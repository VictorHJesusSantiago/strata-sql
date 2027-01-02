using System;
using System.Collections.Generic;
using Strata.Core.Storage;

namespace Strata.Core.Transactions.Ssi;

public sealed record CommittedTransactionRetention(
    long TransactionId,
    long StartTimestamp,
    long CommitTimestamp,
    bool HasActiveConcurrentNeighbors);

public sealed record EpochCollectionResult(
    long EpochId,
    long SafeHorizonTimestamp,
    int ReclaimedTransactionCount,
    int ReclaimedGraphEdges,
    int ReclaimedOracleCommits,
    int RetainedCommittedCount,
    int ActiveTransactionCount,
    IReadOnlyList<long> ReclaimedTransactionIds);

public sealed record EpochGcDiagnostics(
    long CurrentEpochId,
    long LastSafeHorizon,
    int ActiveTrackedCount,
    int CommittedRetainedCount,
    long TotalReclaimedTransactions,
    long TotalReclaimedEdges,
    int HighWatermarkLimit,
    bool IsUnderPressure);

/// <summary>
/// Coletor de lixo baseado em épocas para SSI: retém transações confirmadas enquanto transações ativas
/// concorrentes (ou vizinhos de 1 salto no grafo rw-antidependency) ainda puderem formar ciclos tardios,
/// liberando arestas do grafo e históricos do oráculo somente após o avanço seguro do horizonte.
/// </summary>
public sealed class EpochGarbageCollector
{
    private readonly record struct RetainedCommitInfo(long StartTimestamp, long CommitTimestamp);

    private readonly object _sync = new();
    private readonly int _highWatermarkRetainedCount;
    private readonly bool _requireClusterBarrierForReclaim;
    private readonly Dictionary<long, long> _activeStartTimestamps = new();
    private readonly Dictionary<long, RetainedCommitInfo> _retainedCommitted = new();
    private long _currentEpochId;
    private long _lastSafeHorizon;
    private long _maxObservedCommitTimestamp;
    private long _totalReclaimedTransactions;
    private long _totalReclaimedEdges;

    public EpochGarbageCollector(
        int highWatermarkRetainedCount = 10_000,
        bool requireClusterBarrierForReclaim = true)
    {
        if (highWatermarkRetainedCount < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(highWatermarkRetainedCount),
                "High watermark limit must be >= 1.");
        }

        _highWatermarkRetainedCount = highWatermarkRetainedCount;
        _requireClusterBarrierForReclaim = requireClusterBarrierForReclaim;
    }

    public int HighWatermarkLimit => _highWatermarkRetainedCount;
    public bool RequireClusterBarrierForReclaim => _requireClusterBarrierForReclaim;

    public long CurrentEpochId
    {
        get
        {
            lock (_sync)
            {
                return _currentEpochId;
            }
        }
    }

    public int ActiveCount
    {
        get
        {
            lock (_sync)
            {
                return _activeStartTimestamps.Count;
            }
        }
    }

    public int RetainedCommittedCount
    {
        get
        {
            lock (_sync)
            {
                return _retainedCommitted.Count;
            }
        }
    }

    public void RegisterActiveTransaction(long txId, long startTimestamp)
    {
        ValidateTxId(txId, nameof(txId));
        if (startTimestamp <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(startTimestamp), "Start timestamp must be positive.");
        }

        lock (_sync)
        {
            if (_activeStartTimestamps.ContainsKey(txId) || _retainedCommitted.ContainsKey(txId))
            {
                throw new StrataStorageException(
                    "ST8140",
                    $"Transaction {txId} is already registered in EpochGarbageCollector.");
            }
            _activeStartTimestamps[txId] = startTimestamp;
        }
    }

    public void MarkTransactionCommitted(long txId, long commitTimestamp)
    {
        ValidateTxId(txId, nameof(txId));
        if (commitTimestamp <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(commitTimestamp), "Commit timestamp must be positive.");
        }

        lock (_sync)
        {
            if (_retainedCommitted.ContainsKey(txId))
            {
                throw new StrataStorageException(
                    "ST8141",
                    $"Transaction {txId} is already marked committed in EpochGarbageCollector.");
            }
            if (!_activeStartTimestamps.TryGetValue(txId, out long startTs))
            {
                throw new StrataStorageException(
                    "ST8142",
                    $"Transaction {txId} is not active in EpochGarbageCollector.");
            }
            if (commitTimestamp < startTs)
            {
                throw new StrataStorageException(
                    "ST8143",
                    $"Commit timestamp {commitTimestamp} cannot precede start timestamp {startTs} for transaction {txId}.");
            }
            _activeStartTimestamps.Remove(txId);

            _retainedCommitted[txId] = new RetainedCommitInfo(startTs, commitTimestamp);
            if (commitTimestamp > _maxObservedCommitTimestamp)
            {
                _maxObservedCommitTimestamp = commitTimestamp;
            }
        }
    }

    public bool MarkTransactionAborted(long txId)
    {
        ValidateTxId(txId, nameof(txId));
        lock (_sync)
        {
            bool removedActive = _activeStartTimestamps.Remove(txId);
            bool removedCommitted = _retainedCommitted.Remove(txId);
            return removedActive || removedCommitted;
        }
    }

    public long ComputeSafeHorizon(CommitTimestampOracle? oracle = null)
    {
        lock (_sync)
        {
            return ComputeSafeHorizonUnlocked(oracle);
        }
    }

    public IReadOnlyList<long> FindReclaimableTransactions(
        RwAntidependencyGraph graph,
        long safeHorizon,
        int? maxCount = null)
    {
        ArgumentNullException.ThrowIfNull(graph);
        if (safeHorizon < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(safeHorizon), "Safe horizon cannot be negative.");
        }
        if (maxCount.HasValue && maxCount.Value < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxCount), "Max reclaim count must be >= 1.");
        }

        lock (_sync)
        {
            return FindReclaimableTransactionsUnlocked(graph, safeHorizon, maxCount);
        }
    }

    public EpochCollectionResult Collect(
        RwAntidependencyGraph graph,
        CommitTimestampOracle? oracle = null,
        int? maxReclaimCount = null)
    {
        ArgumentNullException.ThrowIfNull(graph);
        if (maxReclaimCount.HasValue && maxReclaimCount.Value < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxReclaimCount), "Max reclaim count must be >= 1.");
        }

        List<long> reclaimable;
        long epochId;
        long safeHorizon;
        int activeCount;
        int retainedCountAfter;

        lock (_sync)
        {
            _currentEpochId += 1;
            epochId = _currentEpochId;
            safeHorizon = ComputeSafeHorizonUnlocked(oracle);
            if (safeHorizon > _lastSafeHorizon)
            {
                _lastSafeHorizon = safeHorizon;
            }

            reclaimable = FindReclaimableTransactionsUnlocked(graph, safeHorizon, maxReclaimCount);
            foreach (long txId in reclaimable)
            {
                _retainedCommitted.Remove(txId);
            }

            activeCount = _activeStartTimestamps.Count;
            retainedCountAfter = _retainedCommitted.Count;
        }

        int reclaimedEdges = 0;
        foreach (long txId in reclaimable)
        {
            reclaimedEdges += graph.RemoveTransaction(txId);
        }

        int reclaimedOracleCommits = oracle is not null && reclaimable.Count > 0
            ? oracle.PruneCommittedTransactions(reclaimable)
            : 0;

        lock (_sync)
        {
            _totalReclaimedTransactions += reclaimable.Count;
            _totalReclaimedEdges += reclaimedEdges;
        }

        return new EpochCollectionResult(
            epochId,
            safeHorizon,
            reclaimable.Count,
            reclaimedEdges,
            reclaimedOracleCommits,
            retainedCountAfter,
            activeCount,
            reclaimable);
    }

    public IReadOnlyList<CommittedTransactionRetention> GetRetainedTransactions(
        RwAntidependencyGraph? graph = null,
        long? safeHorizon = null)
    {
        lock (_sync)
        {
            long horizon = safeHorizon ?? ComputeSafeHorizonUnlocked(null);
            HashSet<long> protectedSet = graph is not null && _requireClusterBarrierForReclaim
                ? BuildProtectedTransactionsUnlocked(graph, horizon)
                : new HashSet<long>();

            List<CommittedTransactionRetention> result = new(_retainedCommitted.Count);
            foreach (KeyValuePair<long, RetainedCommitInfo> pair in _retainedCommitted)
            {
                bool hasConcurrentNeighbor = pair.Value.CommitTimestamp > horizon || protectedSet.Contains(pair.Key);
                result.Add(new CommittedTransactionRetention(
                    pair.Key,
                    pair.Value.StartTimestamp,
                    pair.Value.CommitTimestamp,
                    hasConcurrentNeighbor));
            }
            result.Sort(static (a, b) => a.CommitTimestamp.CompareTo(b.CommitTimestamp));
            return result;
        }
    }

    public EpochGcDiagnostics GetDiagnostics()
    {
        lock (_sync)
        {
            return new EpochGcDiagnostics(
                _currentEpochId,
                _lastSafeHorizon,
                _activeStartTimestamps.Count,
                _retainedCommitted.Count,
                _totalReclaimedTransactions,
                _totalReclaimedEdges,
                _highWatermarkRetainedCount,
                _retainedCommitted.Count >= _highWatermarkRetainedCount);
        }
    }

    private long ComputeSafeHorizonUnlocked(CommitTimestampOracle? oracle)
    {
        long horizon = long.MaxValue;
        bool hasActive = false;

        foreach (long startTs in _activeStartTimestamps.Values)
        {
            hasActive = true;
            if (startTs < horizon)
            {
                horizon = startTs;
            }
        }

        if (oracle is not null)
        {
            long? oracleOldest = oracle.GetOldestActiveSnapshotTimestamp();
            if (oracleOldest.HasValue)
            {
                hasActive = true;
                if (oracleOldest.Value < horizon)
                {
                    horizon = oracleOldest.Value;
                }
            }
            else if (!hasActive)
            {
                return Math.Max(_maxObservedCommitTimestamp, oracle.CurrentTimestamp);
            }
        }

        return hasActive ? horizon : _maxObservedCommitTimestamp;
    }

    private List<long> FindReclaimableTransactionsUnlocked(
        RwAntidependencyGraph graph,
        long safeHorizon,
        int? maxCount)
    {
        HashSet<long> protectedSet = _requireClusterBarrierForReclaim
            ? BuildProtectedTransactionsUnlocked(graph, safeHorizon)
            : new HashSet<long>();

        List<(long TxId, long CommitTs)> candidates = new();
        foreach (KeyValuePair<long, RetainedCommitInfo> pair in _retainedCommitted)
        {
            if (pair.Value.CommitTimestamp > safeHorizon)
            {
                continue;
            }
            if (protectedSet.Contains(pair.Key))
            {
                continue;
            }
            candidates.Add((pair.Key, pair.Value.CommitTimestamp));
        }

        candidates.Sort(static (a, b) =>
        {
            int cmp = a.CommitTs.CompareTo(b.CommitTs);
            return cmp != 0 ? cmp : a.TxId.CompareTo(b.TxId);
        });

        int limit = maxCount.HasValue ? Math.Min(maxCount.Value, candidates.Count) : candidates.Count;
        List<long> selected = new(limit);
        for (int i = 0; i < limit; i++)
        {
            selected.Add(candidates[i].TxId);
        }
        return selected;
    }

    private HashSet<long> BuildProtectedTransactionsUnlocked(RwAntidependencyGraph graph, long safeHorizon)
    {
        HashSet<long> unsafeAnchors = new();
        foreach (long activeTxId in _activeStartTimestamps.Keys)
        {
            unsafeAnchors.Add(activeTxId);
        }
        foreach (KeyValuePair<long, RetainedCommitInfo> pair in _retainedCommitted)
        {
            if (pair.Value.CommitTimestamp > safeHorizon)
            {
                unsafeAnchors.Add(pair.Key);
            }
        }

        HashSet<long> protectedTxIds = new(unsafeAnchors);
        foreach (long anchor in unsafeAnchors)
        {
            foreach (RwConflictEdge outEdge in graph.GetOutgoingEdges(anchor))
            {
                protectedTxIds.Add(outEdge.WriterTxId);
            }
            foreach (RwConflictEdge inEdge in graph.GetIncomingEdges(anchor))
            {
                protectedTxIds.Add(inEdge.ReaderTxId);
            }
        }
        return protectedTxIds;
    }

    private static void ValidateTxId(long txId, string paramName)
    {
        if (txId <= 0)
        {
            throw new ArgumentOutOfRangeException(paramName, $"Transaction ID must be positive (received {txId}).");
        }
    }
}
