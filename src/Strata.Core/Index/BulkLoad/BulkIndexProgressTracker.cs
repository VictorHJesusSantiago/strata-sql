using System;
using System.Collections.Generic;
using System.Threading;

namespace Strata.Core.Index.BulkLoad;

public enum BulkLoadPhase
{
    Pending,
    Reading,
    Sorting,
    Merging,
    Packing,
    BuildingTree,
    Verifying,
    Completed,
    Failed,
    Cancelled
}

public sealed record PhaseMetrics(
    BulkLoadPhase Phase,
    long ItemsProcessed,
    long BytesProcessed,
    TimeSpan Elapsed,
    DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt);

public sealed record BulkIndexProgressSnapshot(
    BulkLoadPhase CurrentPhase,
    long TotalExpectedItems,
    long ItemsProcessed,
    long BytesProcessed,
    int RunsCompleted,
    int TotalRuns,
    double OverallPercent,
    double ItemsPerSecond,
    double BytesPerSecond,
    TimeSpan Elapsed,
    TimeSpan? EstimatedRemaining,
    string? LastError,
    bool IsTerminal,
    IReadOnlyList<PhaseMetrics> Phases);

public sealed class BulkIndexProgressTracker
{
    private readonly Lock _gate = new();
    private readonly Func<DateTimeOffset> _clock;
    private readonly List<Action<BulkIndexProgressSnapshot>> _listeners = new();
    private readonly List<PhaseState> _phases = new();

    private BulkLoadPhase _currentPhase = BulkLoadPhase.Pending;
    private DateTimeOffset? _startedAt;
    private DateTimeOffset? _endedAt;
    private long _totalExpectedItems;
    private long _itemsProcessed;
    private long _bytesProcessed;
    private int _runsCompleted;
    private int _totalRuns;
    private string? _lastError;

    public BulkIndexProgressTracker(Func<DateTimeOffset>? clock = null)
    {
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public void Start(long expectedItems = 0, int totalRuns = 0)
    {
        if (expectedItems < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(expectedItems), "Expected items must be non-negative.");
        }

        if (totalRuns < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(totalRuns), "Total runs must be non-negative.");
        }

        BulkIndexProgressSnapshot snapshot;
        lock (_gate)
        {
            ResetUnsafe();
            _startedAt = _clock();
            _totalExpectedItems = expectedItems;
            _totalRuns = totalRuns;
            snapshot = BuildSnapshotUnsafe();
        }

        NotifyListeners(snapshot);
    }

    public void SetTotals(long expectedItems, int totalRuns)
    {
        if (expectedItems < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(expectedItems), "Expected items must be non-negative.");
        }

        if (totalRuns < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(totalRuns), "Total runs must be non-negative.");
        }

        BulkIndexProgressSnapshot snapshot;
        lock (_gate)
        {
            _totalExpectedItems = expectedItems;
            _totalRuns = totalRuns;
            snapshot = BuildSnapshotUnsafe();
        }

        NotifyListeners(snapshot);
    }

    public void EnterPhase(BulkLoadPhase phase)
    {
        if (IsTerminalPhase(phase))
        {
            throw new ArgumentException("Use Complete(), Fail(), or Cancel() for terminal phases.", nameof(phase));
        }

        BulkIndexProgressSnapshot snapshot;
        lock (_gate)
        {
            if (IsTerminalPhase(_currentPhase))
            {
                return;
            }

            DateTimeOffset now = _clock();
            _startedAt ??= now;
            CloseCurrentPhaseUnsafe(now);
            _currentPhase = phase;
            _phases.Add(new PhaseState(phase, now));
            snapshot = BuildSnapshotUnsafe();
        }

        NotifyListeners(snapshot);
    }

    public void ReportProgress(long deltaItems, long deltaBytes = 0)
    {
        if (deltaItems < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(deltaItems), "Delta items must be non-negative.");
        }

        if (deltaBytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(deltaBytes), "Delta bytes must be non-negative.");
        }

        BulkIndexProgressSnapshot snapshot;
        lock (_gate)
        {
            if (IsTerminalPhase(_currentPhase))
            {
                return;
            }

            _startedAt ??= _clock();
            _itemsProcessed += deltaItems;
            _bytesProcessed += deltaBytes;

            if (_phases.Count > 0)
            {
                PhaseState active = _phases[^1];
                active.ItemsProcessed += deltaItems;
                active.BytesProcessed += deltaBytes;
            }

            snapshot = BuildSnapshotUnsafe();
        }

        NotifyListeners(snapshot);
    }

    public void ReportRunCompleted()
    {
        BulkIndexProgressSnapshot snapshot;
        lock (_gate)
        {
            if (IsTerminalPhase(_currentPhase))
            {
                return;
            }

            _runsCompleted += 1;
            snapshot = BuildSnapshotUnsafe();
        }

        NotifyListeners(snapshot);
    }

    public void Complete()
    {
        TransitionTerminal(BulkLoadPhase.Completed, null);
    }

    public void Fail(string error)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(error);
        TransitionTerminal(BulkLoadPhase.Failed, error);
    }

    public void Cancel()
    {
        TransitionTerminal(BulkLoadPhase.Cancelled, null);
    }

    public void Subscribe(Action<BulkIndexProgressSnapshot> listener)
    {
        ArgumentNullException.ThrowIfNull(listener);
        lock (_gate)
        {
            _listeners.Add(listener);
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            ResetUnsafe();
        }
    }

    public BulkIndexProgressSnapshot GetSnapshot()
    {
        lock (_gate)
        {
            return BuildSnapshotUnsafe();
        }
    }

    private void TransitionTerminal(BulkLoadPhase terminalPhase, string? error)
    {
        BulkIndexProgressSnapshot snapshot;
        lock (_gate)
        {
            if (IsTerminalPhase(_currentPhase))
            {
                return;
            }

            DateTimeOffset now = _clock();
            _startedAt ??= now;
            CloseCurrentPhaseUnsafe(now);
            _currentPhase = terminalPhase;
            _endedAt = now;
            _lastError = error;
            snapshot = BuildSnapshotUnsafe();
        }

        NotifyListeners(snapshot);
    }

    private void CloseCurrentPhaseUnsafe(DateTimeOffset now)
    {
        if (_phases.Count > 0 && _phases[^1].EndedAt is null)
        {
            _phases[^1].EndedAt = now;
        }
    }

    private void ResetUnsafe()
    {
        _currentPhase = BulkLoadPhase.Pending;
        _startedAt = null;
        _endedAt = null;
        _totalExpectedItems = 0;
        _itemsProcessed = 0;
        _bytesProcessed = 0;
        _runsCompleted = 0;
        _totalRuns = 0;
        _lastError = null;
        _phases.Clear();
    }

    private BulkIndexProgressSnapshot BuildSnapshotUnsafe()
    {
        DateTimeOffset now = _endedAt ?? _clock();
        TimeSpan elapsed = _startedAt.HasValue && now >= _startedAt.Value
            ? now - _startedAt.Value
            : TimeSpan.Zero;

        double seconds = elapsed.TotalSeconds;
        double itemsPerSecond = seconds > 0.0 ? _itemsProcessed / seconds : 0.0;
        double bytesPerSecond = seconds > 0.0 ? _bytesProcessed / seconds : 0.0;

        double percent = ComputeOverallPercentUnsafe();
        TimeSpan? eta = null;
        if (!IsTerminalPhase(_currentPhase) &&
            _totalExpectedItems > _itemsProcessed &&
            itemsPerSecond > 0.0)
        {
            double remainingSeconds = (_totalExpectedItems - _itemsProcessed) / itemsPerSecond;
            eta = TimeSpan.FromSeconds(remainingSeconds);
        }

        List<PhaseMetrics> phaseMetrics = new(_phases.Count);
        foreach (PhaseState state in _phases)
        {
            DateTimeOffset phaseEnd = state.EndedAt ?? now;
            TimeSpan phaseElapsed = phaseEnd >= state.StartedAt ? phaseEnd - state.StartedAt : TimeSpan.Zero;
            phaseMetrics.Add(new PhaseMetrics(
                state.Phase,
                state.ItemsProcessed,
                state.BytesProcessed,
                phaseElapsed,
                state.StartedAt,
                state.EndedAt));
        }

        return new BulkIndexProgressSnapshot(
            _currentPhase,
            _totalExpectedItems,
            _itemsProcessed,
            _bytesProcessed,
            _runsCompleted,
            _totalRuns,
            percent,
            itemsPerSecond,
            bytesPerSecond,
            elapsed,
            eta,
            _lastError,
            IsTerminalPhase(_currentPhase),
            phaseMetrics);
    }

    private double ComputeOverallPercentUnsafe()
    {
        if (_currentPhase == BulkLoadPhase.Completed)
        {
            return 100.0;
        }

        if (_totalExpectedItems > 0)
        {
            return Math.Clamp((double)_itemsProcessed / _totalExpectedItems * 100.0, 0.0, 99.9);
        }

        if (_totalRuns > 0)
        {
            return Math.Clamp((double)_runsCompleted / _totalRuns * 100.0, 0.0, 99.9);
        }

        return 0.0;
    }

    private void NotifyListeners(BulkIndexProgressSnapshot snapshot)
    {
        Action<BulkIndexProgressSnapshot>[] targets;
        lock (_gate)
        {
            if (_listeners.Count == 0)
            {
                return;
            }

            targets = _listeners.ToArray();
        }

        foreach (Action<BulkIndexProgressSnapshot> listener in targets)
        {
            listener(snapshot);
        }
    }

    private static bool IsTerminalPhase(BulkLoadPhase phase) =>
        phase is BulkLoadPhase.Completed or BulkLoadPhase.Failed or BulkLoadPhase.Cancelled;

    private sealed class PhaseState
    {
        public PhaseState(BulkLoadPhase phase, DateTimeOffset startedAt)
        {
            Phase = phase;
            StartedAt = startedAt;
        }

        public BulkLoadPhase Phase { get; }
        public DateTimeOffset StartedAt { get; }
        public DateTimeOffset? EndedAt { get; set; }
        public long ItemsProcessed { get; set; }
        public long BytesProcessed { get; set; }
    }
}
