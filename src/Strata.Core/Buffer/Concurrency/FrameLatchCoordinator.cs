using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Strata.Core.Storage;

namespace Strata.Core.Buffer.Concurrency;

public enum FrameLatchMode : byte
{
    Shared = 1,
    Update = 2,
    Exclusive = 3
}

public readonly record struct HeldFrameLatch(
    int FrameId,
    FrameLatchMode Mode,
    int Depth,
    long AcquisitionSequence);

public sealed record FrameLatchSnapshot(
    int FrameId,
    FrameLatchMode? DominantMode,
    int SharedHolderCount,
    long? UpdateHolderId,
    long? ExclusiveHolderId,
    int WaitingCount,
    long TotalAcquisitions,
    long TotalConflicts,
    long TotalUpgrades);

public sealed record LatchContentionSummary(
    int FrameCount,
    int ActiveLatchedFrames,
    long TotalAcquisitions,
    long TotalConflicts,
    long TotalUpgrades,
    long FailedUpgrades,
    long Timeouts,
    long DeadlocksDetected,
    int HottestFrameId);

/// <summary>
/// Coordenador de latches S/U/X por frame do Buffer Pool com suporte a upgrade,
/// verificação opcional de ordenação estrita de frames e detecção de deadlock no grafo de espera.
/// </summary>
public sealed class FrameLatchCoordinator
{
    private sealed class FrameSlot
    {
        public FrameSlot(int frameId)
        {
            FrameId = frameId;
        }

        public object Sync { get; } = new();
        public int FrameId { get; }
        public Dictionary<long, int> SharedHolders { get; } = new();
        public long? UpdateHolderId { get; set; }
        public int UpdateDepth { get; set; }
        public long? ExclusiveHolderId { get; set; }
        public int ExclusiveDepth { get; set; }
        public Dictionary<long, List<FrameLatchMode>> HolderStacks { get; } = new();
        public int WaitingCount { get; set; }
        public long TotalAcquisitions { get; set; }
        public long TotalConflicts { get; set; }
        public long TotalUpgrades { get; set; }
    }

    private readonly FrameSlot[] _slots;
    private readonly bool _enforceAscendingFrameOrder;
    private readonly object _graphLock = new();
    private readonly Dictionary<long, HashSet<long>> _waitForGraph = new();
    private readonly Dictionary<long, Dictionary<int, long>> _holderFrames = new();
    private long _sequenceCounter;
    private long _failedUpgrades;
    private long _timeouts;
    private long _deadlocksDetected;

    public FrameLatchCoordinator(int frameCount, bool enforceAscendingFrameOrder = false)
    {
        if (frameCount < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(frameCount), "Frame count must be >= 1.");
        }

        _enforceAscendingFrameOrder = enforceAscendingFrameOrder;
        _slots = new FrameSlot[frameCount];
        for (int i = 0; i < frameCount; i++)
        {
            _slots[i] = new FrameSlot(i);
        }
    }

    public int FrameCount => _slots.Length;

    public bool EnforceAscendingFrameOrder => _enforceAscendingFrameOrder;

    public bool TryAcquire(int frameId, long holderId, FrameLatchMode mode)
    {
        ValidateArgs(frameId, holderId, mode);
        FrameSlot slot = _slots[frameId];

        lock (slot.Sync)
        {
            ValidateFrameOrderingIfEnabled(frameId, holderId, slot);
            if (!CanAcquireNow(slot, holderId, mode))
            {
                slot.TotalConflicts += 1;
                return false;
            }

            ApplyAcquisition(slot, holderId, mode);
            return true;
        }
    }

    public bool Acquire(int frameId, long holderId, FrameLatchMode mode, TimeSpan timeout)
    {
        ValidateArgs(frameId, holderId, mode);
        if (timeout < TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "Timeout cannot be negative.");
        }

        FrameSlot slot = _slots[frameId];
        long startStamp = Stopwatch.GetTimestamp();
        bool infinite = timeout == Timeout.InfiniteTimeSpan;

        lock (slot.Sync)
        {
            ValidateFrameOrderingIfEnabled(frameId, holderId, slot);
            if (CanAcquireNow(slot, holderId, mode))
            {
                ApplyAcquisition(slot, holderId, mode);
                return true;
            }

            slot.TotalConflicts += 1;
            if (timeout == TimeSpan.Zero)
            {
                Interlocked.Increment(ref _timeouts);
                return false;
            }

            RegisterWaitAndCheckDeadlock(frameId, holderId, CollectBlockingHolders(slot, holderId, mode));
            slot.WaitingCount += 1;
            try
            {
                while (!CanAcquireNow(slot, holderId, mode))
                {
                    RegisterWaitAndCheckDeadlock(frameId, holderId, CollectBlockingHolders(slot, holderId, mode));

                    int waitMs;
                    if (infinite)
                    {
                        waitMs = Timeout.Infinite;
                    }
                    else
                    {
                        TimeSpan remaining = timeout - Stopwatch.GetElapsedTime(startStamp);
                        if (remaining <= TimeSpan.Zero)
                        {
                            Interlocked.Increment(ref _timeouts);
                            return false;
                        }
                        double ms = Math.Ceiling(remaining.TotalMilliseconds);
                        waitMs = ms >= int.MaxValue ? int.MaxValue : Math.Max(1, (int)ms);
                    }

                    Monitor.Wait(slot.Sync, waitMs);
                }

                ApplyAcquisition(slot, holderId, mode);
                return true;
            }
            finally
            {
                slot.WaitingCount -= 1;
                ClearWaitEdges(holderId);
            }
        }
    }

    public void AcquireOrThrow(int frameId, long holderId, FrameLatchMode mode, TimeSpan timeout)
    {
        if (!Acquire(frameId, holderId, mode, timeout))
        {
            throw new StrataStorageException(
                "ST3110",
                $"Timed out waiting for {mode} latch on frame {frameId} by holder {holderId}.");
        }
    }

    public bool TryUpgradeToExclusive(int frameId, long holderId)
    {
        ValidateFrameId(frameId);
        ValidateHolderId(holderId);
        FrameSlot slot = _slots[frameId];

        lock (slot.Sync)
        {
            if (slot.ExclusiveHolderId == holderId)
            {
                return true;
            }

            bool holdsUpdate = slot.UpdateHolderId == holderId;
            bool holdsShared = slot.SharedHolders.ContainsKey(holderId);
            if (!holdsUpdate && !holdsShared)
            {
                throw new StrataStorageException(
                    "ST3111",
                    $"Holder {holderId} does not hold a Shared or Update latch on frame {frameId} to upgrade.");
            }

            if (slot.ExclusiveHolderId.HasValue || (slot.UpdateHolderId.HasValue && slot.UpdateHolderId.Value != holderId))
            {
                Interlocked.Increment(ref _failedUpgrades);
                slot.TotalConflicts += 1;
                return false;
            }

            int otherSharedCount = 0;
            foreach (long sHolder in slot.SharedHolders.Keys)
            {
                if (sHolder != holderId)
                {
                    otherSharedCount += 1;
                }
            }
            if (otherSharedCount > 0)
            {
                Interlocked.Increment(ref _failedUpgrades);
                slot.TotalConflicts += 1;
                return false;
            }

            int promotedDepth = 0;
            if (holdsUpdate)
            {
                promotedDepth += slot.UpdateDepth;
                slot.UpdateHolderId = null;
                slot.UpdateDepth = 0;
            }
            if (slot.SharedHolders.Remove(holderId, out int sharedDepth))
            {
                promotedDepth += sharedDepth;
            }

            slot.ExclusiveHolderId = holderId;
            slot.ExclusiveDepth = Math.Max(1, promotedDepth);
            if (slot.HolderStacks.TryGetValue(holderId, out List<FrameLatchMode>? stack))
            {
                for (int i = 0; i < stack.Count; i++)
                {
                    stack[i] = FrameLatchMode.Exclusive;
                }
            }
            slot.TotalUpgrades += 1;
            Monitor.PulseAll(slot.Sync);
            return true;
        }
    }

    public void Release(int frameId, long holderId)
    {
        ValidateFrameId(frameId);
        ValidateHolderId(holderId);
        FrameSlot slot = _slots[frameId];

        lock (slot.Sync)
        {
            bool released = ReleaseOneLevelOnSlot(slot, holderId);
            if (!released)
            {
                throw new StrataStorageException(
                    "ST3111",
                    $"Holder {holderId} does not hold any active latch on frame {frameId}.");
            }

            if (!HolderHasAnyLatchOnSlot(slot, holderId))
            {
                RemoveHolderFrameRecord(holderId, frameId);
            }
            Monitor.PulseAll(slot.Sync);
        }
    }

    public int ReleaseAllForHolder(long holderId)
    {
        ValidateHolderId(holderId);
        int[] frameIds;
        lock (_graphLock)
        {
            if (!_holderFrames.TryGetValue(holderId, out Dictionary<int, long>? map) || map.Count == 0)
            {
                _waitForGraph.Remove(holderId);
                return 0;
            }
            frameIds = map.OrderByDescending(static kv => kv.Value).Select(static kv => kv.Key).ToArray();
        }

        int releasedCount = 0;
        foreach (int frameId in frameIds)
        {
            FrameSlot slot = _slots[frameId];
            lock (slot.Sync)
            {
                while (ReleaseOneLevelOnSlot(slot, holderId))
                {
                    releasedCount += 1;
                }
                RemoveHolderFrameRecord(holderId, frameId);
                Monitor.PulseAll(slot.Sync);
            }
        }

        ClearWaitEdges(holderId);
        return releasedCount;
    }

    public FrameLatchSnapshot GetFrameSnapshot(int frameId)
    {
        ValidateFrameId(frameId);
        FrameSlot slot = _slots[frameId];
        lock (slot.Sync)
        {
            FrameLatchMode? dominant = null;
            if (slot.ExclusiveHolderId.HasValue)
            {
                dominant = FrameLatchMode.Exclusive;
            }
            else if (slot.UpdateHolderId.HasValue)
            {
                dominant = FrameLatchMode.Update;
            }
            else if (slot.SharedHolders.Count > 0)
            {
                dominant = FrameLatchMode.Shared;
            }

            return new FrameLatchSnapshot(
                slot.FrameId,
                dominant,
                slot.SharedHolders.Count,
                slot.UpdateHolderId,
                slot.ExclusiveHolderId,
                slot.WaitingCount,
                slot.TotalAcquisitions,
                slot.TotalConflicts,
                slot.TotalUpgrades);
        }
    }

    public IReadOnlyList<HeldFrameLatch> GetHeldFrames(long holderId)
    {
        ValidateHolderId(holderId);
        KeyValuePair<int, long>[] tracked;
        lock (_graphLock)
        {
            if (!_holderFrames.TryGetValue(holderId, out Dictionary<int, long>? frames) || frames.Count == 0)
            {
                return Array.Empty<HeldFrameLatch>();
            }
            tracked = frames.OrderBy(static kv => kv.Value).ToArray();
        }

        List<HeldFrameLatch> result = new(tracked.Length);
        foreach (KeyValuePair<int, long> entry in tracked)
        {
            FrameSlot slot = _slots[entry.Key];
            lock (slot.Sync)
            {
                if (!HolderHasAnyLatchOnSlot(slot, holderId))
                {
                    continue;
                }
                FrameLatchMode mode = slot.ExclusiveHolderId == holderId
                    ? FrameLatchMode.Exclusive
                    : slot.UpdateHolderId == holderId
                        ? FrameLatchMode.Update
                        : FrameLatchMode.Shared;
                int depth = (slot.ExclusiveHolderId == holderId ? slot.ExclusiveDepth : 0)
                    + (slot.UpdateHolderId == holderId ? slot.UpdateDepth : 0)
                    + (slot.SharedHolders.TryGetValue(holderId, out int sDepth) ? sDepth : 0);
                result.Add(new HeldFrameLatch(entry.Key, mode, depth, entry.Value));
            }
        }
        return result;
    }

    public LatchContentionSummary GetContentionSummary()
    {
        int activeFrames = 0;
        long totalAcq = 0;
        long totalConflicts = 0;
        long totalUpgrades = 0;
        long hottestAcq = -1;
        int hottestFrame = 0;

        for (int i = 0; i < _slots.Length; i++)
        {
            FrameSlot slot = _slots[i];
            lock (slot.Sync)
            {
                if (slot.ExclusiveHolderId.HasValue || slot.UpdateHolderId.HasValue || slot.SharedHolders.Count > 0)
                {
                    activeFrames += 1;
                }
                totalAcq += slot.TotalAcquisitions;
                totalConflicts += slot.TotalConflicts;
                totalUpgrades += slot.TotalUpgrades;
                if (slot.TotalAcquisitions > hottestAcq)
                {
                    hottestAcq = slot.TotalAcquisitions;
                    hottestFrame = i;
                }
            }
        }

        return new LatchContentionSummary(
            _slots.Length,
            activeFrames,
            totalAcq,
            totalConflicts,
            totalUpgrades,
            Interlocked.Read(ref _failedUpgrades),
            Interlocked.Read(ref _timeouts),
            Interlocked.Read(ref _deadlocksDetected),
            hottestFrame);
    }

    private static bool CanAcquireNow(FrameSlot slot, long holderId, FrameLatchMode mode)
    {
        if (slot.ExclusiveHolderId.HasValue)
        {
            return slot.ExclusiveHolderId.Value == holderId;
        }
        if (mode == FrameLatchMode.Shared)
        {
            return true;
        }
        if (mode == FrameLatchMode.Update)
        {
            return !slot.UpdateHolderId.HasValue || slot.UpdateHolderId.Value == holderId;
        }

        if (slot.UpdateHolderId.HasValue && slot.UpdateHolderId.Value != holderId)
        {
            return false;
        }
        foreach (long sHolder in slot.SharedHolders.Keys)
        {
            if (sHolder != holderId)
            {
                return false;
            }
        }
        return true;
    }

    private void ApplyAcquisition(FrameSlot slot, long holderId, FrameLatchMode mode)
    {
        if (mode == FrameLatchMode.Shared)
        {
            slot.SharedHolders.TryGetValue(holderId, out int cur);
            slot.SharedHolders[holderId] = cur + 1;
        }
        else if (mode == FrameLatchMode.Update)
        {
            slot.UpdateHolderId = holderId;
            slot.UpdateDepth += 1;
        }
        else
        {
            slot.ExclusiveHolderId = holderId;
            slot.ExclusiveDepth += 1;
        }

        if (!slot.HolderStacks.TryGetValue(holderId, out List<FrameLatchMode>? stack))
        {
            stack = new List<FrameLatchMode>();
            slot.HolderStacks[holderId] = stack;
        }
        stack.Add(mode);

        slot.TotalAcquisitions += 1;
        long seq = Interlocked.Increment(ref _sequenceCounter);
        RecordHolderFrameAcquisition(holderId, slot.FrameId, seq);
    }

    private static bool ReleaseOneLevelOnSlot(FrameSlot slot, long holderId)
    {
        if (!slot.HolderStacks.TryGetValue(holderId, out List<FrameLatchMode>? stack) || stack.Count == 0)
        {
            return false;
        }

        int lastIdx = stack.Count - 1;
        FrameLatchMode mode = stack[lastIdx];
        stack.RemoveAt(lastIdx);
        if (stack.Count == 0)
        {
            slot.HolderStacks.Remove(holderId);
        }

        if (mode == FrameLatchMode.Shared)
        {
            if (slot.SharedHolders.TryGetValue(holderId, out int sharedDepth))
            {
                if (sharedDepth > 1)
                {
                    slot.SharedHolders[holderId] = sharedDepth - 1;
                }
                else
                {
                    slot.SharedHolders.Remove(holderId);
                }
            }
            return true;
        }

        if (mode == FrameLatchMode.Update)
        {
            if (slot.UpdateDepth > 1)
            {
                slot.UpdateDepth -= 1;
            }
            else
            {
                slot.UpdateHolderId = null;
                slot.UpdateDepth = 0;
            }
            return true;
        }

        if (slot.ExclusiveDepth > 1)
        {
            slot.ExclusiveDepth -= 1;
        }
        else
        {
            slot.ExclusiveHolderId = null;
            slot.ExclusiveDepth = 0;
        }
        return true;
    }

    private static bool HolderHasAnyLatchOnSlot(FrameSlot slot, long holderId)
    {
        return slot.ExclusiveHolderId == holderId
            || slot.UpdateHolderId == holderId
            || slot.SharedHolders.ContainsKey(holderId);
    }

    private static List<long> CollectBlockingHolders(FrameSlot slot, long holderId, FrameLatchMode mode)
    {
        List<long> blockers = new();
        if (slot.ExclusiveHolderId.HasValue && slot.ExclusiveHolderId.Value != holderId)
        {
            blockers.Add(slot.ExclusiveHolderId.Value);
        }
        if (mode != FrameLatchMode.Shared && slot.UpdateHolderId.HasValue && slot.UpdateHolderId.Value != holderId)
        {
            blockers.Add(slot.UpdateHolderId.Value);
        }
        if (mode == FrameLatchMode.Exclusive)
        {
            foreach (long sHolder in slot.SharedHolders.Keys)
            {
                if (sHolder != holderId)
                {
                    blockers.Add(sHolder);
                }
            }
        }
        return blockers;
    }

    private void ValidateFrameOrderingIfEnabled(int frameId, long holderId, FrameSlot slot)
    {
        if (!_enforceAscendingFrameOrder || HolderHasAnyLatchOnSlot(slot, holderId))
        {
            return;
        }

        lock (_graphLock)
        {
            if (_holderFrames.TryGetValue(holderId, out Dictionary<int, long>? held))
            {
                foreach (int existingFrame in held.Keys)
                {
                    if (existingFrame > frameId)
                    {
                        throw new StrataStorageException(
                            "ST3114",
                            $"Latch order violation by holder {holderId}: attempted frame {frameId} while holding frame {existingFrame}.");
                    }
                }
            }
        }
    }

    private void RegisterWaitAndCheckDeadlock(int frameId, long waitingHolder, List<long> blockers)
    {
        if (blockers.Count == 0)
        {
            return;
        }

        lock (_graphLock)
        {
            if (!_waitForGraph.TryGetValue(waitingHolder, out HashSet<long>? edges))
            {
                edges = new HashSet<long>();
                _waitForGraph[waitingHolder] = edges;
            }
            edges.Clear();
            foreach (long blocker in blockers)
            {
                if (blocker != waitingHolder)
                {
                    edges.Add(blocker);
                }
            }

            if (HasCycleFrom(waitingHolder))
            {
                _waitForGraph.Remove(waitingHolder);
                Interlocked.Increment(ref _deadlocksDetected);
                throw new StrataStorageException(
                    "ST3113",
                    $"Latch deadlock detected involving holder {waitingHolder} waiting on frame {frameId}.");
            }
        }
    }

    private bool HasCycleFrom(long startHolder)
    {
        HashSet<long> visited = new();
        HashSet<long> activeStack = new();
        return DfsCycle(startHolder, visited, activeStack);
    }

    private bool DfsCycle(long node, HashSet<long> visited, HashSet<long> activeStack)
    {
        if (!activeStack.Add(node))
        {
            return true;
        }
        if (!visited.Add(node))
        {
            activeStack.Remove(node);
            return false;
        }
        if (_waitForGraph.TryGetValue(node, out HashSet<long>? neighbors))
        {
            foreach (long next in neighbors)
            {
                if (DfsCycle(next, visited, activeStack))
                {
                    return true;
                }
            }
        }
        activeStack.Remove(node);
        return false;
    }

    private void ClearWaitEdges(long holderId)
    {
        lock (_graphLock)
        {
            _waitForGraph.Remove(holderId);
        }
    }

    private void RecordHolderFrameAcquisition(long holderId, int frameId, long sequence)
    {
        lock (_graphLock)
        {
            if (!_holderFrames.TryGetValue(holderId, out Dictionary<int, long>? map))
            {
                map = new Dictionary<int, long>();
                _holderFrames[holderId] = map;
            }
            if (!map.ContainsKey(frameId))
            {
                map[frameId] = sequence;
            }
        }
    }

    private void RemoveHolderFrameRecord(long holderId, int frameId)
    {
        lock (_graphLock)
        {
            if (_holderFrames.TryGetValue(holderId, out Dictionary<int, long>? map))
            {
                map.Remove(frameId);
                if (map.Count == 0)
                {
                    _holderFrames.Remove(holderId);
                }
            }
        }
    }

    private void ValidateArgs(int frameId, long holderId, FrameLatchMode mode)
    {
        ValidateFrameId(frameId);
        ValidateHolderId(holderId);
        if (!Enum.IsDefined(mode))
        {
            throw new ArgumentOutOfRangeException(nameof(mode), $"Unknown latch mode: {mode}.");
        }
    }

    private void ValidateFrameId(int frameId)
    {
        if (frameId < 0 || frameId >= _slots.Length)
        {
            throw new ArgumentOutOfRangeException(
                nameof(frameId),
                $"Frame id {frameId} out of bounds [0..{_slots.Length - 1}].");
        }
    }

    private static void ValidateHolderId(long holderId)
    {
        if (holderId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(holderId), $"Holder id cannot be negative (received {holderId}).");
        }
    }
}
