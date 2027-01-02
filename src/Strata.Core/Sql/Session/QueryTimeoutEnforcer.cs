using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Strata.Core.Sql.Session
{
    public enum TimeoutOutcome
    {
        Running,
        Completed,
        TimedOut,
        Canceled
    }

    public sealed record TimeoutSnapshot(
        long ExecutionId,
        string StatementId,
        TimeSpan Elapsed,
        TimeSpan Limit,
        TimeSpan Remaining,
        bool WarningTriggered,
        TimeoutOutcome Outcome);

    public sealed class QueryTimeoutException : TimeoutException
    {
        public QueryTimeoutException(string statementId, TimeSpan elapsed, TimeSpan limit)
            : base($"Query '{statementId}' exceeded timeout of {limit.TotalMilliseconds:F0} ms (elapsed: {elapsed.TotalMilliseconds:F0} ms).")
        {
            StatementId = statementId;
            Elapsed = elapsed;
            Limit = limit;
        }

        public string SqlState => "57014";
        public string StatementId { get; }
        public TimeSpan Elapsed { get; }
        public TimeSpan Limit { get; }
    }

    public sealed class QueryExecutionLease : IDisposable
    {
        private readonly QueryTimeoutEnforcer _owner;
        private readonly CancellationTokenSource _cts;
        private readonly CancellationTokenRegistration _externalRegistration;
        private readonly object _sync = new();
        private TimeoutOutcome _outcome = TimeoutOutcome.Running;
        private TimeSpan _finalElapsed;
        private bool _disposed;

        internal QueryExecutionLease(
            QueryTimeoutEnforcer owner,
            long executionId,
            string statementId,
            DateTimeOffset startedAt,
            TimeSpan limit,
            double warningRatio,
            CancellationToken externalToken)
        {
            _owner = owner;
            ExecutionId = executionId;
            StatementId = statementId;
            StartedAt = startedAt;
            Limit = limit;
            Deadline = startedAt.Add(limit);
            WarningAt = startedAt.Add(TimeSpan.FromTicks((long)(limit.Ticks * warningRatio)));
            _cts = new CancellationTokenSource();
            if (externalToken.CanBeCanceled)
            {
                _externalRegistration = externalToken.Register(() => Cancel());
            }
        }

        public long ExecutionId { get; }
        public string StatementId { get; }
        public DateTimeOffset StartedAt { get; }
        public DateTimeOffset Deadline { get; }
        public DateTimeOffset WarningAt { get; }
        public TimeSpan Limit { get; }
        public CancellationToken CancellationToken => _cts.Token;

        public TimeSpan Elapsed
        {
            get
            {
                lock (_sync)
                {
                    return _outcome == TimeoutOutcome.Running
                        ? _owner.UtcNow - StartedAt
                        : _finalElapsed;
                }
            }
        }

        public TimeSpan Remaining
        {
            get
            {
                var remaining = Limit - Elapsed;
                return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
            }
        }

        public bool IsWarningReached => Elapsed >= WarningAt - StartedAt;

        public bool IsExpired
        {
            get
            {
                lock (_sync)
                {
                    if (_outcome == TimeoutOutcome.TimedOut)
                    {
                        return true;
                    }

                    if (_outcome != TimeoutOutcome.Running)
                    {
                        return false;
                    }

                    var elapsed = _owner.UtcNow - StartedAt;
                    return elapsed >= Limit;
                }
            }
        }

        public TimeoutOutcome Outcome
        {
            get
            {
                lock (_sync)
                {
                    return _outcome;
                }
            }
        }

        public void ThrowIfExpired()
        {
            TimeSpan elapsed;
            CancellationToken token;
            lock (_sync)
            {
                if (_outcome == TimeoutOutcome.Canceled)
                {
                    token = _cts.Token;
                    throw new OperationCanceledException($"Query '{StatementId}' was canceled.", token);
                }

                elapsed = _owner.UtcNow - StartedAt;
                if (_outcome == TimeoutOutcome.Running && elapsed >= Limit)
                {
                    _outcome = TimeoutOutcome.TimedOut;
                    _finalElapsed = elapsed;
                    _cts.Cancel();
                    _owner.RecordFinalization(ExecutionId, TimeoutOutcome.TimedOut, elapsed);
                }

                if (_outcome == TimeoutOutcome.TimedOut)
                {
                    throw new QueryTimeoutException(StatementId, _finalElapsed, Limit);
                }
            }
        }

        public void Complete()
        {
            FinalizeWith(TimeoutOutcome.Completed);
        }

        public void Cancel()
        {
            FinalizeWith(TimeoutOutcome.Canceled);
        }

        internal bool TryExpireIfDue(DateTimeOffset now)
        {
            lock (_sync)
            {
                if (_outcome != TimeoutOutcome.Running)
                {
                    return false;
                }

                var elapsed = now - StartedAt;
                if (elapsed < Limit)
                {
                    return false;
                }

                _outcome = TimeoutOutcome.TimedOut;
                _finalElapsed = elapsed;
                _cts.Cancel();
                _owner.RecordFinalization(ExecutionId, TimeoutOutcome.TimedOut, elapsed);
                return true;
            }
        }

        public TimeoutSnapshot GetSnapshot()
        {
            lock (_sync)
            {
                var elapsed = _outcome == TimeoutOutcome.Running
                    ? _owner.UtcNow - StartedAt
                    : _finalElapsed;
                if (elapsed < TimeSpan.Zero)
                {
                    elapsed = TimeSpan.Zero;
                }

                var remaining = Limit - elapsed;
                if (remaining < TimeSpan.Zero)
                {
                    remaining = TimeSpan.Zero;
                }

                var warning = elapsed >= (WarningAt - StartedAt);
                return new TimeoutSnapshot(ExecutionId, StatementId, elapsed, Limit, remaining, warning, _outcome);
            }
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
            }

            if (Outcome == TimeoutOutcome.Running)
            {
                Complete();
            }

            _externalRegistration.Dispose();
            _cts.Dispose();
        }

        private void FinalizeWith(TimeoutOutcome target)
        {
            TimeSpan elapsed;
            bool shouldNotify = false;
            lock (_sync)
            {
                if (_outcome != TimeoutOutcome.Running)
                {
                    return;
                }

                elapsed = _owner.UtcNow - StartedAt;
                if (elapsed < TimeSpan.Zero)
                {
                    elapsed = TimeSpan.Zero;
                }

                _outcome = target;
                _finalElapsed = elapsed;
                shouldNotify = true;
                if (target == TimeoutOutcome.Canceled || target == TimeoutOutcome.TimedOut)
                {
                    _cts.Cancel();
                }
            }

            if (shouldNotify)
            {
                _owner.RecordFinalization(ExecutionId, target, elapsed);
            }
        }
    }

    public sealed class QueryTimeoutEnforcer
    {
        private readonly TimeProvider _timeProvider;
        private readonly double _warningRatio;
        private readonly object _sync = new();
        private readonly Dictionary<long, QueryExecutionLease> _active = new();
        private long _nextExecutionId;
        private long _totalStarted;
        private long _totalCompleted;
        private long _totalTimedOut;
        private long _totalCanceled;
        private long _totalDurationTicks;

        public QueryTimeoutEnforcer(
            TimeSpan defaultTimeout,
            TimeSpan maxTimeout,
            double warningRatio = 0.8,
            TimeProvider? timeProvider = null)
        {
            if (defaultTimeout <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(defaultTimeout), "Default timeout must be positive.");
            }

            if (maxTimeout <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(maxTimeout), "Max timeout must be positive.");
            }

            if (defaultTimeout > maxTimeout)
            {
                throw new ArgumentException("Default timeout cannot exceed max timeout.", nameof(defaultTimeout));
            }

            if (warningRatio <= 0.0 || warningRatio >= 1.0)
            {
                throw new ArgumentOutOfRangeException(nameof(warningRatio), "Warning ratio must be strictly between 0 and 1.");
            }

            DefaultTimeout = defaultTimeout;
            MaxTimeout = maxTimeout;
            _warningRatio = warningRatio;
            _timeProvider = timeProvider ?? TimeProvider.System;
        }

        public TimeSpan DefaultTimeout { get; }
        public TimeSpan MaxTimeout { get; }
        internal DateTimeOffset UtcNow => _timeProvider.GetUtcNow();

        public long TotalStarted
        {
            get { lock (_sync) { return _totalStarted; } }
        }

        public long TotalCompleted
        {
            get { lock (_sync) { return _totalCompleted; } }
        }

        public long TotalTimedOut
        {
            get { lock (_sync) { return _totalTimedOut; } }
        }

        public long TotalCanceled
        {
            get { lock (_sync) { return _totalCanceled; } }
        }

        public TimeSpan AverageDuration
        {
            get
            {
                lock (_sync)
                {
                    var finished = _totalCompleted + _totalTimedOut + _totalCanceled;
                    return finished == 0
                        ? TimeSpan.Zero
                        : TimeSpan.FromTicks(_totalDurationTicks / finished);
                }
            }
        }

        public TimeSpan ResolveEffectiveTimeout(TimeSpan? requestedTimeout, bool clampToMax = false)
        {
            if (requestedTimeout is null)
            {
                return DefaultTimeout;
            }

            var value = requestedTimeout.Value;
            if (value <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(requestedTimeout), "Requested timeout must be positive.");
            }

            if (value > MaxTimeout)
            {
                if (clampToMax)
                {
                    return MaxTimeout;
                }

                throw new ArgumentOutOfRangeException(
                    nameof(requestedTimeout),
                    $"Requested timeout ({value.TotalMilliseconds:F0} ms) exceeds maximum allowed ({MaxTimeout.TotalMilliseconds:F0} ms).");
            }

            return value;
        }

        public QueryExecutionLease Begin(
            string statementId,
            TimeSpan? requestedTimeout = null,
            CancellationToken externalToken = default,
            bool clampToMax = false)
        {
            if (string.IsNullOrWhiteSpace(statementId))
            {
                throw new ArgumentException("Statement id cannot be empty.", nameof(statementId));
            }

            var effectiveTimeout = ResolveEffectiveTimeout(requestedTimeout, clampToMax);
            var id = Interlocked.Increment(ref _nextExecutionId);
            var lease = new QueryExecutionLease(
                this,
                id,
                statementId.Trim(),
                UtcNow,
                effectiveTimeout,
                _warningRatio,
                externalToken);

            lock (_sync)
            {
                _active[id] = lease;
                _totalStarted++;
            }

            return lease;
        }

        public T Execute<T>(
            string statementId,
            Func<QueryExecutionLease, T> action,
            TimeSpan? requestedTimeout = null,
            CancellationToken externalToken = default,
            bool clampToMax = false)
        {
            ArgumentNullException.ThrowIfNull(action);
            using var lease = Begin(statementId, requestedTimeout, externalToken, clampToMax);
            lease.ThrowIfExpired();
            var result = action(lease);
            lease.ThrowIfExpired();
            lease.Complete();
            return result;
        }

        public IReadOnlyList<TimeoutSnapshot> GetActiveExecutions()
        {
            List<QueryExecutionLease> leases;
            lock (_sync)
            {
                leases = _active.Values.ToList();
            }

            return leases
                .Select(l => l.GetSnapshot())
                .OrderBy(s => s.ExecutionId)
                .ToArray();
        }

        public bool TryGetExecution(long executionId, out TimeoutSnapshot? snapshot)
        {
            QueryExecutionLease? lease;
            lock (_sync)
            {
                _active.TryGetValue(executionId, out lease);
            }

            if (lease is null)
            {
                snapshot = null;
                return false;
            }

            snapshot = lease.GetSnapshot();
            return true;
        }

        public int SweepExpired()
        {
            var now = UtcNow;
            List<QueryExecutionLease> leases;
            lock (_sync)
            {
                leases = _active.Values.ToList();
            }

            var expiredCount = 0;
            foreach (var lease in leases)
            {
                if (lease.TryExpireIfDue(now))
                {
                    expiredCount++;
                }
            }

            return expiredCount;
        }

        internal void RecordFinalization(long executionId, TimeoutOutcome outcome, TimeSpan elapsed)
        {
            lock (_sync)
            {
                _active.Remove(executionId);
                _totalDurationTicks += elapsed.Ticks;
                switch (outcome)
                {
                    case TimeoutOutcome.Completed:
                        _totalCompleted++;
                        break;
                    case TimeoutOutcome.TimedOut:
                        _totalTimedOut++;
                        break;
                    case TimeoutOutcome.Canceled:
                        _totalCanceled++;
                        break;
                }
            }
        }
    }
}
