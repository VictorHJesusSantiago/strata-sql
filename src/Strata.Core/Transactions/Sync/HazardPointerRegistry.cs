using System;
using System.Collections.Generic;
using System.Threading;

namespace Strata.Core.Transactions.Sync;

public readonly record struct HazardSlotSnapshot(int SlotId, bool IsAllocated, object? ProtectedReference);

public sealed class HazardPointerRegistry
{
    private readonly int[] _slotStates;
    private readonly object?[] _hazardPointers;
    private readonly List<RetiredNode> _retiredNodes = new();
    private readonly Lock _reclaimLock = new();
    private readonly int _reclaimThreshold;

    private long _totalProtections;
    private long _totalRetired;
    private long _totalReclaimed;
    private long _totalScans;

    public HazardPointerRegistry(int maxSlots = 64, int reclaimThreshold = 16)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxSlots, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(reclaimThreshold, 1);

        _slotStates = new int[maxSlots];
        _hazardPointers = new object?[maxSlots];
        _reclaimThreshold = reclaimThreshold;
    }

    public int MaxSlots => _slotStates.Length;

    public int ReclaimThreshold => _reclaimThreshold;

    public long TotalProtections => Interlocked.Read(ref _totalProtections);

    public long TotalRetired => Interlocked.Read(ref _totalRetired);

    public long TotalReclaimed => Interlocked.Read(ref _totalReclaimed);

    public long TotalScans => Interlocked.Read(ref _totalScans);

    public int AcquireSlot()
    {
        for (int i = 0; i < _slotStates.Length; i++)
        {
            if (Interlocked.CompareExchange(ref _slotStates[i], 1, 0) == 0)
            {
                Volatile.Write(ref _hazardPointers[i], null);
                return i;
            }
        }

        throw new InvalidOperationException($"All {MaxSlots} hazard pointer slots are currently in use.");
    }

    public IDisposable AcquireSlotGuard(out int slotId)
    {
        slotId = AcquireSlot();
        return new HazardSlotGuard(this, slotId);
    }

    public void ReleaseSlot(int slotId)
    {
        ValidateSlotId(slotId);
        if (Volatile.Read(ref _slotStates[slotId]) == 0)
        {
            throw new InvalidOperationException($"Hazard pointer slot {slotId} is not currently allocated.");
        }

        Volatile.Write(ref _hazardPointers[slotId], null);
        Volatile.Write(ref _slotStates[slotId], 0);
    }

    public void ProtectReference(int slotId, object target)
    {
        ArgumentNullException.ThrowIfNull(target);
        EnsureSlotAllocated(slotId);
        Volatile.Write(ref _hazardPointers[slotId], target);
        Interlocked.Increment(ref _totalProtections);
    }

    public T? Protect<T>(int slotId, Func<T?> readSource) where T : class
    {
        ArgumentNullException.ThrowIfNull(readSource);
        EnsureSlotAllocated(slotId);

        T? candidate = readSource();
        while (candidate is not null)
        {
            Volatile.Write(ref _hazardPointers[slotId], candidate);
            T? verified = readSource();
            if (ReferenceEquals(candidate, verified))
            {
                Interlocked.Increment(ref _totalProtections);
                return candidate;
            }

            candidate = verified;
        }

        Volatile.Write(ref _hazardPointers[slotId], null);
        return null;
    }

    public void Clear(int slotId)
    {
        EnsureSlotAllocated(slotId);
        Volatile.Write(ref _hazardPointers[slotId], null);
    }

    public bool IsProtected(object target)
    {
        ArgumentNullException.ThrowIfNull(target);
        for (int i = 0; i < _hazardPointers.Length; i++)
        {
            if (Volatile.Read(ref _slotStates[i]) != 0 &&
                ReferenceEquals(Volatile.Read(ref _hazardPointers[i]), target))
            {
                return true;
            }
        }

        return false;
    }

    public void Retire(object target, Action<object> reclaimAction)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(reclaimAction);

        bool shouldScan;
        lock (_reclaimLock)
        {
            _retiredNodes.Add(new RetiredNode(target, reclaimAction));
            Interlocked.Increment(ref _totalRetired);
            shouldScan = _retiredNodes.Count >= _reclaimThreshold;
        }

        if (shouldScan)
        {
            ScanAndReclaim();
        }
    }

    public int ScanAndReclaim()
    {
        List<RetiredNode> readyToReclaim;
        lock (_reclaimLock)
        {
            Interlocked.Increment(ref _totalScans);
            if (_retiredNodes.Count == 0)
            {
                return 0;
            }

            var protectedSet = new HashSet<object>(ReferenceEqualityComparer.Instance);
            for (int i = 0; i < _hazardPointers.Length; i++)
            {
                if (Volatile.Read(ref _slotStates[i]) == 0)
                {
                    continue;
                }

                object? ptr = Volatile.Read(ref _hazardPointers[i]);
                if (ptr is not null)
                {
                    protectedSet.Add(ptr);
                }
            }

            readyToReclaim = new List<RetiredNode>();
            int writeIndex = 0;
            for (int readIndex = 0; readIndex < _retiredNodes.Count; readIndex++)
            {
                RetiredNode node = _retiredNodes[readIndex];
                if (protectedSet.Contains(node.Target))
                {
                    _retiredNodes[writeIndex++] = node;
                }
                else
                {
                    readyToReclaim.Add(node);
                }
            }

            if (writeIndex < _retiredNodes.Count)
            {
                _retiredNodes.RemoveRange(writeIndex, _retiredNodes.Count - writeIndex);
            }
        }

        int reclaimed = 0;
        List<Exception>? errors = null;
        for (int i = 0; i < readyToReclaim.Count; i++)
        {
            RetiredNode node = readyToReclaim[i];
            try
            {
                node.ReclaimAction(node.Target);
                Interlocked.Increment(ref _totalReclaimed);
                reclaimed++;
            }
            catch (Exception ex)
            {
                errors ??= new List<Exception>();
                errors.Add(ex);
            }
        }

        if (errors is not null)
        {
            throw new AggregateException("One or more hazard pointer reclamation callbacks failed.", errors);
        }

        return reclaimed;
    }

    public int GetActiveProtectionCount()
    {
        int count = 0;
        for (int i = 0; i < _hazardPointers.Length; i++)
        {
            if (Volatile.Read(ref _slotStates[i]) != 0 &&
                Volatile.Read(ref _hazardPointers[i]) is not null)
            {
                count++;
            }
        }

        return count;
    }

    public int GetRetiredCount()
    {
        lock (_reclaimLock)
        {
            return _retiredNodes.Count;
        }
    }

    public IReadOnlyList<HazardSlotSnapshot> GetSlotSnapshot()
    {
        var snapshot = new HazardSlotSnapshot[_slotStates.Length];
        for (int i = 0; i < _slotStates.Length; i++)
        {
            bool allocated = Volatile.Read(ref _slotStates[i]) != 0;
            object? reference = allocated ? Volatile.Read(ref _hazardPointers[i]) : null;
            snapshot[i] = new HazardSlotSnapshot(i, allocated, reference);
        }

        return snapshot;
    }

    private void EnsureSlotAllocated(int slotId)
    {
        ValidateSlotId(slotId);
        if (Volatile.Read(ref _slotStates[slotId]) == 0)
        {
            throw new InvalidOperationException($"Hazard pointer slot {slotId} is not allocated.");
        }
    }

    private void ValidateSlotId(int slotId)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(slotId);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(slotId, _slotStates.Length);
    }

    private readonly record struct RetiredNode(object Target, Action<object> ReclaimAction);

    private sealed class HazardSlotGuard : IDisposable
    {
        private HazardPointerRegistry? _registry;
        private readonly int _slotId;

        public HazardSlotGuard(HazardPointerRegistry registry, int slotId)
        {
            _registry = registry;
            _slotId = slotId;
        }

        public void Dispose()
        {
            HazardPointerRegistry? owner = Interlocked.Exchange(ref _registry, null);
            owner?.ReleaseSlot(_slotId);
        }
    }
}
