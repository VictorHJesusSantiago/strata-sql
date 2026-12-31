using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Maintenance.Vacuum;

public enum VacuumPhase
{
    Initializing = 0,
    ScanningHeap = 1,
    VacuumingIndexes = 2,
    VacuumingHeap = 3,
    ClearingIndexes = 4,
    TruncatingHeap = 5,
    PerformingFinalCleanup = 6,
    Completed = 7,
    Aborted = 8
}

public sealed record VacuumProgressSnapshot(
    string SessionId,
    string Relation,
    VacuumPhase Phase,
    DateTimeOffset StartedUtc,
    DateTimeOffset LastUpdatedUtc,
    DateTimeOffset? CompletedUtc,
    long HeapBlksTotal,
    long HeapBlksScanned,
    long HeapBlksVacuumed,
    int IndexVacuumCount,
    long NumDeadTuples,
    long MaxDeadTuples,
    double ProgressPercent,
    double? EstimatedSecondsRemaining,
    string? ErrorMessage);

public sealed class VacuumProgressReporter
{
    private readonly object _sync = new();
    private readonly Dictionary<string, VacuumProgressSnapshot> _active = new(StringComparer.Ordinal);
    private readonly List<VacuumProgressSnapshot> _history = new();
    private readonly List<Action<VacuumProgressSnapshot>> _subscribers = new();
    private long _nextSessionSeq;

    public string StartSession(
        string relation,
        long heapBlksTotal,
        long maxDeadTuples,
        DateTimeOffset startedUtc)
    {
        if (string.IsNullOrWhiteSpace(relation))
        {
            throw new ArgumentException("Relation name cannot be null or whitespace.", nameof(relation));
        }

        ArgumentOutOfRangeException.ThrowIfNegative(heapBlksTotal);
        ArgumentOutOfRangeException.ThrowIfNegative(maxDeadTuples);

        VacuumProgressSnapshot snapshot;
        lock (_sync)
        {
            _nextSessionSeq++;
            string sessionId = $"vac-{_nextSessionSeq:D6}";
            snapshot = new VacuumProgressSnapshot(
                sessionId,
                relation,
                VacuumPhase.Initializing,
                startedUtc,
                startedUtc,
                null,
                heapBlksTotal,
                0,
                0,
                0,
                0,
                maxDeadTuples,
                0.0,
                null,
                null);
            _active[sessionId] = snapshot;
        }

        NotifySubscribers(snapshot);
        return snapshot.SessionId;
    }

    public VacuumProgressSnapshot TransitionPhase(string sessionId, VacuumPhase phase, DateTimeOffset updatedUtc)
    {
        if (phase is VacuumPhase.Completed or VacuumPhase.Aborted)
        {
            throw new ArgumentException("Use CompleteSession or AbortSession for terminal phases.", nameof(phase));
        }

        VacuumProgressSnapshot updated;
        lock (_sync)
        {
            var current = GetActiveOrThrow(sessionId);
            if (phase < current.Phase)
            {
                throw new InvalidOperationException(
                    $"Cannot transition session '{sessionId}' backwards from {current.Phase} to {phase}.");
            }

            updated = current with
            {
                Phase = phase,
                LastUpdatedUtc = updatedUtc,
                ProgressPercent = ComputePercent(current.HeapBlksTotal, current.HeapBlksScanned, current.HeapBlksVacuumed, phase),
                EstimatedSecondsRemaining = EstimateRemainingSeconds(current, updatedUtc, phase)
            };
            _active[sessionId] = updated;
        }

        NotifySubscribers(updated);
        return updated;
    }

    public VacuumProgressSnapshot ReportHeapScan(
        string sessionId,
        long blksScanned,
        long deadTuplesFound,
        DateTimeOffset updatedUtc)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(blksScanned);
        ArgumentOutOfRangeException.ThrowIfNegative(deadTuplesFound);

        VacuumProgressSnapshot updated;
        lock (_sync)
        {
            var current = GetActiveOrThrow(sessionId);
            long clampedScanned = Math.Min(blksScanned, current.HeapBlksTotal);
            VacuumPhase phase = current.Phase < VacuumPhase.ScanningHeap ? VacuumPhase.ScanningHeap : current.Phase;

            var candidate = current with
            {
                Phase = phase,
                HeapBlksScanned = Math.Max(current.HeapBlksScanned, clampedScanned),
                NumDeadTuples = Math.Max(current.NumDeadTuples, deadTuplesFound),
                LastUpdatedUtc = updatedUtc
            };

            updated = candidate with
            {
                ProgressPercent = ComputePercent(candidate.HeapBlksTotal, candidate.HeapBlksScanned, candidate.HeapBlksVacuumed, phase),
                EstimatedSecondsRemaining = EstimateRemainingSeconds(candidate, updatedUtc, phase)
            };
            _active[sessionId] = updated;
        }

        NotifySubscribers(updated);
        return updated;
    }

    public VacuumProgressSnapshot ReportHeapVacuum(string sessionId, long blksVacuumed, DateTimeOffset updatedUtc)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(blksVacuumed);

        VacuumProgressSnapshot updated;
        lock (_sync)
        {
            var current = GetActiveOrThrow(sessionId);
            long clampedVacuumed = Math.Min(blksVacuumed, current.HeapBlksTotal);
            VacuumPhase phase = current.Phase < VacuumPhase.VacuumingHeap ? VacuumPhase.VacuumingHeap : current.Phase;

            var candidate = current with
            {
                Phase = phase,
                HeapBlksVacuumed = Math.Max(current.HeapBlksVacuumed, clampedVacuumed),
                LastUpdatedUtc = updatedUtc
            };

            updated = candidate with
            {
                ProgressPercent = ComputePercent(candidate.HeapBlksTotal, candidate.HeapBlksScanned, candidate.HeapBlksVacuumed, phase),
                EstimatedSecondsRemaining = EstimateRemainingSeconds(candidate, updatedUtc, phase)
            };
            _active[sessionId] = updated;
        }

        NotifySubscribers(updated);
        return updated;
    }

    public VacuumProgressSnapshot IncrementIndexVacuum(string sessionId, DateTimeOffset updatedUtc)
    {
        VacuumProgressSnapshot updated;
        lock (_sync)
        {
            var current = GetActiveOrThrow(sessionId);
            updated = current with
            {
                IndexVacuumCount = current.IndexVacuumCount + 1,
                LastUpdatedUtc = updatedUtc
            };
            _active[sessionId] = updated;
        }

        NotifySubscribers(updated);
        return updated;
    }

    public VacuumProgressSnapshot CompleteSession(string sessionId, DateTimeOffset completedUtc)
    {
        VacuumProgressSnapshot finished;
        lock (_sync)
        {
            var current = GetActiveOrThrow(sessionId);
            finished = current with
            {
                Phase = VacuumPhase.Completed,
                LastUpdatedUtc = completedUtc,
                CompletedUtc = completedUtc,
                HeapBlksScanned = current.HeapBlksTotal,
                HeapBlksVacuumed = current.HeapBlksTotal,
                ProgressPercent = 100.0,
                EstimatedSecondsRemaining = 0.0
            };
            _active.Remove(sessionId);
            _history.Add(finished);
        }

        NotifySubscribers(finished);
        return finished;
    }

    public VacuumProgressSnapshot AbortSession(string sessionId, string reason, DateTimeOffset abortedUtc)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new ArgumentException("Abort reason cannot be null or whitespace.", nameof(reason));
        }

        VacuumProgressSnapshot aborted;
        lock (_sync)
        {
            var current = GetActiveOrThrow(sessionId);
            aborted = current with
            {
                Phase = VacuumPhase.Aborted,
                LastUpdatedUtc = abortedUtc,
                CompletedUtc = abortedUtc,
                EstimatedSecondsRemaining = null,
                ErrorMessage = reason
            };
            _active.Remove(sessionId);
            _history.Add(aborted);
        }

        NotifySubscribers(aborted);
        return aborted;
    }

    public VacuumProgressSnapshot GetSnapshot(string sessionId)
    {
        lock (_sync)
        {
            if (_active.TryGetValue(sessionId, out var active))
            {
                return active;
            }

            var historical = _history.LastOrDefault(s => string.Equals(s.SessionId, sessionId, StringComparison.Ordinal));
            if (historical is not null)
            {
                return historical;
            }
        }

        throw new KeyNotFoundException($"Vacuum session '{sessionId}' was not found.");
    }

    public IReadOnlyList<VacuumProgressSnapshot> GetActiveSessions()
    {
        lock (_sync)
        {
            return _active.Values.OrderBy(static s => s.SessionId, StringComparer.Ordinal).ToList();
        }
    }

    public IReadOnlyList<VacuumProgressSnapshot> GetHistory(string? relation = null)
    {
        lock (_sync)
        {
            if (relation is null)
            {
                return _history.ToList();
            }

            return _history.Where(s => string.Equals(s.Relation, relation, StringComparison.Ordinal)).ToList();
        }
    }

    public int PruneHistory(int maxRetained)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxRetained);
        lock (_sync)
        {
            if (_history.Count <= maxRetained)
            {
                return 0;
            }

            int removeCount = _history.Count - maxRetained;
            _history.RemoveRange(0, removeCount);
            return removeCount;
        }
    }

    public IDisposable Subscribe(Action<VacuumProgressSnapshot> listener)
    {
        ArgumentNullException.ThrowIfNull(listener);
        lock (_sync)
        {
            _subscribers.Add(listener);
        }

        return new Unsubscriber(_sync, _subscribers, listener);
    }

    private VacuumProgressSnapshot GetActiveOrThrow(string sessionId)
    {
        if (_active.TryGetValue(sessionId, out var snapshot))
        {
            return snapshot;
        }

        throw new InvalidOperationException($"Vacuum session '{sessionId}' is not active.");
    }

    private void NotifySubscribers(VacuumProgressSnapshot snapshot)
    {
        Action<VacuumProgressSnapshot>[] targets;
        lock (_sync)
        {
            if (_subscribers.Count == 0)
            {
                return;
            }

            targets = _subscribers.ToArray();
        }

        foreach (var target in targets)
        {
            target(snapshot);
        }
    }

    private static double ComputePercent(long total, long scanned, long vacuumed, VacuumPhase phase)
    {
        if (phase == VacuumPhase.Completed)
        {
            return 100.0;
        }

        if (total == 0)
        {
            return phase >= VacuumPhase.PerformingFinalCleanup ? 95.0 : 0.0;
        }

        double scanRatio = Math.Clamp((double)scanned / total, 0.0, 1.0);
        double vacRatio = Math.Clamp((double)vacuumed / total, 0.0, 1.0);
        double raw = scanRatio * 50.0 + vacRatio * 45.0;
        if (phase >= VacuumPhase.TruncatingHeap)
        {
            raw = Math.Max(raw, 95.0);
        }

        return Math.Round(Math.Clamp(raw, 0.0, 99.9), 2);
    }

    private static double? EstimateRemainingSeconds(VacuumProgressSnapshot snapshot, DateTimeOffset now, VacuumPhase phase)
    {
        double pct = ComputePercent(snapshot.HeapBlksTotal, snapshot.HeapBlksScanned, snapshot.HeapBlksVacuumed, phase);
        double elapsedSeconds = (now - snapshot.StartedUtc).TotalSeconds;
        if (pct <= 0.0 || elapsedSeconds <= 0.0)
        {
            return null;
        }

        double remaining = elapsedSeconds * ((100.0 - pct) / pct);
        return Math.Round(Math.Max(0.0, remaining), 2);
    }

    private sealed class Unsubscriber : IDisposable
    {
        private readonly object _sync;
        private readonly List<Action<VacuumProgressSnapshot>> _list;
        private readonly Action<VacuumProgressSnapshot> _listener;
        private bool _disposed;

        public Unsubscriber(
            object sync,
            List<Action<VacuumProgressSnapshot>> list,
            Action<VacuumProgressSnapshot> listener)
        {
            _sync = sync;
            _list = list;
            _listener = listener;
        }

        public void Dispose()
        {
            lock (_sync)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                _list.Remove(_listener);
            }
        }
    }
}
