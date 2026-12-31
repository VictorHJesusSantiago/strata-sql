using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Strata.Core.Sdk.Resilience;

public sealed class TransientRetryOptions
{
    public int MaxRetries { get; init; } = 3;

    public TimeSpan BaseDelay { get; init; } = TimeSpan.FromMilliseconds(50);

    public TimeSpan MaxDelay { get; init; } = TimeSpan.FromSeconds(2);

    public double BackoffMultiplier { get; init; } = 2.0;

    public double JitterRatio { get; init; } = 0.2;

    public Func<Exception, bool>? RetryableExceptionPredicate { get; init; }

    public void Validate()
    {
        if (MaxRetries < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxRetries), "MaxRetries cannot be negative.");
        }

        if (BaseDelay < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(BaseDelay), "BaseDelay cannot be negative.");
        }

        if (MaxDelay < BaseDelay)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxDelay), "MaxDelay must be greater than or equal to BaseDelay.");
        }

        if (double.IsNaN(BackoffMultiplier) || double.IsInfinity(BackoffMultiplier) || BackoffMultiplier < 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(BackoffMultiplier), "BackoffMultiplier must be a finite number >= 1.0.");
        }

        if (double.IsNaN(JitterRatio) || double.IsInfinity(JitterRatio) || JitterRatio < 0.0 || JitterRatio > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(JitterRatio), "JitterRatio must be within [0.0, 1.0].");
        }
    }
}

public sealed record RetryAttemptRecord(
    int AttemptNumber,
    TimeSpan DelayBeforeNextAttempt,
    string? ExceptionType,
    string? ErrorMessage,
    bool Succeeded);

public sealed record RetryExecutionResult<T>(
    T Value,
    int TotalAttempts,
    TimeSpan TotalDelay,
    IReadOnlyList<RetryAttemptRecord> AttemptHistory);

public sealed class TransientRetryExecutor
{
    private static readonly string[] TransientMessageTokens =
    [
        "deadlock",
        "timeout",
        "timed out",
        "database is locked",
        "busy",
        "temporarily unavailable",
        "too many connections",
        "connection reset",
        "serialization failure"
    ];

    private readonly TransientRetryOptions _options;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayFunc;
    private readonly Func<double> _jitterSample;

    public TransientRetryExecutor(
        TransientRetryOptions? options = null,
        Func<TimeSpan, CancellationToken, Task>? delayFunc = null,
        Func<double>? jitterSample = null)
    {
        _options = options ?? new TransientRetryOptions();
        _options.Validate();
        _delayFunc = delayFunc ?? Task.Delay;
        _jitterSample = jitterSample ?? (() => Random.Shared.NextDouble());
    }

    public TransientRetryOptions Options => _options;

    public async Task<T> ExecuteAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        RetryExecutionResult<T> result = await ExecuteWithDetailsAsync(operation, cancellationToken).ConfigureAwait(false);
        return result.Value;
    }

    public async Task ExecuteAsync(
        Func<CancellationToken, Task> operation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        await ExecuteWithDetailsAsync(
            async ct =>
            {
                await operation(ct).ConfigureAwait(false);
                return true;
            },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<RetryExecutionResult<T>> ExecuteWithDetailsAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        var history = new List<RetryAttemptRecord>(_options.MaxRetries + 1);
        TimeSpan totalDelay = TimeSpan.Zero;

        for (int attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                T value = await operation(cancellationToken).ConfigureAwait(false);
                history.Add(new RetryAttemptRecord(attempt, TimeSpan.Zero, null, null, true));
                return new RetryExecutionResult<T>(value, attempt, totalDelay, history);
            }
            catch (Exception ex) when (attempt <= _options.MaxRetries && ShouldRetry(ex, cancellationToken))
            {
                TimeSpan delay = ComputeBackoffDelay(attempt - 1);
                history.Add(new RetryAttemptRecord(attempt, delay, ex.GetType().Name, ex.Message, false));
                totalDelay += delay;
                if (delay > TimeSpan.Zero)
                {
                    await _delayFunc(delay, cancellationToken).ConfigureAwait(false);
                }
            }
        }
    }

    public RetryExecutionResult<T> ExecuteWithDetails<T>(
        Func<T> operation,
        Action<TimeSpan>? waitAction = null)
    {
        ArgumentNullException.ThrowIfNull(operation);
        var history = new List<RetryAttemptRecord>(_options.MaxRetries + 1);
        TimeSpan totalDelay = TimeSpan.Zero;
        Action<TimeSpan> wait = waitAction ?? (delay => Thread.Sleep(delay));

        for (int attempt = 1; ; attempt++)
        {
            try
            {
                T value = operation();
                history.Add(new RetryAttemptRecord(attempt, TimeSpan.Zero, null, null, true));
                return new RetryExecutionResult<T>(value, attempt, totalDelay, history);
            }
            catch (Exception ex) when (attempt <= _options.MaxRetries && ShouldRetry(ex, CancellationToken.None))
            {
                TimeSpan delay = ComputeBackoffDelay(attempt - 1);
                history.Add(new RetryAttemptRecord(attempt, delay, ex.GetType().Name, ex.Message, false));
                totalDelay += delay;
                if (delay > TimeSpan.Zero)
                {
                    wait(delay);
                }
            }
        }
    }

    public TimeSpan ComputeBackoffDelay(int retryIndex)
    {
        if (retryIndex < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(retryIndex), "retryIndex cannot be negative.");
        }

        if (_options.BaseDelay == TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }

        double scaledMs = _options.BaseDelay.TotalMilliseconds * Math.Pow(_options.BackoffMultiplier, retryIndex);
        double clampedMs = Math.Min(scaledMs, _options.MaxDelay.TotalMilliseconds);

        if (_options.JitterRatio > 0.0)
        {
            double sample = Math.Clamp(_jitterSample(), 0.0, 1.0);
            double offset = ((sample * 2.0) - 1.0) * _options.JitterRatio;
            clampedMs *= 1.0 + offset;
        }

        double finalMs = Math.Clamp(clampedMs, 0.0, _options.MaxDelay.TotalMilliseconds);
        return TimeSpan.FromMilliseconds(finalMs);
    }

    public bool ShouldRetry(Exception exception, CancellationToken callerToken)
    {
        ArgumentNullException.ThrowIfNull(exception);
        if (callerToken.IsCancellationRequested)
        {
            return false;
        }

        Func<Exception, bool> predicate = _options.RetryableExceptionPredicate ?? DefaultIsTransient;
        return predicate(exception);
    }

    public static bool DefaultIsTransient(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var visited = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        var stack = new Stack<Exception>();
        stack.Push(exception);

        while (stack.Count > 0)
        {
            Exception current = stack.Pop();
            if (!visited.Add(current))
            {
                continue;
            }

            if (current is TimeoutException or IOException)
            {
                return true;
            }

            if (!string.IsNullOrEmpty(current.Message))
            {
                foreach (string token in TransientMessageTokens)
                {
                    if (current.Message.Contains(token, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }

            if (current is AggregateException aggregate)
            {
                foreach (Exception inner in aggregate.InnerExceptions)
                {
                    stack.Push(inner);
                }
            }
            else if (current.InnerException is not null)
            {
                stack.Push(current.InnerException);
            }
        }

        return false;
    }
}
