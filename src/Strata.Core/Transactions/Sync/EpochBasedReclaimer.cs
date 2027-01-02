using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;

namespace Strata.Core.Transactions.Sync;

public readonly record struct EpochReclaimerStats(
    long GlobalEpoch,
    int ActiveParticipants,
    int PinnedParticipants,
    int PendingReclamations,
    long TotalRetired,
    long TotalReclaimed);

public sealed class EpochBasedReclaimer
{
    private const int EpochBucketCount = 3;

    private readonly ConcurrentDictionary<long, ParticipantState> _participants = new();
    private readonly ConcurrentQueue<RetiredEntry>[] _retiredBuckets;
    private readonly Lock _advanceLock = new();

    private long _globalEpoch;
    private long _nextParticipantId;
    private long _totalRetired;
    private long _totalReclaimed;
    private int _pendingCount;

    public EpochBasedReclaimer()
    {
        _retiredBuckets = new ConcurrentQueue<RetiredEntry>[EpochBucketCount];
        for (int i = 0; i < EpochBucketCount; i++)
        {
            _retiredBuckets[i] = new ConcurrentQueue<RetiredEntry>();
        }
    }

    public long GlobalEpoch => Volatile.Read(ref _globalEpoch);

    public long TotalRetired => Interlocked.Read(ref _totalRetired);

    public long TotalReclaimed => Interlocked.Read(ref _totalReclaimed);

    public int PendingReclamations => Volatile.Read(ref _pendingCount);

    public long RegisterParticipant()
    {
        long id = Interlocked.Increment(ref _nextParticipantId);
        var state = new ParticipantState(id, GlobalEpoch);
        _participants[id] = state;
        return id;
    }

    public void UnregisterParticipant(long participantId)
    {
        if (!_participants.TryGetValue(participantId, out ParticipantState? state))
        {
            throw new KeyNotFoundException($"Participant {participantId} is not registered.");
        }

        if (Volatile.Read(ref state.PinDepth) > 0)
        {
            throw new InvalidOperationException(
                $"Participant {participantId} cannot unregister while pinned in a critical section.");
        }

        if (!_participants.TryRemove(participantId, out _))
        {
            throw new KeyNotFoundException($"Participant {participantId} was already unregistered.");
        }
    }

    public IDisposable Pin(long participantId)
    {
        EnterCriticalSection(participantId);
        return new EpochGuard(this, participantId);
    }

    public void EnterCriticalSection(long participantId)
    {
        ParticipantState state = GetParticipant(participantId);
        int depth = Interlocked.Increment(ref state.PinDepth);
        if (depth == 1)
        {
            Volatile.Write(ref state.LocalEpoch, Volatile.Read(ref _globalEpoch));
            Volatile.Write(ref state.IsPinned, 1);
            // Re-read global epoch after publishing pin to observe any concurrent advance.
            long confirmedEpoch = Volatile.Read(ref _globalEpoch);
            if (confirmedEpoch != state.LocalEpoch)
            {
                Volatile.Write(ref state.LocalEpoch, confirmedEpoch);
            }
        }
    }

    public void ExitCriticalSection(long participantId)
    {
        ParticipantState state = GetParticipant(participantId);
        int currentDepth = Volatile.Read(ref state.PinDepth);
        if (currentDepth <= 0)
        {
            throw new InvalidOperationException($"Participant {participantId} is not currently pinned.");
        }

        int newDepth = Interlocked.Decrement(ref state.PinDepth);
        if (newDepth < 0)
        {
            Interlocked.Increment(ref state.PinDepth);
            throw new InvalidOperationException($"Participant {participantId} pin depth underflow.");
        }

        if (newDepth == 0)
        {
            Volatile.Write(ref state.IsPinned, 0);
        }
    }

    public void Retire(Action reclaimAction)
    {
        ArgumentNullException.ThrowIfNull(reclaimAction);
        long epoch = Volatile.Read(ref _globalEpoch);
        int bucket = GetBucketIndex(epoch);
        _retiredBuckets[bucket].Enqueue(new RetiredEntry(epoch, reclaimAction));
        Interlocked.Increment(ref _totalRetired);
        Interlocked.Increment(ref _pendingCount);
    }

    public void Retire<T>(T target, Action<T> reclaimAction)
    {
        ArgumentNullException.ThrowIfNull(reclaimAction);
        Retire(() => reclaimAction(target));
    }

    public bool TryAdvanceEpoch()
    {
        lock (_advanceLock)
        {
            long currentEpoch = Volatile.Read(ref _globalEpoch);
            if (!CanAdvanceEpoch(currentEpoch))
            {
                return false;
            }

            long nextEpoch = currentEpoch + 1;
            Volatile.Write(ref _globalEpoch, nextEpoch);
            long safeThreshold = nextEpoch - 2;
            if (safeThreshold >= 0)
            {
                ReclaimUpTo(safeThreshold);
            }

            return true;
        }
    }

    public int ForceReclaimAll()
    {
        lock (_advanceLock)
        {
            foreach (KeyValuePair<long, ParticipantState> kvp in _participants)
            {
                if (Volatile.Read(ref kvp.Value.IsPinned) != 0)
                {
                    throw new InvalidOperationException(
                        $"Cannot force reclaim while participant {kvp.Key} is pinned.");
                }
            }

            int reclaimed = 0;
            List<Exception>? errors = null;
            for (int i = 0; i < EpochBucketCount; i++)
            {
                ConcurrentQueue<RetiredEntry> queue = _retiredBuckets[i];
                while (queue.TryDequeue(out RetiredEntry entry))
                {
                    Interlocked.Decrement(ref _pendingCount);
                    reclaimed += InvokeEntry(entry, ref errors);
                }
            }

            if (errors is not null)
            {
                throw new AggregateException("One or more epoch reclamation callbacks failed.", errors);
            }

            return reclaimed;
        }
    }

    public EpochReclaimerStats GetStatistics()
    {
        int active = 0;
        int pinned = 0;
        foreach (KeyValuePair<long, ParticipantState> kvp in _participants)
        {
            active++;
            if (Volatile.Read(ref kvp.Value.IsPinned) != 0)
            {
                pinned++;
            }
        }

        return new EpochReclaimerStats(
            GlobalEpoch: GlobalEpoch,
            ActiveParticipants: active,
            PinnedParticipants: pinned,
            PendingReclamations: PendingReclamations,
            TotalRetired: TotalRetired,
            TotalReclaimed: TotalReclaimed);
    }

    private bool CanAdvanceEpoch(long currentEpoch)
    {
        foreach (KeyValuePair<long, ParticipantState> kvp in _participants)
        {
            ParticipantState state = kvp.Value;
            if (Volatile.Read(ref state.IsPinned) != 0 &&
                Volatile.Read(ref state.LocalEpoch) < currentEpoch)
            {
                return false;
            }
        }

        return true;
    }

    private void ReclaimUpTo(long maxSafeEpoch)
    {
        List<Exception>? errors = null;
        for (int i = 0; i < EpochBucketCount; i++)
        {
            ConcurrentQueue<RetiredEntry> queue = _retiredBuckets[i];
            var deferred = new List<RetiredEntry>();
            while (queue.TryDequeue(out RetiredEntry entry))
            {
                if (entry.Epoch <= maxSafeEpoch)
                {
                    Interlocked.Decrement(ref _pendingCount);
                    InvokeEntry(entry, ref errors);
                }
                else
                {
                    deferred.Add(entry);
                }
            }

            for (int d = 0; d < deferred.Count; d++)
            {
                queue.Enqueue(deferred[d]);
            }
        }

        if (errors is not null)
        {
            throw new AggregateException("One or more epoch reclamation callbacks failed.", errors);
        }
    }

    private int InvokeEntry(RetiredEntry entry, ref List<Exception>? errors)
    {
        try
        {
            entry.Callback();
            Interlocked.Increment(ref _totalReclaimed);
            return 1;
        }
        catch (Exception ex)
        {
            errors ??= new List<Exception>();
            errors.Add(ex);
            return 0;
        }
    }

    private ParticipantState GetParticipant(long participantId)
    {
        if (!_participants.TryGetValue(participantId, out ParticipantState? state))
        {
            throw new KeyNotFoundException($"Participant {participantId} is not registered.");
        }

        return state;
    }

    private static int GetBucketIndex(long epoch)
    {
        int mod = (int)(epoch % EpochBucketCount);
        return mod < 0 ? mod + EpochBucketCount : mod;
    }

    private sealed class ParticipantState
    {
        public readonly long Id;
        public long LocalEpoch;
        public int PinDepth;
        public int IsPinned;

        public ParticipantState(long id, long initialEpoch)
        {
            Id = id;
            LocalEpoch = initialEpoch;
        }
    }

    private readonly record struct RetiredEntry(long Epoch, Action Callback);

    private sealed class EpochGuard : IDisposable
    {
        private EpochBasedReclaimer? _reclaimer;
        private readonly long _participantId;

        public EpochGuard(EpochBasedReclaimer reclaimer, long participantId)
        {
            _reclaimer = reclaimer;
            _participantId = participantId;
        }

        public void Dispose()
        {
            EpochBasedReclaimer? owner = Interlocked.Exchange(ref _reclaimer, null);
            owner?.ExitCriticalSection(_participantId);
        }
    }
}
