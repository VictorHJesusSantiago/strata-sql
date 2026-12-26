using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Wal.GroupCommit;

public enum RetentionPinSource : byte
{
    None = 0,
    Checkpoint = 1,
    ActiveTransaction = 2,
    ReplicationSlot = 3,
    Archiver = 4,
    BackupPin = 5,
    MinKeepSize = 6
}

public enum RetentionPressureLevel : byte
{
    Normal = 0,
    Elevated = 1,
    Critical = 2
}

public sealed record WalSegmentDescriptor(
    long SegmentId,
    long StartLsn,
    long EndLsn,
    long SizeBytes,
    long CreatedAtTicks,
    bool IsSealed,
    bool IsArchived,
    bool ContainsCheckpoint);

public sealed record WalReplicationSlot(
    string SlotId,
    long RestartLsn,
    long ConfirmedFlushLsn,
    long LastHeartbeatTicks,
    bool IsActive,
    bool IsPhysical);

public sealed record WalBackupPin(
    string PinName,
    long PinnedLsn,
    long CreatedAtTicks,
    long? ExpiresAtTicks);

public sealed record WalTruncationHorizon(
    long SafeTruncationLsn,
    RetentionPinSource LimitingSource,
    string? LimitingIdentifier,
    long CheckpointPinLsn,
    long? ActiveTxPinLsn,
    long? SlotPinLsn,
    long? ArchiverPinLsn,
    long? BackupPinLsn,
    long? MinKeepPinLsn);

public sealed record WalRetentionPlan(
    WalTruncationHorizon Horizon,
    IReadOnlyList<WalSegmentDescriptor> ReclaimableSegments,
    IReadOnlyList<WalSegmentDescriptor> RetainedSegments,
    IReadOnlyList<WalReplicationSlot> StaleSlots,
    long TotalBytes,
    long ReclaimableBytes,
    long RetainedBytes,
    long SpaceDeficitBytes,
    double UtilizationRatio,
    RetentionPressureLevel PressureLevel);

public sealed record WalReclamationResult(
    IReadOnlyList<WalSegmentDescriptor> ReclaimedSegments,
    long FreedBytes,
    long RemainingBytes,
    long? EarliestAvailableLsn,
    WalTruncationHorizon Horizon);

/// <summary>
/// Governs safe WAL segment retention and reclamation across checkpoints, active transactions,
/// replication slots, archiver watermarks, PITR backup pins, and minimum/maximum WAL size limits.
/// </summary>
public sealed class WalRetentionPolicy
{
    private readonly object _sync = new();
    private readonly long _maxTotalWalBytes;
    private readonly long _minKeepBytes;
    private readonly long _minSegmentRetentionTicks;
    private readonly double _highWatermarkRatio;
    private readonly bool _requireArchiveCompletion;
    private readonly bool _ignoreStaleSlotsInTruncation;
    private readonly long? _maxSlotLagBytes;
    private readonly long? _maxInactiveSlotTicks;

    private readonly List<WalSegmentDescriptor> _segments = new();
    private readonly Dictionary<string, WalReplicationSlot> _slots = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, WalBackupPin> _pins = new(StringComparer.OrdinalIgnoreCase);

    private long _checkpointRedoLsn = 1;
    private long? _oldestActiveTxLsn;
    private long _archivedThroughLsn;

    public WalRetentionPolicy(
        long maxTotalWalBytes = 64L * 1024 * 1024,
        long minKeepBytes = 0L,
        long minSegmentRetentionTicks = 0L,
        double highWatermarkRatio = 0.80,
        bool requireArchiveCompletion = true,
        bool ignoreStaleSlotsInTruncation = false,
        long? maxSlotLagBytes = null,
        long? maxInactiveSlotTicks = null)
    {
        if (maxTotalWalBytes < 1024)
        {
            throw new ArgumentOutOfRangeException(nameof(maxTotalWalBytes), "Max total WAL bytes must be >= 1024.");
        }
        if (minKeepBytes < 0 || minKeepBytes > maxTotalWalBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(minKeepBytes),
                "Min keep bytes must be between 0 and maxTotalWalBytes.");
        }
        if (minSegmentRetentionTicks < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(minSegmentRetentionTicks),
                "Min segment retention ticks cannot be negative.");
        }
        if (!double.IsFinite(highWatermarkRatio) || highWatermarkRatio <= 0.0 || highWatermarkRatio > 1.0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(highWatermarkRatio),
                "High watermark ratio must be in (0.0, 1.0].");
        }
        if (maxSlotLagBytes is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxSlotLagBytes), "Max slot lag bytes cannot be negative.");
        }
        if (maxInactiveSlotTicks is < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxInactiveSlotTicks),
                "Max inactive slot ticks must be >= 1.");
        }

        _maxTotalWalBytes = maxTotalWalBytes;
        _minKeepBytes = minKeepBytes;
        _minSegmentRetentionTicks = minSegmentRetentionTicks;
        _highWatermarkRatio = highWatermarkRatio;
        _requireArchiveCompletion = requireArchiveCompletion;
        _ignoreStaleSlotsInTruncation = ignoreStaleSlotsInTruncation;
        _maxSlotLagBytes = maxSlotLagBytes;
        _maxInactiveSlotTicks = maxInactiveSlotTicks;
    }

    public long MaxTotalWalBytes => _maxTotalWalBytes;
    public long MinKeepBytes => _minKeepBytes;
    public long MinSegmentRetentionTicks => _minSegmentRetentionTicks;
    public bool RequireArchiveCompletion => _requireArchiveCompletion;
    public bool IgnoreStaleSlotsInTruncation => _ignoreStaleSlotsInTruncation;

    public void RegisterSegment(WalSegmentDescriptor segment)
    {
        ArgumentNullException.ThrowIfNull(segment);
        if (segment.SegmentId < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(segment), "Segment ID must be >= 1.");
        }
        if (segment.StartLsn < 1 || segment.EndLsn < segment.StartLsn)
        {
            throw new ArgumentOutOfRangeException(nameof(segment), "Segment LSN range must satisfy 1 <= StartLsn <= EndLsn.");
        }
        if (segment.SizeBytes < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(segment), "Segment size bytes must be >= 1.");
        }
        if (segment.CreatedAtTicks < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(segment), "Segment creation timestamp cannot be negative.");
        }

        lock (_sync)
        {
            foreach (WalSegmentDescriptor existing in _segments)
            {
                if (existing.SegmentId == segment.SegmentId)
                {
                    throw new InvalidOperationException($"WAL segment {segment.SegmentId} is already registered.");
                }
                if (existing.StartLsn <= segment.EndLsn && segment.StartLsn <= existing.EndLsn)
                {
                    throw new InvalidOperationException(
                        $"WAL segment {segment.SegmentId} [{segment.StartLsn}..{segment.EndLsn}] overlaps segment {existing.SegmentId} [{existing.StartLsn}..{existing.EndLsn}].");
                }
            }

            bool archived = segment.IsArchived || segment.EndLsn <= _archivedThroughLsn;
            _segments.Add(segment with { IsArchived = archived });
            _segments.Sort(static (a, b) => a.StartLsn.CompareTo(b.StartLsn));
        }
    }

    public bool SealSegment(
        long segmentId,
        long finalEndLsn,
        long finalSizeBytes,
        bool containsCheckpoint = false)
    {
        if (segmentId < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(segmentId), "Segment ID must be >= 1.");
        }
        if (finalSizeBytes < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(finalSizeBytes), "Final size bytes must be >= 1.");
        }

        lock (_sync)
        {
            int idx = _segments.FindIndex(s => s.SegmentId == segmentId);
            if (idx < 0)
            {
                return false;
            }

            WalSegmentDescriptor seg = _segments[idx];
            if (finalEndLsn < seg.StartLsn)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(finalEndLsn),
                    $"Final EndLsn ({finalEndLsn}) cannot be less than StartLsn ({seg.StartLsn}).");
            }

            foreach (WalSegmentDescriptor other in _segments)
            {
                if (other.SegmentId != segmentId
                    && other.StartLsn <= finalEndLsn
                    && seg.StartLsn <= other.EndLsn)
                {
                    throw new InvalidOperationException(
                        $"Updated segment {segmentId} range [{seg.StartLsn}..{finalEndLsn}] overlaps segment {other.SegmentId}.");
                }
            }

            _segments[idx] = seg with
            {
                EndLsn = finalEndLsn,
                SizeBytes = finalSizeBytes,
                IsSealed = true,
                ContainsCheckpoint = seg.ContainsCheckpoint || containsCheckpoint,
                IsArchived = seg.IsArchived || finalEndLsn <= _archivedThroughLsn
            };
            _segments.Sort(static (a, b) => a.StartLsn.CompareTo(b.StartLsn));
            return true;
        }
    }

    public int MarkArchivedThrough(long archivedThroughLsn)
    {
        if (archivedThroughLsn < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(archivedThroughLsn), "Archived LSN cannot be negative.");
        }

        lock (_sync)
        {
            if (archivedThroughLsn < _archivedThroughLsn)
            {
                throw new InvalidOperationException(
                    $"Archived LSN ({archivedThroughLsn}) cannot regress below {_archivedThroughLsn}.");
            }

            _archivedThroughLsn = archivedThroughLsn;
            int updated = 0;
            for (int i = 0; i < _segments.Count; i++)
            {
                WalSegmentDescriptor seg = _segments[i];
                if (!seg.IsArchived && seg.IsSealed && seg.EndLsn <= archivedThroughLsn)
                {
                    _segments[i] = seg with { IsArchived = true };
                    updated += 1;
                }
            }
            return updated;
        }
    }

    public void AdvanceCheckpointRedoLsn(long redoLsn)
    {
        if (redoLsn < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(redoLsn), "Checkpoint redo LSN must be >= 1.");
        }

        lock (_sync)
        {
            if (redoLsn < _checkpointRedoLsn)
            {
                throw new InvalidOperationException(
                    $"Checkpoint redo LSN ({redoLsn}) cannot regress below {_checkpointRedoLsn}.");
            }
            _checkpointRedoLsn = redoLsn;
        }
    }

    public void SetOldestActiveTransactionLsn(long? oldestActiveTxLsn)
    {
        if (oldestActiveTxLsn is < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(oldestActiveTxLsn),
                "Oldest active transaction LSN must be >= 1 when specified.");
        }

        lock (_sync)
        {
            _oldestActiveTxLsn = oldestActiveTxLsn;
        }
    }

    public void RegisterOrAdvanceSlot(
        string slotId,
        long restartLsn,
        long confirmedFlushLsn,
        long currentTicks,
        bool isActive = true,
        bool isPhysical = true)
    {
        if (string.IsNullOrWhiteSpace(slotId))
        {
            throw new ArgumentException("Slot ID cannot be empty or whitespace.", nameof(slotId));
        }
        if (restartLsn < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(restartLsn), "Restart LSN must be >= 1.");
        }
        if (confirmedFlushLsn < 0 || confirmedFlushLsn < restartLsn)
        {
            throw new ArgumentOutOfRangeException(
                nameof(confirmedFlushLsn),
                "Confirmed flush LSN must be >= restartLsn.");
        }
        if (currentTicks < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(currentTicks), "Timestamp cannot be negative.");
        }

        string key = slotId.Trim();
        lock (_sync)
        {
            if (_slots.TryGetValue(key, out WalReplicationSlot? existing))
            {
                if (restartLsn < existing.RestartLsn || confirmedFlushLsn < existing.ConfirmedFlushLsn)
                {
                    throw new InvalidOperationException(
                        $"Slot '{key}' LSN cannot regress below ({existing.RestartLsn}/{existing.ConfirmedFlushLsn}).");
                }
            }

            _slots[key] = new WalReplicationSlot(
                key,
                restartLsn,
                confirmedFlushLsn,
                currentTicks,
                isActive,
                isPhysical);
        }
    }

    public bool SetSlotActivity(string slotId, bool isActive, long currentTicks)
    {
        if (string.IsNullOrWhiteSpace(slotId))
        {
            throw new ArgumentException("Slot ID cannot be empty or whitespace.", nameof(slotId));
        }
        if (currentTicks < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(currentTicks), "Timestamp cannot be negative.");
        }

        string key = slotId.Trim();
        lock (_sync)
        {
            if (!_slots.TryGetValue(key, out WalReplicationSlot? existing))
            {
                return false;
            }
            _slots[key] = existing with
            {
                IsActive = isActive,
                LastHeartbeatTicks = isActive ? currentTicks : existing.LastHeartbeatTicks
            };
            return true;
        }
    }

    public bool DropSlot(string slotId)
    {
        if (string.IsNullOrWhiteSpace(slotId))
        {
            throw new ArgumentException("Slot ID cannot be empty or whitespace.", nameof(slotId));
        }

        lock (_sync)
        {
            return _slots.Remove(slotId.Trim());
        }
    }

    public void AddBackupPin(string pinName, long pinnedLsn, long currentTicks, long? expiresAtTicks = null)
    {
        if (string.IsNullOrWhiteSpace(pinName))
        {
            throw new ArgumentException("Pin name cannot be empty or whitespace.", nameof(pinName));
        }
        if (pinnedLsn < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(pinnedLsn), "Pinned LSN must be >= 1.");
        }
        if (currentTicks < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(currentTicks), "Timestamp cannot be negative.");
        }
        if (expiresAtTicks.HasValue && expiresAtTicks.Value <= currentTicks)
        {
            throw new ArgumentOutOfRangeException(
                nameof(expiresAtTicks),
                "Expiration timestamp must be greater than currentTicks.");
        }

        string key = pinName.Trim();
        lock (_sync)
        {
            if (_pins.ContainsKey(key))
            {
                throw new InvalidOperationException($"Backup pin '{key}' already exists.");
            }
            _pins[key] = new WalBackupPin(key, pinnedLsn, currentTicks, expiresAtTicks);
        }
    }

    public bool ReleaseBackupPin(string pinName)
    {
        if (string.IsNullOrWhiteSpace(pinName))
        {
            throw new ArgumentException("Pin name cannot be empty or whitespace.", nameof(pinName));
        }

        lock (_sync)
        {
            return _pins.Remove(pinName.Trim());
        }
    }

    public int PruneExpiredPins(long currentTicks)
    {
        if (currentTicks < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(currentTicks), "Timestamp cannot be negative.");
        }

        lock (_sync)
        {
            List<string> expired = _pins.Values
                .Where(p => p.ExpiresAtTicks.HasValue && currentTicks >= p.ExpiresAtTicks.Value)
                .Select(static p => p.PinName)
                .ToList();
            foreach (string name in expired)
            {
                _pins.Remove(name);
            }
            return expired.Count;
        }
    }

    public WalTruncationHorizon ComputeSafeTruncationLsn(long currentTicks)
    {
        if (currentTicks < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(currentTicks), "Timestamp cannot be negative.");
        }

        lock (_sync)
        {
            List<WalReplicationSlot> stale = FindStaleSlotsUnsafe(currentTicks);
            return ComputeHorizonUnsafe(currentTicks, stale);
        }
    }

    public WalRetentionPlan EvaluateRetention(long currentTicks)
    {
        if (currentTicks < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(currentTicks), "Timestamp cannot be negative.");
        }

        lock (_sync)
        {
            return EvaluatePlanUnsafe(currentTicks);
        }
    }

    public WalReclamationResult ApplyReclamation(long currentTicks, long? targetFreeBytes = null)
    {
        if (currentTicks < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(currentTicks), "Timestamp cannot be negative.");
        }
        if (targetFreeBytes is < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(targetFreeBytes),
                "Target free bytes must be >= 1 when specified.");
        }

        lock (_sync)
        {
            WalRetentionPlan plan = EvaluatePlanUnsafe(currentTicks);
            List<WalSegmentDescriptor> reclaimed = new();
            long freedBytes = 0;

            foreach (WalSegmentDescriptor candidate in plan.ReclaimableSegments)
            {
                if (targetFreeBytes.HasValue && freedBytes >= targetFreeBytes.Value)
                {
                    break;
                }
                _segments.RemoveAll(s => s.SegmentId == candidate.SegmentId);
                reclaimed.Add(candidate);
                freedBytes += candidate.SizeBytes;
            }

            long remainingBytes = _segments.Sum(static s => s.SizeBytes);
            long? earliestLsn = _segments.Count == 0 ? null : _segments[0].StartLsn;
            WalTruncationHorizon updatedHorizon = ComputeHorizonUnsafe(
                currentTicks,
                FindStaleSlotsUnsafe(currentTicks));

            return new WalReclamationResult(
                reclaimed,
                freedBytes,
                remainingBytes,
                earliestLsn,
                updatedHorizon);
        }
    }

    public IReadOnlyList<WalSegmentDescriptor> GetSegmentsSnapshot()
    {
        lock (_sync)
        {
            return _segments.ToList();
        }
    }

    private WalRetentionPlan EvaluatePlanUnsafe(long currentTicks)
    {
        List<WalReplicationSlot> staleSlots = FindStaleSlotsUnsafe(currentTicks);
        WalTruncationHorizon horizon = ComputeHorizonUnsafe(currentTicks, staleSlots);

        List<WalSegmentDescriptor> reclaimable = new();
        List<WalSegmentDescriptor> retained = new();
        long totalBytes = 0;
        long reclaimableBytes = 0;
        long retainedBytes = 0;

        foreach (WalSegmentDescriptor seg in _segments)
        {
            totalBytes += seg.SizeBytes;
            bool ageSatisfied = (currentTicks - seg.CreatedAtTicks) >= _minSegmentRetentionTicks;
            bool belowHorizon = seg.EndLsn < horizon.SafeTruncationLsn;
            bool archiveSatisfied = !_requireArchiveCompletion || seg.IsArchived;

            if (seg.IsSealed && ageSatisfied && belowHorizon && archiveSatisfied)
            {
                reclaimable.Add(seg);
                reclaimableBytes += seg.SizeBytes;
            }
            else
            {
                retained.Add(seg);
                retainedBytes += seg.SizeBytes;
            }
        }

        long deficit = Math.Max(0L, retainedBytes - _maxTotalWalBytes);
        double utilization = (double)totalBytes / _maxTotalWalBytes;
        RetentionPressureLevel pressure = totalBytes >= _maxTotalWalBytes || deficit > 0
            ? RetentionPressureLevel.Critical
            : utilization >= _highWatermarkRatio
                ? RetentionPressureLevel.Elevated
                : RetentionPressureLevel.Normal;

        return new WalRetentionPlan(
            horizon,
            reclaimable,
            retained,
            staleSlots,
            totalBytes,
            reclaimableBytes,
            retainedBytes,
            deficit,
            utilization,
            pressure);
    }

    private List<WalReplicationSlot> FindStaleSlotsUnsafe(long currentTicks)
    {
        List<WalReplicationSlot> stale = new();
        foreach (WalReplicationSlot slot in _slots.Values)
        {
            bool inactiveTimeout = !slot.IsActive
                && _maxInactiveSlotTicks.HasValue
                && (currentTicks - slot.LastHeartbeatTicks) > _maxInactiveSlotTicks.Value;

            long pinnedBytes = ComputePinnedBytesFromLsnUnsafe(slot.RestartLsn);
            bool lagExceeded = _maxSlotLagBytes.HasValue && pinnedBytes > _maxSlotLagBytes.Value;

            if (inactiveTimeout || lagExceeded)
            {
                stale.Add(slot);
            }
        }
        return stale.OrderBy(static s => s.RestartLsn).ThenBy(static s => s.SlotId, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private long ComputePinnedBytesFromLsnUnsafe(long restartLsn)
    {
        long bytes = 0;
        foreach (WalSegmentDescriptor seg in _segments)
        {
            if (seg.EndLsn >= restartLsn)
            {
                bytes += seg.SizeBytes;
            }
        }
        return bytes;
    }

    private WalTruncationHorizon ComputeHorizonUnsafe(
        long currentTicks,
        List<WalReplicationSlot> staleSlots)
    {
        long checkpointPin = _checkpointRedoLsn;
        long? activeTxPin = _oldestActiveTxLsn;

        HashSet<string>? ignoredSlotIds = _ignoreStaleSlotsInTruncation
            ? new HashSet<string>(staleSlots.Select(static s => s.SlotId), StringComparer.OrdinalIgnoreCase)
            : null;

        WalReplicationSlot? limitingSlot = _slots.Values
            .Where(s => ignoredSlotIds is null || !ignoredSlotIds.Contains(s.SlotId))
            .OrderBy(static s => s.RestartLsn)
            .ThenBy(static s => s.SlotId, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
        long? slotPin = limitingSlot?.RestartLsn;

        long? archiverPin = null;
        if (_requireArchiveCompletion)
        {
            WalSegmentDescriptor? firstUnarchived = _segments.FirstOrDefault(static s => s.IsSealed && !s.IsArchived);
            if (firstUnarchived is not null)
            {
                archiverPin = firstUnarchived.StartLsn;
            }
        }

        WalBackupPin? limitingBackup = _pins.Values
            .Where(p => !p.ExpiresAtTicks.HasValue || currentTicks < p.ExpiresAtTicks.Value)
            .OrderBy(static p => p.PinnedLsn)
            .ThenBy(static p => p.PinName, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
        long? backupPin = limitingBackup?.PinnedLsn;

        long? minKeepPin = ComputeMinKeepPinUnsafe();

        long safeLsn = checkpointPin;
        RetentionPinSource limitingSource = RetentionPinSource.Checkpoint;
        string? limitingId = "checkpoint";

        ConsiderAnchor(ref safeLsn, ref limitingSource, ref limitingId, activeTxPin, RetentionPinSource.ActiveTransaction, "active-tx");
        ConsiderAnchor(ref safeLsn, ref limitingSource, ref limitingId, slotPin, RetentionPinSource.ReplicationSlot, limitingSlot?.SlotId);
        ConsiderAnchor(ref safeLsn, ref limitingSource, ref limitingId, archiverPin, RetentionPinSource.Archiver, "archiver");
        ConsiderAnchor(ref safeLsn, ref limitingSource, ref limitingId, backupPin, RetentionPinSource.BackupPin, limitingBackup?.PinName);
        ConsiderAnchor(ref safeLsn, ref limitingSource, ref limitingId, minKeepPin, RetentionPinSource.MinKeepSize, "min-keep-bytes");

        return new WalTruncationHorizon(
            safeLsn,
            limitingSource,
            limitingId,
            checkpointPin,
            activeTxPin,
            slotPin,
            archiverPin,
            backupPin,
            minKeepPin);
    }

    private long? ComputeMinKeepPinUnsafe()
    {
        if (_minKeepBytes <= 0 || _segments.Count == 0)
        {
            return null;
        }

        long accumulated = 0;
        for (int i = _segments.Count - 1; i >= 0; i--)
        {
            accumulated += _segments[i].SizeBytes;
            if (accumulated >= _minKeepBytes)
            {
                return _segments[i].StartLsn;
            }
        }

        return _segments[0].StartLsn;
    }

    private static void ConsiderAnchor(
        ref long bestLsn,
        ref RetentionPinSource bestSource,
        ref string? bestId,
        long? candidateLsn,
        RetentionPinSource candidateSource,
        string? candidateId)
    {
        if (candidateLsn.HasValue && candidateLsn.Value < bestLsn)
        {
            bestLsn = candidateLsn.Value;
            bestSource = candidateSource;
            bestId = candidateId;
        }
    }
}
