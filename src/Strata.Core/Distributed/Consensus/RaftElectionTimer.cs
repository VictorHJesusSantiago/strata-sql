using System;

namespace Strata.Core.Distributed.Consensus;

public enum ElectionRole
{
    Follower,
    PreCandidate,
    Candidate,
    Leader
}

public readonly record struct ElectionTimerOptions(
    long MinTimeoutMs,
    long MaxTimeoutMs,
    long HeartbeatIntervalMs,
    int MaxBackoffExponent = 4,
    double BackoffMultiplier = 1.5)
{
    public void Validate()
    {
        if (MinTimeoutMs <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MinTimeoutMs), "Minimum timeout must be positive.");
        }

        if (MaxTimeoutMs < MinTimeoutMs)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxTimeoutMs), "Maximum timeout must be >= minimum timeout.");
        }

        if (HeartbeatIntervalMs <= 0 || HeartbeatIntervalMs >= MinTimeoutMs)
        {
            throw new ArgumentOutOfRangeException(
                nameof(HeartbeatIntervalMs),
                "Heartbeat interval must be positive and strictly less than MinTimeoutMs.");
        }

        if (MaxBackoffExponent < 0 || MaxBackoffExponent > 10)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxBackoffExponent), "Backoff exponent must be between 0 and 10.");
        }

        if (double.IsNaN(BackoffMultiplier) || double.IsInfinity(BackoffMultiplier) || BackoffMultiplier < 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(BackoffMultiplier), "Backoff multiplier must be finite and >= 1.0.");
        }
    }
}

public readonly record struct ElectionTickResult(
    bool TimedOut,
    bool ShouldSendHeartbeat,
    long RemainingMs,
    long DeadlineMs);

public readonly record struct ElectionTimerDiagnostics(
    ElectionRole Role,
    bool IsStarted,
    bool IsPaused,
    int ConsecutiveTimeouts,
    long CurrentTimeoutMs,
    long DeadlineMs,
    long LastActivityMs,
    long NextHeartbeatMs);

public sealed class RaftElectionTimer
{
    private readonly ElectionTimerOptions _options;
    private readonly Func<double> _randomUnit;
    private ElectionRole _role;
    private bool _started;
    private bool _paused;
    private long _pausedRemainingMs;
    private long _deadlineMs;
    private long _currentTimeoutMs;
    private long _lastActivityMs;
    private long _nextHeartbeatMs;
    private int _consecutiveTimeouts;

    public RaftElectionTimer(ElectionTimerOptions options, Func<double>? randomUnit = null)
    {
        options.Validate();
        _options = options;
        _randomUnit = randomUnit ?? (() => Random.Shared.NextDouble());
        _role = ElectionRole.Follower;
    }

    public ElectionTimerOptions Options => _options;
    public ElectionRole Role => _role;
    public bool IsStarted => _started;
    public bool IsPaused => _paused;
    public int ConsecutiveTimeouts => _consecutiveTimeouts;
    public long CurrentTimeoutMs => _currentTimeoutMs;
    public long DeadlineMs => _deadlineMs;

    public void Start(long nowMs)
    {
        EnsureNonNegative(nowMs, nameof(nowMs));
        _started = true;
        _paused = false;
        _pausedRemainingMs = 0;
        _consecutiveTimeouts = 0;
        _lastActivityMs = nowMs;
        ScheduleElectionDeadline(nowMs, applyBackoff: false);
        _nextHeartbeatMs = nowMs + _options.HeartbeatIntervalMs;
    }

    public void Reset(long nowMs)
    {
        EnsureNonNegative(nowMs, nameof(nowMs));
        _started = true;
        _paused = false;
        _pausedRemainingMs = 0;
        _consecutiveTimeouts = 0;
        _lastActivityMs = nowMs;
        ScheduleElectionDeadline(nowMs, applyBackoff: false);
    }

    public void RecordHeartbeatReceived(long nowMs)
    {
        EnsureNonNegative(nowMs, nameof(nowMs));
        _lastActivityMs = nowMs;
        _consecutiveTimeouts = 0;
        if (_role != ElectionRole.Leader)
        {
            _role = ElectionRole.Follower;
        }

        if (_paused)
        {
            _pausedRemainingMs = ComputeNextTimeoutMs(applyBackoff: false);
            return;
        }

        _started = true;
        ScheduleElectionDeadline(nowMs, applyBackoff: false);
    }

    public void RecordHeartbeatSent(long nowMs)
    {
        EnsureNonNegative(nowMs, nameof(nowMs));
        if (_role != ElectionRole.Leader)
        {
            throw new InvalidOperationException("Heartbeats can only be sent while in the Leader role.");
        }

        _lastActivityMs = nowMs;
        _nextHeartbeatMs = nowMs + _options.HeartbeatIntervalMs;
    }

    public void TransitionTo(ElectionRole newRole, long nowMs)
    {
        EnsureNonNegative(nowMs, nameof(nowMs));
        _role = newRole;
        _started = true;
        _paused = false;
        _pausedRemainingMs = 0;
        _lastActivityMs = nowMs;

        if (newRole == ElectionRole.Leader)
        {
            _consecutiveTimeouts = 0;
            _currentTimeoutMs = _options.HeartbeatIntervalMs;
            _deadlineMs = long.MaxValue;
            _nextHeartbeatMs = nowMs;
            return;
        }

        if (newRole == ElectionRole.Follower)
        {
            _consecutiveTimeouts = 0;
            ScheduleElectionDeadline(nowMs, applyBackoff: false);
            return;
        }

        ScheduleElectionDeadline(nowMs, applyBackoff: true);
    }

    public void Pause(long nowMs)
    {
        EnsureNonNegative(nowMs, nameof(nowMs));
        if (!_started || _paused)
        {
            return;
        }

        _pausedRemainingMs = _role == ElectionRole.Leader
            ? Math.Max(0, _nextHeartbeatMs - nowMs)
            : Math.Max(0, _deadlineMs - nowMs);
        _paused = true;
    }

    public void Resume(long nowMs)
    {
        EnsureNonNegative(nowMs, nameof(nowMs));
        if (!_started || !_paused)
        {
            return;
        }

        _paused = false;
        _lastActivityMs = nowMs;
        if (_role == ElectionRole.Leader)
        {
            _nextHeartbeatMs = nowMs + _pausedRemainingMs;
            _deadlineMs = long.MaxValue;
        }
        else
        {
            _deadlineMs = nowMs + _pausedRemainingMs;
        }

        _pausedRemainingMs = 0;
    }

    public ElectionTickResult Tick(long nowMs)
    {
        EnsureNonNegative(nowMs, nameof(nowMs));
        if (!_started)
        {
            throw new InvalidOperationException("Timer must be started before ticking.");
        }

        if (_paused)
        {
            return new ElectionTickResult(false, false, _pausedRemainingMs, _deadlineMs);
        }

        if (_role == ElectionRole.Leader)
        {
            bool sendHeartbeat = nowMs >= _nextHeartbeatMs;
            long heartbeatRemaining = sendHeartbeat ? 0 : _nextHeartbeatMs - nowMs;
            return new ElectionTickResult(false, sendHeartbeat, heartbeatRemaining, _nextHeartbeatMs);
        }

        if (nowMs >= _deadlineMs)
        {
            _consecutiveTimeouts = Math.Min(_consecutiveTimeouts + 1, _options.MaxBackoffExponent + 1);
            ScheduleElectionDeadline(nowMs, applyBackoff: true);
            return new ElectionTickResult(true, false, 0, _deadlineMs);
        }

        return new ElectionTickResult(false, false, _deadlineMs - nowMs, _deadlineMs);
    }

    public long ComputeNextTimeoutMs(bool applyBackoff)
    {
        double sample = _randomUnit();
        if (double.IsNaN(sample) || double.IsInfinity(sample))
        {
            throw new InvalidOperationException("Random unit sampler returned a non-finite value.");
        }

        double clamped = Math.Clamp(sample, 0.0, 1.0);
        double span = _options.MaxTimeoutMs - _options.MinTimeoutMs;
        double baseTimeout = _options.MinTimeoutMs + (span * clamped);

        if (!applyBackoff || _consecutiveTimeouts <= 0)
        {
            return Math.Max(_options.MinTimeoutMs, (long)Math.Round(baseTimeout));
        }

        int exponent = Math.Min(_consecutiveTimeouts, _options.MaxBackoffExponent);
        double factor = Math.Pow(_options.BackoffMultiplier, exponent);
        double scaled = baseTimeout * factor;
        double cap = _options.MaxTimeoutMs * Math.Pow(_options.BackoffMultiplier, _options.MaxBackoffExponent);
        return (long)Math.Round(Math.Min(scaled, cap));
    }

    public long GetRemainingMs(long nowMs)
    {
        EnsureNonNegative(nowMs, nameof(nowMs));
        if (!_started)
        {
            return 0;
        }

        if (_paused)
        {
            return _pausedRemainingMs;
        }

        long target = _role == ElectionRole.Leader ? _nextHeartbeatMs : _deadlineMs;
        return Math.Max(0, target - nowMs);
    }

    public ElectionTimerDiagnostics GetDiagnostics()
    {
        return new ElectionTimerDiagnostics(
            _role,
            _started,
            _paused,
            _consecutiveTimeouts,
            _currentTimeoutMs,
            _deadlineMs,
            _lastActivityMs,
            _nextHeartbeatMs);
    }

    private void ScheduleElectionDeadline(long nowMs, bool applyBackoff)
    {
        _currentTimeoutMs = ComputeNextTimeoutMs(applyBackoff);
        _deadlineMs = nowMs + _currentTimeoutMs;
    }

    private static void EnsureNonNegative(long value, string paramName)
    {
        if (value < 0)
        {
            throw new ArgumentOutOfRangeException(paramName, "Timestamp must be non-negative.");
        }
    }
}
