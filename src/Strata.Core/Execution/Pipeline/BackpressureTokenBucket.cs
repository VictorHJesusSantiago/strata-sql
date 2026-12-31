using System;
using System.Diagnostics;
using System.Threading;

namespace Strata.Core.Execution.Pipeline;

public enum BackpressureState
{
    Flowing = 0,
    Throttled = 1,
    Paused = 2
}

public sealed record TokenAcquireResult(
    bool Granted,
    double TokensGranted,
    double RemainingTokens,
    double Deficit,
    double RecommendedDelayMs,
    BackpressureState State);

public sealed record BackpressureSnapshot(
    double Capacity,
    double AvailableTokens,
    double UtilizationRatio,
    double RefillRatePerSecond,
    BackpressureState State,
    long GrantedRequests,
    long RejectedRequests,
    double TotalTokensGranted,
    double TotalTokensReleased,
    int ThrottleTransitions);

public sealed class BackpressureTokenBucket
{
    private readonly double _capacity;
    private readonly double _refillRatePerSecond;
    private readonly double _highWatermarkRatio;
    private readonly double _lowWatermarkRatio;
    private readonly Func<long> _clockTicks;
    private readonly Lock _gate = new();

    private double _availableTokens;
    private long _lastRefillTicks;
    private BackpressureState _state = BackpressureState.Flowing;
    private bool _manuallyPaused;
    private long _grantedRequests;
    private long _rejectedRequests;
    private double _totalTokensGranted;
    private double _totalTokensReleased;
    private int _throttleTransitions;

    public BackpressureTokenBucket(
        double capacity,
        double refillRatePerSecond,
        double highWatermarkRatio = 0.8,
        double lowWatermarkRatio = 0.4,
        Func<long>? clockTicks = null)
    {
        if (double.IsNaN(capacity) || double.IsInfinity(capacity) || capacity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), "Capacity must be a positive finite number.");
        }

        if (double.IsNaN(refillRatePerSecond) || double.IsInfinity(refillRatePerSecond) || refillRatePerSecond < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(refillRatePerSecond),
                "Refill rate must be a non-negative finite number.");
        }

        if (highWatermarkRatio is <= 0 or > 1.0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(highWatermarkRatio),
                "High watermark ratio must be in (0, 1].");
        }

        if (lowWatermarkRatio is < 0 or >= 1.0 || lowWatermarkRatio >= highWatermarkRatio)
        {
            throw new ArgumentOutOfRangeException(
                nameof(lowWatermarkRatio),
                "Low watermark ratio must be in [0, highWatermarkRatio).");
        }

        _capacity = capacity;
        _refillRatePerSecond = refillRatePerSecond;
        _highWatermarkRatio = highWatermarkRatio;
        _lowWatermarkRatio = lowWatermarkRatio;
        _clockTicks = clockTicks ?? Stopwatch.GetTimestamp;

        _availableTokens = capacity;
        _lastRefillTicks = _clockTicks();
    }

    public double Capacity => _capacity;

    public double RefillRatePerSecond => _refillRatePerSecond;

    public BackpressureState State
    {
        get
        {
            lock (_gate)
            {
                RefillLocked(_clockTicks());
                return _state;
            }
        }
    }

    public TokenAcquireResult TryAcquire(double tokens)
    {
        ValidatePositiveTokens(tokens, nameof(tokens));

        lock (_gate)
        {
            RefillLocked(_clockTicks());

            if (_manuallyPaused)
            {
                _rejectedRequests++;
                return new TokenAcquireResult(false, 0, _availableTokens, tokens, double.PositiveInfinity, _state);
            }

            if (tokens <= _availableTokens + 1e-9)
            {
                _availableTokens = Math.Max(0, _availableTokens - tokens);
                _grantedRequests++;
                _totalTokensGranted += tokens;
                UpdateStateLocked();
                return new TokenAcquireResult(true, tokens, _availableTokens, 0, 0, _state);
            }

            double deficit = tokens - _availableTokens;
            double delayMs = EstimateWaitTimeMsLocked(deficit);
            _rejectedRequests++;
            UpdateStateLocked();
            return new TokenAcquireResult(false, 0, _availableTokens, deficit, delayMs, _state);
        }
    }

    public double Release(double tokens)
    {
        ValidatePositiveTokens(tokens, nameof(tokens));

        lock (_gate)
        {
            RefillLocked(_clockTicks());
            double previous = _availableTokens;
            _availableTokens = Math.Min(_capacity, _availableTokens + tokens);
            double accepted = _availableTokens - previous;
            _totalTokensReleased += accepted;
            UpdateStateLocked();
            return accepted;
        }
    }

    public void ForcePause()
    {
        lock (_gate)
        {
            _manuallyPaused = true;
            _state = BackpressureState.Paused;
        }
    }

    public void Resume()
    {
        lock (_gate)
        {
            _manuallyPaused = false;
            RefillLocked(_clockTicks());
            UpdateStateLocked();
        }
    }

    public double EstimateWaitTimeMs(double tokens)
    {
        ValidatePositiveTokens(tokens, nameof(tokens));

        lock (_gate)
        {
            RefillLocked(_clockTicks());
            if (_manuallyPaused)
            {
                return double.PositiveInfinity;
            }

            double deficit = Math.Max(0, tokens - _availableTokens);
            return EstimateWaitTimeMsLocked(deficit);
        }
    }

    public BackpressureSnapshot GetSnapshot()
    {
        lock (_gate)
        {
            RefillLocked(_clockTicks());
            double utilization = 1.0 - (_availableTokens / _capacity);
            return new BackpressureSnapshot(
                _capacity,
                _availableTokens,
                Math.Clamp(utilization, 0, 1),
                _refillRatePerSecond,
                _state,
                _grantedRequests,
                _rejectedRequests,
                _totalTokensGranted,
                _totalTokensReleased,
                _throttleTransitions);
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            _availableTokens = _capacity;
            _lastRefillTicks = _clockTicks();
            _manuallyPaused = false;
            _state = BackpressureState.Flowing;
            _grantedRequests = 0;
            _rejectedRequests = 0;
            _totalTokensGranted = 0;
            _totalTokensReleased = 0;
            _throttleTransitions = 0;
        }
    }

    private void RefillLocked(long nowTicks)
    {
        if (nowTicks <= _lastRefillTicks)
        {
            return;
        }

        long deltaTicks = nowTicks - _lastRefillTicks;
        _lastRefillTicks = nowTicks;

        if (_refillRatePerSecond <= 0)
        {
            return;
        }

        double elapsedSeconds = (double)deltaTicks / Stopwatch.Frequency;
        double added = elapsedSeconds * _refillRatePerSecond;
        if (added > 0)
        {
            _availableTokens = Math.Min(_capacity, _availableTokens + added);
            UpdateStateLocked();
        }
    }

    private void UpdateStateLocked()
    {
        if (_manuallyPaused)
        {
            _state = BackpressureState.Paused;
            return;
        }

        double utilization = 1.0 - (_availableTokens / _capacity);
        if (_state == BackpressureState.Flowing && utilization >= _highWatermarkRatio)
        {
            _state = BackpressureState.Throttled;
            _throttleTransitions++;
        }
        else if (_state == BackpressureState.Throttled && utilization <= _lowWatermarkRatio)
        {
            _state = BackpressureState.Flowing;
        }
        else if (_state == BackpressureState.Paused)
        {
            _state = utilization >= _highWatermarkRatio ? BackpressureState.Throttled : BackpressureState.Flowing;
        }
    }

    private double EstimateWaitTimeMsLocked(double deficit)
    {
        if (deficit <= 0)
        {
            return 0;
        }

        if (_refillRatePerSecond <= 0)
        {
            return double.PositiveInfinity;
        }

        return (deficit / _refillRatePerSecond) * 1000.0;
    }

    private static void ValidatePositiveTokens(double tokens, string paramName)
    {
        if (double.IsNaN(tokens) || double.IsInfinity(tokens) || tokens <= 0)
        {
            throw new ArgumentOutOfRangeException(paramName, "Token count must be a positive finite number.");
        }
    }
}
