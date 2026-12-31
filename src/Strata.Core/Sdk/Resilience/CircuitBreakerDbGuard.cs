using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Strata.Core.Sdk.Resilience;

public enum CircuitState
{
    Closed = 0,
    Open = 1,
    HalfOpen = 2
}

public sealed class CircuitBreakerOptions
{
    public int FailureThreshold { get; init; } = 5;

    public int SuccessThreshold { get; init; } = 2;

    public TimeSpan OpenDuration { get; init; } = TimeSpan.FromSeconds(30);

    public int SlidingWindowSize { get; init; } = 20;

    public int MinimumThroughput { get; init; } = 0;

    public double FailureRateThreshold { get; init; } = 0.5;

    public Func<Exception, bool>? ShouldCountException { get; init; }

    public void Validate()
    {
        if (FailureThreshold <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(FailureThreshold), "FailureThreshold must be positive.");
        }

        if (SuccessThreshold <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(SuccessThreshold), "SuccessThreshold must be positive.");
        }

        if (OpenDuration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(OpenDuration), "OpenDuration must be positive.");
        }

        if (SlidingWindowSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(SlidingWindowSize), "SlidingWindowSize must be positive.");
        }

        if (MinimumThroughput < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MinimumThroughput), "MinimumThroughput cannot be negative.");
        }

        if (double.IsNaN(FailureRateThreshold) || FailureRateThreshold <= 0.0 || FailureRateThreshold > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(FailureRateThreshold), "FailureRateThreshold must be within (0.0, 1.0].");
        }
    }
}

public sealed class CircuitBreakerOpenException : InvalidOperationException
{
    public CircuitBreakerOpenException(string message, TimeSpan retryAfter, int consecutiveFailures)
        : base(message)
    {
        RetryAfter = retryAfter;
        ConsecutiveFailures = consecutiveFailures;
    }

    public TimeSpan RetryAfter { get; }

    public int ConsecutiveFailures { get; }
}

public sealed record CircuitStateTransition(
    CircuitState FromState,
    CircuitState ToState,
    DateTimeOffset TimestampUtc,
    string Reason);

public sealed record CircuitBreakerSnapshot(
    CircuitState State,
    int ConsecutiveFailures,
    int ConsecutiveSuccesses,
    long TotalCalls,
    long TotalFailures,
    long TotalRejected,
    DateTimeOffset? OpenedAtUtc,
    IReadOnlyList<CircuitStateTransition> Transitions);

public sealed class CircuitBreakerDbGuard
{
    private readonly object _gate = new();
    private readonly CircuitBreakerOptions _options;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Queue<bool> _recentOutcomes = new();
    private readonly List<CircuitStateTransition> _transitions = new();

    private CircuitState _state = CircuitState.Closed;
    private int _consecutiveFailures;
    private int _consecutiveSuccesses;
    private long _totalCalls;
    private long _totalFailures;
    private long _totalRejected;
    private DateTimeOffset? _openedAtUtc;

    public CircuitBreakerDbGuard(
        CircuitBreakerOptions? options = null,
        Func<DateTimeOffset>? clock = null)
    {
        _options = options ?? new CircuitBreakerOptions();
        _options.Validate();
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public CircuitState CurrentState
    {
        get
        {
            lock (_gate)
            {
                EvaluateHalfOpenTransition(_clock());
                return _state;
            }
        }
    }

    public CircuitBreakerSnapshot GetSnapshot()
    {
        lock (_gate)
        {
            EvaluateHalfOpenTransition(_clock());
            return new CircuitBreakerSnapshot(
                _state,
                _consecutiveFailures,
                _consecutiveSuccesses,
                _totalCalls,
                _totalFailures,
                _totalRejected,
                _openedAtUtc,
                _transitions.ToList());
        }
    }

    public bool TryAcquireExecutionPermit(out TimeSpan retryAfter)
    {
        lock (_gate)
        {
            DateTimeOffset now = _clock();
            EvaluateHalfOpenTransition(now);
            _totalCalls++;

            if (_state == CircuitState.Open)
            {
                _totalRejected++;
                TimeSpan elapsed = _openedAtUtc.HasValue ? now - _openedAtUtc.Value : TimeSpan.Zero;
                TimeSpan remaining = _options.OpenDuration - elapsed;
                retryAfter = remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
                return false;
            }

            retryAfter = TimeSpan.Zero;
            return true;
        }
    }

    public async Task<T> ExecuteAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        if (!TryAcquireExecutionPermit(out TimeSpan retryAfter))
        {
            throw new CircuitBreakerOpenException(
                $"Database circuit breaker is open. Retry after {retryAfter.TotalMilliseconds:F0} ms.",
                retryAfter,
                _consecutiveFailures);
        }

        try
        {
            T result = await operation(cancellationToken).ConfigureAwait(false);
            RecordSuccess();
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            RecordFailure(ex);
            throw;
        }
    }

    public T Execute<T>(Func<T> operation)
    {
        ArgumentNullException.ThrowIfNull(operation);
        if (!TryAcquireExecutionPermit(out TimeSpan retryAfter))
        {
            throw new CircuitBreakerOpenException(
                $"Database circuit breaker is open. Retry after {retryAfter.TotalMilliseconds:F0} ms.",
                retryAfter,
                _consecutiveFailures);
        }

        try
        {
            T result = operation();
            RecordSuccess();
            return result;
        }
        catch (Exception ex)
        {
            RecordFailure(ex);
            throw;
        }
    }

    public void RecordSuccess()
    {
        lock (_gate)
        {
            DateTimeOffset now = _clock();
            EvaluateHalfOpenTransition(now);
            EnqueueOutcome(true);
            _consecutiveFailures = 0;

            if (_state == CircuitState.HalfOpen)
            {
                _consecutiveSuccesses++;
                if (_consecutiveSuccesses >= _options.SuccessThreshold)
                {
                    TransitionTo(CircuitState.Closed, now, "Probe successes met threshold.");
                    _consecutiveSuccesses = 0;
                    _openedAtUtc = null;
                    _recentOutcomes.Clear();
                }
            }
            else if (_state == CircuitState.Closed)
            {
                _consecutiveSuccesses++;
            }
        }
    }

    public void RecordFailure(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        if (_options.ShouldCountException is not null && !_options.ShouldCountException(exception))
        {
            return;
        }

        lock (_gate)
        {
            DateTimeOffset now = _clock();
            EvaluateHalfOpenTransition(now);
            _totalFailures++;
            _consecutiveFailures++;
            _consecutiveSuccesses = 0;
            EnqueueOutcome(false);

            if (_state == CircuitState.HalfOpen)
            {
                TransitionTo(CircuitState.Open, now, $"Half-open probe failed: {exception.GetType().Name}.");
                _openedAtUtc = now;
                return;
            }

            if (_state == CircuitState.Closed && ShouldOpenFromClosedState())
            {
                TransitionTo(CircuitState.Open, now, $"Failure threshold exceeded ({_consecutiveFailures} consecutive).");
                _openedAtUtc = now;
            }
        }
    }

    public void TripOpen(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        lock (_gate)
        {
            DateTimeOffset now = _clock();
            if (_state != CircuitState.Open)
            {
                TransitionTo(CircuitState.Open, now, reason);
            }

            _openedAtUtc = now;
            _consecutiveSuccesses = 0;
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            DateTimeOffset now = _clock();
            if (_state != CircuitState.Closed)
            {
                TransitionTo(CircuitState.Closed, now, "Manual reset.");
            }

            _consecutiveFailures = 0;
            _consecutiveSuccesses = 0;
            _openedAtUtc = null;
            _recentOutcomes.Clear();
        }
    }

    private void EvaluateHalfOpenTransition(DateTimeOffset now)
    {
        if (_state == CircuitState.Open && _openedAtUtc.HasValue)
        {
            if (now - _openedAtUtc.Value >= _options.OpenDuration)
            {
                TransitionTo(CircuitState.HalfOpen, now, "Open duration elapsed.");
                _consecutiveSuccesses = 0;
            }
        }
    }

    private bool ShouldOpenFromClosedState()
    {
        if (_consecutiveFailures >= _options.FailureThreshold)
        {
            return true;
        }

        if (_options.MinimumThroughput > 0 && _recentOutcomes.Count >= _options.MinimumThroughput)
        {
            int failures = _recentOutcomes.Count(static outcome => !outcome);
            double rate = (double)failures / _recentOutcomes.Count;
            return rate >= _options.FailureRateThreshold;
        }

        return false;
    }

    private void EnqueueOutcome(bool succeeded)
    {
        _recentOutcomes.Enqueue(succeeded);
        while (_recentOutcomes.Count > _options.SlidingWindowSize)
        {
            _recentOutcomes.Dequeue();
        }
    }

    private void TransitionTo(CircuitState nextState, DateTimeOffset timestampUtc, string reason)
    {
        CircuitState previous = _state;
        _state = nextState;
        _transitions.Add(new CircuitStateTransition(previous, nextState, timestampUtc, reason));
    }
}
