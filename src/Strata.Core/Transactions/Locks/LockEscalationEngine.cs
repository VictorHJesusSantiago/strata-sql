using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Transactions.Locks;

public enum TableEscalationSetting : byte
{
    Auto = 0,
    Table = 1,
    Partition = 2,
    Disable = 3
}

public enum EscalationStatus : byte
{
    BelowThreshold = 0,
    Escalated = 1,
    DisabledForTable = 2,
    BlockedByConflict = 3,
    InCooldown = 4,
    NoEligibleLocks = 5
}

public sealed record LockEscalationConfig(
    int TableLockThreshold = 5000,
    int PartitionLockThreshold = 2500,
    int GlobalLockMemoryCeiling = 50000,
    double MemoryPressureTriggerRatio = 0.80,
    int ConflictBackoffEvaluations = 16,
    int EstimatedBytesPerLock = 96,
    int MinNetLocksSaved = 2);

public sealed record LockEscalationOutcome(
    EscalationStatus Status,
    long TransactionId,
    string DatabaseName,
    string SchemaName,
    string TableName,
    int? PartitionId,
    LockGranularity? TargetGranularity,
    HierarchyLockMode? TargetMode,
    int FineLocksReleased,
    long EstimatedBytesReclaimed,
    IReadOnlyList<long> BlockingTransactions);

public sealed record EscalationTelemetrySnapshot(
    long TotalEvaluations,
    long SuccessfulEscalations,
    long BlockedByConflictCount,
    long SkippedCooldownCount,
    long SkippedDisabledCount,
    long TotalFineLocksCollapsed,
    long TotalBytesReclaimed);

/// <summary>
/// Evaluates fine-grained lock accumulation per table or partition and atomically escalates
/// Row/Page locks into Partition or Table Shared/Exclusive locks with conflict backoff.
/// </summary>
public sealed class LockEscalationEngine
{
    private readonly record struct ScopeKey(long TxId, string Database, string Schema, string Table, int? PartitionId);

    private readonly IntentLockHierarchy _hierarchy;
    private readonly LockEscalationConfig _config;
    private readonly Dictionary<string, TableEscalationSetting> _tableSettings =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<ScopeKey, int> _cooldowns = new();

    private long _totalEvaluations;
    private long _successfulEscalations;
    private long _blockedByConflict;
    private long _skippedCooldown;
    private long _skippedDisabled;
    private long _totalFineLocksCollapsed;
    private long _totalBytesReclaimed;

    public LockEscalationEngine(IntentLockHierarchy hierarchy, LockEscalationConfig? config = null)
    {
        _hierarchy = hierarchy ?? throw new ArgumentNullException(nameof(hierarchy));
        _config = config ?? new LockEscalationConfig();
        ValidateConfig(_config);
    }

    public LockEscalationConfig Config => _config;

    public void SetTableSetting(string databaseName, string schemaName, string tableName, TableEscalationSetting setting)
    {
        if (!Enum.IsDefined(setting))
        {
            throw new ArgumentOutOfRangeException(nameof(setting), $"Unsupported escalation setting: {setting}.");
        }

        string key = BuildTableKey(databaseName, schemaName, tableName);
        _tableSettings[key] = setting;
    }

    public TableEscalationSetting GetTableSetting(string databaseName, string schemaName, string tableName)
    {
        string key = BuildTableKey(databaseName, schemaName, tableName);
        return _tableSettings.TryGetValue(key, out TableEscalationSetting setting)
            ? setting
            : TableEscalationSetting.Auto;
    }

    public LockEscalationOutcome EvaluateAndEscalate(
        long txId,
        string databaseName,
        string schemaName,
        string tableName,
        int? partitionId = null)
    {
        if (txId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(txId), "Transaction id must be positive.");
        }
        if (partitionId.HasValue && partitionId.Value < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(partitionId), "Partition id must be non-negative.");
        }

        string db = RequireName(databaseName, nameof(databaseName));
        string schema = RequireName(schemaName, nameof(schemaName));
        string table = RequireName(tableName, nameof(tableName));

        _totalEvaluations += 1;

        TableEscalationSetting setting = GetTableSetting(db, schema, table);
        if (setting == TableEscalationSetting.Disable)
        {
            _skippedDisabled += 1;
            return CreateOutcome(EscalationStatus.DisabledForTable, txId, db, schema, table, partitionId, null, null, 0, Array.Empty<long>());
        }

        bool usePartitionTarget = setting == TableEscalationSetting.Partition
            || (setting == TableEscalationSetting.Auto && partitionId.HasValue);

        if (setting == TableEscalationSetting.Partition && !partitionId.HasValue)
        {
            return CreateOutcome(EscalationStatus.NoEligibleLocks, txId, db, schema, table, null, null, null, 0, Array.Empty<long>());
        }

        int? scopePartition = usePartitionTarget ? partitionId : null;
        ScopeKey scopeKey = new(txId, db.ToUpperInvariant(), schema.ToUpperInvariant(), table.ToUpperInvariant(), scopePartition);

        IReadOnlyList<HeldHierarchyLock> allTxLocks = _hierarchy.GetTransactionLocks(txId);
        List<HeldHierarchyLock> candidateFineLocks = FilterFineLocksForScope(allTxLocks, db, schema, table, scopePartition);
        if (candidateFineLocks.Count == 0)
        {
            return CreateOutcome(EscalationStatus.NoEligibleLocks, txId, db, schema, table, scopePartition, null, null, 0, Array.Empty<long>());
        }

        int baseThreshold = usePartitionTarget ? _config.PartitionLockThreshold : _config.TableLockThreshold;
        int effectiveThreshold = IsUnderMemoryPressure()
            ? Math.Max(_config.MinNetLocksSaved + 1, baseThreshold / 2)
            : baseThreshold;

        int fineHoldUnits = candidateFineLocks.Sum(static l => l.ExplicitHoldCount);
        if (fineHoldUnits < effectiveThreshold || candidateFineLocks.Count < _config.MinNetLocksSaved)
        {
            return CreateOutcome(EscalationStatus.BelowThreshold, txId, db, schema, table, scopePartition, null, null, 0, Array.Empty<long>());
        }

        if (_cooldowns.TryGetValue(scopeKey, out int remainingCooldown) && remainingCooldown > 0)
        {
            _cooldowns[scopeKey] = remainingCooldown - 1;
            _skippedCooldown += 1;
            return CreateOutcome(EscalationStatus.InCooldown, txId, db, schema, table, scopePartition, null, null, 0, Array.Empty<long>());
        }

        HierarchyLockMode targetMode = DetermineTargetCoarseMode(candidateFineLocks);
        HierarchyNodeKey targetNode = usePartitionTarget
            ? HierarchyNodeKey.ForPartition(db, schema, table, scopePartition!.Value)
            : HierarchyNodeKey.ForTable(db, schema, table);

        if (!_hierarchy.TryAcquire(txId, targetNode, targetMode, out HierarchyConflictInfo? conflict))
        {
            _blockedByConflict += 1;
            _cooldowns[scopeKey] = _config.ConflictBackoffEvaluations;
            return CreateOutcome(
                EscalationStatus.BlockedByConflict,
                txId,
                db,
                schema,
                table,
                scopePartition,
                targetNode.Granularity,
                targetMode,
                0,
                conflict.BlockingTransactionIds);
        }

        int collapsedCount = 0;
        foreach (HeldHierarchyLock fineLock in candidateFineLocks
                     .OrderByDescending(static l => l.Node.Granularity)
                     .ThenBy(static l => l.Node.ToString(), StringComparer.Ordinal))
        {
            collapsedCount += _hierarchy.ReleaseNodeCompletely(txId, fineLock.Node);
        }

        _cooldowns.Remove(scopeKey);
        _successfulEscalations += 1;
        _totalFineLocksCollapsed += collapsedCount;
        long reclaimedBytes = (long)collapsedCount * _config.EstimatedBytesPerLock;
        _totalBytesReclaimed += reclaimedBytes;

        return new LockEscalationOutcome(
            EscalationStatus.Escalated,
            txId,
            db,
            schema,
            table,
            scopePartition,
            targetNode.Granularity,
            targetMode,
            collapsedCount,
            reclaimedBytes,
            Array.Empty<long>());
    }

    public IReadOnlyList<LockEscalationOutcome> EscalateAllEligibleForTransaction(long txId)
    {
        if (txId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(txId), "Transaction id must be positive.");
        }

        List<(string Db, string Schema, string Table, int? PartitionId)> distinctScopes = _hierarchy
            .GetTransactionLocks(txId)
            .Where(static l => l.Node.Granularity is LockGranularity.Page or LockGranularity.Row)
            .Select(l =>
            {
                string db = l.Node.DatabaseName;
                string schema = l.Node.SchemaName!;
                string table = l.Node.TableName!;
                TableEscalationSetting setting = GetTableSetting(db, schema, table);
                int? targetPart = setting == TableEscalationSetting.Table ? null : l.Node.PartitionId;
                return (Db: db, Schema: schema, Table: table, PartitionId: targetPart);
            })
            .Distinct()
            .OrderBy(static s => s.Db, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static s => s.Schema, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static s => s.Table, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static s => s.PartitionId ?? -1)
            .ToList();

        List<LockEscalationOutcome> outcomes = new(distinctScopes.Count);
        foreach ((string db, string schema, string table, int? partId) in distinctScopes)
        {
            outcomes.Add(EvaluateAndEscalate(txId, db, schema, table, partId));
        }
        return outcomes;
    }

    public void ClearTransactionCooldowns(long txId)
    {
        if (txId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(txId), "Transaction id must be positive.");
        }

        List<ScopeKey> keys = _cooldowns.Keys.Where(k => k.TxId == txId).ToList();
        foreach (ScopeKey key in keys)
        {
            _cooldowns.Remove(key);
        }
    }

    public EscalationTelemetrySnapshot GetTelemetry()
    {
        return new EscalationTelemetrySnapshot(
            _totalEvaluations,
            _successfulEscalations,
            _blockedByConflict,
            _skippedCooldown,
            _skippedDisabled,
            _totalFineLocksCollapsed,
            _totalBytesReclaimed);
    }

    private bool IsUnderMemoryPressure()
    {
        double ceilingThreshold = _config.GlobalLockMemoryCeiling * _config.MemoryPressureTriggerRatio;
        return _hierarchy.TotalActiveHoldCount >= ceilingThreshold;
    }

    private static List<HeldHierarchyLock> FilterFineLocksForScope(
        IReadOnlyList<HeldHierarchyLock> locks,
        string db,
        string schema,
        string table,
        int? partitionId)
    {
        List<HeldHierarchyLock> filtered = new();
        foreach (HeldHierarchyLock entry in locks)
        {
            if (entry.Node.Granularity is not (LockGranularity.Page or LockGranularity.Row))
            {
                continue;
            }
            if (!string.Equals(entry.Node.DatabaseName, db, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(entry.Node.SchemaName, schema, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(entry.Node.TableName, table, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (partitionId.HasValue && entry.Node.PartitionId != partitionId.Value)
            {
                continue;
            }
            if (entry.ExplicitHoldCount > 0)
            {
                filtered.Add(entry);
            }
        }
        return filtered;
    }

    private static HierarchyLockMode DetermineTargetCoarseMode(List<HeldHierarchyLock> fineLocks)
    {
        foreach (HeldHierarchyLock fineLock in fineLocks)
        {
            if (fineLock.EffectiveMode is HierarchyLockMode.Exclusive
                or HierarchyLockMode.Update
                or HierarchyLockMode.SharedIntentExclusive
                or HierarchyLockMode.IntentExclusive)
            {
                return HierarchyLockMode.Exclusive;
            }
        }
        return HierarchyLockMode.Shared;
    }

    private LockEscalationOutcome CreateOutcome(
        EscalationStatus status,
        long txId,
        string db,
        string schema,
        string table,
        int? partitionId,
        LockGranularity? targetGranularity,
        HierarchyLockMode? targetMode,
        int collapsed,
        IReadOnlyList<long> blockers)
    {
        return new LockEscalationOutcome(
            status,
            txId,
            db,
            schema,
            table,
            partitionId,
            targetGranularity,
            targetMode,
            collapsed,
            (long)collapsed * _config.EstimatedBytesPerLock,
            blockers);
    }

    private static string BuildTableKey(string db, string schema, string table)
    {
        return $"{RequireName(db, nameof(db))}.{RequireName(schema, nameof(schema))}.{RequireName(table, nameof(table))}";
    }

    private static string RequireName(string value, string paramName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, paramName);
        return value.Trim();
    }

    private static void ValidateConfig(LockEscalationConfig config)
    {
        if (config.TableLockThreshold < 2)
        {
            throw new ArgumentOutOfRangeException(nameof(config), "TableLockThreshold must be >= 2.");
        }
        if (config.PartitionLockThreshold < 2)
        {
            throw new ArgumentOutOfRangeException(nameof(config), "PartitionLockThreshold must be >= 2.");
        }
        if (config.GlobalLockMemoryCeiling < 2)
        {
            throw new ArgumentOutOfRangeException(nameof(config), "GlobalLockMemoryCeiling must be >= 2.");
        }
        if (config.MemoryPressureTriggerRatio <= 0.0 || config.MemoryPressureTriggerRatio > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(config), "MemoryPressureTriggerRatio must be in (0, 1].");
        }
        if (config.ConflictBackoffEvaluations < 0 || config.EstimatedBytesPerLock <= 0 || config.MinNetLocksSaved < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(config), "Invalid escalation configuration bounds.");
        }
    }
}
