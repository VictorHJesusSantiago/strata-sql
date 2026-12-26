using System;
using System.Collections.Generic;

namespace Strata.Core.Transactions.Optimistic;

public enum RetryJitterStrategy : byte
{
    None = 0,
    FullJitter = 1,
    EqualJitter = 2,
    DecorrelatedJitter = 3
}

public enum RetryableFailureReason : byte
{
    SerializationConflict = 1,
    WriteWriteConflict = 2,
    PhantomConflict = 3,
    DeadlockVictim = 4,
    LockWaitTimeout = 5,
    TransactionTimedOut = 6,
    PermanentError = 7
}

public sealed record RetryDecision(
    int AttemptNumber,
    bool ShouldRetry,
    TimeSpan Delay,
    RetryableFailureReason Reason,
    string Explanation,
    double EffectiveMultiplierApplied,
    TimeSpan? RemainingBudgetAfterDelay);

public sealed record RetryScheduleStep(
    int AttemptNumber,
    TimeSpan UnjitteredCapDelay,
    TimeSpan ComputedDelay,
    TimeSpan CumulativeDelay);

public sealed record RetryPolicyMetrics(
    long TotalEvaluations,
    long TotalRetriesGranted,
    long TotalMaxRetriesExhausted,
    long TotalNonRetryableAborts,
    long TotalBudgetExhaustedAborts,
    long TotalSucceededAfterRetry,
    double RollingConflictRate,
    TimeSpan TotalDelayScheduled,
    IReadOnlyDictionary<RetryableFailureReason, long> FailureCountsByReason);

/// <summary>
/// Bounded exponential retry backoff scheduler with deterministic jitter strategies,
/// remaining-budget headroom enforcement, and adaptive contention scaling for OCC conflicts.
/// </summary>
public sealed class RetryBackoffPolicy
{
    private readonly object _sync = new();
    private readonly int _maxRetries;
    private readonly TimeSpan _baseDelay;
    private readonly TimeSpan _maxDelay;
    private readonly double _backoffMultiplier;
    private readonly RetryJitterStrategy _jitterStrategy;
    private readonly TimeSpan _minExecutionHeadroom;
    private readonly bool _adaptiveContentionScaling;

    private readonly Dictionary<RetryableFailureReason, long> _failureCountsByReason = new();
    private ulong _rngState;
    private double _rollingConflictEwma;
    private long _totalEvaluations;
    private long _totalRetriesGranted;
    private long _totalMaxRetriesExhausted;
    private long _totalNonRetryableAborts;
    private long _totalBudgetExhaustedAborts;
    private long _totalSucceededAfterRetry;
    private TimeSpan _totalDelayScheduled;

    public RetryBackoffPolicy(
        int maxRetries = 5,
        TimeSpan? baseDelay = null,
        TimeSpan? maxDelay = null,
        double backoffMultiplier = 2.0,
        RetryJitterStrategy jitterStrategy = RetryJitterStrategy.FullJitter,
        TimeSpan? minExecutionHeadroom = null,
        bool adaptiveContentionScaling = false,
        ulong? deterministicSeed = null)
    {
        TimeSpan resolvedBase = baseDelay ?? TimeSpan.FromMilliseconds(10);
        TimeSpan resolvedMax = maxDelay ?? TimeSpan.FromSeconds(2);
        TimeSpan resolvedHeadroom = minExecutionHeadroom ?? TimeSpan.Zero;

        if (maxRetries < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxRetries), "MaxRetries cannot be negative.");
        }
        if (resolvedBase <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(baseDelay), "BaseDelay must be positive.");
        }
        if (resolvedMax < resolvedBase)
        {
            throw new ArgumentOutOfRangeException(nameof(maxDelay), "MaxDelay must be >= BaseDelay.");
        }
        if (double.IsNaN(backoffMultiplier) || double.IsInfinity(backoffMultiplier) || backoffMultiplier < 1.0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(backoffMultiplier),
                "BackoffMultiplier must be finite and >= 1.0.");
        }
        if (!Enum.IsDefined(jitterStrategy))
        {
            throw new ArgumentOutOfRangeException(nameof(jitterStrategy), $"Unknown jitter strategy: {jitterStrategy}.");
        }
        if (resolvedHeadroom < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(minExecutionHeadroom),
                "MinExecutionHeadroom cannot be negative.");
        }

        _maxRetries = maxRetries;
        _baseDelay = resolvedBase;
        _maxDelay = resolvedMax;
        _backoffMultiplier = backoffMultiplier;
        _jitterStrategy = jitterStrategy;
        _minExecutionHeadroom = resolvedHeadroom;
        _adaptiveContentionScaling = adaptiveContentionScaling;
        _rngState = deterministicSeed.HasValue && deterministicSeed.Value != 0UL
            ? deterministicSeed.Value
            : 0x9E3779B97F4A7C15UL;
    }

    public int MaxRetries => _maxRetries;
    public TimeSpan BaseDelay => _baseDelay;
    public TimeSpan MaxDelay => _maxDelay;
    public double BackoffMultiplier => _backoffMultiplier;
    public RetryJitterStrategy JitterStrategy => _jitterStrategy;
    public TimeSpan MinExecutionHeadroom => _minExecutionHeadroom;
    public bool AdaptiveContentionScaling => _adaptiveContentionScaling;

    public static bool IsRetryableReason(RetryableFailureReason reason)
    {
        return reason switch
        {
            RetryableFailureReason.SerializationConflict => true,
            RetryableFailureReason.WriteWriteConflict => true,
            RetryableFailureReason.PhantomConflict => true,
            RetryableFailureReason.DeadlockVictim => true,
            RetryableFailureReason.LockWaitTimeout => true,
            RetryableFailureReason.TransactionTimedOut => false,
            RetryableFailureReason.PermanentError => false,
            _ => false
        };
    }

    public RetryDecision EvaluateRetry(
        int failedAttemptNumber,
        RetryableFailureReason reason,
        TimeSpan? remainingBudget = null,
        TimeSpan? previousDelay = null)
    {
        if (failedAttemptNumber < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(failedAttemptNumber),
                "Failed attempt number must be >= 1.");
        }
        if (!Enum.IsDefined(reason))
        {
            throw new ArgumentOutOfRangeException(nameof(reason), $"Unknown failure reason: {reason}.");
        }
        if (previousDelay.HasValue && previousDelay.Value < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(previousDelay), "Previous delay cannot be negative.");
        }

        lock (_sync)
        {
            _totalEvaluations += 1;
            double contentionFactor = ComputeContentionMultiplierUnsafe();
            RetryDecision decision = EvaluateRetryCore(
                failedAttemptNumber,
                reason,
                remainingBudget,
                previousDelay,
                contentionFactor,
                ref _rngState);

            if (decision.ShouldRetry)
            {
                _totalRetriesGranted += 1;
                _totalDelayScheduled += decision.Delay;
            }
            else if (!IsRetryableReason(reason))
            {
                _totalNonRetryableAborts += 1;
            }
            else if (failedAttemptNumber > _maxRetries)
            {
                _totalMaxRetriesExhausted += 1;
            }
            else
            {
                _totalBudgetExhaustedAborts += 1;
            }

            return decision;
        }
    }

    public void RecordAttemptOutcome(bool succeeded, RetryableFailureReason? failureReason = null, bool wasRetryAttempt = false)
    {
        if (failureReason.HasValue && !Enum.IsDefined(failureReason.Value))
        {
            throw new ArgumentOutOfRangeException(
                nameof(failureReason),
                $"Unknown failure reason: {failureReason.Value}.");
        }

        lock (_sync)
        {
            double sample = succeeded ? 0.0 : 1.0;
            _rollingConflictEwma = (_rollingConflictEwma * 0.80) + (sample * 0.20);
            if (!succeeded && failureReason.HasValue)
            {
                _failureCountsByReason.TryGetValue(failureReason.Value, out long count);
                _failureCountsByReason[failureReason.Value] = count + 1;
            }
            if (succeeded && wasRetryAttempt)
            {
                _totalSucceededAfterRetry += 1;
            }
        }
    }

    public IReadOnlyList<RetryScheduleStep> BuildProjectedSchedule(
        RetryableFailureReason reason = RetryableFailureReason.SerializationConflict,
        TimeSpan? totalBudget = null)
    {
        if (!Enum.IsDefined(reason))
        {
            throw new ArgumentOutOfRangeException(nameof(reason), $"Unknown failure reason: {reason}.");
        }
        if (!IsRetryableReason(reason) || _maxRetries == 0)
        {
            return Array.Empty<RetryScheduleStep>();
        }

        ulong simRng;
        double contentionFactor;
        lock (_sync)
        {
            simRng = _rngState;
            contentionFactor = ComputeContentionMultiplierUnsafe();
        }

        List<RetryScheduleStep> steps = new(_maxRetries);
        TimeSpan? remaining = totalBudget;
        TimeSpan? prevDelay = null;
        TimeSpan cumulative = TimeSpan.Zero;

        for (int attempt = 1; attempt <= _maxRetries; attempt++)
        {
            double capMs = ComputeUnjitteredCapMs(attempt, contentionFactor);
            RetryDecision decision = EvaluateRetryCore(
                attempt,
                reason,
                remaining,
                prevDelay,
                contentionFactor,
                ref simRng);
            if (!decision.ShouldRetry)
            {
                break;
            }

            cumulative += decision.Delay;
            steps.Add(new RetryScheduleStep(
                attempt,
                TimeSpan.FromMilliseconds(Math.Round(capMs, 3)),
                decision.Delay,
                cumulative));

            prevDelay = decision.Delay;
            remaining = decision.RemainingBudgetAfterDelay;
        }

        return steps;
    }

    public RetryPolicyMetrics GetMetrics()
    {
        lock (_sync)
        {
            return new RetryPolicyMetrics(
                _totalEvaluations,
                _totalRetriesGranted,
                _totalMaxRetriesExhausted,
                _totalNonRetryableAborts,
                _totalBudgetExhaustedAborts,
                _totalSucceededAfterRetry,
                _rollingConflictEwma,
                _totalDelayScheduled,
                new Dictionary<RetryableFailureReason, long>(_failureCountsByReason));
        }
    }

    public void ResetMetrics()
    {
        lock (_sync)
        {
            _rollingConflictEwma = 0.0;
            _totalEvaluations = 0;
            _totalRetriesGranted = 0;
            _totalMaxRetriesExhausted = 0;
            _totalNonRetryableAborts = 0;
            _totalBudgetExhaustedAborts = 0;
            _totalSucceededAfterRetry = 0;
            _totalDelayScheduled = TimeSpan.Zero;
            _failureCountsByReason.Clear();
        }
    }

    private RetryDecision EvaluateRetryCore(
        int failedAttemptNumber,
        RetryableFailureReason reason,
        TimeSpan? remainingBudget,
        TimeSpan? previousDelay,
        double contentionFactor,
        ref ulong rngState)
    {
        if (!IsRetryableReason(reason))
        {
            return new RetryDecision(
                failedAttemptNumber,
                ShouldRetry: false,
                TimeSpan.Zero,
                reason,
                $"Failure reason {reason} is not eligible for retry.",
                1.0,
                remainingBudget);
        }

        if (failedAttemptNumber > _maxRetries)
        {
            return new RetryDecision(
                failedAttemptNumber,
                ShouldRetry: false,
                TimeSpan.Zero,
                reason,
                $"Retry limit of {_maxRetries} exhausted at attempt {failedAttemptNumber}.",
                1.0,
                remainingBudget);
        }

        double capMs = ComputeUnjitteredCapMs(failedAttemptNumber, contentionFactor);
        double computedMs = ApplyJitter(capMs, previousDelay, ref rngState);
        TimeSpan delay = TimeSpan.FromMilliseconds(Math.Round(computedMs, 3));
        if (delay > _maxDelay)
        {
            delay = _maxDelay;
        }
        if (delay < TimeSpan.Zero)
        {
            delay = TimeSpan.Zero;
        }

        TimeSpan? remainingAfter = null;
        if (remainingBudget.HasValue)
        {
            TimeSpan usableBudget = remainingBudget.Value - _minExecutionHeadroom;
            if (usableBudget <= TimeSpan.Zero || delay > usableBudget)
            {
                return new RetryDecision(
                    failedAttemptNumber,
                    ShouldRetry: false,
                    TimeSpan.Zero,
                    reason,
                    $"Computed backoff {delay.TotalMilliseconds:F1}ms exceeds usable remaining budget ({Math.Max(0.0, usableBudget.TotalMilliseconds):F1}ms).",
                    contentionFactor,
                    remainingBudget.Value);
            }
            remainingAfter = remainingBudget.Value - delay;
        }

        return new RetryDecision(
            failedAttemptNumber,
            ShouldRetry: true,
            delay,
            reason,
            $"Scheduled retry after {delay.TotalMilliseconds:F1}ms using {_jitterStrategy} for {reason}.",
            contentionFactor,
            remainingAfter);
    }

    private double ComputeContentionMultiplierUnsafe()
    {
        if (!_adaptiveContentionScaling || _rollingConflictEwma <= 0.25)
        {
            return 1.0;
        }
        return 1.0 + Math.Min(3.0, (_rollingConflictEwma - 0.25) * 4.0);
    }

    private double ComputeUnjitteredCapMs(int attemptNumber, double contentionFactor)
    {
        int exponent = Math.Min(attemptNumber - 1, 60);
        double scaled = _baseDelay.TotalMilliseconds * Math.Pow(_backoffMultiplier, exponent) * contentionFactor;
        if (double.IsInfinity(scaled) || double.IsNaN(scaled) || scaled > _maxDelay.TotalMilliseconds)
        {
            return _maxDelay.TotalMilliseconds;
        }
        return scaled;
    }

    private double ApplyJitter(double capMs, TimeSpan? previousDelay, ref ulong rngState)
    {
        switch (_jitterStrategy)
        {
            case RetryJitterStrategy.None:
                return capMs;
            case RetryJitterStrategy.FullJitter:
                return NextUnitDouble(ref rngState) * capMs;
            case RetryJitterStrategy.EqualJitter:
                double half = capMs * 0.5;
                return half + (NextUnitDouble(ref rngState) * half);
            case RetryJitterStrategy.DecorrelatedJitter:
                double prevMs = previousDelay.HasValue && previousDelay.Value > TimeSpan.Zero
                    ? previousDelay.Value.TotalMilliseconds
                    : _baseDelay.TotalMilliseconds;
                double baseMs = _baseDelay.TotalMilliseconds;
                double upper = Math.Min(_maxDelay.TotalMilliseconds, Math.Max(baseMs, prevMs * 3.0));
                return baseMs + (NextUnitDouble(ref rngState) * Math.Max(0.0, upper - baseMs));
            default:
                return capMs;
        }
    }

    private static double NextUnitDouble(ref ulong rngState)
    {
        ulong z = rngState += 0x9E3779B97F4A7C15UL;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        z ^= z >> 31;
        return (z >> 11) * (1.0 / (1UL << 53));
    }
}
