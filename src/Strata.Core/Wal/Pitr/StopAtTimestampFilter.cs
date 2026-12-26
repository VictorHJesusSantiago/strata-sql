using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Wal.Pitr;

public enum PitrEventKind : byte
{
    Begin = 0,
    DataWrite = 1,
    Prepare = 2,
    Commit = 3,
    Abort = 4,
    Checkpoint = 5,
    RestorePoint = 6
}

public enum RecoveryTargetAction : byte
{
    Pause = 0,
    Promote = 1,
    Shutdown = 2
}

public enum PitrFilterAction : byte
{
    Apply = 0,
    ApplyAndStop = 1,
    StopBeforeRecord = 2,
    IgnoreAfterStop = 3
}

public sealed record PitrLogEvent(
    long Lsn,
    long TransactionId,
    PitrEventKind Kind,
    DateTimeOffset TimestampUtc,
    string? RestorePointName = null);

public sealed record PitrFilterDecision(
    long Lsn,
    PitrFilterAction Action,
    bool ConsistencyReached,
    bool TargetMatched,
    string Reason);

public sealed record PitrFilterSummary(
    int EvaluatedCount,
    int AppliedCount,
    bool Stopped,
    bool TargetMatched,
    bool ConsistencyReached,
    long? StoppedAtLsn,
    DateTimeOffset? StoppedAtTimestampUtc,
    RecoveryTargetAction TargetAction,
    IReadOnlyList<long> UncommittedTransactionsAtStop,
    int ClockSkewWarnings,
    IReadOnlyList<PitrLogEvent> AppliedEvents);

/// <summary>
/// Evaluates sequential WAL events during Point-In-Time Recovery replay against
/// timestamp, LSN, transaction ID, and restore-point boundaries while respecting
/// minimum backup consistency LSN and inclusive/exclusive commit semantics.
/// </summary>
public sealed class StopAtTimestampFilter
{
    private readonly PitrRecoveryTarget _target;
    private readonly long _minimumConsistencyLsn;
    private readonly RecoveryTargetAction _targetAction;
    private readonly bool _stopTimestampAtTransactionBoundaryOnly;

    private readonly HashSet<long> _activeTransactions = new();
    private readonly List<PitrLogEvent> _appliedEvents = new();

    private long _lastSeenLsn = -1;
    private long? _lastAppliedLsn;
    private DateTimeOffset? _lastAppliedTimestampUtc;
    private DateTimeOffset _maxObservedTimestampUtc;
    private bool _hasTimestampSample;
    private bool _consistencyReached;
    private bool _stopped;
    private bool _targetMatched;
    private bool _targetOvershotBeforeConsistency;
    private long? _stoppedAtLsn;
    private DateTimeOffset? _stoppedAtTimestampUtc;
    private int _evaluatedCount;
    private int _clockSkewWarnings;

    public StopAtTimestampFilter(
        PitrRecoveryTarget target,
        long minimumConsistencyLsn = 0,
        RecoveryTargetAction targetAction = RecoveryTargetAction.Promote,
        bool stopTimestampAtTransactionBoundaryOnly = true)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (minimumConsistencyLsn < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(minimumConsistencyLsn),
                "Minimum consistency LSN cannot be negative.");
        }
        if (!Enum.IsDefined(targetAction))
        {
            throw new ArgumentOutOfRangeException(nameof(targetAction), "Unknown recovery target action.");
        }

        if (target.Kind == PitrRecoveryTargetKind.TargetLsn)
        {
            long targetLsn = target.TargetLsn!.Value;
            if (target.Inclusive && targetLsn < minimumConsistencyLsn)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(target),
                    $"Target LSN {targetLsn} cannot be earlier than minimum consistency LSN {minimumConsistencyLsn}.");
            }
            if (!target.Inclusive && targetLsn <= minimumConsistencyLsn)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(target),
                    $"Exclusive target LSN {targetLsn} cannot precede or equal minimum consistency LSN {minimumConsistencyLsn}.");
            }
        }

        _target = target;
        _minimumConsistencyLsn = minimumConsistencyLsn;
        _targetAction = targetAction;
        _stopTimestampAtTransactionBoundaryOnly = stopTimestampAtTransactionBoundaryOnly;
        _consistencyReached = minimumConsistencyLsn == 0;
    }

    public PitrRecoveryTarget Target => _target;
    public long MinimumConsistencyLsn => _minimumConsistencyLsn;
    public RecoveryTargetAction TargetAction => _targetAction;
    public bool StopTimestampAtTransactionBoundaryOnly => _stopTimestampAtTransactionBoundaryOnly;
    public bool ConsistencyReached => _consistencyReached;
    public bool IsStopped => _stopped;
    public bool TargetMatched => _targetMatched;
    public int ClockSkewWarnings => _clockSkewWarnings;

    public void Reset()
    {
        _activeTransactions.Clear();
        _appliedEvents.Clear();
        _lastSeenLsn = -1;
        _lastAppliedLsn = null;
        _lastAppliedTimestampUtc = null;
        _maxObservedTimestampUtc = default;
        _hasTimestampSample = false;
        _consistencyReached = _minimumConsistencyLsn == 0;
        _stopped = false;
        _targetMatched = false;
        _targetOvershotBeforeConsistency = false;
        _stoppedAtLsn = null;
        _stoppedAtTimestampUtc = null;
        _evaluatedCount = 0;
        _clockSkewWarnings = 0;
    }

    public PitrFilterDecision Evaluate(PitrLogEvent logEvent)
    {
        ValidateEvent(logEvent);

        if (_stopped)
        {
            return new PitrFilterDecision(
                logEvent.Lsn,
                PitrFilterAction.IgnoreAfterStop,
                _consistencyReached,
                _targetMatched,
                "Recovery filter already stopped at configured target.");
        }

        _evaluatedCount += 1;
        if (_hasTimestampSample && logEvent.TimestampUtc < _maxObservedTimestampUtc)
        {
            _clockSkewWarnings += 1;
        }
        if (!_hasTimestampSample || logEvent.TimestampUtc > _maxObservedTimestampUtc)
        {
            _maxObservedTimestampUtc = logEvent.TimestampUtc;
            _hasTimestampSample = true;
        }

        _lastSeenLsn = logEvent.Lsn;

        if (!_consistencyReached && logEvent.Lsn < _minimumConsistencyLsn)
        {
            if (WouldStopBeforeConsistency(logEvent))
            {
                _targetOvershotBeforeConsistency = true;
            }

            ApplyInternal(logEvent);
            return new PitrFilterDecision(
                logEvent.Lsn,
                PitrFilterAction.Apply,
                ConsistencyReached: false,
                TargetMatched: false,
                "Applying WAL record before reaching minimum consistency LSN.");
        }

        if (!_consistencyReached && logEvent.Lsn >= _minimumConsistencyLsn)
        {
            _consistencyReached = true;
            if (_targetOvershotBeforeConsistency)
            {
                throw new InvalidOperationException(
                    $"Recovery target {_target.Kind} was already passed before reaching minimum consistency LSN {_minimumConsistencyLsn}.");
            }
        }

        (PitrFilterAction action, bool matched, string reason) = EvaluateAfterConsistency(logEvent);
        if (matched)
        {
            _targetMatched = true;
        }

        if (action == PitrFilterAction.Apply)
        {
            ApplyInternal(logEvent);
            return new PitrFilterDecision(logEvent.Lsn, action, _consistencyReached, _targetMatched, reason);
        }

        if (action == PitrFilterAction.ApplyAndStop)
        {
            ApplyInternal(logEvent);
            _stopped = true;
            _stoppedAtLsn = logEvent.Lsn;
            _stoppedAtTimestampUtc = logEvent.TimestampUtc;
            return new PitrFilterDecision(logEvent.Lsn, action, _consistencyReached, _targetMatched, reason);
        }

        if (_minimumConsistencyLsn > 0
            && (!_lastAppliedLsn.HasValue || _lastAppliedLsn.Value < _minimumConsistencyLsn))
        {
            throw new InvalidOperationException(
                $"Recovery target {_target.Kind} requires stopping before minimum consistency LSN {_minimumConsistencyLsn}.");
        }

        _stopped = true;
        _stoppedAtLsn = _lastAppliedLsn;
        _stoppedAtTimestampUtc = _lastAppliedTimestampUtc;
        return new PitrFilterDecision(logEvent.Lsn, PitrFilterAction.StopBeforeRecord, _consistencyReached, _targetMatched, reason);
    }

    public PitrFilterSummary FilterStream(IEnumerable<PitrLogEvent> events)
    {
        ArgumentNullException.ThrowIfNull(events);

        foreach (PitrLogEvent logEvent in events)
        {
            PitrFilterDecision decision = Evaluate(logEvent);
            if (decision.Action is PitrFilterAction.ApplyAndStop or PitrFilterAction.StopBeforeRecord)
            {
                break;
            }
        }

        return GetSummary();
    }

    public PitrFilterSummary GetSummary()
    {
        long[] uncommitted = _activeTransactions.OrderBy(static id => id).ToArray();
        return new PitrFilterSummary(
            _evaluatedCount,
            _appliedEvents.Count,
            _stopped,
            _targetMatched,
            _consistencyReached,
            _stoppedAtLsn,
            _stoppedAtTimestampUtc,
            _targetAction,
            uncommitted,
            _clockSkewWarnings,
            _appliedEvents.ToArray());
    }

    private void ValidateEvent(PitrLogEvent logEvent)
    {
        ArgumentNullException.ThrowIfNull(logEvent);
        if (logEvent.Lsn < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(logEvent), "Event LSN cannot be negative.");
        }
        if (logEvent.Lsn <= _lastSeenLsn)
        {
            throw new InvalidOperationException(
                $"WAL event LSN {logEvent.Lsn} must be strictly greater than previously seen LSN {_lastSeenLsn}.");
        }
        if (!Enum.IsDefined(logEvent.Kind))
        {
            throw new ArgumentOutOfRangeException(nameof(logEvent), "Unknown WAL event kind.");
        }
        if (logEvent.Kind == PitrEventKind.RestorePoint && string.IsNullOrWhiteSpace(logEvent.RestorePointName))
        {
            throw new ArgumentException("RestorePoint event must carry a non-empty RestorePointName.", nameof(logEvent));
        }
    }

    private bool WouldStopBeforeConsistency(PitrLogEvent logEvent)
    {
        switch (_target.Kind)
        {
            case PitrRecoveryTargetKind.TargetTimestamp:
                if (!IsTimestampStopEligible(logEvent))
                {
                    return false;
                }

                DateTimeOffset targetTs = _target.TargetTimestampUtc!.Value;
                return _target.Inclusive
                    ? logEvent.TimestampUtc > targetTs
                    : logEvent.TimestampUtc >= targetTs;

            case PitrRecoveryTargetKind.TargetTransactionId:
                return logEvent.TransactionId == _target.TargetTransactionId!.Value
                    && logEvent.Kind is PitrEventKind.Commit or PitrEventKind.Abort;

            case PitrRecoveryTargetKind.NamedRestorePoint:
                return logEvent.Kind == PitrEventKind.RestorePoint
                    && string.Equals(logEvent.RestorePointName, _target.RestorePointName, StringComparison.Ordinal);

            default:
                return false;
        }
    }

    private (PitrFilterAction Action, bool Matched, string Reason) EvaluateAfterConsistency(PitrLogEvent logEvent)
    {
        switch (_target.Kind)
        {
            case PitrRecoveryTargetKind.LatestOnTimeline:
                return (PitrFilterAction.Apply, true, "Replaying through latest available WAL record.");

            case PitrRecoveryTargetKind.TargetLsn:
                long targetLsn = _target.TargetLsn!.Value;
                if (_target.Inclusive)
                {
                    if (logEvent.Lsn == targetLsn)
                    {
                        return (PitrFilterAction.ApplyAndStop, true, $"Reached inclusive target LSN {targetLsn}.");
                    }
                    if (logEvent.Lsn > targetLsn)
                    {
                        return (PitrFilterAction.StopBeforeRecord, true, $"Passed inclusive target LSN {targetLsn} at LSN {logEvent.Lsn}.");
                    }
                }
                else if (logEvent.Lsn >= targetLsn)
                {
                    return (PitrFilterAction.StopBeforeRecord, true, $"Reached exclusive target LSN {targetLsn} at LSN {logEvent.Lsn}.");
                }
                return (PitrFilterAction.Apply, false, "Below target LSN.");

            case PitrRecoveryTargetKind.TargetTimestamp:
                if (!IsTimestampStopEligible(logEvent))
                {
                    return (PitrFilterAction.Apply, false, "Record is not a transaction stop boundary.");
                }

                DateTimeOffset targetTs = _target.TargetTimestampUtc!.Value;
                if (_target.Inclusive)
                {
                    if (logEvent.TimestampUtc > targetTs)
                    {
                        return (
                            PitrFilterAction.StopBeforeRecord,
                            true,
                            $"Commit boundary timestamp {logEvent.TimestampUtc:O} exceeds inclusive target {targetTs:O}.");
                    }

                    bool exactMatch = logEvent.TimestampUtc == targetTs;
                    return (PitrFilterAction.Apply, exactMatch, "Within inclusive target timestamp window.");
                }

                if (logEvent.TimestampUtc >= targetTs)
                {
                    return (
                        PitrFilterAction.StopBeforeRecord,
                        true,
                        $"Reached exclusive target timestamp {targetTs:O} at {logEvent.TimestampUtc:O}.");
                }
                return (PitrFilterAction.Apply, false, "Before exclusive target timestamp.");

            case PitrRecoveryTargetKind.TargetTransactionId:
                if (logEvent.TransactionId == _target.TargetTransactionId!.Value
                    && logEvent.Kind is PitrEventKind.Commit or PitrEventKind.Abort)
                {
                    return _target.Inclusive
                        ? (PitrFilterAction.ApplyAndStop, true, $"Reached inclusive transaction {logEvent.TransactionId} completion.")
                        : (PitrFilterAction.StopBeforeRecord, true, $"Reached exclusive transaction {logEvent.TransactionId} completion.");
                }
                return (PitrFilterAction.Apply, false, "Target transaction not yet completed.");

            case PitrRecoveryTargetKind.NamedRestorePoint:
                if (logEvent.Kind == PitrEventKind.RestorePoint
                    && string.Equals(logEvent.RestorePointName, _target.RestorePointName, StringComparison.Ordinal))
                {
                    return _target.Inclusive
                        ? (PitrFilterAction.ApplyAndStop, true, $"Reached inclusive restore point '{_target.RestorePointName}'.")
                        : (PitrFilterAction.StopBeforeRecord, true, $"Reached exclusive restore point '{_target.RestorePointName}'.");
                }
                return (PitrFilterAction.Apply, false, "Named restore point not yet reached.");

            default:
                return (PitrFilterAction.Apply, false, "Default replay.");
        }
    }

    private bool IsTimestampStopEligible(PitrLogEvent logEvent)
    {
        if (!_stopTimestampAtTransactionBoundaryOnly)
        {
            return true;
        }

        return logEvent.Kind is PitrEventKind.Commit or PitrEventKind.Abort or PitrEventKind.RestorePoint;
    }

    private void ApplyInternal(PitrLogEvent logEvent)
    {
        if (logEvent.TransactionId > 0)
        {
            switch (logEvent.Kind)
            {
                case PitrEventKind.Begin:
                    _activeTransactions.Add(logEvent.TransactionId);
                    break;
                case PitrEventKind.Commit:
                case PitrEventKind.Abort:
                    _activeTransactions.Remove(logEvent.TransactionId);
                    break;
            }
        }

        _appliedEvents.Add(logEvent);
        _lastAppliedLsn = logEvent.Lsn;
        _lastAppliedTimestampUtc = logEvent.TimestampUtc;
    }
}
