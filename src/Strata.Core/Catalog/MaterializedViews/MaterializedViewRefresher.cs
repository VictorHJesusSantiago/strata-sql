using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Strata.Core.Catalog;
using Strata.Core.Engine;
using Strata.Core.Storage;

namespace Strata.Core.Catalog.MaterializedViews;

public enum RefreshMode
{
    Complete = 1,
    ConcurrentDiff = 2,
    IncrementalDelta = 3
}

public sealed record MaterializedRow(string RowKey, IReadOnlyList<DbValue> Values);

public sealed record RefreshDeltaSummary(
    int InsertedRows,
    int UpdatedRows,
    int DeletedRows,
    int UnchangedRows);

public sealed record RefreshExecutionReport(
    string QualifiedName,
    RefreshMode Mode,
    bool SkippedBecauseFresh,
    RefreshDeltaSummary Delta,
    long ResultingRowCount,
    long DurationMs,
    long DataChecksum);

/// <summary>
/// Executor de atualização (refresh) de views materializadas com suporte a modos completo,
/// concorrente por diff de chaves, delta incremental e cascata topológica por dependência.
/// </summary>
public sealed class MaterializedViewRefresher
{
    private readonly MaterializedViewRegistry _registry;
    private readonly Func<long> _clockProvider;
    private readonly Dictionary<string, List<MaterializedRow>> _snapshots = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _activeRefreshes = new(StringComparer.OrdinalIgnoreCase);

    public MaterializedViewRefresher(MaterializedViewRegistry registry, Func<long>? clockProvider = null)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _clockProvider = clockProvider ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    public bool IsRefreshing(string schemaName, string viewName)
    {
        string key = DependencyGraphResolver.NormalizeKey(schemaName, viewName);
        return _activeRefreshes.Contains(key);
    }

    public IReadOnlyList<MaterializedRow> ReadSnapshot(string schemaName, string viewName)
    {
        MaterializedViewEntry entry = _registry.GetOrThrow(schemaName, viewName);
        if (entry.State == MaterializedViewState.Unpopulated)
        {
            throw new StrataStorageException("ST2301", $"View materializada '{entry.Definition.SchemaName}.{entry.Definition.ViewName}' ainda não foi populada (WITH NO DATA).");
        }
        if (entry.State == MaterializedViewState.Invalid)
        {
            throw new StrataStorageException("ST2302", $"View materializada '{entry.Definition.SchemaName}.{entry.Definition.ViewName}' está inválida: {entry.InvalidationReason}");
        }
        string key = DependencyGraphResolver.NormalizeKey(schemaName, viewName);
        return _snapshots.TryGetValue(key, out List<MaterializedRow>? rows) ? rows.AsReadOnly() : Array.Empty<MaterializedRow>();
    }

    public RefreshExecutionReport RefreshView(
        string schemaName,
        string viewName,
        Func<IReadOnlyList<MaterializedRow>> queryEvaluator,
        RefreshMode mode = RefreshMode.Complete,
        bool forceIfFresh = false)
    {
        ArgumentNullException.ThrowIfNull(queryEvaluator);
        MaterializedViewEntry entry = _registry.GetOrThrow(schemaName, viewName);
        string key = DependencyGraphResolver.NormalizeKey(entry.Definition.SchemaName, entry.Definition.ViewName);

        if (entry.State == MaterializedViewState.Invalid)
        {
            throw new StrataStorageException("ST2302", $"Não é possível atualizar view inválida '{key}': {entry.InvalidationReason}");
        }

        List<MaterializedRow> existing = _snapshots.TryGetValue(key, out List<MaterializedRow>? found) ? found : new List<MaterializedRow>();
        if (entry.State == MaterializedViewState.Fresh && !forceIfFresh)
        {
            return new RefreshExecutionReport(
                key,
                mode,
                SkippedBecauseFresh: true,
                new RefreshDeltaSummary(0, 0, 0, existing.Count),
                existing.Count,
                DurationMs: 0L,
                entry.DataChecksum);
        }

        if (!_activeRefreshes.Add(key))
        {
            throw new StrataStorageException("ST2303", $"Atualização concorrente já em andamento para '{key}'.");
        }

        try
        {
            long started = _clockProvider();
            IReadOnlyList<MaterializedRow> evaluated = queryEvaluator()
                ?? throw new StrataStorageException("ST2304", $"Avaliador da view '{key}' retornou conjunto nulo.");
            ValidateRowsAgainstSchema(entry, evaluated, requireUniqueKeys: mode != RefreshMode.Complete);

            RefreshDeltaSummary delta;
            List<MaterializedRow> nextSnapshot;
            if (mode == RefreshMode.Complete)
            {
                delta = new RefreshDeltaSummary(evaluated.Count, 0, existing.Count, 0);
                nextSnapshot = evaluated.ToList();
            }
            else
            {
                nextSnapshot = ComputeSnapshotDiff(existing, evaluated, out delta);
            }

            _snapshots[key] = nextSnapshot;
            long checksum = ComputeSnapshotChecksum(nextSnapshot);
            long finished = _clockProvider();
            long duration = Math.Max(0L, finished - started);
            _registry.MarkPopulated(entry.Definition.SchemaName, entry.Definition.ViewName, nextSnapshot.Count, finished, checksum);
            return new RefreshExecutionReport(key, mode, SkippedBecauseFresh: false, delta, nextSnapshot.Count, duration, checksum);
        }
        finally
        {
            _activeRefreshes.Remove(key);
        }
    }

    public RefreshExecutionReport ApplyIncrementalDelta(
        string schemaName,
        string viewName,
        IReadOnlyList<MaterializedRow> upserts,
        IReadOnlyList<string> deletedKeys)
    {
        ArgumentNullException.ThrowIfNull(upserts);
        ArgumentNullException.ThrowIfNull(deletedKeys);

        MaterializedViewEntry entry = _registry.GetOrThrow(schemaName, viewName);
        string key = DependencyGraphResolver.NormalizeKey(entry.Definition.SchemaName, entry.Definition.ViewName);
        if (entry.State == MaterializedViewState.Unpopulated)
        {
            throw new StrataStorageException("ST2301", $"View '{key}' não está populada para receber delta incremental.");
        }
        if (entry.State == MaterializedViewState.Invalid)
        {
            throw new StrataStorageException("ST2302", $"View '{key}' está inválida e não aceita delta incremental.");
        }
        if (!_activeRefreshes.Add(key))
        {
            throw new StrataStorageException("ST2303", $"Atualização concorrente já em andamento para '{key}'.");
        }

        try
        {
            long started = _clockProvider();
            ValidateRowsAgainstSchema(entry, upserts, requireUniqueKeys: true);
            List<MaterializedRow> current = _snapshots.TryGetValue(key, out List<MaterializedRow>? existing)
                ? existing
                : new List<MaterializedRow>();

            Dictionary<string, MaterializedRow> map = new(StringComparer.Ordinal);
            foreach (MaterializedRow row in current)
            {
                map[row.RowKey] = row;
            }

            int deleted = 0;
            foreach (string delKey in deletedKeys)
            {
                if (!string.IsNullOrWhiteSpace(delKey) && map.Remove(delKey))
                {
                    deleted++;
                }
            }

            int inserted = 0;
            int updated = 0;
            foreach (MaterializedRow upsert in upserts)
            {
                if (map.TryGetValue(upsert.RowKey, out MaterializedRow? oldRow))
                {
                    if (ComputeRowHash(oldRow) != ComputeRowHash(upsert))
                    {
                        updated++;
                    }
                    map[upsert.RowKey] = upsert;
                }
                else
                {
                    map[upsert.RowKey] = upsert;
                    inserted++;
                }
            }

            List<MaterializedRow> nextSnapshot = map.Values.OrderBy(r => r.RowKey, StringComparer.Ordinal).ToList();
            int unchanged = Math.Max(0, nextSnapshot.Count - inserted - updated);
            _snapshots[key] = nextSnapshot;
            long checksum = ComputeSnapshotChecksum(nextSnapshot);
            long finished = _clockProvider();
            _registry.MarkPopulated(entry.Definition.SchemaName, entry.Definition.ViewName, nextSnapshot.Count, finished, checksum);

            RefreshDeltaSummary delta = new(inserted, updated, deleted, unchanged);
            return new RefreshExecutionReport(key, RefreshMode.IncrementalDelta, SkippedBecauseFresh: false, delta, nextSnapshot.Count, Math.Max(0L, finished - started), checksum);
        }
        finally
        {
            _activeRefreshes.Remove(key);
        }
    }

    public IReadOnlyList<RefreshExecutionReport> RefreshCascadeFromSource(
        string sourceSchema,
        string sourceName,
        Func<MaterializedViewEntry, IReadOnlyList<MaterializedRow>> evaluatorFactory,
        RefreshMode mode = RefreshMode.Complete,
        bool forceIfFresh = false)
    {
        ArgumentNullException.ThrowIfNull(evaluatorFactory);
        IReadOnlyList<CatalogObjectId> ordered = _registry.DependencyGraph.GetSubgraphRefreshOrder(sourceSchema, sourceName);
        List<RefreshExecutionReport> reports = new();
        foreach (CatalogObjectId obj in ordered)
        {
            if (_registry.TryGet(obj.SchemaName, obj.ObjectName, out MaterializedViewEntry? entry))
            {
                MaterializedViewEntry captured = entry;
                reports.Add(RefreshView(captured.Definition.SchemaName, captured.Definition.ViewName, () => evaluatorFactory(captured), mode, forceIfFresh));
            }
        }
        return reports;
    }

    public int RefreshAllDue(
        long nowEpochMs,
        Func<MaterializedViewEntry, IReadOnlyList<MaterializedRow>> evaluatorFactory,
        RefreshMode mode = RefreshMode.Complete)
    {
        ArgumentNullException.ThrowIfNull(evaluatorFactory);
        HashSet<string> dueKeys = _registry.FindDueScheduledViews(nowEpochMs)
            .Select(v => DependencyGraphResolver.NormalizeKey(v.Definition.SchemaName, v.Definition.ViewName))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        int refreshed = 0;
        foreach (CatalogObjectId obj in _registry.DependencyGraph.GetTopologicalOrder())
        {
            if (!dueKeys.Contains(obj.QualifiedName) || !_registry.TryGet(obj.SchemaName, obj.ObjectName, out MaterializedViewEntry? entry))
            {
                continue;
            }
            MaterializedViewEntry captured = entry;
            RefreshExecutionReport report = RefreshView(captured.Definition.SchemaName, captured.Definition.ViewName, () => evaluatorFactory(captured), mode, forceIfFresh: true);
            if (!report.SkippedBecauseFresh)
            {
                refreshed++;
            }
        }
        return refreshed;
    }

    public void ClearSnapshot(string schemaName, string viewName)
    {
        string key = DependencyGraphResolver.NormalizeKey(schemaName, viewName);
        _snapshots.Remove(key);
    }

    private static void ValidateRowsAgainstSchema(MaterializedViewEntry entry, IReadOnlyList<MaterializedRow> rows, bool requireUniqueKeys)
    {
        IReadOnlyList<MaterializedViewColumn> cols = entry.Definition.Columns;
        HashSet<string> keys = new(StringComparer.Ordinal);
        foreach (MaterializedRow row in rows)
        {
            if (row is null || row.Values is null)
            {
                throw new StrataStorageException("ST2304", "Linha materializada inválida (nula).");
            }
            if (requireUniqueKeys)
            {
                if (string.IsNullOrWhiteSpace(row.RowKey))
                {
                    throw new StrataStorageException("ST2305", "RowKey não pode ser vazia no modo concorrente ou incremental.");
                }
                if (!keys.Add(row.RowKey))
                {
                    throw new StrataStorageException("ST2305", $"RowKey duplicada '{row.RowKey}' viola requisito de unicidade.");
                }
            }
            if (row.Values.Count != cols.Count)
            {
                throw new StrataStorageException("ST2304", $"Quantidade de colunas ({row.Values.Count}) diverge da definição ({cols.Count}).");
            }
            for (int i = 0; i < cols.Count; i++)
            {
                DbValue val = row.Values[i];
                MaterializedViewColumn col = cols[i];
                if (!col.IsNullable && val.IsNull)
                {
                    throw new StrataStorageException("ST2304", $"Coluna NOT NULL '{col.Name}' recebeu valor NULL.");
                }
                if (!val.IsNull && val.Type != col.Type)
                {
                    throw new StrataStorageException("ST2304", $"Coluna '{col.Name}' espera tipo {col.Type}, recebido {val.Type}.");
                }
            }
        }
    }

    private static List<MaterializedRow> ComputeSnapshotDiff(
        IReadOnlyList<MaterializedRow> previous,
        IReadOnlyList<MaterializedRow> next,
        out RefreshDeltaSummary summary)
    {
        Dictionary<string, ulong> oldHashes = new(StringComparer.Ordinal);
        foreach (MaterializedRow row in previous)
        {
            oldHashes[row.RowKey] = ComputeRowHash(row);
        }

        int inserted = 0;
        int updated = 0;
        int unchanged = 0;
        HashSet<string> nextKeys = new(StringComparer.Ordinal);
        foreach (MaterializedRow row in next)
        {
            nextKeys.Add(row.RowKey);
            ulong newHash = ComputeRowHash(row);
            if (!oldHashes.TryGetValue(row.RowKey, out ulong oldHash))
            {
                inserted++;
            }
            else if (oldHash != newHash)
            {
                updated++;
            }
            else
            {
                unchanged++;
            }
        }

        int deleted = oldHashes.Keys.Count(k => !nextKeys.Contains(k));
        summary = new RefreshDeltaSummary(inserted, updated, deleted, unchanged);
        return next.ToList();
    }

    private static ulong ComputeRowHash(MaterializedRow row)
    {
        ulong hash = 14695981039346656037UL;
        MixString(ref hash, row.RowKey ?? string.Empty);
        foreach (DbValue v in row.Values)
        {
            MixByte(ref hash, v.IsNull ? (byte)0 : (byte)1);
            MixInt64(ref hash, (long)v.Type);
            if (v.IsNull)
            {
                continue;
            }
            switch (v.Type)
            {
                case ColumnType.Int:
                    MixInt64(ref hash, v.IntValue);
                    break;
                case ColumnType.Real:
                    MixInt64(ref hash, BitConverter.DoubleToInt64Bits(v.RealValue));
                    break;
                case ColumnType.Bool:
                    MixByte(ref hash, v.BoolValue ? (byte)1 : (byte)0);
                    break;
                case ColumnType.Text:
                    MixString(ref hash, v.TextValue ?? string.Empty);
                    break;
            }
        }
        return hash;
    }

    private static long ComputeSnapshotChecksum(IReadOnlyList<MaterializedRow> rows)
    {
        ulong total = 14695981039346656037UL;
        foreach (MaterializedRow row in rows)
        {
            MixInt64(ref total, unchecked((long)ComputeRowHash(row)));
        }
        return unchecked((long)total);
    }

    private static void MixString(ref ulong hash, string value)
    {
        foreach (byte b in Encoding.UTF8.GetBytes(value))
        {
            MixByte(ref hash, b);
        }
    }

    private static void MixInt64(ref ulong hash, long value)
    {
        ulong u = unchecked((ulong)value);
        for (int i = 0; i < 8; i++)
        {
            MixByte(ref hash, (byte)(u & 0xFF));
            u >>= 8;
        }
    }

    private static void MixByte(ref ulong hash, byte b)
    {
        hash ^= b;
        hash *= 1099511628211UL;
    }
}
