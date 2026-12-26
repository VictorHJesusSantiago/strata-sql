using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Strata.Core.Storage;

namespace Strata.Core.Buffer.Concurrency;

public enum PinLeakSeverity : byte
{
    Healthy = 0,
    Suspect = 1,
    Critical = 2
}

public sealed record ActivePinLease(
    long LeaseId,
    int FrameId,
    PageId PageId,
    long OwnerId,
    string OperationTag,
    DateTimeOffset AcquiredAtUtc);

public sealed record PinTagStatistics(
    string OperationTag,
    long TotalAcquires,
    long TotalReleases,
    long ForcedReclaims,
    int ActiveCount,
    TimeSpan TotalHoldDuration,
    TimeSpan MaxHoldDuration);

public sealed record PinLeakItem(
    ActivePinLease Lease,
    TimeSpan Age,
    PinLeakSeverity Severity);

public sealed record PinLeakReport(
    DateTimeOffset EvaluatedAtUtc,
    int TotalActivePins,
    int SuspectCount,
    int CriticalCount,
    IReadOnlyList<PinLeakItem> LeakedPins,
    IReadOnlyDictionary<int, int> OverPinnedFrames,
    IReadOnlyList<PinTagStatistics> TagStats);

public sealed record PinScopeAuditResult(
    long OwnerId,
    bool IsClean,
    int LeakedPinCount,
    IReadOnlyList<ActivePinLease> LeakedLeases);

/// <summary>
/// Detector e auditor de vazamento de pins (pin leaks) e double-unpin em frames do Buffer Pool,
/// rastreando leases por operador/transação, tempo de retenção e escopos não liberados.
/// </summary>
public sealed class PinLeakDetector
{
    private sealed class TagAccumulator
    {
        public TagAccumulator(string tag)
        {
            Tag = tag;
        }

        public string Tag { get; }
        public long TotalAcquires { get; set; }
        public long TotalReleases { get; set; }
        public long ForcedReclaims { get; set; }
        public int ActiveCount { get; set; }
        public TimeSpan TotalHoldDuration { get; set; }
        public TimeSpan MaxHoldDuration { get; set; }
    }

    private const int ReleasedHistoryCapacity = 4096;

    private readonly int _overPinThreshold;
    private readonly Func<DateTimeOffset> _clock;
    private readonly object _sync = new();
    private readonly Dictionary<long, ActivePinLease> _activeLeases = new();
    private readonly Dictionary<int, int> _framePinCounts = new();
    private readonly Dictionary<long, HashSet<long>> _ownerLeases = new();
    private readonly Dictionary<string, TagAccumulator> _tagStats = new(StringComparer.Ordinal);
    private readonly Queue<long> _releasedOrder = new();
    private readonly HashSet<long> _releasedSet = new();
    private long _nextLeaseId = 1;

    public PinLeakDetector(int overPinThreshold = 16, Func<DateTimeOffset>? clock = null)
    {
        if (overPinThreshold < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(overPinThreshold), "Over-pin threshold must be >= 1.");
        }
        _overPinThreshold = overPinThreshold;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public int OverPinThreshold => _overPinThreshold;

    public ActivePinLease AcquirePin(int frameId, PageId pageId, long ownerId, string operationTag)
    {
        if (frameId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(frameId), $"Frame id cannot be negative (received {frameId}).");
        }
        if (!pageId.IsValid)
        {
            throw new ArgumentOutOfRangeException(nameof(pageId), $"PageId must be valid (received {pageId}).");
        }
        if (ownerId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(ownerId), $"Owner id cannot be negative (received {ownerId}).");
        }
        if (string.IsNullOrWhiteSpace(operationTag))
        {
            throw new ArgumentException("Operation tag cannot be empty.", nameof(operationTag));
        }

        string normalizedTag = operationTag.Trim();
        lock (_sync)
        {
            long leaseId = _nextLeaseId++;
            ActivePinLease lease = new(leaseId, frameId, pageId, ownerId, normalizedTag, _clock());
            _activeLeases[leaseId] = lease;

            _framePinCounts.TryGetValue(frameId, out int frameCount);
            _framePinCounts[frameId] = frameCount + 1;

            if (!_ownerLeases.TryGetValue(ownerId, out HashSet<long>? owned))
            {
                owned = new HashSet<long>();
                _ownerLeases[ownerId] = owned;
            }
            owned.Add(leaseId);

            TagAccumulator acc = GetOrCreateTagAccumulator(normalizedTag);
            acc.TotalAcquires += 1;
            acc.ActiveCount += 1;
            return lease;
        }
    }

    public TimeSpan ReleasePin(long leaseId)
    {
        if (leaseId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(leaseId), "Lease id must be positive.");
        }

        lock (_sync)
        {
            if (!_activeLeases.Remove(leaseId, out ActivePinLease? lease))
            {
                if (_releasedSet.Contains(leaseId))
                {
                    throw new StrataStorageException(
                        "ST3121",
                        $"Double unpin detected: pin lease {leaseId} was already released.");
                }
                throw new StrataStorageException(
                    "ST3123",
                    $"Unknown pin lease {leaseId}; cannot release unrecorded pin.");
            }

            TimeSpan holdDuration = _clock() - lease.AcquiredAtUtc;
            if (holdDuration < TimeSpan.Zero)
            {
                holdDuration = TimeSpan.Zero;
            }

            DecrementFrameCount(lease.FrameId);
            RemoveOwnerLease(lease.OwnerId, lease.LeaseId);
            RecordReleasedHistory(lease.LeaseId);

            TagAccumulator acc = GetOrCreateTagAccumulator(lease.OperationTag);
            acc.TotalReleases += 1;
            acc.ActiveCount = Math.Max(0, acc.ActiveCount - 1);
            acc.TotalHoldDuration += holdDuration;
            if (holdDuration > acc.MaxHoldDuration)
            {
                acc.MaxHoldDuration = holdDuration;
            }

            return holdDuration;
        }
    }

    public IReadOnlyList<ActivePinLease> ReleaseAllForOwner(long ownerId)
    {
        if (ownerId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(ownerId), "Owner id cannot be negative.");
        }

        lock (_sync)
        {
            if (!_ownerLeases.Remove(ownerId, out HashSet<long>? owned) || owned.Count == 0)
            {
                return Array.Empty<ActivePinLease>();
            }

            DateTimeOffset now = _clock();
            List<ActivePinLease> reclaimed = new(owned.Count);
            foreach (long leaseId in owned.OrderBy(static id => id))
            {
                if (_activeLeases.Remove(leaseId, out ActivePinLease? lease))
                {
                    reclaimed.Add(lease);
                    DecrementFrameCount(lease.FrameId);
                    RecordReleasedHistory(lease.LeaseId);

                    TimeSpan holdDuration = now - lease.AcquiredAtUtc;
                    if (holdDuration < TimeSpan.Zero)
                    {
                        holdDuration = TimeSpan.Zero;
                    }

                    TagAccumulator acc = GetOrCreateTagAccumulator(lease.OperationTag);
                    acc.ForcedReclaims += 1;
                    acc.ActiveCount = Math.Max(0, acc.ActiveCount - 1);
                    acc.TotalHoldDuration += holdDuration;
                    if (holdDuration > acc.MaxHoldDuration)
                    {
                        acc.MaxHoldDuration = holdDuration;
                    }
                }
            }

            return reclaimed;
        }
    }

    public PinScopeAuditResult AuditOwnerScope(long ownerId)
    {
        if (ownerId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(ownerId), "Owner id cannot be negative.");
        }

        lock (_sync)
        {
            if (!_ownerLeases.TryGetValue(ownerId, out HashSet<long>? owned) || owned.Count == 0)
            {
                return new PinScopeAuditResult(ownerId, true, 0, Array.Empty<ActivePinLease>());
            }

            List<ActivePinLease> active = owned
                .Where(_activeLeases.ContainsKey)
                .Select(id => _activeLeases[id])
                .OrderBy(static l => l.LeaseId)
                .ToList();

            return new PinScopeAuditResult(ownerId, active.Count == 0, active.Count, active);
        }
    }

    public void AssertOwnerScopeClean(long ownerId)
    {
        PinScopeAuditResult audit = AuditOwnerScope(ownerId);
        if (!audit.IsClean)
        {
            string details = string.Join(
                ", ",
                audit.LeakedLeases.Select(static l => $"Frame={l.FrameId}/Page={l.PageId}/Tag={l.OperationTag}"));
            throw new StrataStorageException(
                "ST3122",
                $"Pin leak detected at end of scope for owner {ownerId} ({audit.LeakedPinCount} leaked): {details}.");
        }
    }

    public PinLeakReport DetectLeaks(TimeSpan suspectThreshold, TimeSpan criticalThreshold)
    {
        if (suspectThreshold <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(suspectThreshold), "Suspect threshold must be positive.");
        }
        if (criticalThreshold < suspectThreshold)
        {
            throw new ArgumentOutOfRangeException(
                nameof(criticalThreshold),
                "Critical threshold must be >= suspect threshold.");
        }

        lock (_sync)
        {
            DateTimeOffset now = _clock();
            List<PinLeakItem> leaks = new();
            int suspectCount = 0;
            int criticalCount = 0;

            foreach (ActivePinLease lease in _activeLeases.Values.OrderBy(static l => l.LeaseId))
            {
                TimeSpan age = now - lease.AcquiredAtUtc;
                if (age < TimeSpan.Zero)
                {
                    age = TimeSpan.Zero;
                }

                if (age >= criticalThreshold)
                {
                    criticalCount += 1;
                    leaks.Add(new PinLeakItem(lease, age, PinLeakSeverity.Critical));
                }
                else if (age >= suspectThreshold)
                {
                    suspectCount += 1;
                    leaks.Add(new PinLeakItem(lease, age, PinLeakSeverity.Suspect));
                }
            }

            Dictionary<int, int> overPinned = new();
            foreach (KeyValuePair<int, int> kv in _framePinCounts)
            {
                if (kv.Value >= _overPinThreshold)
                {
                    overPinned[kv.Key] = kv.Value;
                }
            }

            List<PinTagStatistics> tags = BuildTagStatisticsList();
            return new PinLeakReport(
                now,
                _activeLeases.Count,
                suspectCount,
                criticalCount,
                leaks,
                overPinned,
                tags);
        }
    }

    public int GetFramePinCount(int frameId)
    {
        if (frameId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(frameId), "Frame id cannot be negative.");
        }
        lock (_sync)
        {
            return _framePinCounts.TryGetValue(frameId, out int count) ? count : 0;
        }
    }

    public IReadOnlyList<ActivePinLease> GetActivePinsForFrame(int frameId)
    {
        if (frameId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(frameId), "Frame id cannot be negative.");
        }
        lock (_sync)
        {
            return _activeLeases.Values
                .Where(l => l.FrameId == frameId)
                .OrderBy(static l => l.LeaseId)
                .ToList();
        }
    }

    public IReadOnlyList<PinTagStatistics> GetTagStatistics()
    {
        lock (_sync)
        {
            return BuildTagStatisticsList();
        }
    }

    public static string FormatReport(PinLeakReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        StringBuilder sb = new();
        sb.AppendLine($"=== Pin Leak Report ({report.EvaluatedAtUtc:O}) ===");
        sb.AppendLine($"Active Pins: {report.TotalActivePins} | Suspect: {report.SuspectCount} | Critical: {report.CriticalCount}");
        foreach (PinLeakItem item in report.LeakedPins)
        {
            sb.AppendLine(
                $"  [{item.Severity}] Lease={item.Lease.LeaseId} Frame={item.Lease.FrameId} Page={item.Lease.PageId} Owner={item.Lease.OwnerId} Tag={item.Lease.OperationTag} AgeMs={item.Age.TotalMilliseconds:F0}");
        }
        return sb.ToString().TrimEnd();
    }

    private TagAccumulator GetOrCreateTagAccumulator(string tag)
    {
        if (!_tagStats.TryGetValue(tag, out TagAccumulator? acc))
        {
            acc = new TagAccumulator(tag);
            _tagStats[tag] = acc;
        }
        return acc;
    }

    private void DecrementFrameCount(int frameId)
    {
        if (_framePinCounts.TryGetValue(frameId, out int current))
        {
            if (current <= 1)
            {
                _framePinCounts.Remove(frameId);
            }
            else
            {
                _framePinCounts[frameId] = current - 1;
            }
        }
    }

    private void RemoveOwnerLease(long ownerId, long leaseId)
    {
        if (_ownerLeases.TryGetValue(ownerId, out HashSet<long>? owned))
        {
            owned.Remove(leaseId);
            if (owned.Count == 0)
            {
                _ownerLeases.Remove(ownerId);
            }
        }
    }

    private void RecordReleasedHistory(long leaseId)
    {
        _releasedSet.Add(leaseId);
        _releasedOrder.Enqueue(leaseId);
        while (_releasedOrder.Count > ReleasedHistoryCapacity)
        {
            long oldest = _releasedOrder.Dequeue();
            _releasedSet.Remove(oldest);
        }
    }

    private List<PinTagStatistics> BuildTagStatisticsList()
    {
        return _tagStats.Values
            .OrderBy(static t => t.Tag, StringComparer.Ordinal)
            .Select(static t => new PinTagStatistics(
                t.Tag,
                t.TotalAcquires,
                t.TotalReleases,
                t.ForcedReclaims,
                t.ActiveCount,
                t.TotalHoldDuration,
                t.MaxHoldDuration))
            .ToList();
    }
}
