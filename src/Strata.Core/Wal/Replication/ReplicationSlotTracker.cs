using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using Strata.Core.Storage;

namespace Strata.Core.Wal.Replication;

public enum ReplicationSlotType : byte
{
    Physical = 1,
    Logical = 2
}

public enum ReplicationSlotState : byte
{
    Inactive = 0,
    Active = 1,
    Invalidated = 2
}

public sealed record ReplicationSlotSnapshot(
    string SlotName,
    ReplicationSlotType Type,
    ReplicationSlotState State,
    int TimelineId,
    long RestartLsn,
    long ConfirmedFlushLsn,
    long? CatalogXmin,
    long CreatedAtTick,
    long LastHeartbeatTick,
    string? InvalidationReason);

public sealed record WalRetentionHorizon(
    long CurrentPrimaryLsn,
    long MinRestartLsn,
    long SafeTruncateUpToLsn,
    long RetainedLsnSpan,
    string? BlockingSlotName,
    long? MinCatalogXmin,
    int ValidSlotCount,
    int InvalidatedSlotCount);

/// <summary>
/// Manages physical and logical replication slots to enforce WAL retention horizons,
/// monotonic standby flush advancement, and stale/oversized slot invalidation.
/// </summary>
public sealed class ReplicationSlotTracker
{
    private sealed class SlotEntry
    {
        public SlotEntry(
            string slotName,
            ReplicationSlotType type,
            ReplicationSlotState state,
            int timelineId,
            long restartLsn,
            long confirmedFlushLsn,
            long? catalogXmin,
            long createdAtTick,
            long lastHeartbeatTick)
        {
            SlotName = slotName;
            Type = type;
            State = state;
            TimelineId = timelineId;
            RestartLsn = restartLsn;
            ConfirmedFlushLsn = confirmedFlushLsn;
            CatalogXmin = catalogXmin;
            CreatedAtTick = createdAtTick;
            LastHeartbeatTick = lastHeartbeatTick;
        }

        public string SlotName { get; }
        public ReplicationSlotType Type { get; }
        public ReplicationSlotState State { get; set; }
        public int TimelineId { get; set; }
        public long RestartLsn { get; set; }
        public long ConfirmedFlushLsn { get; set; }
        public long? CatalogXmin { get; set; }
        public long CreatedAtTick { get; }
        public long LastHeartbeatTick { get; set; }
        public string? InvalidationReason { get; set; }

        public ReplicationSlotSnapshot ToSnapshot() => new(
            SlotName,
            Type,
            State,
            TimelineId,
            RestartLsn,
            ConfirmedFlushLsn,
            CatalogXmin,
            CreatedAtTick,
            LastHeartbeatTick,
            InvalidationReason);
    }

    private readonly int _maxSlots;
    private readonly Dictionary<string, SlotEntry> _slots = new(StringComparer.Ordinal);

    public ReplicationSlotTracker(int maxSlots = 64)
    {
        if (maxSlots < 1 || maxSlots > 4096)
        {
            throw new ArgumentOutOfRangeException(nameof(maxSlots), "Max slots must be between 1 and 4096.");
        }

        _maxSlots = maxSlots;
    }

    public int MaxSlots => _maxSlots;
    public int SlotCount => _slots.Count;

    public int ActiveSlotCount
    {
        get
        {
            int count = 0;
            foreach (SlotEntry entry in _slots.Values)
            {
                if (entry.State == ReplicationSlotState.Active)
                {
                    count++;
                }
            }
            return count;
        }
    }

    public int InvalidatedSlotCount
    {
        get
        {
            int count = 0;
            foreach (SlotEntry entry in _slots.Values)
            {
                if (entry.State == ReplicationSlotState.Invalidated)
                {
                    count++;
                }
            }
            return count;
        }
    }

    public ReplicationSlotSnapshot CreateSlot(
        string slotName,
        ReplicationSlotType type,
        long initialRestartLsn,
        int timelineId = 1,
        long currentTick = 0,
        long? catalogXmin = null,
        bool activateImmediately = false)
    {
        string normalized = NormalizeAndValidateSlotName(slotName);
        if (!Enum.IsDefined<ReplicationSlotType>(type))
        {
            throw new ArgumentOutOfRangeException(nameof(type), $"Invalid replication slot type: {type}.");
        }
        if (initialRestartLsn <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(initialRestartLsn), "Initial restart LSN must be positive.");
        }
        if (timelineId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(timelineId), "Timeline ID must be positive.");
        }
        if (currentTick < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(currentTick), "Current tick cannot be negative.");
        }
        if (catalogXmin is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(catalogXmin), "Catalog xmin must be positive when specified.");
        }
        if (_slots.ContainsKey(normalized))
        {
            throw new StrataStorageException("ST7411", $"Replication slot '{normalized}' already exists.");
        }
        if (_slots.Count >= _maxSlots)
        {
            throw new StrataStorageException(
                "ST7411",
                $"Maximum replication slot capacity ({_maxSlots}) reached.");
        }

        ReplicationSlotState initialState = activateImmediately
            ? ReplicationSlotState.Active
            : ReplicationSlotState.Inactive;

        SlotEntry entry = new(
            normalized,
            type,
            initialState,
            timelineId,
            initialRestartLsn,
            initialRestartLsn,
            catalogXmin,
            currentTick,
            currentTick);

        _slots.Add(normalized, entry);
        return entry.ToSnapshot();
    }

    public ReplicationSlotSnapshot AcquireSlot(string slotName, long currentTick)
    {
        if (currentTick < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(currentTick), "Current tick cannot be negative.");
        }

        SlotEntry entry = GetEntryOrThrow(slotName);
        if (entry.State == ReplicationSlotState.Invalidated)
        {
            throw new StrataStorageException(
                "ST7414",
                $"Cannot acquire invalidated slot '{entry.SlotName}': {entry.InvalidationReason}.");
        }
        if (entry.State == ReplicationSlotState.Active)
        {
            throw new StrataStorageException(
                "ST7413",
                $"Replication slot '{entry.SlotName}' is already active.");
        }

        entry.State = ReplicationSlotState.Active;
        entry.LastHeartbeatTick = Math.Max(entry.LastHeartbeatTick, currentTick);
        return entry.ToSnapshot();
    }

    public ReplicationSlotSnapshot ReleaseSlot(string slotName, long currentTick)
    {
        if (currentTick < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(currentTick), "Current tick cannot be negative.");
        }

        SlotEntry entry = GetEntryOrThrow(slotName);
        if (entry.State == ReplicationSlotState.Invalidated)
        {
            throw new StrataStorageException(
                "ST7414",
                $"Cannot release invalidated slot '{entry.SlotName}'.");
        }
        if (entry.State != ReplicationSlotState.Active)
        {
            throw new StrataStorageException(
                "ST7415",
                $"Replication slot '{entry.SlotName}' is not currently active.");
        }

        entry.State = ReplicationSlotState.Inactive;
        entry.LastHeartbeatTick = Math.Max(entry.LastHeartbeatTick, currentTick);
        return entry.ToSnapshot();
    }

    public ReplicationSlotSnapshot AdvanceSlot(
        string slotName,
        long restartLsn,
        long confirmedFlushLsn,
        long currentTick,
        long? catalogXmin = null,
        int? timelineId = null)
    {
        if (restartLsn <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(restartLsn), "Restart LSN must be positive.");
        }
        if (confirmedFlushLsn < restartLsn)
        {
            throw new ArgumentOutOfRangeException(
                nameof(confirmedFlushLsn),
                "Confirmed flush LSN cannot precede restart LSN.");
        }
        if (currentTick < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(currentTick), "Current tick cannot be negative.");
        }
        if (catalogXmin is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(catalogXmin), "Catalog xmin must be positive when specified.");
        }
        if (timelineId is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(timelineId), "Timeline ID must be positive when specified.");
        }

        SlotEntry entry = GetEntryOrThrow(slotName);
        if (entry.State == ReplicationSlotState.Invalidated)
        {
            throw new StrataStorageException(
                "ST7414",
                $"Cannot advance invalidated slot '{entry.SlotName}'.");
        }

        if (restartLsn < entry.RestartLsn)
        {
            throw new StrataStorageException(
                "ST7416",
                $"Restart LSN regression on slot '{entry.SlotName}': {restartLsn} < {entry.RestartLsn}.");
        }
        if (confirmedFlushLsn < entry.ConfirmedFlushLsn)
        {
            throw new StrataStorageException(
                "ST7416",
                $"Confirmed flush LSN regression on slot '{entry.SlotName}': {confirmedFlushLsn} < {entry.ConfirmedFlushLsn}.");
        }
        if (catalogXmin.HasValue && entry.CatalogXmin.HasValue && catalogXmin.Value < entry.CatalogXmin.Value)
        {
            throw new StrataStorageException(
                "ST7416",
                $"Catalog xmin regression on slot '{entry.SlotName}': {catalogXmin.Value} < {entry.CatalogXmin.Value}.");
        }
        if (timelineId.HasValue && timelineId.Value < entry.TimelineId)
        {
            throw new StrataStorageException(
                "ST7416",
                $"Timeline regression on slot '{entry.SlotName}': {timelineId.Value} < {entry.TimelineId}.");
        }

        entry.RestartLsn = restartLsn;
        entry.ConfirmedFlushLsn = confirmedFlushLsn;
        if (catalogXmin.HasValue)
        {
            entry.CatalogXmin = catalogXmin.Value;
        }
        if (timelineId.HasValue)
        {
            entry.TimelineId = timelineId.Value;
        }
        entry.LastHeartbeatTick = Math.Max(entry.LastHeartbeatTick, currentTick);
        return entry.ToSnapshot();
    }

    public ReplicationSlotSnapshot InvalidateSlot(string slotName, string reason, long currentTick)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new ArgumentException("Invalidation reason must be provided.", nameof(reason));
        }
        if (currentTick < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(currentTick), "Current tick cannot be negative.");
        }

        SlotEntry entry = GetEntryOrThrow(slotName);
        if (entry.State == ReplicationSlotState.Invalidated)
        {
            return entry.ToSnapshot();
        }

        entry.State = ReplicationSlotState.Invalidated;
        entry.InvalidationReason = reason.Trim();
        entry.LastHeartbeatTick = Math.Max(entry.LastHeartbeatTick, currentTick);
        return entry.ToSnapshot();
    }

    public IReadOnlyList<ReplicationSlotSnapshot> InvalidateLaggingOrIdleSlots(
        long currentPrimaryLsn,
        long currentTick,
        long maxRetainedLsnSpan,
        long? maxIdleTicks = null)
    {
        if (currentPrimaryLsn < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(currentPrimaryLsn), "Current primary LSN cannot be negative.");
        }
        if (currentTick < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(currentTick), "Current tick cannot be negative.");
        }
        if (maxRetainedLsnSpan <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxRetainedLsnSpan), "Max retained LSN span must be positive.");
        }
        if (maxIdleTicks is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxIdleTicks), "Max idle ticks must be positive when specified.");
        }

        List<ReplicationSlotSnapshot> invalidated = new();
        foreach (SlotEntry entry in _slots.Values.OrderBy(static s => s.SlotName, StringComparer.Ordinal))
        {
            if (entry.State == ReplicationSlotState.Invalidated)
            {
                continue;
            }

            long retainedSpan = currentPrimaryLsn > entry.RestartLsn
                ? currentPrimaryLsn - entry.RestartLsn
                : 0L;

            if (retainedSpan > maxRetainedLsnSpan)
            {
                entry.State = ReplicationSlotState.Invalidated;
                entry.InvalidationReason =
                    $"WAL retention span ({retainedSpan} LSNs) exceeded limit ({maxRetainedLsnSpan}).";
                entry.LastHeartbeatTick = Math.Max(entry.LastHeartbeatTick, currentTick);
                invalidated.Add(entry.ToSnapshot());
                continue;
            }

            if (maxIdleTicks.HasValue && entry.State == ReplicationSlotState.Inactive)
            {
                long idleTicks = currentTick > entry.LastHeartbeatTick
                    ? currentTick - entry.LastHeartbeatTick
                    : 0L;

                if (idleTicks > maxIdleTicks.Value)
                {
                    entry.State = ReplicationSlotState.Invalidated;
                    entry.InvalidationReason =
                        $"Inactive slot exceeded idle limit ({idleTicks} > {maxIdleTicks.Value} ticks).";
                    entry.LastHeartbeatTick = Math.Max(entry.LastHeartbeatTick, currentTick);
                    invalidated.Add(entry.ToSnapshot());
                }
            }
        }

        return invalidated;
    }

    public bool DropSlot(string slotName, bool force = false)
    {
        string normalized = NormalizeAndValidateSlotName(slotName);
        if (!_slots.TryGetValue(normalized, out SlotEntry? entry))
        {
            return false;
        }
        if (entry.State == ReplicationSlotState.Active && !force)
        {
            throw new StrataStorageException(
                "ST7415",
                $"Cannot drop active replication slot '{normalized}' without force=true.");
        }

        _slots.Remove(normalized);
        return true;
    }

    public WalRetentionHorizon ComputeWalRetentionHorizon(long currentPrimaryLsn)
    {
        if (currentPrimaryLsn < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(currentPrimaryLsn), "Current primary LSN cannot be negative.");
        }

        long minRestart = long.MaxValue;
        string? blockingSlot = null;
        long? minXmin = null;
        int validCount = 0;
        int invalidatedCount = 0;

        foreach (SlotEntry entry in _slots.Values.OrderBy(static s => s.SlotName, StringComparer.Ordinal))
        {
            if (entry.State == ReplicationSlotState.Invalidated)
            {
                invalidatedCount++;
                continue;
            }

            validCount++;
            if (entry.RestartLsn < minRestart)
            {
                minRestart = entry.RestartLsn;
                blockingSlot = entry.SlotName;
            }

            if (entry.CatalogXmin.HasValue)
            {
                minXmin = minXmin.HasValue
                    ? Math.Min(minXmin.Value, entry.CatalogXmin.Value)
                    : entry.CatalogXmin.Value;
            }
        }

        if (validCount == 0)
        {
            return new WalRetentionHorizon(
                currentPrimaryLsn,
                currentPrimaryLsn,
                currentPrimaryLsn,
                0L,
                null,
                null,
                0,
                invalidatedCount);
        }

        long safeTruncate = minRestart > 0 ? minRestart - 1 : 0L;
        long span = currentPrimaryLsn > minRestart ? currentPrimaryLsn - minRestart : 0L;
        return new WalRetentionHorizon(
            currentPrimaryLsn,
            minRestart,
            safeTruncate,
            span,
            blockingSlot,
            minXmin,
            validCount,
            invalidatedCount);
    }

    public bool TryGetSlot(string slotName, [NotNullWhen(true)] out ReplicationSlotSnapshot? snapshot)
    {
        snapshot = null;
        if (string.IsNullOrWhiteSpace(slotName))
        {
            return false;
        }

        string trimmed = slotName.Trim();
        if (!_slots.TryGetValue(trimmed, out SlotEntry? entry))
        {
            return false;
        }

        snapshot = entry.ToSnapshot();
        return true;
    }

    public ReplicationSlotSnapshot GetSlotOrThrow(string slotName)
    {
        return GetEntryOrThrow(slotName).ToSnapshot();
    }

    public IReadOnlyList<ReplicationSlotSnapshot> ListSlots(ReplicationSlotState? stateFilter = null)
    {
        List<ReplicationSlotSnapshot> results = new();
        foreach (SlotEntry entry in _slots.Values.OrderBy(static s => s.SlotName, StringComparer.Ordinal))
        {
            if (!stateFilter.HasValue || entry.State == stateFilter.Value)
            {
                results.Add(entry.ToSnapshot());
            }
        }
        return results;
    }

    private SlotEntry GetEntryOrThrow(string slotName)
    {
        string normalized = NormalizeAndValidateSlotName(slotName);
        if (!_slots.TryGetValue(normalized, out SlotEntry? entry))
        {
            throw new StrataStorageException("ST7412", $"Replication slot '{normalized}' does not exist.");
        }
        return entry;
    }

    private static string NormalizeAndValidateSlotName(string slotName)
    {
        if (string.IsNullOrWhiteSpace(slotName))
        {
            throw new ArgumentException("Replication slot name cannot be empty or whitespace.", nameof(slotName));
        }

        string trimmed = slotName.Trim();
        if (trimmed.Length > 64)
        {
            throw new ArgumentException("Replication slot name cannot exceed 64 characters.", nameof(slotName));
        }

        foreach (char ch in trimmed)
        {
            bool allowed = char.IsLetterOrDigit(ch) || ch == '_' || ch == '-' || ch == '.';
            if (!allowed)
            {
                throw new ArgumentException(
                    $"Replication slot name '{trimmed}' contains invalid character '{ch}'.",
                    nameof(slotName));
            }
        }

        return trimmed;
    }
}
