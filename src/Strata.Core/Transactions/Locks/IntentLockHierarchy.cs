using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using Strata.Core.Storage;

namespace Strata.Core.Transactions.Locks;

public enum LockGranularity : byte
{
    Database = 0,
    Schema = 1,
    Table = 2,
    Partition = 3,
    Page = 4,
    Row = 5
}

public enum HierarchyLockMode : byte
{
    IntentShared = 1,
    IntentExclusive = 2,
    Shared = 3,
    SharedIntentExclusive = 4,
    Update = 5,
    Exclusive = 6
}

public sealed class HierarchyNodeKey : IEquatable<HierarchyNodeKey>
{
    private HierarchyNodeKey(
        LockGranularity granularity,
        string databaseName,
        string? schemaName,
        string? tableName,
        int? partitionId,
        long? pageId,
        long? rowId)
    {
        Granularity = granularity;
        DatabaseName = databaseName;
        SchemaName = schemaName;
        TableName = tableName;
        PartitionId = partitionId;
        PageId = pageId;
        RowId = rowId;
    }

    public LockGranularity Granularity { get; }
    public string DatabaseName { get; }
    public string? SchemaName { get; }
    public string? TableName { get; }
    public int? PartitionId { get; }
    public long? PageId { get; }
    public long? RowId { get; }

    public static HierarchyNodeKey ForDatabase(string databaseName)
    {
        return new HierarchyNodeKey(
            LockGranularity.Database,
            RequireIdentifier(databaseName, nameof(databaseName)),
            null,
            null,
            null,
            null,
            null);
    }

    public static HierarchyNodeKey ForSchema(string databaseName, string schemaName)
    {
        return new HierarchyNodeKey(
            LockGranularity.Schema,
            RequireIdentifier(databaseName, nameof(databaseName)),
            RequireIdentifier(schemaName, nameof(schemaName)),
            null,
            null,
            null,
            null);
    }

    public static HierarchyNodeKey ForTable(string databaseName, string schemaName, string tableName)
    {
        return new HierarchyNodeKey(
            LockGranularity.Table,
            RequireIdentifier(databaseName, nameof(databaseName)),
            RequireIdentifier(schemaName, nameof(schemaName)),
            RequireIdentifier(tableName, nameof(tableName)),
            null,
            null,
            null);
    }

    public static HierarchyNodeKey ForPartition(
        string databaseName,
        string schemaName,
        string tableName,
        int partitionId)
    {
        if (partitionId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(partitionId), "Partition id must be non-negative.");
        }

        return new HierarchyNodeKey(
            LockGranularity.Partition,
            RequireIdentifier(databaseName, nameof(databaseName)),
            RequireIdentifier(schemaName, nameof(schemaName)),
            RequireIdentifier(tableName, nameof(tableName)),
            partitionId,
            null,
            null);
    }

    public static HierarchyNodeKey ForPage(
        string databaseName,
        string schemaName,
        string tableName,
        long pageId,
        int? partitionId = null)
    {
        ValidateOptionalPartition(partitionId);
        if (pageId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(pageId), "Page id must be non-negative.");
        }

        return new HierarchyNodeKey(
            LockGranularity.Page,
            RequireIdentifier(databaseName, nameof(databaseName)),
            RequireIdentifier(schemaName, nameof(schemaName)),
            RequireIdentifier(tableName, nameof(tableName)),
            partitionId,
            pageId,
            null);
    }

    public static HierarchyNodeKey ForRow(
        string databaseName,
        string schemaName,
        string tableName,
        long pageId,
        long rowId,
        int? partitionId = null)
    {
        ValidateOptionalPartition(partitionId);
        if (pageId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(pageId), "Page id must be non-negative.");
        }
        if (rowId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(rowId), "Row id must be non-negative.");
        }

        return new HierarchyNodeKey(
            LockGranularity.Row,
            RequireIdentifier(databaseName, nameof(databaseName)),
            RequireIdentifier(schemaName, nameof(schemaName)),
            RequireIdentifier(tableName, nameof(tableName)),
            partitionId,
            pageId,
            rowId);
    }

    public IReadOnlyList<HierarchyNodeKey> GetPathTopDown()
    {
        List<HierarchyNodeKey> path = new(6) { ForDatabase(DatabaseName) };
        if (Granularity == LockGranularity.Database)
        {
            return path;
        }

        path.Add(ForSchema(DatabaseName, SchemaName!));
        if (Granularity == LockGranularity.Schema)
        {
            return path;
        }

        path.Add(ForTable(DatabaseName, SchemaName!, TableName!));
        if (Granularity == LockGranularity.Table)
        {
            return path;
        }

        if (PartitionId.HasValue)
        {
            path.Add(ForPartition(DatabaseName, SchemaName!, TableName!, PartitionId.Value));
            if (Granularity == LockGranularity.Partition)
            {
                return path;
            }
        }

        path.Add(ForPage(DatabaseName, SchemaName!, TableName!, PageId!.Value, PartitionId));
        if (Granularity == LockGranularity.Page)
        {
            return path;
        }

        path.Add(this);
        return path;
    }

    public bool IsStrictAncestorOf(HierarchyNodeKey candidateDescendant)
    {
        ArgumentNullException.ThrowIfNull(candidateDescendant);
        if (Granularity >= candidateDescendant.Granularity)
        {
            return false;
        }

        if (!string.Equals(DatabaseName, candidateDescendant.DatabaseName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (Granularity == LockGranularity.Database)
        {
            return true;
        }

        if (!string.Equals(SchemaName, candidateDescendant.SchemaName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (Granularity == LockGranularity.Schema)
        {
            return true;
        }

        if (!string.Equals(TableName, candidateDescendant.TableName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (Granularity == LockGranularity.Table)
        {
            return true;
        }

        if (PartitionId != candidateDescendant.PartitionId)
        {
            return false;
        }
        if (Granularity == LockGranularity.Partition)
        {
            return true;
        }

        return PageId == candidateDescendant.PageId;
    }

    public bool Equals(HierarchyNodeKey? other)
    {
        if (other is null)
        {
            return false;
        }
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        return Granularity == other.Granularity
            && string.Equals(DatabaseName, other.DatabaseName, StringComparison.OrdinalIgnoreCase)
            && string.Equals(SchemaName, other.SchemaName, StringComparison.OrdinalIgnoreCase)
            && string.Equals(TableName, other.TableName, StringComparison.OrdinalIgnoreCase)
            && PartitionId == other.PartitionId
            && PageId == other.PageId
            && RowId == other.RowId;
    }

    public override bool Equals(object? obj) => obj is HierarchyNodeKey other && Equals(other);

    public override int GetHashCode()
    {
        HashCode hash = new();
        hash.Add(Granularity);
        hash.Add(StringComparer.OrdinalIgnoreCase.GetHashCode(DatabaseName));
        hash.Add(SchemaName is null ? 0 : StringComparer.OrdinalIgnoreCase.GetHashCode(SchemaName));
        hash.Add(TableName is null ? 0 : StringComparer.OrdinalIgnoreCase.GetHashCode(TableName));
        hash.Add(PartitionId);
        hash.Add(PageId);
        hash.Add(RowId);
        return hash.ToHashCode();
    }

    public override string ToString()
    {
        return Granularity switch
        {
            LockGranularity.Database => DatabaseName,
            LockGranularity.Schema => $"{DatabaseName}.{SchemaName}",
            LockGranularity.Table => $"{DatabaseName}.{SchemaName}.{TableName}",
            LockGranularity.Partition => $"{DatabaseName}.{SchemaName}.{TableName}#P{PartitionId}",
            LockGranularity.Page => PartitionId.HasValue
                ? $"{DatabaseName}.{SchemaName}.{TableName}#P{PartitionId}:Pg{PageId}"
                : $"{DatabaseName}.{SchemaName}.{TableName}:Pg{PageId}",
            LockGranularity.Row => PartitionId.HasValue
                ? $"{DatabaseName}.{SchemaName}.{TableName}#P{PartitionId}:Pg{PageId}:R{RowId}"
                : $"{DatabaseName}.{SchemaName}.{TableName}:Pg{PageId}:R{RowId}",
            _ => DatabaseName
        };
    }

    private static string RequireIdentifier(string value, string paramName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, paramName);
        return value.Trim();
    }

    private static void ValidateOptionalPartition(int? partitionId)
    {
        if (partitionId.HasValue && partitionId.Value < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(partitionId), "Partition id must be non-negative.");
        }
    }
}

public sealed record HierarchyConflictInfo(
    HierarchyNodeKey ConflictingNode,
    HierarchyLockMode RequestedMode,
    IReadOnlyList<long> BlockingTransactionIds,
    IReadOnlyDictionary<long, HierarchyLockMode> ConflictingHolders);

public sealed record HeldHierarchyLock(
    HierarchyNodeKey Node,
    HierarchyLockMode EffectiveMode,
    int ExplicitHoldCount,
    int DerivedIntentIsCount,
    int DerivedIntentIxCount);

/// <summary>
/// Manages Gray-style multiple-granularity intent locking across Database, Schema, Table,
/// Partition, Page, and Row nodes with mode-lattice upgrades and bottom-up release enforcement.
/// </summary>
public sealed class IntentLockHierarchy
{
    private sealed class TxNodeHold
    {
        public List<HierarchyLockMode> ExplicitStack { get; } = new();
        public int DerivedIntentIsCount { get; set; }
        public int DerivedIntentIxCount { get; set; }
        public HierarchyLockMode EffectiveMode { get; set; }
    }

    private static readonly bool[,] CompatibilityMatrix =
    {
        // Held \ Req:   IS     IX     S      SIX    U      X
        /* IS  */ { true,  true,  true,  true,  true,  false },
        /* IX  */ { true,  true,  false, false, false, false },
        /* S   */ { true,  false, true,  false, true,  false },
        /* SIX */ { true,  false, false, false, false, false },
        /* U   */ { true,  false, true,  false, false, false },
        /* X   */ { false, false, false, false, false, false }
    };

    private static readonly HierarchyLockMode[,] ModeCombinationMatrix =
    {
        // First \ Second:      IS                              IX                              S                               SIX                             U                               X
        /* IS  */ { HierarchyLockMode.IntentShared,   HierarchyLockMode.IntentExclusive,      HierarchyLockMode.Shared,               HierarchyLockMode.SharedIntentExclusive, HierarchyLockMode.Update,    HierarchyLockMode.Exclusive },
        /* IX  */ { HierarchyLockMode.IntentExclusive, HierarchyLockMode.IntentExclusive,     HierarchyLockMode.SharedIntentExclusive, HierarchyLockMode.SharedIntentExclusive, HierarchyLockMode.Exclusive, HierarchyLockMode.Exclusive },
        /* S   */ { HierarchyLockMode.Shared,          HierarchyLockMode.SharedIntentExclusive, HierarchyLockMode.Shared,               HierarchyLockMode.SharedIntentExclusive, HierarchyLockMode.Update,    HierarchyLockMode.Exclusive },
        /* SIX */ { HierarchyLockMode.SharedIntentExclusive, HierarchyLockMode.SharedIntentExclusive, HierarchyLockMode.SharedIntentExclusive, HierarchyLockMode.SharedIntentExclusive, HierarchyLockMode.Exclusive, HierarchyLockMode.Exclusive },
        /* U   */ { HierarchyLockMode.Update,          HierarchyLockMode.Exclusive,            HierarchyLockMode.Update,               HierarchyLockMode.Exclusive,            HierarchyLockMode.Update,    HierarchyLockMode.Exclusive },
        /* X   */ { HierarchyLockMode.Exclusive,       HierarchyLockMode.Exclusive,            HierarchyLockMode.Exclusive,            HierarchyLockMode.Exclusive,            HierarchyLockMode.Exclusive, HierarchyLockMode.Exclusive }
    };

    private readonly Dictionary<HierarchyNodeKey, Dictionary<long, TxNodeHold>> _nodeHolders = new();
    private readonly Dictionary<long, HashSet<HierarchyNodeKey>> _nodesByTx = new();

    public int ActiveLockedNodeCount => _nodeHolders.Count;

    public int TotalActiveHoldCount
    {
        get
        {
            int count = 0;
            foreach (Dictionary<long, TxNodeHold> holders in _nodeHolders.Values)
            {
                count += holders.Count;
            }
            return count;
        }
    }

    public static bool AreCompatible(HierarchyLockMode heldMode, HierarchyLockMode requestedMode)
    {
        ValidateMode(heldMode);
        ValidateMode(requestedMode);
        return CompatibilityMatrix[(int)heldMode - 1, (int)requestedMode - 1];
    }

    public static HierarchyLockMode CombineModes(HierarchyLockMode first, HierarchyLockMode second)
    {
        ValidateMode(first);
        ValidateMode(second);
        return ModeCombinationMatrix[(int)first - 1, (int)second - 1];
    }

    public static bool RequiresExclusiveAncestorIntent(HierarchyLockMode mode)
    {
        ValidateMode(mode);
        return mode is HierarchyLockMode.IntentExclusive
            or HierarchyLockMode.SharedIntentExclusive
            or HierarchyLockMode.Update
            or HierarchyLockMode.Exclusive;
    }

    public bool TryAcquire(
        long txId,
        HierarchyNodeKey target,
        HierarchyLockMode mode,
        [NotNullWhen(false)] out HierarchyConflictInfo? conflict)
    {
        ValidateTxId(txId);
        ArgumentNullException.ThrowIfNull(target);
        ValidateMode(mode);

        IReadOnlyList<HierarchyNodeKey> path = target.GetPathTopDown();
        HierarchyLockMode ancestorIntent = RequiresExclusiveAncestorIntent(mode)
            ? HierarchyLockMode.IntentExclusive
            : HierarchyLockMode.IntentShared;

        for (int i = 0; i < path.Count; i++)
        {
            HierarchyNodeKey node = path[i];
            HierarchyLockMode stepMode = i == path.Count - 1 ? mode : ancestorIntent;
            HierarchyConflictInfo? stepConflict = CheckNodeCompatibility(txId, node, stepMode);
            if (stepConflict is not null)
            {
                conflict = stepConflict;
                return false;
            }
        }

        for (int i = 0; i < path.Count; i++)
        {
            HierarchyNodeKey node = path[i];
            TxNodeHold hold = GetOrCreateHold(txId, node);
            if (i == path.Count - 1)
            {
                hold.ExplicitStack.Add(mode);
            }
            else if (ancestorIntent == HierarchyLockMode.IntentExclusive)
            {
                hold.DerivedIntentIxCount += 1;
            }
            else
            {
                hold.DerivedIntentIsCount += 1;
            }

            hold.EffectiveMode = ComputeEffectiveMode(hold);
        }

        conflict = null;
        return true;
    }

    public void AcquireOrThrow(long txId, HierarchyNodeKey target, HierarchyLockMode mode)
    {
        if (!TryAcquire(txId, target, mode, out HierarchyConflictInfo? conflict))
        {
            string blockers = string.Join(", ", conflict.BlockingTransactionIds.Select(static id => $"T{id}"));
            throw new StrataStorageException(
                "ST8101",
                $"Hierarchy lock conflict for T{txId} requesting {mode} on {target}: blocked at {conflict.ConflictingNode} by [{blockers}].");
        }
    }

    public void Release(long txId, HierarchyNodeKey target)
    {
        ValidateTxId(txId);
        ArgumentNullException.ThrowIfNull(target);

        TxNodeHold hold = RequireExplicitHold(txId, target);
        EnsureNoDescendantHolds(txId, target);

        int lastIdx = hold.ExplicitStack.Count - 1;
        HierarchyLockMode releasedMode = hold.ExplicitStack[lastIdx];
        hold.ExplicitStack.RemoveAt(lastIdx);
        RecomputeOrRemoveHold(txId, target, hold);

        IReadOnlyList<HierarchyNodeKey> path = target.GetPathTopDown();
        bool usedIx = RequiresExclusiveAncestorIntent(releasedMode);
        for (int i = 0; i < path.Count - 1; i++)
        {
            ReleaseAncestorIntentStep(txId, path[i], usedIx);
        }
    }

    public int ReleaseNodeCompletely(long txId, HierarchyNodeKey target)
    {
        ValidateTxId(txId);
        ArgumentNullException.ThrowIfNull(target);

        TxNodeHold hold = RequireExplicitHold(txId, target);
        EnsureNoDescendantHolds(txId, target);

        List<HierarchyLockMode> removedModes = new(hold.ExplicitStack);
        hold.ExplicitStack.Clear();
        RecomputeOrRemoveHold(txId, target, hold);

        IReadOnlyList<HierarchyNodeKey> path = target.GetPathTopDown();
        foreach (HierarchyLockMode removed in removedModes)
        {
            bool usedIx = RequiresExclusiveAncestorIntent(removed);
            for (int i = 0; i < path.Count - 1; i++)
            {
                ReleaseAncestorIntentStep(txId, path[i], usedIx);
            }
        }

        return removedModes.Count;
    }

    public int ReleaseAll(long txId)
    {
        ValidateTxId(txId);
        if (!_nodesByTx.Remove(txId, out HashSet<HierarchyNodeKey>? nodes) || nodes.Count == 0)
        {
            return 0;
        }

        int releasedHoldCount = 0;
        foreach (HierarchyNodeKey node in nodes)
        {
            if (_nodeHolders.TryGetValue(node, out Dictionary<long, TxNodeHold>? holders)
                && holders.Remove(txId, out TxNodeHold? removed))
            {
                releasedHoldCount += removed.ExplicitStack.Count > 0 ? removed.ExplicitStack.Count : 1;
                if (holders.Count == 0)
                {
                    _nodeHolders.Remove(node);
                }
            }
        }

        return releasedHoldCount;
    }

    public HierarchyLockMode? GetEffectiveMode(long txId, HierarchyNodeKey node)
    {
        ValidateTxId(txId);
        ArgumentNullException.ThrowIfNull(node);
        if (_nodeHolders.TryGetValue(node, out Dictionary<long, TxNodeHold>? holders)
            && holders.TryGetValue(txId, out TxNodeHold? hold))
        {
            return hold.EffectiveMode;
        }
        return null;
    }

    public IReadOnlyDictionary<long, HierarchyLockMode> GetNodeHolders(HierarchyNodeKey node)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (!_nodeHolders.TryGetValue(node, out Dictionary<long, TxNodeHold>? holders) || holders.Count == 0)
        {
            return new Dictionary<long, HierarchyLockMode>();
        }

        Dictionary<long, HierarchyLockMode> snapshot = new(holders.Count);
        foreach (KeyValuePair<long, TxNodeHold> kv in holders)
        {
            snapshot[kv.Key] = kv.Value.EffectiveMode;
        }
        return snapshot;
    }

    public IReadOnlyList<HeldHierarchyLock> GetTransactionLocks(long txId)
    {
        ValidateTxId(txId);
        if (!_nodesByTx.TryGetValue(txId, out HashSet<HierarchyNodeKey>? nodes) || nodes.Count == 0)
        {
            return Array.Empty<HeldHierarchyLock>();
        }

        List<HeldHierarchyLock> result = new(nodes.Count);
        foreach (HierarchyNodeKey node in nodes.OrderBy(static n => n.Granularity).ThenBy(static n => n.ToString(), StringComparer.Ordinal))
        {
            TxNodeHold hold = _nodeHolders[node][txId];
            result.Add(new HeldHierarchyLock(
                node,
                hold.EffectiveMode,
                hold.ExplicitStack.Count,
                hold.DerivedIntentIsCount,
                hold.DerivedIntentIxCount));
        }
        return result;
    }

    private HierarchyConflictInfo? CheckNodeCompatibility(long txId, HierarchyNodeKey node, HierarchyLockMode neededMode)
    {
        if (!_nodeHolders.TryGetValue(node, out Dictionary<long, TxNodeHold>? holders) || holders.Count == 0)
        {
            return null;
        }

        HierarchyLockMode targetMode = neededMode;
        if (holders.TryGetValue(txId, out TxNodeHold? ownHold))
        {
            targetMode = CombineModes(ownHold.EffectiveMode, neededMode);
        }

        Dictionary<long, HierarchyLockMode>? conflictingHolders = null;
        foreach (KeyValuePair<long, TxNodeHold> kv in holders)
        {
            if (kv.Key == txId)
            {
                continue;
            }
            if (!AreCompatible(kv.Value.EffectiveMode, targetMode))
            {
                conflictingHolders ??= new Dictionary<long, HierarchyLockMode>();
                conflictingHolders[kv.Key] = kv.Value.EffectiveMode;
            }
        }

        if (conflictingHolders is null)
        {
            return null;
        }

        List<long> sortedIds = conflictingHolders.Keys.OrderBy(static id => id).ToList();
        return new HierarchyConflictInfo(node, targetMode, sortedIds, conflictingHolders);
    }

    private TxNodeHold GetOrCreateHold(long txId, HierarchyNodeKey node)
    {
        if (!_nodeHolders.TryGetValue(node, out Dictionary<long, TxNodeHold>? holders))
        {
            holders = new Dictionary<long, TxNodeHold>();
            _nodeHolders[node] = holders;
        }
        if (!holders.TryGetValue(txId, out TxNodeHold? hold))
        {
            hold = new TxNodeHold();
            holders[txId] = hold;
        }

        if (!_nodesByTx.TryGetValue(txId, out HashSet<HierarchyNodeKey>? txNodes))
        {
            txNodes = new HashSet<HierarchyNodeKey>();
            _nodesByTx[txId] = txNodes;
        }
        txNodes.Add(node);
        return hold;
    }

    private TxNodeHold RequireExplicitHold(long txId, HierarchyNodeKey target)
    {
        if (!_nodeHolders.TryGetValue(target, out Dictionary<long, TxNodeHold>? holders)
            || !holders.TryGetValue(txId, out TxNodeHold? hold)
            || hold.ExplicitStack.Count == 0)
        {
            throw new StrataStorageException(
                "ST8102",
                $"Transaction T{txId} does not hold an explicit lock on {target}.");
        }
        return hold;
    }

    private void EnsureNoDescendantHolds(long txId, HierarchyNodeKey target)
    {
        if (!_nodesByTx.TryGetValue(txId, out HashSet<HierarchyNodeKey>? txNodes))
        {
            return;
        }

        foreach (HierarchyNodeKey heldNode in txNodes)
        {
            if (target.IsStrictAncestorOf(heldNode))
            {
                throw new StrataStorageException(
                    "ST8103",
                    $"Cannot release {target} for T{txId} while descendant lock {heldNode} is still held.");
            }
        }
    }

    private void ReleaseAncestorIntentStep(long txId, HierarchyNodeKey ancestor, bool wasIx)
    {
        if (!_nodeHolders.TryGetValue(ancestor, out Dictionary<long, TxNodeHold>? holders)
            || !holders.TryGetValue(txId, out TxNodeHold? hold))
        {
            return;
        }

        if (wasIx)
        {
            if (hold.DerivedIntentIxCount > 0)
            {
                hold.DerivedIntentIxCount -= 1;
            }
        }
        else if (hold.DerivedIntentIsCount > 0)
        {
            hold.DerivedIntentIsCount -= 1;
        }

        RecomputeOrRemoveHold(txId, ancestor, hold);
    }

    private void RecomputeOrRemoveHold(long txId, HierarchyNodeKey node, TxNodeHold hold)
    {
        if (hold.ExplicitStack.Count == 0 && hold.DerivedIntentIsCount == 0 && hold.DerivedIntentIxCount == 0)
        {
            if (_nodeHolders.TryGetValue(node, out Dictionary<long, TxNodeHold>? holders))
            {
                holders.Remove(txId);
                if (holders.Count == 0)
                {
                    _nodeHolders.Remove(node);
                }
            }
            if (_nodesByTx.TryGetValue(txId, out HashSet<HierarchyNodeKey>? txNodes))
            {
                txNodes.Remove(node);
                if (txNodes.Count == 0)
                {
                    _nodesByTx.Remove(txId);
                }
            }
            return;
        }

        hold.EffectiveMode = ComputeEffectiveMode(hold);
    }

    private static HierarchyLockMode ComputeEffectiveMode(TxNodeHold hold)
    {
        HierarchyLockMode? combined = null;
        foreach (HierarchyLockMode explicitMode in hold.ExplicitStack)
        {
            combined = combined.HasValue ? CombineModes(combined.Value, explicitMode) : explicitMode;
        }
        if (hold.DerivedIntentIsCount > 0)
        {
            combined = combined.HasValue
                ? CombineModes(combined.Value, HierarchyLockMode.IntentShared)
                : HierarchyLockMode.IntentShared;
        }
        if (hold.DerivedIntentIxCount > 0)
        {
            combined = combined.HasValue
                ? CombineModes(combined.Value, HierarchyLockMode.IntentExclusive)
                : HierarchyLockMode.IntentExclusive;
        }
        return combined!.Value;
    }

    private static void ValidateTxId(long txId)
    {
        if (txId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(txId), "Transaction id must be positive.");
        }
    }

    private static void ValidateMode(HierarchyLockMode mode)
    {
        if (!Enum.IsDefined(mode))
        {
            throw new ArgumentOutOfRangeException(nameof(mode), $"Unsupported hierarchy lock mode: {mode}.");
        }
    }
}
