using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Distributed.Consensus;

public readonly record struct LogPosition(long Term, long Index) : IComparable<LogPosition>
{
    public static readonly LogPosition Empty = new(0, 0);

    public int CompareTo(LogPosition other)
    {
        int termCompare = Term.CompareTo(other.Term);
        return termCompare != 0 ? termCompare : Index.CompareTo(other.Index);
    }

    public bool IsAtLeastAsUpToDateAs(LogPosition other)
    {
        return CompareTo(other) >= 0;
    }
}

public readonly record struct VoteRequest(
    long Term,
    string CandidateId,
    LogPosition LastLog,
    bool IsPreVote = false);

public readonly record struct VoteDecision(
    bool Granted,
    long CurrentTerm,
    bool StepDownRequired,
    string Reason);

public readonly record struct TermVoteRecord(
    long Term,
    string? VotedFor,
    long RecordedAtMs,
    bool WasLeader);

public readonly record struct TermVoteSnapshot(
    long CurrentTerm,
    string? VotedFor,
    IReadOnlyList<TermVoteRecord> History);

public sealed class TermVoteLedger
{
    private readonly int _maxHistoryEntries;
    private readonly List<TermVoteRecord> _history = [];
    private long _currentTerm;
    private string? _votedFor;
    private bool _wasLeaderInCurrentTerm;
    private long _lastRecordedAtMs;

    public TermVoteLedger(int maxHistoryEntries = 128)
    {
        if (maxHistoryEntries <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxHistoryEntries), "History limit must be positive.");
        }

        _maxHistoryEntries = maxHistoryEntries;
    }

    public long CurrentTerm => _currentTerm;
    public string? VotedFor => _votedFor;
    public bool WasLeaderInCurrentTerm => _wasLeaderInCurrentTerm;
    public long LastRecordedAtMs => _lastRecordedAtMs;
    public int HistoryCount => _history.Count;

    public VoteDecision EvaluateVote(VoteRequest request, LogPosition localLastLog, long timestampMs)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.CandidateId);
        ValidateNonNegative(request.Term, nameof(request.Term));
        ValidateLogPosition(request.LastLog, nameof(request.LastLog));
        ValidateLogPosition(localLastLog, nameof(localLastLog));
        ValidateNonNegative(timestampMs, nameof(timestampMs));

        if (request.Term < _currentTerm)
        {
            return new VoteDecision(false, _currentTerm, false, "Candidate term is older than current term.");
        }

        bool stepDown = false;
        if (request.IsPreVote)
        {
            if (request.Term == _currentTerm && _votedFor is not null && !string.Equals(_votedFor, request.CandidateId, StringComparison.Ordinal))
            {
                return new VoteDecision(false, _currentTerm, false, "Already voted for another candidate in current term.");
            }

            if (!request.LastLog.IsAtLeastAsUpToDateAs(localLastLog))
            {
                return new VoteDecision(false, _currentTerm, false, "Candidate log is behind local log.");
            }

            return new VoteDecision(true, _currentTerm, false, "Pre-vote granted.");
        }

        if (request.Term > _currentTerm)
        {
            AdvanceTermInternal(request.Term, votedFor: null, wasLeader: false, timestampMs);
            stepDown = true;
        }

        bool voteAvailable = _votedFor is null || string.Equals(_votedFor, request.CandidateId, StringComparison.Ordinal);
        if (!voteAvailable)
        {
            return new VoteDecision(false, _currentTerm, stepDown, $"Already voted for '{_votedFor}' in term {_currentTerm}.");
        }

        if (!request.LastLog.IsAtLeastAsUpToDateAs(localLastLog))
        {
            return new VoteDecision(false, _currentTerm, stepDown, "Candidate log is less up-to-date than local log.");
        }

        _votedFor = request.CandidateId;
        _lastRecordedAtMs = timestampMs;
        UpsertHistoryRecord(new TermVoteRecord(_currentTerm, _votedFor, timestampMs, _wasLeaderInCurrentTerm));
        return new VoteDecision(true, _currentTerm, stepDown, "Vote granted.");
    }

    public long StartElectionTerm(string selfNodeId, long timestampMs)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(selfNodeId);
        ValidateNonNegative(timestampMs, nameof(timestampMs));

        long nextTerm = checked(_currentTerm + 1);
        AdvanceTermInternal(nextTerm, selfNodeId, wasLeader: false, timestampMs);
        return _currentTerm;
    }

    public bool ObserveHigherTerm(long observedTerm, long timestampMs)
    {
        ValidateNonNegative(observedTerm, nameof(observedTerm));
        ValidateNonNegative(timestampMs, nameof(timestampMs));

        if (observedTerm <= _currentTerm)
        {
            return false;
        }

        AdvanceTermInternal(observedTerm, votedFor: null, wasLeader: false, timestampMs);
        return true;
    }

    public void AdvanceTerm(long newTerm, string? votedFor, long timestampMs)
    {
        ValidateNonNegative(newTerm, nameof(newTerm));
        ValidateNonNegative(timestampMs, nameof(timestampMs));
        if (votedFor is not null && string.IsNullOrWhiteSpace(votedFor))
        {
            throw new ArgumentException("VotedFor must be null or a non-whitespace node identifier.", nameof(votedFor));
        }

        if (newTerm < _currentTerm)
        {
            throw new InvalidOperationException($"Cannot regress term from {_currentTerm} to {newTerm}.");
        }

        if (newTerm == _currentTerm && _votedFor is not null && votedFor is not null &&
            !string.Equals(_votedFor, votedFor, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Cannot change vote in term {_currentTerm} from '{_votedFor}' to '{votedFor}'.");
        }

        if (newTerm > _currentTerm)
        {
            AdvanceTermInternal(newTerm, votedFor, wasLeader: false, timestampMs);
            return;
        }

        if (votedFor is not null)
        {
            _votedFor = votedFor;
            _lastRecordedAtMs = timestampMs;
            UpsertHistoryRecord(new TermVoteRecord(_currentTerm, _votedFor, timestampMs, _wasLeaderInCurrentTerm));
        }
    }

    public void MarkTermAsLeader(long timestampMs)
    {
        ValidateNonNegative(timestampMs, nameof(timestampMs));
        if (_currentTerm == 0)
        {
            throw new InvalidOperationException("Cannot mark term 0 as leader.");
        }

        _wasLeaderInCurrentTerm = true;
        _lastRecordedAtMs = timestampMs;
        UpsertHistoryRecord(new TermVoteRecord(_currentTerm, _votedFor, timestampMs, true));
    }

    public bool HasVotedInTerm(long term)
    {
        return GetVoteForTerm(term) is not null;
    }

    public string? GetVoteForTerm(long term)
    {
        ValidateNonNegative(term, nameof(term));
        if (term == _currentTerm)
        {
            return _votedFor;
        }

        for (int i = _history.Count - 1; i >= 0; i--)
        {
            if (_history[i].Term == term)
            {
                return _history[i].VotedFor;
            }
        }

        return null;
    }

    public TermVoteSnapshot CreateSnapshot()
    {
        return new TermVoteSnapshot(_currentTerm, _votedFor, _history.ToArray());
    }

    public void RestoreFromSnapshot(TermVoteSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot.History);
        ValidateNonNegative(snapshot.CurrentTerm, nameof(snapshot.CurrentTerm));
        if (snapshot.VotedFor is not null && string.IsNullOrWhiteSpace(snapshot.VotedFor))
        {
            throw new ArgumentException("Snapshot VotedFor cannot be whitespace.", nameof(snapshot));
        }

        long previousTerm = -1;
        bool leaderFlag = false;
        foreach (TermVoteRecord record in snapshot.History)
        {
            ValidateNonNegative(record.Term, nameof(snapshot.History));
            if (record.Term <= previousTerm)
            {
                throw new FormatException("Snapshot history terms must be strictly increasing.");
            }

            if (record.Term > snapshot.CurrentTerm)
            {
                throw new FormatException("Snapshot history contains a term greater than CurrentTerm.");
            }

            if (record.Term == snapshot.CurrentTerm)
            {
                if (!string.Equals(record.VotedFor, snapshot.VotedFor, StringComparison.Ordinal))
                {
                    throw new FormatException("Snapshot CurrentTerm record does not match VotedFor.");
                }

                leaderFlag = record.WasLeader;
            }

            previousTerm = record.Term;
        }

        _currentTerm = snapshot.CurrentTerm;
        _votedFor = snapshot.VotedFor;
        _wasLeaderInCurrentTerm = leaderFlag;
        _history.Clear();
        int skip = Math.Max(0, snapshot.History.Count - _maxHistoryEntries);
        for (int i = skip; i < snapshot.History.Count; i++)
        {
            _history.Add(snapshot.History[i]);
        }

        _lastRecordedAtMs = _history.Count > 0 ? _history[^1].RecordedAtMs : 0;
    }

    private void AdvanceTermInternal(long newTerm, string? votedFor, bool wasLeader, long timestampMs)
    {
        _currentTerm = newTerm;
        _votedFor = votedFor;
        _wasLeaderInCurrentTerm = wasLeader;
        _lastRecordedAtMs = timestampMs;
        UpsertHistoryRecord(new TermVoteRecord(newTerm, votedFor, timestampMs, wasLeader));
    }

    private void UpsertHistoryRecord(TermVoteRecord record)
    {
        if (_history.Count > 0 && _history[^1].Term == record.Term)
        {
            _history[^1] = record;
            return;
        }

        _history.Add(record);
        if (_history.Count > _maxHistoryEntries)
        {
            _history.RemoveAt(0);
        }
    }

    private static void ValidateNonNegative(long value, string paramName)
    {
        if (value < 0)
        {
            throw new ArgumentOutOfRangeException(paramName, "Value must be non-negative.");
        }
    }

    private static void ValidateLogPosition(LogPosition position, string paramName)
    {
        if (position.Term < 0 || position.Index < 0)
        {
            throw new ArgumentOutOfRangeException(paramName, "Log position term and index must be non-negative.");
        }
    }
}
