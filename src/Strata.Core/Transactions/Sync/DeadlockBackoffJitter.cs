using System;
using System.Collections.Generic;
using System.Threading;

namespace Strata.Core.Transactions.Sync;

public enum JitterStrategy
{
    None = 0,
    Full = 1,
    Equal = 2,
    Decorrelated = 3
}

public sealed class DeadlockBackoffJitter
{
    private const int MaxExponent = 30;

    private readonly Random _random;
    private readonly Lock _stateLock = new();

    private TimeSpan _previousDecorrelatedDelay;
    private TimeSpan _totalDelayAccumulated;
    private TimeSpan _lastDelay;
    private TimeSpan _peakDelay;
    private int _totalRetries;
    private int _consecutiveFailures;

    public DeadlockBackoffJitter(
        TimeSpan baseDelay,
        TimeSpan maxDelay,
        double multiplier = 2.0,
        int maxAttempts = 8,
        JitterStrategy strategy = JitterStrategy.Full,
        int? seed = null)
    {
        if (baseDelay <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(baseDelay), "Base delay must be strictly positive.");
        }

        if (maxDelay < baseDelay)
        {
            throw new ArgumentOutOfRangeException(nameof(maxDelay), "Max delay must be greater than or equal to base delay.");
        }

        if (double.IsNaN(multiplier) || double.IsInfinity(multiplier) || multiplier < 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(multiplier), "Multiplier must be finite and at least 1.0.");
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(maxAttempts, 1);

        if (!Enum.IsDefined(strategy))
        {
            throw new ArgumentOutOfRangeException(nameof(strategy), $"Unsupported jitter strategy: {strategy}.");
        }

        BaseDelay = baseDelay;
        MaxDelay = maxDelay;
        Multiplier = multiplier;
        MaxAttempts = maxAttempts;
        Strategy = strategy;
        _random = seed.HasValue ? new Random(seed.Value) : new Random();
        _previousDecorrelatedDelay = baseDelay;
    }

    public TimeSpan BaseDelay { get; }

    public TimeSpan MaxDelay { get; }

    public double Multiplier { get; }

    public int MaxAttempts { get; }

    public JitterStrategy Strategy { get; }

    public int TotalRetries
    {
        get
        {
            lock (_stateLock)
            {
                return _totalRetries;
            }
        }
    }

    public int ConsecutiveFailures
    {
        get
        {
            lock (_stateLock)
            {
                return _consecutiveFailures;
            }
        }
    }

    public TimeSpan TotalDelayAccumulated
    {
        get
        {
            lock (_stateLock)
            {
                return _totalDelayAccumulated;
            }
        }
    }

    public TimeSpan LastDelay
    {
        get
        {
            lock (_stateLock)
            {
                return _lastDelay;
            }
        }
    }

    public TimeSpan PeakDelay
    {
        get
        {
            lock (_stateLock)
            {
                return _peakDelay;
            }
        }
    }

    public bool ShouldRetry(int attempt)
    {
        return attempt >= 0 && attempt < MaxAttempts;
    }

    public TimeSpan NextDelay(int attempt)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(attempt);

        double capMs = ComputeOverflowSafeCap(BaseDelay, MaxDelay, Multiplier, attempt).TotalMilliseconds;
        double baseMs = BaseDelay.TotalMilliseconds;
        double maxMs = MaxDelay.TotalMilliseconds;

        lock (_stateLock)
        {
            double delayMs = Strategy switch
            {
                JitterStrategy.None => capMs,
                JitterStrategy.Full => _random.NextDouble() * capMs,
                JitterStrategy.Equal => (capMs * 0.5) + (_random.NextDouble() * capMs * 0.5),
                JitterStrategy.Decorrelated => ComputeDecorrelatedMs(baseMs, maxMs),
                _ => capMs
            };

            delayMs = Math.Clamp(delayMs, 0.0, maxMs);
            return TimeSpan.FromMilliseconds(delayMs);
        }
    }

    public IReadOnlyList<TimeSpan> ComputeSchedule(int attemptCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(attemptCount);

        var schedule = new TimeSpan[attemptCount];
        for (int i = 0; i < attemptCount; i++)
        {
            schedule[i] = NextDelay(i);
        }

        return schedule;
    }

    public void RecordFailure(TimeSpan delayApplied)
    {
        if (delayApplied < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(delayApplied), "Applied delay cannot be negative.");
        }

        lock (_stateLock)
        {
            _totalRetries++;
            _consecutiveFailures++;
            _totalDelayAccumulated += delayApplied;
            _lastDelay = delayApplied;
            if (delayApplied > _peakDelay)
            {
                _peakDelay = delayApplied;
            }
        }
    }

    public void RecordSuccess()
    {
        lock (_stateLock)
        {
            _consecutiveFailures = 0;
            _previousDecorrelatedDelay = BaseDelay;
        }
    }

    public void Reset()
    {
        lock (_stateLock)
        {
            _totalRetries = 0;
            _consecutiveFailures = 0;
            _totalDelayAccumulated = TimeSpan.Zero;
            _lastDelay = TimeSpan.Zero;
            _peakDelay = TimeSpan.Zero;
            _previousDecorrelatedDelay = BaseDelay;
        }
    }

    public static TimeSpan ComputeOverflowSafeCap(
        TimeSpan baseDelay,
        TimeSpan maxDelay,
        double multiplier,
        int attempt)
    {
        if (baseDelay <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(baseDelay), "Base delay must be strictly positive.");
        }

        if (maxDelay < baseDelay)
        {
            throw new ArgumentOutOfRangeException(nameof(maxDelay), "Max delay must be >= base delay.");
        }

        if (double.IsNaN(multiplier) || double.IsInfinity(multiplier) || multiplier < 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(multiplier), "Multiplier must be finite and >= 1.0.");
        }

        ArgumentOutOfRangeException.ThrowIfNegative(attempt);

        int boundedExponent = Math.Min(attempt, MaxExponent);
        double scaled = baseDelay.TotalMilliseconds * Math.Pow(multiplier, boundedExponent);
        double maxMs = maxDelay.TotalMilliseconds;
        if (double.IsNaN(scaled) || double.IsInfinity(scaled) || scaled >= maxMs)
        {
            return maxDelay;
        }

        return TimeSpan.FromMilliseconds(scaled);
    }

    private double ComputeDecorrelatedMs(double baseMs, double maxMs)
    {
        double upperMs = Math.Max(baseMs, _previousDecorrelatedDelay.TotalMilliseconds * 3.0);
        double candidateMs = baseMs + (_random.NextDouble() * (upperMs - baseMs));
        double boundedMs = Math.Min(maxMs, candidateMs);
        _previousDecorrelatedDelay = TimeSpan.FromMilliseconds(boundedMs);
        return boundedMs;
    }
}
