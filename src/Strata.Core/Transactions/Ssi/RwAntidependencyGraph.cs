using System;
using System.Collections.Generic;
using Strata.Core.Storage;

namespace Strata.Core.Transactions.Ssi;

public readonly record struct SsiResourceKey
{
    public SsiResourceKey(string tableName, string tupleKey)
    {
        if (string.IsNullOrWhiteSpace(tableName))
        {
            throw new ArgumentException("Table name cannot be null or whitespace.", nameof(tableName));
        }
        ArgumentNullException.ThrowIfNull(tupleKey);
        TableName = tableName.Trim();
        TupleKey = tupleKey;
    }

    public string TableName { get; }
    public string TupleKey { get; }

    public override string ToString() => $"{TableName}:{TupleKey}";
}

internal sealed class SsiResourceKeyComparer : IEqualityComparer<SsiResourceKey>
{
    public static readonly SsiResourceKeyComparer Instance = new();

    public bool Equals(SsiResourceKey x, SsiResourceKey y)
    {
        return string.Equals(x.TableName, y.TableName, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.TupleKey, y.TupleKey, StringComparison.Ordinal);
    }

    public int GetHashCode(SsiResourceKey obj)
    {
        return HashCode.Combine(
            StringComparer.OrdinalIgnoreCase.GetHashCode(obj.TableName ?? string.Empty),
            StringComparer.Ordinal.GetHashCode(obj.TupleKey ?? string.Empty));
    }
}

public sealed record SsiRangePredicate(
    long TransactionId,
    string TableName,
    string MinKeyInclusive,
    string MaxKeyInclusive);

public sealed record RwConflictEdge(
    long ReaderTxId,
    long WriterTxId,
    string TableName,
    string ResourceKey,
    long SequenceNumber,
    bool WriterCommitted,
    long? WriterCommitTimestamp);

public sealed record TransactionConflictSummary(
    long TransactionId,
    int InConflictCount,
    int OutConflictCount,
    int PointReadCount,
    int RangeReadCount,
    int WriteCount,
    IReadOnlyList<RwConflictEdge> IncomingEdges,
    IReadOnlyList<RwConflictEdge> OutgoingEdges);

/// <summary>
/// Grafo direcionado de antidependências leitura-escrita (rw-antidependency) para SSI:
/// rastreia bloqueios SIREAD pontuais e por intervalo de predicado, escritas concorrentes
/// e arestas ReaderTx --rw--&gt; WriterTx com atualização de estado de commit do escritor.
/// </summary>
public sealed class RwAntidependencyGraph
{
    private readonly record struct EdgeKey(
        long ReaderTxId,
        long WriterTxId,
        string TableName,
        string ResourceKey);

    private sealed class EdgeKeyComparer : IEqualityComparer<EdgeKey>
    {
        public static readonly EdgeKeyComparer Instance = new();

        public bool Equals(EdgeKey x, EdgeKey y)
        {
            return x.ReaderTxId == y.ReaderTxId
                && x.WriterTxId == y.WriterTxId
                && string.Equals(x.TableName, y.TableName, StringComparison.OrdinalIgnoreCase)
                && string.Equals(x.ResourceKey, y.ResourceKey, StringComparison.Ordinal);
        }

        public int GetHashCode(EdgeKey obj)
        {
            return HashCode.Combine(
                obj.ReaderTxId,
                obj.WriterTxId,
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.TableName ?? string.Empty),
                StringComparer.Ordinal.GetHashCode(obj.ResourceKey ?? string.Empty));
        }
    }

    private readonly object _sync = new();
    private readonly Dictionary<SsiResourceKey, HashSet<long>> _pointReadsByResource = new(SsiResourceKeyComparer.Instance);
    private readonly Dictionary<SsiResourceKey, HashSet<long>> _writesByResource = new(SsiResourceKeyComparer.Instance);
    private readonly Dictionary<long, HashSet<SsiResourceKey>> _txPointReads = new();
    private readonly Dictionary<long, HashSet<SsiResourceKey>> _txWrites = new();
    private readonly Dictionary<string, List<SsiRangePredicate>> _rangeReadsByTable = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<long, HashSet<string>> _txRangeTables = new();
    private readonly Dictionary<long, List<RwConflictEdge>> _outgoing = new();
    private readonly Dictionary<long, List<RwConflictEdge>> _incoming = new();
    private readonly Dictionary<EdgeKey, RwConflictEdge> _edgesByKey = new(EdgeKeyComparer.Instance);
    private readonly Dictionary<long, long> _committedWriters = new();
    private long _sequenceCounter;

    public int EdgeCount
    {
        get
        {
            lock (_sync)
            {
                return _edgesByKey.Count;
            }
        }
    }

    public int TrackedTransactionCount
    {
        get
        {
            lock (_sync)
            {
                return CollectTrackedTransactionsUnlocked().Count;
            }
        }
    }

    public IReadOnlyList<RwConflictEdge> RecordRead(
        long readerTxId,
        string tableName,
        string tupleKey,
        IReadOnlySet<long>? concurrentTxIds = null)
    {
        ValidateTxId(readerTxId, nameof(readerTxId));
        SsiResourceKey resource = new(tableName, tupleKey);

        lock (_sync)
        {
            AddResourceHolderUnlocked(_pointReadsByResource, _txPointReads, resource, readerTxId);

            if (!_writesByResource.TryGetValue(resource, out HashSet<long>? writers) || writers.Count == 0)
            {
                return Array.Empty<RwConflictEdge>();
            }

            List<RwConflictEdge> created = new();
            foreach (long writerTxId in writers)
            {
                if (writerTxId == readerTxId || !IsConcurrentMatch(writerTxId, concurrentTxIds))
                {
                    continue;
                }

                RwConflictEdge? added = TryAddEdgeUnlocked(readerTxId, writerTxId, resource.TableName, resource.TupleKey);
                if (added is not null)
                {
                    created.Add(added);
                }
            }
            return created;
        }
    }

    public IReadOnlyList<RwConflictEdge> RecordRangeRead(
        long readerTxId,
        string tableName,
        string minKeyInclusive,
        string maxKeyInclusive,
        IReadOnlySet<long>? concurrentTxIds = null)
    {
        ValidateTxId(readerTxId, nameof(readerTxId));
        if (string.IsNullOrWhiteSpace(tableName))
        {
            throw new ArgumentException("Table name cannot be null or whitespace.", nameof(tableName));
        }
        ArgumentNullException.ThrowIfNull(minKeyInclusive);
        ArgumentNullException.ThrowIfNull(maxKeyInclusive);

        if (string.CompareOrdinal(minKeyInclusive, maxKeyInclusive) > 0)
        {
            throw new StrataStorageException(
                "ST8110",
                $"Invalid range predicate [{minKeyInclusive}, {maxKeyInclusive}] on table '{tableName}'.");
        }

        string normalizedTable = tableName.Trim();
        SsiRangePredicate predicate = new(readerTxId, normalizedTable, minKeyInclusive, maxKeyInclusive);

        lock (_sync)
        {
            if (!_rangeReadsByTable.TryGetValue(normalizedTable, out List<SsiRangePredicate>? predicates))
            {
                predicates = new List<SsiRangePredicate>();
                _rangeReadsByTable[normalizedTable] = predicates;
            }
            if (!predicates.Contains(predicate))
            {
                predicates.Add(predicate);
            }

            if (!_txRangeTables.TryGetValue(readerTxId, out HashSet<string>? tables))
            {
                tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                _txRangeTables[readerTxId] = tables;
            }
            tables.Add(normalizedTable);

            List<RwConflictEdge> created = new();
            foreach (KeyValuePair<SsiResourceKey, HashSet<long>> pair in _writesByResource)
            {
                if (!string.Equals(pair.Key.TableName, normalizedTable, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (string.CompareOrdinal(pair.Key.TupleKey, minKeyInclusive) < 0
                    || string.CompareOrdinal(pair.Key.TupleKey, maxKeyInclusive) > 0)
                {
                    continue;
                }

                foreach (long writerTxId in pair.Value)
                {
                    if (writerTxId == readerTxId || !IsConcurrentMatch(writerTxId, concurrentTxIds))
                    {
                        continue;
                    }

                    RwConflictEdge? added = TryAddEdgeUnlocked(readerTxId, writerTxId, normalizedTable, pair.Key.TupleKey);
                    if (added is not null)
                    {
                        created.Add(added);
                    }
                }
            }
            return created;
        }
    }

    public IReadOnlyList<RwConflictEdge> RecordWrite(
        long writerTxId,
        string tableName,
        string tupleKey,
        IReadOnlySet<long>? concurrentTxIds = null)
    {
        ValidateTxId(writerTxId, nameof(writerTxId));
        SsiResourceKey resource = new(tableName, tupleKey);

        lock (_sync)
        {
            AddResourceHolderUnlocked(_writesByResource, _txWrites, resource, writerTxId);
            List<RwConflictEdge> created = new();

            if (_pointReadsByResource.TryGetValue(resource, out HashSet<long>? readers))
            {
                foreach (long readerTxId in readers)
                {
                    if (readerTxId == writerTxId || !IsConcurrentMatch(readerTxId, concurrentTxIds))
                    {
                        continue;
                    }

                    RwConflictEdge? added = TryAddEdgeUnlocked(readerTxId, writerTxId, resource.TableName, resource.TupleKey);
                    if (added is not null)
                    {
                        created.Add(added);
                    }
                }
            }

            if (_rangeReadsByTable.TryGetValue(resource.TableName, out List<SsiRangePredicate>? predicates))
            {
                foreach (SsiRangePredicate pred in predicates)
                {
                    if (pred.TransactionId == writerTxId || !IsConcurrentMatch(pred.TransactionId, concurrentTxIds))
                    {
                        continue;
                    }
                    if (string.CompareOrdinal(pred.MinKeyInclusive, resource.TupleKey) <= 0
                        && string.CompareOrdinal(resource.TupleKey, pred.MaxKeyInclusive) <= 0)
                    {
                        RwConflictEdge? added = TryAddEdgeUnlocked(
                            pred.TransactionId,
                            writerTxId,
                            resource.TableName,
                            resource.TupleKey);
                        if (added is not null)
                        {
                            created.Add(added);
                        }
                    }
                }
            }

            return created;
        }
    }

    public bool AddRwConflict(
        long readerTxId,
        long writerTxId,
        string tableName,
        string resourceKey,
        bool writerCommitted = false,
        long? writerCommitTimestamp = null)
    {
        ValidateTxId(readerTxId, nameof(readerTxId));
        ValidateTxId(writerTxId, nameof(writerTxId));
        if (string.IsNullOrWhiteSpace(tableName))
        {
            throw new ArgumentException("Table name cannot be null or whitespace.", nameof(tableName));
        }
        ArgumentNullException.ThrowIfNull(resourceKey);
        if (writerCommitTimestamp.HasValue && writerCommitTimestamp.Value <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(writerCommitTimestamp),
                "Writer commit timestamp must be positive.");
        }
        if (readerTxId == writerTxId)
        {
            throw new StrataStorageException(
                "ST8111",
                $"Self-antidependency edge is invalid for transaction {readerTxId}.");
        }

        string normalizedTable = tableName.Trim();
        lock (_sync)
        {
            if (writerCommitted && writerCommitTimestamp.HasValue)
            {
                _committedWriters[writerTxId] = writerCommitTimestamp.Value;
            }

            EdgeKey edgeKey = new(readerTxId, writerTxId, normalizedTable, resourceKey);
            if (_edgesByKey.TryGetValue(edgeKey, out RwConflictEdge? existing))
            {
                if (writerCommitted && (!existing.WriterCommitted || existing.WriterCommitTimestamp != writerCommitTimestamp))
                {
                    RwConflictEdge updated = existing with
                    {
                        WriterCommitted = true,
                        WriterCommitTimestamp = writerCommitTimestamp ?? existing.WriterCommitTimestamp
                    };
                    ReplaceEdgeUnlocked(edgeKey, updated);
                }
                return false;
            }

            bool committed = writerCommitted || _committedWriters.ContainsKey(writerTxId);
            long? commitTs = writerCommitTimestamp
                ?? (_committedWriters.TryGetValue(writerTxId, out long knownCommitTs) ? knownCommitTs : null);
            RwConflictEdge edge = new(
                readerTxId,
                writerTxId,
                normalizedTable,
                resourceKey,
                ++_sequenceCounter,
                committed,
                commitTs);
            StoreNewEdgeUnlocked(edgeKey, edge);
            return true;
        }
    }

    public int MarkWriterCommitted(long writerTxId, long commitTimestamp)
    {
        ValidateTxId(writerTxId, nameof(writerTxId));
        if (commitTimestamp <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(commitTimestamp), "Commit timestamp must be positive.");
        }

        lock (_sync)
        {
            _committedWriters[writerTxId] = commitTimestamp;
            if (!_incoming.TryGetValue(writerTxId, out List<RwConflictEdge>? inEdges) || inEdges.Count == 0)
            {
                return 0;
            }

            int updatedCount = 0;
            for (int i = 0; i < inEdges.Count; i++)
            {
                RwConflictEdge current = inEdges[i];
                if (current.WriterCommitted && current.WriterCommitTimestamp == commitTimestamp)
                {
                    continue;
                }
                RwConflictEdge updated = current with
                {
                    WriterCommitted = true,
                    WriterCommitTimestamp = commitTimestamp
                };
                inEdges[i] = updated;
                EdgeKey key = new(updated.ReaderTxId, updated.WriterTxId, updated.TableName, updated.ResourceKey);
                _edgesByKey[key] = updated;
                UpdateEdgeInListUnlocked(_outgoing, updated.ReaderTxId, key, updated);
                updatedCount += 1;
            }
            return updatedCount;
        }
    }

    public bool HasEdge(long readerTxId, long writerTxId)
    {
        ValidateTxId(readerTxId, nameof(readerTxId));
        ValidateTxId(writerTxId, nameof(writerTxId));

        lock (_sync)
        {
            if (!_outgoing.TryGetValue(readerTxId, out List<RwConflictEdge>? outEdges))
            {
                return false;
            }
            foreach (RwConflictEdge edge in outEdges)
            {
                if (edge.WriterTxId == writerTxId)
                {
                    return true;
                }
            }
            return false;
        }
    }

    public bool HasInAndOutConflicts(long txId)
    {
        ValidateTxId(txId, nameof(txId));
        lock (_sync)
        {
            bool hasIn = _incoming.TryGetValue(txId, out List<RwConflictEdge>? inEdges) && inEdges.Count > 0;
            bool hasOut = _outgoing.TryGetValue(txId, out List<RwConflictEdge>? outEdges) && outEdges.Count > 0;
            return hasIn && hasOut;
        }
    }

    public IReadOnlyList<RwConflictEdge> GetIncomingEdges(long txId)
    {
        ValidateTxId(txId, nameof(txId));
        lock (_sync)
        {
            return _incoming.TryGetValue(txId, out List<RwConflictEdge>? edges)
                ? edges.ToArray()
                : Array.Empty<RwConflictEdge>();
        }
    }

    public IReadOnlyList<RwConflictEdge> GetOutgoingEdges(long txId)
    {
        ValidateTxId(txId, nameof(txId));
        lock (_sync)
        {
            return _outgoing.TryGetValue(txId, out List<RwConflictEdge>? edges)
                ? edges.ToArray()
                : Array.Empty<RwConflictEdge>();
        }
    }

    public IReadOnlyList<RwConflictEdge> GetAllEdges()
    {
        lock (_sync)
        {
            List<RwConflictEdge> edges = new(_edgesByKey.Values);
            edges.Sort(static (a, b) => a.SequenceNumber.CompareTo(b.SequenceNumber));
            return edges;
        }
    }

    public IReadOnlyList<long> GetAllTrackedTransactions()
    {
        lock (_sync)
        {
            List<long> txIds = new(CollectTrackedTransactionsUnlocked());
            txIds.Sort();
            return txIds;
        }
    }

    public TransactionConflictSummary GetTransactionSummary(long txId)
    {
        ValidateTxId(txId, nameof(txId));
        lock (_sync)
        {
            RwConflictEdge[] incoming = _incoming.TryGetValue(txId, out List<RwConflictEdge>? inList)
                ? inList.ToArray()
                : Array.Empty<RwConflictEdge>();
            RwConflictEdge[] outgoing = _outgoing.TryGetValue(txId, out List<RwConflictEdge>? outList)
                ? outList.ToArray()
                : Array.Empty<RwConflictEdge>();
            int pointReads = _txPointReads.TryGetValue(txId, out HashSet<SsiResourceKey>? pr) ? pr.Count : 0;
            int writes = _txWrites.TryGetValue(txId, out HashSet<SsiResourceKey>? wr) ? wr.Count : 0;
            int rangeReads = CountRangeReadsForTxUnlocked(txId);

            return new TransactionConflictSummary(
                txId,
                incoming.Length,
                outgoing.Length,
                pointReads,
                rangeReads,
                writes,
                incoming,
                outgoing);
        }
    }

    public int RemoveTransaction(long txId)
    {
        ValidateTxId(txId, nameof(txId));
        lock (_sync)
        {
            RemoveTxResourcesUnlocked(_txPointReads, _pointReadsByResource, txId);
            RemoveTxResourcesUnlocked(_txWrites, _writesByResource, txId);
            RemoveTxRangePredicatesUnlocked(txId);
            _committedWriters.Remove(txId);

            int removedEdges = 0;
            if (_outgoing.Remove(txId, out List<RwConflictEdge>? outEdges))
            {
                foreach (RwConflictEdge edge in outEdges)
                {
                    EdgeKey key = new(edge.ReaderTxId, edge.WriterTxId, edge.TableName, edge.ResourceKey);
                    if (_edgesByKey.Remove(key))
                    {
                        removedEdges += 1;
                    }
                    RemoveMatchingEdgesFromMapUnlocked(_incoming, edge.WriterTxId, readerTxId: txId, writerTxId: edge.WriterTxId);
                }
            }

            if (_incoming.Remove(txId, out List<RwConflictEdge>? inEdges))
            {
                foreach (RwConflictEdge edge in inEdges)
                {
                    EdgeKey key = new(edge.ReaderTxId, edge.WriterTxId, edge.TableName, edge.ResourceKey);
                    if (_edgesByKey.Remove(key))
                    {
                        removedEdges += 1;
                    }
                    RemoveMatchingEdgesFromMapUnlocked(_outgoing, edge.ReaderTxId, readerTxId: edge.ReaderTxId, writerTxId: txId);
                }
            }

            return removedEdges;
        }
    }

    private RwConflictEdge? TryAddEdgeUnlocked(long readerTxId, long writerTxId, string tableName, string resourceKey)
    {
        EdgeKey key = new(readerTxId, writerTxId, tableName, resourceKey);
        if (_edgesByKey.ContainsKey(key))
        {
            return null;
        }

        bool writerCommitted = _committedWriters.TryGetValue(writerTxId, out long commitTs);
        RwConflictEdge edge = new(
            readerTxId,
            writerTxId,
            tableName,
            resourceKey,
            ++_sequenceCounter,
            writerCommitted,
            writerCommitted ? commitTs : null);
        StoreNewEdgeUnlocked(key, edge);
        return edge;
    }

    private void StoreNewEdgeUnlocked(EdgeKey key, RwConflictEdge edge)
    {
        _edgesByKey[key] = edge;
        if (!_outgoing.TryGetValue(edge.ReaderTxId, out List<RwConflictEdge>? outList))
        {
            outList = new List<RwConflictEdge>();
            _outgoing[edge.ReaderTxId] = outList;
        }
        outList.Add(edge);

        if (!_incoming.TryGetValue(edge.WriterTxId, out List<RwConflictEdge>? inList))
        {
            inList = new List<RwConflictEdge>();
            _incoming[edge.WriterTxId] = inList;
        }
        inList.Add(edge);
    }

    private void ReplaceEdgeUnlocked(EdgeKey key, RwConflictEdge updated)
    {
        _edgesByKey[key] = updated;
        UpdateEdgeInListUnlocked(_outgoing, updated.ReaderTxId, key, updated);
        UpdateEdgeInListUnlocked(_incoming, updated.WriterTxId, key, updated);
    }

    private static void UpdateEdgeInListUnlocked(
        Dictionary<long, List<RwConflictEdge>> map,
        long txId,
        EdgeKey key,
        RwConflictEdge updated)
    {
        if (!map.TryGetValue(txId, out List<RwConflictEdge>? list))
        {
            return;
        }
        for (int i = 0; i < list.Count; i++)
        {
            EdgeKey candidate = new(list[i].ReaderTxId, list[i].WriterTxId, list[i].TableName, list[i].ResourceKey);
            if (EdgeKeyComparer.Instance.Equals(candidate, key))
            {
                list[i] = updated;
            }
        }
    }

    private static void RemoveMatchingEdgesFromMapUnlocked(
        Dictionary<long, List<RwConflictEdge>> map,
        long bucketTxId,
        long readerTxId,
        long writerTxId)
    {
        if (!map.TryGetValue(bucketTxId, out List<RwConflictEdge>? list))
        {
            return;
        }
        for (int i = list.Count - 1; i >= 0; i--)
        {
            if (list[i].ReaderTxId == readerTxId && list[i].WriterTxId == writerTxId)
            {
                list.RemoveAt(i);
            }
        }
        if (list.Count == 0)
        {
            map.Remove(bucketTxId);
        }
    }

    private static void AddResourceHolderUnlocked(
        Dictionary<SsiResourceKey, HashSet<long>> byResource,
        Dictionary<long, HashSet<SsiResourceKey>> byTx,
        SsiResourceKey resource,
        long txId)
    {
        if (!byResource.TryGetValue(resource, out HashSet<long>? holders))
        {
            holders = new HashSet<long>();
            byResource[resource] = holders;
        }
        holders.Add(txId);

        if (!byTx.TryGetValue(txId, out HashSet<SsiResourceKey>? resources))
        {
            resources = new HashSet<SsiResourceKey>(SsiResourceKeyComparer.Instance);
            byTx[txId] = resources;
        }
        resources.Add(resource);
    }

    private static void RemoveTxResourcesUnlocked(
        Dictionary<long, HashSet<SsiResourceKey>> byTx,
        Dictionary<SsiResourceKey, HashSet<long>> byResource,
        long txId)
    {
        if (!byTx.Remove(txId, out HashSet<SsiResourceKey>? keys))
        {
            return;
        }
        foreach (SsiResourceKey key in keys)
        {
            if (byResource.TryGetValue(key, out HashSet<long>? holders))
            {
                holders.Remove(txId);
                if (holders.Count == 0)
                {
                    byResource.Remove(key);
                }
            }
        }
    }

    private void RemoveTxRangePredicatesUnlocked(long txId)
    {
        if (!_txRangeTables.Remove(txId, out HashSet<string>? tables))
        {
            return;
        }
        foreach (string table in tables)
        {
            if (!_rangeReadsByTable.TryGetValue(table, out List<SsiRangePredicate>? list))
            {
                continue;
            }
            for (int i = list.Count - 1; i >= 0; i--)
            {
                if (list[i].TransactionId == txId)
                {
                    list.RemoveAt(i);
                }
            }
            if (list.Count == 0)
            {
                _rangeReadsByTable.Remove(table);
            }
        }
    }

    private int CountRangeReadsForTxUnlocked(long txId)
    {
        if (!_txRangeTables.TryGetValue(txId, out HashSet<string>? tables))
        {
            return 0;
        }
        int count = 0;
        foreach (string table in tables)
        {
            if (_rangeReadsByTable.TryGetValue(table, out List<SsiRangePredicate>? list))
            {
                foreach (SsiRangePredicate pred in list)
                {
                    if (pred.TransactionId == txId)
                    {
                        count += 1;
                    }
                }
            }
        }
        return count;
    }

    private HashSet<long> CollectTrackedTransactionsUnlocked()
    {
        HashSet<long> txIds = new();
        foreach (long id in _txPointReads.Keys)
        {
            txIds.Add(id);
        }
        foreach (long id in _txWrites.Keys)
        {
            txIds.Add(id);
        }
        foreach (long id in _txRangeTables.Keys)
        {
            txIds.Add(id);
        }
        foreach (long id in _outgoing.Keys)
        {
            txIds.Add(id);
        }
        foreach (long id in _incoming.Keys)
        {
            txIds.Add(id);
        }
        foreach (long id in _committedWriters.Keys)
        {
            txIds.Add(id);
        }
        return txIds;
    }

    private static bool IsConcurrentMatch(long otherTxId, IReadOnlySet<long>? concurrentTxIds)
    {
        return concurrentTxIds is null || concurrentTxIds.Contains(otherTxId);
    }

    private static void ValidateTxId(long txId, string paramName)
    {
        if (txId <= 0)
        {
            throw new ArgumentOutOfRangeException(paramName, $"Transaction ID must be positive (received {txId}).");
        }
    }
}
