using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Runtime.Memory;

public enum MemoryPressureLevel
{
    None = 0,
    Advisory = 1,
    SpillRecommended = 2,
    SpillUrgent = 3,
    Critical = 4
}

public sealed record SpillSignalEvent(
    DateTimeOffset Timestamp,
    MemoryPressureLevel PreviousLevel,
    MemoryPressureLevel NewLevel,
    long UsedBytes,
    long LimitBytes,
    double UsageRatio,
    string Source,
    bool IsForced);

public sealed class MemoryPressureSpillSignal
{
    private sealed class Subscription : IDisposable
    {
        private readonly MemoryPressureSpillSignal _owner;
        private readonly Action<SpillSignalEvent> _listener;
        private bool _disposed;

        public Subscription(MemoryPressureSpillSignal owner, Action<SpillSignalEvent> listener)
        {
            _owner = owner;
            _listener = listener;
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            _owner.Unsubscribe(_listener);
        }
    }

    private readonly object _gate = new();
    private readonly List<Action<SpillSignalEvent>> _listeners = new();
    private readonly Queue<SpillSignalEvent> _history = new();
    private readonly Func<DateTimeOffset> _clock;
    private readonly double _advisoryRatio;
    private readonly double _highRatio;
    private readonly double _urgentRatio;
    private readonly double _criticalRatio;
    private readonly double _hysteresisRatio;
    private readonly int _maxHistoryEntries;
    private MemoryPressureLevel _currentLevel = MemoryPressureLevel.None;
    private long _lastUsedBytes;
    private long _lastLimitBytes;
    private double _peakUsageRatio;
    private long _transitionCount;
    private bool _forcedSpillActive;

    public MemoryPressureSpillSignal(
        double advisoryRatio = 0.60,
        double highRatio = 0.75,
        double urgentRatio = 0.88,
        double criticalRatio = 0.95,
        double hysteresisRatio = 0.05,
        int maxHistoryEntries = 128,
        Func<DateTimeOffset>? clock = null)
    {
        if (advisoryRatio <= 0 || advisoryRatio >= highRatio || highRatio >= urgentRatio || urgentRatio >= criticalRatio || criticalRatio > 1.0)
            throw new ArgumentException("Pressure ratios must satisfy 0 < advisory < high < urgent < critical <= 1.0.");
        if (hysteresisRatio < 0 || hysteresisRatio >= advisoryRatio)
            throw new ArgumentOutOfRangeException(nameof(hysteresisRatio), "Hysteresis ratio must be in [0, advisoryRatio).");
        if (maxHistoryEntries <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxHistoryEntries), "Max history entries must be positive.");

        _advisoryRatio = advisoryRatio;
        _highRatio = highRatio;
        _urgentRatio = urgentRatio;
        _criticalRatio = criticalRatio;
        _hysteresisRatio = hysteresisRatio;
        _maxHistoryEntries = maxHistoryEntries;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public MemoryPressureLevel CurrentLevel { get { lock (_gate) return _currentLevel; } }
    public double PeakUsageRatio { get { lock (_gate) return _peakUsageRatio; } }
    public long TransitionCount { get { lock (_gate) return _transitionCount; } }
    public bool ForcedSpillActive { get { lock (_gate) return _forcedSpillActive; } }

    public SpillSignalEvent? ReportUsage(long usedBytes, long limitBytes, string source = "runtime")
    {
        if (usedBytes < 0)
            throw new ArgumentOutOfRangeException(nameof(usedBytes), "Used bytes cannot be negative.");
        if (limitBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(limitBytes), "Limit bytes must be positive.");
        if (string.IsNullOrWhiteSpace(source))
            throw new ArgumentException("Source must not be empty.", nameof(source));

        double ratio = (double)usedBytes / limitBytes;
        SpillSignalEvent? emitted = null;
        Action<SpillSignalEvent>[]? snapshotListeners = null;

        lock (_gate)
        {
            _lastUsedBytes = usedBytes;
            _lastLimitBytes = limitBytes;
            if (ratio > _peakUsageRatio)
                _peakUsageRatio = ratio;

            MemoryPressureLevel computed = _forcedSpillActive
                ? MaxLevel(MemoryPressureLevel.SpillUrgent, EvaluateWithHysteresis(ratio, _currentLevel))
                : EvaluateWithHysteresis(ratio, _currentLevel);

            if (computed != _currentLevel)
            {
                emitted = new SpillSignalEvent(_clock(), _currentLevel, computed, usedBytes, limitBytes, ratio, source, _forcedSpillActive);
                _currentLevel = computed;
                _transitionCount++;
                RecordHistoryLocked(emitted);
                snapshotListeners = _listeners.ToArray();
            }
        }

        if (emitted is not null && snapshotListeners is not null)
            NotifyListeners(snapshotListeners, emitted);

        return emitted;
    }

    public SpillSignalEvent? ForceSpill(string reason, MemoryPressureLevel level = MemoryPressureLevel.SpillUrgent)
    {
        if (string.IsNullOrWhiteSpace(reason))
            throw new ArgumentException("Reason must not be empty.", nameof(reason));
        if (level < MemoryPressureLevel.SpillRecommended)
            throw new ArgumentOutOfRangeException(nameof(level), "Forced spill level must be at least SpillRecommended.");

        SpillSignalEvent? emitted = null;
        Action<SpillSignalEvent>[]? snapshotListeners = null;

        lock (_gate)
        {
            _forcedSpillActive = true;
            MemoryPressureLevel target = MaxLevel(level, _currentLevel);
            if (target != _currentLevel)
            {
                double ratio = _lastLimitBytes > 0 ? (double)_lastUsedBytes / _lastLimitBytes : 0.0;
                emitted = new SpillSignalEvent(_clock(), _currentLevel, target, _lastUsedBytes, _lastLimitBytes, ratio, reason, true);
                _currentLevel = target;
                _transitionCount++;
                RecordHistoryLocked(emitted);
                snapshotListeners = _listeners.ToArray();
            }
        }

        if (emitted is not null && snapshotListeners is not null)
            NotifyListeners(snapshotListeners, emitted);

        return emitted;
    }

    public SpillSignalEvent? ClearForcedSpill(string source = "manual-clear")
    {
        SpillSignalEvent? emitted = null;
        Action<SpillSignalEvent>[]? snapshotListeners = null;

        lock (_gate)
        {
            _forcedSpillActive = false;
            double ratio = _lastLimitBytes > 0 ? (double)_lastUsedBytes / _lastLimitBytes : 0.0;
            MemoryPressureLevel next = EvaluateDirect(ratio);
            if (next != _currentLevel)
            {
                emitted = new SpillSignalEvent(_clock(), _currentLevel, next, _lastUsedBytes, _lastLimitBytes, ratio, source, false);
                _currentLevel = next;
                _transitionCount++;
                RecordHistoryLocked(emitted);
                snapshotListeners = _listeners.ToArray();
            }
        }

        if (emitted is not null && snapshotListeners is not null)
            NotifyListeners(snapshotListeners, emitted);

        return emitted;
    }

    public bool ShouldSpill(MemoryPressureLevel minimumLevel = MemoryPressureLevel.SpillRecommended)
    {
        lock (_gate)
            return _currentLevel >= minimumLevel;
    }

    public long GetSpillTargetBytes(long currentUsedBytes, long limitBytes, double targetRatio = 0.65)
    {
        if (currentUsedBytes < 0)
            throw new ArgumentOutOfRangeException(nameof(currentUsedBytes), "Current used bytes cannot be negative.");
        if (limitBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(limitBytes), "Limit bytes must be positive.");
        if (targetRatio <= 0 || targetRatio >= 1.0)
            throw new ArgumentOutOfRangeException(nameof(targetRatio), "Target ratio must be between 0 and 1.");

        long targetBytes = (long)Math.Floor(limitBytes * targetRatio);
        return currentUsedBytes > targetBytes ? currentUsedBytes - targetBytes : 0;
    }

    public IDisposable Subscribe(Action<SpillSignalEvent> listener)
    {
        if (listener is null)
            throw new ArgumentNullException(nameof(listener));
        lock (_gate)
            _listeners.Add(listener);
        return new Subscription(this, listener);
    }

    public IReadOnlyList<SpillSignalEvent> GetRecentEvents(int maxCount = 32)
    {
        if (maxCount <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxCount), "Max count must be positive.");
        lock (_gate)
            return _history.Reverse().Take(maxCount).ToArray();
    }

    private void Unsubscribe(Action<SpillSignalEvent> listener)
    {
        lock (_gate)
            _listeners.Remove(listener);
    }

    private void RecordHistoryLocked(SpillSignalEvent evt)
    {
        _history.Enqueue(evt);
        while (_history.Count > _maxHistoryEntries)
            _history.Dequeue();
    }

    private MemoryPressureLevel EvaluateDirect(double ratio)
    {
        if (ratio >= _criticalRatio)
            return MemoryPressureLevel.Critical;
        if (ratio >= _urgentRatio)
            return MemoryPressureLevel.SpillUrgent;
        if (ratio >= _highRatio)
            return MemoryPressureLevel.SpillRecommended;
        if (ratio >= _advisoryRatio)
            return MemoryPressureLevel.Advisory;
        return MemoryPressureLevel.None;
    }

    private MemoryPressureLevel EvaluateWithHysteresis(double ratio, MemoryPressureLevel current)
    {
        MemoryPressureLevel direct = EvaluateDirect(ratio);
        if (direct >= current)
            return direct;

        MemoryPressureLevel level = current;
        while (level > direct)
        {
            double threshold = GetThreshold(level) - _hysteresisRatio;
            if (ratio >= threshold)
                break;
            level = (MemoryPressureLevel)((int)level - 1);
        }
        return level;
    }

    private double GetThreshold(MemoryPressureLevel level) => level switch
    {
        MemoryPressureLevel.Critical => _criticalRatio,
        MemoryPressureLevel.SpillUrgent => _urgentRatio,
        MemoryPressureLevel.SpillRecommended => _highRatio,
        MemoryPressureLevel.Advisory => _advisoryRatio,
        _ => 0.0
    };

    private static MemoryPressureLevel MaxLevel(MemoryPressureLevel a, MemoryPressureLevel b) => a >= b ? a : b;

    private static void NotifyListeners(Action<SpillSignalEvent>[] listeners, SpillSignalEvent evt)
    {
        foreach (Action<SpillSignalEvent> listener in listeners)
            listener(evt);
    }
}
