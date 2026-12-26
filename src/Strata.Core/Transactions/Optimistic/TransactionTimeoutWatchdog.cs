using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using Strata.Core.Storage;

namespace Strata.Core.Transactions.Optimistic;

public enum TxExecutionPhase : byte
{
    IdleInTransaction = 1,
    ExecutingStatement = 2,
    Validating = 3,
    Committing = 4
}

public enum TimeoutBreachKind : byte
{
    TransactionLifetimeExceeded = 1,
    IdleInTransactionExceeded = 2,
    StatementTimeoutExceeded = 3,
    ValidationTimeoutExceeded = 4
}

public enum WatchdogEnforcementAction : byte
{
    None = 0,
    CancelStatement = 1,
    AbortValidation = 2,
    KillTransaction = 3
}

public sealed record TransactionTimeoutBudget
{
    public TransactionTimeoutBudget(
        TimeSpan? transactionTimeout,
        TimeSpan? idleInTransactionTimeout,
        TimeSpan? statementTimeout,
        TimeSpan? validationTimeout = null)
    {
        ValidatePositiveIfPresent(transactionTimeout, nameof(transactionTimeout));
        ValidatePositiveIfPresent(idleInTransactionTimeout, nameof(idleInTransactionTimeout));
        ValidatePositiveIfPresent(statementTimeout, nameof(statementTimeout));
        ValidatePositiveIfPresent(validationTimeout, nameof(validationTimeout));

        TransactionTimeout = transactionTimeout;
        IdleInTransactionTimeout = idleInTransactionTimeout;
        StatementTimeout = statementTimeout;
        ValidationTimeout = validationTimeout;
    }

    public TimeSpan? TransactionTimeout { get; }
    public TimeSpan? IdleInTransactionTimeout { get; }
    public TimeSpan? StatementTimeout { get; }
    public TimeSpan? ValidationTimeout { get; }

    private static void ValidatePositiveIfPresent(TimeSpan? value, string paramName)
    {
        if (value.HasValue && value.Value <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(paramName, "Timeout duration must be positive when specified.");
        }
    }
}

public sealed record TrackedTransactionInfo(
    long TransactionId,
    string SessionTag,
    bool IsReadOnly,
    TxExecutionPhase Phase,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset LastActivityUtc,
    DateTimeOffset? CurrentStatementStartedAtUtc,
    string? CurrentStatementTag,
    int StatementCount,
    TransactionTimeoutBudget EffectiveBudget);

public sealed record TimeoutViolationRecord(
    long TransactionId,
    string SessionTag,
    TimeoutBreachKind BreachKind,
    WatchdogEnforcementAction ActionTaken,
    DateTimeOffset DetectedAtUtc,
    TimeSpan Elapsed,
    TimeSpan ConfiguredLimit,
    string? StatementTag);

public sealed record TimeoutApproachingWarning(
    long TransactionId,
    TimeoutBreachKind NearestLimitKind,
    TimeSpan Elapsed,
    TimeSpan ConfiguredLimit,
    double UtilizationRatio);

public sealed record WatchdogMetricsSnapshot(
    int ActiveCount,
    int TrackedKilledCount,
    int RecentViolationCount,
    long TotalRegistered,
    long TotalCompletedNormally,
    long TotalViolationsDetected,
    long TotalTransactionsKilled,
    long TotalStatementsCancelled,
    TimeSpan MaxObservedCompletedDuration);

/// <summary>
/// Tracks active transactions against transaction-lifetime, idle-in-transaction,
/// statement, and validation timeout budgets, enforcing cancellations and kills on breach.
/// </summary>
public sealed class TransactionTimeoutWatchdog
{
    private sealed class TrackedEntry
    {
        public TrackedEntry(
            long transactionId,
            string sessionTag,
            bool isReadOnly,
            DateTimeOffset startedAtUtc,
            TransactionTimeoutBudget effectiveBudget)
        {
            TransactionId = transactionId;
            SessionTag = sessionTag;
            IsReadOnly = isReadOnly;
            StartedAtUtc = startedAtUtc;
            LastActivityUtc = startedAtUtc;
            EffectiveBudget = effectiveBudget;
            Phase = TxExecutionPhase.IdleInTransaction;
        }

        public long TransactionId { get; }
        public string SessionTag { get; }
        public bool IsReadOnly { get; }
        public DateTimeOffset StartedAtUtc { get; }
        public DateTimeOffset LastActivityUtc { get; set; }
        public DateTimeOffset? CurrentStatementStartedAtUtc { get; set; }
        public DateTimeOffset? ValidationStartedAtUtc { get; set; }
        public string? CurrentStatementTag { get; set; }
        public int StatementCount { get; set; }
        public TxExecutionPhase Phase { get; set; }
        public TransactionTimeoutBudget EffectiveBudget { get; }

        public TrackedTransactionInfo ToInfo()
        {
            return new TrackedTransactionInfo(
                TransactionId,
                SessionTag,
                IsReadOnly,
                Phase,
                StartedAtUtc,
                LastActivityUtc,
                CurrentStatementStartedAtUtc,
                CurrentStatementTag,
                StatementCount,
                EffectiveBudget);
        }
    }

    private readonly object _sync = new();
    private readonly TransactionTimeoutBudget _defaultBudget;
    private readonly Func<DateTimeOffset> _clock;
    private readonly bool _killTransactionOnStatementTimeout;
    private readonly bool _autoEvictKilledTransactions;
    private readonly int _maxViolationHistory;

    private readonly Dictionary<long, TrackedEntry> _active = new();
    private readonly Dictionary<long, TimeoutViolationRecord> _killed = new();
    private readonly Queue<long> _killedOrder = new();
    private readonly Queue<TimeoutViolationRecord> _violationHistory = new();

    private long _totalRegistered;
    private long _totalCompletedNormally;
    private long _totalViolationsDetected;
    private long _totalTransactionsKilled;
    private long _totalStatementsCancelled;
    private TimeSpan _maxObservedCompletedDuration;

    public TransactionTimeoutWatchdog(
        TransactionTimeoutBudget? defaultBudget = null,
        Func<DateTimeOffset>? clock = null,
        bool killTransactionOnStatementTimeout = false,
        bool autoEvictKilledTransactions = true,
        int maxViolationHistory = 512)
    {
        if (maxViolationHistory < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxViolationHistory),
                "Maximum violation history must be >= 1.");
        }

        _defaultBudget = defaultBudget ?? new TransactionTimeoutBudget(
            transactionTimeout: TimeSpan.FromMinutes(5),
            idleInTransactionTimeout: TimeSpan.FromSeconds(30),
            statementTimeout: TimeSpan.FromSeconds(60),
            validationTimeout: TimeSpan.FromSeconds(10));
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _killTransactionOnStatementTimeout = killTransactionOnStatementTimeout;
        _autoEvictKilledTransactions = autoEvictKilledTransactions;
        _maxViolationHistory = maxViolationHistory;
    }

    public TransactionTimeoutBudget DefaultBudget => _defaultBudget;

    public TrackedTransactionInfo RegisterTransaction(
        long txId,
        TransactionTimeoutBudget? budgetOverride = null,
        string? sessionTag = null,
        bool isReadOnly = false)
    {
        if (txId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(txId), "TransactionId must be positive.");
        }

        TransactionTimeoutBudget effective = budgetOverride ?? _defaultBudget;
        string normalizedTag = string.IsNullOrWhiteSpace(sessionTag) ? $"tx-{txId}" : sessionTag.Trim();

        lock (_sync)
        {
            if (_active.ContainsKey(txId))
            {
                throw new InvalidOperationException($"Transaction T{txId} is already registered in watchdog.");
            }
            if (_killed.ContainsKey(txId))
            {
                throw new StrataStorageException(
                    "ST4104",
                    $"Transaction T{txId} was previously terminated by watchdog and cannot be re-registered.");
            }

            DateTimeOffset now = _clock();
            TrackedEntry entry = new(txId, normalizedTag, isReadOnly, now, effective);
            _active[txId] = entry;
            _totalRegistered += 1;
            return entry.ToInfo();
        }
    }

    public void BeginStatement(long txId, string? statementTag = null)
    {
        lock (_sync)
        {
            TrackedEntry entry = GetActiveEntryOrThrow(txId);
            if (entry.Phase == TxExecutionPhase.ExecutingStatement)
            {
                throw new InvalidOperationException(
                    $"Transaction T{txId} already has an active statement '{entry.CurrentStatementTag}'.");
            }

            DateTimeOffset now = _clock();
            entry.Phase = TxExecutionPhase.ExecutingStatement;
            entry.CurrentStatementStartedAtUtc = now;
            entry.CurrentStatementTag = string.IsNullOrWhiteSpace(statementTag) ? "stmt" : statementTag.Trim();
            entry.LastActivityUtc = now;
            entry.ValidationStartedAtUtc = null;
            entry.StatementCount += 1;
        }
    }

    public void EndStatement(long txId)
    {
        lock (_sync)
        {
            TrackedEntry entry = GetActiveEntryOrThrow(txId);
            if (entry.Phase != TxExecutionPhase.ExecutingStatement)
            {
                throw new InvalidOperationException(
                    $"Transaction T{txId} is not currently executing a statement (phase: {entry.Phase}).");
            }

            entry.Phase = TxExecutionPhase.IdleInTransaction;
            entry.CurrentStatementStartedAtUtc = null;
            entry.CurrentStatementTag = null;
            entry.LastActivityUtc = _clock();
        }
    }

    public void TransitionPhase(long txId, TxExecutionPhase newPhase)
    {
        if (!Enum.IsDefined(newPhase))
        {
            throw new ArgumentOutOfRangeException(nameof(newPhase), $"Unknown execution phase: {newPhase}.");
        }

        lock (_sync)
        {
            TrackedEntry entry = GetActiveEntryOrThrow(txId);
            DateTimeOffset now = _clock();
            entry.Phase = newPhase;
            entry.LastActivityUtc = now;

            if (newPhase == TxExecutionPhase.Validating)
            {
                entry.ValidationStartedAtUtc = now;
                entry.CurrentStatementStartedAtUtc = null;
                entry.CurrentStatementTag = null;
            }
            else if (newPhase == TxExecutionPhase.ExecutingStatement)
            {
                entry.CurrentStatementStartedAtUtc ??= now;
                entry.ValidationStartedAtUtc = null;
            }
            else
            {
                entry.ValidationStartedAtUtc = null;
                if (newPhase != TxExecutionPhase.Committing)
                {
                    entry.CurrentStatementStartedAtUtc = null;
                    entry.CurrentStatementTag = null;
                }
            }
        }
    }

    public void RecordHeartbeat(long txId)
    {
        lock (_sync)
        {
            TrackedEntry entry = GetActiveEntryOrThrow(txId);
            entry.LastActivityUtc = _clock();
        }
    }

    public TimeSpan CompleteTransaction(long txId)
    {
        if (!TryCompleteTransaction(txId, out TimeSpan elapsed))
        {
            lock (_sync)
            {
                if (_killed.TryGetValue(txId, out TimeoutViolationRecord? kill))
                {
                    throw new StrataStorageException(
                        "ST4104",
                        $"Transaction T{txId} was terminated by watchdog ({kill.BreachKind}).");
                }
            }
            throw new StrataStorageException("ST4103", $"Transaction T{txId} is not tracked by watchdog.");
        }
        return elapsed;
    }

    public bool TryCompleteTransaction(long txId, out TimeSpan elapsed)
    {
        if (txId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(txId), "TransactionId must be positive.");
        }

        lock (_sync)
        {
            if (!_active.Remove(txId, out TrackedEntry? entry))
            {
                elapsed = TimeSpan.Zero;
                return false;
            }

            elapsed = NonNegativeElapsed(_clock() - entry.StartedAtUtc);
            _totalCompletedNormally += 1;
            if (elapsed > _maxObservedCompletedDuration)
            {
                _maxObservedCompletedDuration = elapsed;
            }
            return true;
        }
    }

    public TimeoutViolationRecord? EvaluateTransaction(long txId)
    {
        if (txId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(txId), "TransactionId must be positive.");
        }

        lock (_sync)
        {
            if (_killed.TryGetValue(txId, out TimeoutViolationRecord? priorKill))
            {
                return priorKill;
            }
            if (!_active.TryGetValue(txId, out TrackedEntry? entry))
            {
                return null;
            }
            return CheckBreach(entry, _clock());
        }
    }

    public void EnsureWithinBudgetOrThrow(long txId)
    {
        lock (_sync)
        {
            if (_killed.TryGetValue(txId, out TimeoutViolationRecord? priorKill))
            {
                throw new StrataStorageException(
                    "ST4104",
                    $"Transaction T{txId} was killed by watchdog due to {priorKill.BreachKind} ({priorKill.Elapsed.TotalMilliseconds:F0}ms >= {priorKill.ConfiguredLimit.TotalMilliseconds:F0}ms).");
            }

            TrackedEntry entry = GetActiveEntryOrThrow(txId);
            DateTimeOffset now = _clock();
            TimeoutViolationRecord? violation = CheckBreach(entry, now);
            if (violation is not null)
            {
                ApplyEnforcementUnsafe(entry, violation);
                throw new StrataStorageException(
                    "ST4104",
                    $"Transaction T{txId} breached {violation.BreachKind} ({violation.Elapsed.TotalMilliseconds:F0}ms >= {violation.ConfiguredLimit.TotalMilliseconds:F0}ms).");
            }
        }
    }

    public IReadOnlyList<TimeoutViolationRecord> SweepExpiredTransactions()
    {
        lock (_sync)
        {
            DateTimeOffset now = _clock();
            List<TimeoutViolationRecord> violations = new();

            foreach (TrackedEntry entry in _active.Values.OrderBy(static e => e.TransactionId).ToList())
            {
                if (_killed.ContainsKey(entry.TransactionId))
                {
                    continue;
                }
                TimeoutViolationRecord? violation = CheckBreach(entry, now);
                if (violation is null)
                {
                    continue;
                }

                ApplyEnforcementUnsafe(entry, violation);
                violations.Add(violation);
            }

            return violations;
        }
    }

    public IReadOnlyList<TimeoutApproachingWarning> FindApproachingTimeouts(double warningThresholdRatio = 0.80)
    {
        if (double.IsNaN(warningThresholdRatio) || warningThresholdRatio <= 0.0 || warningThresholdRatio > 1.0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(warningThresholdRatio),
                "Warning threshold ratio must be in (0.0, 1.0].");
        }

        lock (_sync)
        {
            DateTimeOffset now = _clock();
            List<TimeoutApproachingWarning> warnings = new();

            foreach (TrackedEntry entry in _active.Values)
            {
                TimeoutApproachingWarning? highest = ComputeHighestUtilization(entry, now);
                if (highest is not null && highest.UtilizationRatio >= warningThresholdRatio)
                {
                    warnings.Add(highest);
                }
            }

            return warnings
                .OrderByDescending(static w => w.UtilizationRatio)
                .ThenBy(static w => w.TransactionId)
                .ToList();
        }
    }

    public bool TryGetActiveTransaction(long txId, [NotNullWhen(true)] out TrackedTransactionInfo? info)
    {
        if (txId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(txId), "TransactionId must be positive.");
        }

        lock (_sync)
        {
            if (_active.TryGetValue(txId, out TrackedEntry? entry))
            {
                info = entry.ToInfo();
                return true;
            }
            info = null;
            return false;
        }
    }

    public bool WasKilledByWatchdog(long txId, [NotNullWhen(true)] out TimeoutViolationRecord? violation)
    {
        if (txId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(txId), "TransactionId must be positive.");
        }

        lock (_sync)
        {
            return _killed.TryGetValue(txId, out violation);
        }
    }

    public IReadOnlyList<TrackedTransactionInfo> GetActiveTransactions()
    {
        lock (_sync)
        {
            return _active.Values
                .OrderBy(static e => e.TransactionId)
                .Select(static e => e.ToInfo())
                .ToList();
        }
    }

    public IReadOnlyList<TimeoutViolationRecord> GetRecentViolations()
    {
        lock (_sync)
        {
            return _violationHistory.ToArray();
        }
    }

    public WatchdogMetricsSnapshot GetMetrics()
    {
        lock (_sync)
        {
            return new WatchdogMetricsSnapshot(
                _active.Count,
                _killed.Count,
                _violationHistory.Count,
                _totalRegistered,
                _totalCompletedNormally,
                _totalViolationsDetected,
                _totalTransactionsKilled,
                _totalStatementsCancelled,
                _maxObservedCompletedDuration);
        }
    }

    private TrackedEntry GetActiveEntryOrThrow(long txId)
    {
        if (txId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(txId), "TransactionId must be positive.");
        }
        if (_killed.TryGetValue(txId, out TimeoutViolationRecord? kill))
        {
            throw new StrataStorageException(
                "ST4104",
                $"Transaction T{txId} was already terminated by watchdog ({kill.BreachKind}).");
        }
        if (!_active.TryGetValue(txId, out TrackedEntry? entry))
        {
            throw new StrataStorageException("ST4103", $"Transaction T{txId} is not registered in watchdog.");
        }
        return entry;
    }

    private TimeoutViolationRecord? CheckBreach(TrackedEntry entry, DateTimeOffset now)
    {
        TransactionTimeoutBudget budget = entry.EffectiveBudget;

        if (budget.TransactionTimeout.HasValue)
        {
            TimeSpan lifeElapsed = NonNegativeElapsed(now - entry.StartedAtUtc);
            if (lifeElapsed >= budget.TransactionTimeout.Value)
            {
                return new TimeoutViolationRecord(
                    entry.TransactionId,
                    entry.SessionTag,
                    TimeoutBreachKind.TransactionLifetimeExceeded,
                    WatchdogEnforcementAction.KillTransaction,
                    now,
                    lifeElapsed,
                    budget.TransactionTimeout.Value,
                    entry.CurrentStatementTag);
            }
        }

        if (entry.Phase == TxExecutionPhase.Validating
            && entry.ValidationStartedAtUtc.HasValue
            && budget.ValidationTimeout.HasValue)
        {
            TimeSpan valElapsed = NonNegativeElapsed(now - entry.ValidationStartedAtUtc.Value);
            if (valElapsed >= budget.ValidationTimeout.Value)
            {
                return new TimeoutViolationRecord(
                    entry.TransactionId,
                    entry.SessionTag,
                    TimeoutBreachKind.ValidationTimeoutExceeded,
                    WatchdogEnforcementAction.AbortValidation,
                    now,
                    valElapsed,
                    budget.ValidationTimeout.Value,
                    null);
            }
        }

        if (entry.Phase == TxExecutionPhase.ExecutingStatement
            && entry.CurrentStatementStartedAtUtc.HasValue
            && budget.StatementTimeout.HasValue)
        {
            TimeSpan stmtElapsed = NonNegativeElapsed(now - entry.CurrentStatementStartedAtUtc.Value);
            if (stmtElapsed >= budget.StatementTimeout.Value)
            {
                WatchdogEnforcementAction action = _killTransactionOnStatementTimeout
                    ? WatchdogEnforcementAction.KillTransaction
                    : WatchdogEnforcementAction.CancelStatement;
                return new TimeoutViolationRecord(
                    entry.TransactionId,
                    entry.SessionTag,
                    TimeoutBreachKind.StatementTimeoutExceeded,
                    action,
                    now,
                    stmtElapsed,
                    budget.StatementTimeout.Value,
                    entry.CurrentStatementTag);
            }
        }

        if (entry.Phase == TxExecutionPhase.IdleInTransaction && budget.IdleInTransactionTimeout.HasValue)
        {
            TimeSpan idleElapsed = NonNegativeElapsed(now - entry.LastActivityUtc);
            if (idleElapsed >= budget.IdleInTransactionTimeout.Value)
            {
                return new TimeoutViolationRecord(
                    entry.TransactionId,
                    entry.SessionTag,
                    TimeoutBreachKind.IdleInTransactionExceeded,
                    WatchdogEnforcementAction.KillTransaction,
                    now,
                    idleElapsed,
                    budget.IdleInTransactionTimeout.Value,
                    null);
            }
        }

        return null;
    }

    private void ApplyEnforcementUnsafe(TrackedEntry entry, TimeoutViolationRecord violation)
    {
        _totalViolationsDetected += 1;
        _violationHistory.Enqueue(violation);
        while (_violationHistory.Count > _maxViolationHistory)
        {
            _violationHistory.Dequeue();
        }

        if (violation.ActionTaken == WatchdogEnforcementAction.KillTransaction)
        {
            _totalTransactionsKilled += 1;
            _killed[entry.TransactionId] = violation;
            _killedOrder.Enqueue(entry.TransactionId);
            while (_killedOrder.Count > _maxViolationHistory)
            {
                long oldestKilled = _killedOrder.Dequeue();
                _killed.Remove(oldestKilled);
            }
            if (_autoEvictKilledTransactions)
            {
                _active.Remove(entry.TransactionId);
            }
        }
        else if (violation.ActionTaken == WatchdogEnforcementAction.CancelStatement)
        {
            _totalStatementsCancelled += 1;
            entry.Phase = TxExecutionPhase.IdleInTransaction;
            entry.CurrentStatementStartedAtUtc = null;
            entry.CurrentStatementTag = null;
            entry.LastActivityUtc = violation.DetectedAtUtc;
        }
        else if (violation.ActionTaken == WatchdogEnforcementAction.AbortValidation)
        {
            entry.Phase = TxExecutionPhase.IdleInTransaction;
            entry.ValidationStartedAtUtc = null;
            entry.LastActivityUtc = violation.DetectedAtUtc;
        }
    }

    private static TimeoutApproachingWarning? ComputeHighestUtilization(TrackedEntry entry, DateTimeOffset now)
    {
        TransactionTimeoutBudget b = entry.EffectiveBudget;
        TimeoutApproachingWarning? best = null;

        if (b.TransactionTimeout.HasValue)
        {
            best = PickHigher(best, entry.TransactionId, TimeoutBreachKind.TransactionLifetimeExceeded,
                NonNegativeElapsed(now - entry.StartedAtUtc), b.TransactionTimeout.Value);
        }
        if (entry.Phase == TxExecutionPhase.Validating
            && entry.ValidationStartedAtUtc.HasValue
            && b.ValidationTimeout.HasValue)
        {
            best = PickHigher(best, entry.TransactionId, TimeoutBreachKind.ValidationTimeoutExceeded,
                NonNegativeElapsed(now - entry.ValidationStartedAtUtc.Value), b.ValidationTimeout.Value);
        }
        if (entry.Phase == TxExecutionPhase.ExecutingStatement
            && entry.CurrentStatementStartedAtUtc.HasValue
            && b.StatementTimeout.HasValue)
        {
            best = PickHigher(best, entry.TransactionId, TimeoutBreachKind.StatementTimeoutExceeded,
                NonNegativeElapsed(now - entry.CurrentStatementStartedAtUtc.Value), b.StatementTimeout.Value);
        }
        if (entry.Phase == TxExecutionPhase.IdleInTransaction && b.IdleInTransactionTimeout.HasValue)
        {
            best = PickHigher(best, entry.TransactionId, TimeoutBreachKind.IdleInTransactionExceeded,
                NonNegativeElapsed(now - entry.LastActivityUtc), b.IdleInTransactionTimeout.Value);
        }

        return best;
    }

    private static TimeoutApproachingWarning PickHigher(
        TimeoutApproachingWarning? current,
        long txId,
        TimeoutBreachKind kind,
        TimeSpan elapsed,
        TimeSpan limit)
    {
        double ratio = elapsed.TotalMilliseconds / limit.TotalMilliseconds;
        if (current is null || ratio > current.UtilizationRatio)
        {
            return new TimeoutApproachingWarning(txId, kind, elapsed, limit, ratio);
        }
        return current;
    }

    private static TimeSpan NonNegativeElapsed(TimeSpan value) => value < TimeSpan.Zero ? TimeSpan.Zero : value;
}
