using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Storage;

namespace Strata.Core.Transactions.Distributed;

public enum TwoPhaseParticipantVote : byte
{
    PreparedCommit = 1,
    Abort = 2,
    ReadOnly = 3
}

public enum TwoPhaseCoordinatorState : byte
{
    Active = 1,
    Preparing = 2,
    Committing = 3,
    Aborting = 4,
    Committed = 5,
    Aborted = 6
}

public enum TwoPhaseCommitDecision : byte
{
    Undecided = 0,
    Commit = 1,
    Abort = 2
}

public sealed record CoordinatorLogEntry(
    long SequenceNumber,
    string GlobalTxId,
    TwoPhaseCommitDecision Decision,
    IReadOnlyList<string> Phase2Targets,
    DateTimeOffset LoggedAtUtc);

public sealed record ParticipantVoteStatus(
    string ParticipantId,
    bool HasVoted,
    TwoPhaseParticipantVote? Vote,
    long PreparedLsn,
    bool NeedsPhase2Delivery,
    bool Phase2Acknowledged);

public sealed record CoordinatorTransactionSnapshot(
    string GlobalTxId,
    TwoPhaseCoordinatorState State,
    TwoPhaseCommitDecision Decision,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? PrepareStartedAtUtc,
    DateTimeOffset? DecisionLoggedAtUtc,
    IReadOnlyList<ParticipantVoteStatus> Participants);

public sealed record DecisionQueryResult(
    string GlobalTxId,
    TwoPhaseCommitDecision Decision,
    bool IsPresumedAbort,
    TwoPhaseCoordinatorState? CoordinatorState);

public sealed record TwoPhaseCommitMetrics(
    long TotalTransactionsStarted,
    long TotalCommitted,
    long TotalAborted,
    long TotalReadOnlyFastCommits,
    long TotalPrepareTimeouts,
    long TotalPresumedAbortQueries,
    int ActiveOrInFlightCount);

/// <summary>
/// Two-Phase Commit (2PC) coordinator managing distributed transaction enlistment,
/// Phase-1 prepare/voting with read-only optimization and early abort, durable decision
/// logging, Phase-2 acknowledgment tracking, prepare timeouts, and Presumed-Abort recovery.
/// </summary>
public sealed class TwoPhaseCommitCoordinator
{
    private sealed class ParticipantState
    {
        public ParticipantState(string participantId)
        {
            ParticipantId = participantId;
        }

        public string ParticipantId { get; }
        public bool HasVoted { get; set; }
        public TwoPhaseParticipantVote? Vote { get; set; }
        public long PreparedLsn { get; set; }
        public bool NeedsPhase2Delivery { get; set; }
        public bool Phase2Acknowledged { get; set; }
    }

    private sealed class CoordinatorTxState
    {
        public CoordinatorTxState(string globalTxId, DateTimeOffset createdAtUtc)
        {
            GlobalTxId = globalTxId;
            CreatedAtUtc = createdAtUtc;
            State = TwoPhaseCoordinatorState.Active;
            Decision = TwoPhaseCommitDecision.Undecided;
        }

        public string GlobalTxId { get; }
        public TwoPhaseCoordinatorState State { get; set; }
        public TwoPhaseCommitDecision Decision { get; set; }
        public DateTimeOffset CreatedAtUtc { get; }
        public DateTimeOffset? PrepareStartedAtUtc { get; set; }
        public DateTimeOffset? DecisionLoggedAtUtc { get; set; }
        public Dictionary<string, ParticipantState> Participants { get; } = new(StringComparer.Ordinal);
        public List<string> ParticipantOrder { get; } = new();
    }

    private readonly object _sync = new();
    private readonly TimeSpan _prepareTimeout;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Dictionary<string, CoordinatorTxState> _transactions = new(StringComparer.Ordinal);
    private readonly List<CoordinatorLogEntry> _decisionLog = new();
    private long _nextLogSeq;
    private long _totalStarted;
    private long _totalCommitted;
    private long _totalAborted;
    private long _totalReadOnlyFastCommits;
    private long _totalPrepareTimeouts;
    private long _totalPresumedAbortQueries;

    public TwoPhaseCommitCoordinator(TimeSpan? prepareTimeout = null, Func<DateTimeOffset>? clock = null)
    {
        TimeSpan resolvedTimeout = prepareTimeout ?? TimeSpan.FromSeconds(30);
        if (resolvedTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(prepareTimeout), "Prepare timeout must be positive.");
        }
        _prepareTimeout = resolvedTimeout;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public TimeSpan PrepareTimeout => _prepareTimeout;

    public CoordinatorTransactionSnapshot BeginTransaction(
        string globalTxId,
        IReadOnlyList<string>? initialParticipants = null)
    {
        string txKey = ValidateNonEmptyId(globalTxId, nameof(globalTxId), "ST8220");
        lock (_sync)
        {
            if (_transactions.ContainsKey(txKey))
            {
                throw new StrataStorageException(
                    "ST8221",
                    $"Distributed transaction '{txKey}' already exists on coordinator.");
            }

            CoordinatorTxState tx = new(txKey, _clock());
            if (initialParticipants is not null)
            {
                foreach (string rawId in initialParticipants)
                {
                    AddParticipantCore(tx, rawId);
                }
            }

            _transactions[txKey] = tx;
            _totalStarted += 1;
            return BuildSnapshot(tx);
        }
    }

    public CoordinatorTransactionSnapshot EnlistParticipant(string globalTxId, string participantId)
    {
        string txKey = ValidateNonEmptyId(globalTxId, nameof(globalTxId), "ST8220");
        lock (_sync)
        {
            CoordinatorTxState tx = GetTxOrThrow(txKey);
            if (tx.State != TwoPhaseCoordinatorState.Active)
            {
                throw new StrataStorageException(
                    "ST8223",
                    $"Cannot enlist participant in transaction '{txKey}' while in state {tx.State}.");
            }
            AddParticipantCore(tx, participantId);
            return BuildSnapshot(tx);
        }
    }

    public CoordinatorTransactionSnapshot BeginPrepare(string globalTxId)
    {
        string txKey = ValidateNonEmptyId(globalTxId, nameof(globalTxId), "ST8220");
        lock (_sync)
        {
            CoordinatorTxState tx = GetTxOrThrow(txKey);
            if (tx.State != TwoPhaseCoordinatorState.Active)
            {
                throw new StrataStorageException(
                    "ST8223",
                    $"Transaction '{txKey}' cannot enter Preparing from state {tx.State}.");
            }
            if (tx.Participants.Count == 0)
            {
                throw new StrataStorageException(
                    "ST8222",
                    $"Transaction '{txKey}' requires at least one enlisted participant before Prepare.");
            }

            tx.State = TwoPhaseCoordinatorState.Preparing;
            tx.PrepareStartedAtUtc = _clock();
            return BuildSnapshot(tx);
        }
    }

    public CoordinatorTransactionSnapshot RecordVote(
        string globalTxId,
        string participantId,
        TwoPhaseParticipantVote vote,
        long preparedLsn = 0)
    {
        string txKey = ValidateNonEmptyId(globalTxId, nameof(globalTxId), "ST8220");
        string partKey = ValidateNonEmptyId(participantId, nameof(participantId), "ST8224");
        if (!Enum.IsDefined(vote))
        {
            throw new ArgumentOutOfRangeException(nameof(vote), $"Invalid participant vote: {vote}.");
        }
        if (vote == TwoPhaseParticipantVote.PreparedCommit && preparedLsn <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(preparedLsn),
                "PreparedCommit vote requires a durable participant PreparedLsn > 0.");
        }

        lock (_sync)
        {
            CoordinatorTxState tx = GetTxOrThrow(txKey);
            if (!tx.Participants.TryGetValue(partKey, out ParticipantState? participant))
            {
                throw new StrataStorageException(
                    "ST8224",
                    $"Participant '{partKey}' is not enlisted in transaction '{txKey}'.");
            }

            if (tx.State == TwoPhaseCoordinatorState.Active)
            {
                throw new StrataStorageException(
                    "ST8223",
                    $"Transaction '{txKey}' has not begun Phase-1 Prepare.");
            }

            if (participant.HasVoted)
            {
                if (participant.Vote == vote && participant.PreparedLsn == preparedLsn)
                {
                    return BuildSnapshot(tx);
                }
                throw new StrataStorageException(
                    "ST8225",
                    $"Conflicting repeat vote from participant '{partKey}' in transaction '{txKey}'.");
            }

            participant.HasVoted = true;
            participant.Vote = vote;
            participant.PreparedLsn = vote == TwoPhaseParticipantVote.PreparedCommit ? preparedLsn : 0;

            if (tx.State == TwoPhaseCoordinatorState.Aborting || tx.State == TwoPhaseCoordinatorState.Aborted)
            {
                if (vote == TwoPhaseParticipantVote.PreparedCommit)
                {
                    participant.NeedsPhase2Delivery = true;
                    participant.Phase2Acknowledged = false;
                }
                else
                {
                    participant.NeedsPhase2Delivery = false;
                    participant.Phase2Acknowledged = true;
                }
                return BuildSnapshot(tx);
            }

            if (tx.State == TwoPhaseCoordinatorState.Committing || tx.State == TwoPhaseCoordinatorState.Committed)
            {
                throw new StrataStorageException(
                    "ST8225",
                    $"Late vote received for transaction '{txKey}' already in state {tx.State}.");
            }

            if (vote == TwoPhaseParticipantVote.Abort)
            {
                TransitionToAbort(tx, abortingVoterId: partKey);
                return BuildSnapshot(tx);
            }

            if (vote == TwoPhaseParticipantVote.ReadOnly)
            {
                participant.NeedsPhase2Delivery = false;
                participant.Phase2Acknowledged = true;
            }
            else
            {
                participant.NeedsPhase2Delivery = true;
                participant.Phase2Acknowledged = false;
            }

            bool allVoted = tx.Participants.Values.All(static p => p.HasVoted);
            if (allVoted)
            {
                TransitionAfterAllNonAbortVotes(tx);
            }

            return BuildSnapshot(tx);
        }
    }

    public IReadOnlyList<string> EvaluatePrepareTimeouts()
    {
        lock (_sync)
        {
            DateTimeOffset now = _clock();
            List<string> timedOut = new();
            foreach (CoordinatorTxState tx in _transactions.Values)
            {
                if (tx.State == TwoPhaseCoordinatorState.Preparing
                    && tx.PrepareStartedAtUtc.HasValue
                    && now - tx.PrepareStartedAtUtc.Value >= _prepareTimeout)
                {
                    TransitionToAbort(tx, abortingVoterId: null);
                    _totalPrepareTimeouts += 1;
                    timedOut.Add(tx.GlobalTxId);
                }
            }
            return timedOut;
        }
    }

    public IReadOnlyList<string> GetPendingPhase2Participants(string globalTxId)
    {
        string txKey = ValidateNonEmptyId(globalTxId, nameof(globalTxId), "ST8220");
        lock (_sync)
        {
            CoordinatorTxState tx = GetTxOrThrow(txKey);
            if (tx.State != TwoPhaseCoordinatorState.Committing && tx.State != TwoPhaseCoordinatorState.Aborting)
            {
                return Array.Empty<string>();
            }
            List<string> pending = new();
            foreach (string id in tx.ParticipantOrder)
            {
                ParticipantState p = tx.Participants[id];
                if (p.NeedsPhase2Delivery && !p.Phase2Acknowledged)
                {
                    pending.Add(id);
                }
            }
            return pending;
        }
    }

    public CoordinatorTransactionSnapshot AcknowledgePhase2(string globalTxId, string participantId)
    {
        string txKey = ValidateNonEmptyId(globalTxId, nameof(globalTxId), "ST8220");
        string partKey = ValidateNonEmptyId(participantId, nameof(participantId), "ST8224");
        lock (_sync)
        {
            CoordinatorTxState tx = GetTxOrThrow(txKey);
            if (tx.State == TwoPhaseCoordinatorState.Active || tx.State == TwoPhaseCoordinatorState.Preparing)
            {
                throw new StrataStorageException(
                    "ST8227",
                    $"Cannot acknowledge Phase-2 for transaction '{txKey}' in state {tx.State}.");
            }
            if (!tx.Participants.TryGetValue(partKey, out ParticipantState? participant))
            {
                throw new StrataStorageException(
                    "ST8224",
                    $"Participant '{partKey}' is not enlisted in transaction '{txKey}'.");
            }

            participant.Phase2Acknowledged = true;
            if (tx.Participants.Values.All(static p => !p.NeedsPhase2Delivery || p.Phase2Acknowledged))
            {
                if (tx.State == TwoPhaseCoordinatorState.Committing)
                {
                    tx.State = TwoPhaseCoordinatorState.Committed;
                    _totalCommitted += 1;
                }
                else if (tx.State == TwoPhaseCoordinatorState.Aborting)
                {
                    tx.State = TwoPhaseCoordinatorState.Aborted;
                    _totalAborted += 1;
                }
            }

            return BuildSnapshot(tx);
        }
    }

    public DecisionQueryResult QueryDecision(string globalTxId)
    {
        string txKey = ValidateNonEmptyId(globalTxId, nameof(globalTxId), "ST8220");
        lock (_sync)
        {
            if (!_transactions.TryGetValue(txKey, out CoordinatorTxState? tx))
            {
                _totalPresumedAbortQueries += 1;
                return new DecisionQueryResult(
                    txKey,
                    TwoPhaseCommitDecision.Abort,
                    IsPresumedAbort: true,
                    CoordinatorState: null);
            }

            return new DecisionQueryResult(
                tx.GlobalTxId,
                tx.Decision,
                IsPresumedAbort: false,
                CoordinatorState: tx.State);
        }
    }

    public void ForgetCompletedTransaction(string globalTxId)
    {
        string txKey = ValidateNonEmptyId(globalTxId, nameof(globalTxId), "ST8220");
        lock (_sync)
        {
            CoordinatorTxState tx = GetTxOrThrow(txKey);
            if (tx.State != TwoPhaseCoordinatorState.Committed && tx.State != TwoPhaseCoordinatorState.Aborted)
            {
                throw new StrataStorageException(
                    "ST8228",
                    $"Cannot forget transaction '{txKey}' while still in state {tx.State}.");
            }
            _transactions.Remove(txKey);
        }
    }

    public int RecoverFromLog(IEnumerable<CoordinatorLogEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        lock (_sync)
        {
            int recovered = 0;
            foreach (CoordinatorLogEntry entry in entries)
            {
                if (entry.Decision != TwoPhaseCommitDecision.Commit && entry.Decision != TwoPhaseCommitDecision.Abort)
                {
                    throw new StrataStorageException(
                        "ST8229",
                        $"Coordinator log entry for '{entry.GlobalTxId}' has invalid decision {entry.Decision}.");
                }

                if (!_transactions.TryGetValue(entry.GlobalTxId, out CoordinatorTxState? tx))
                {
                    tx = new CoordinatorTxState(entry.GlobalTxId, entry.LoggedAtUtc);
                    _transactions[entry.GlobalTxId] = tx;
                }

                tx.Decision = entry.Decision;
                tx.DecisionLoggedAtUtc = entry.LoggedAtUtc;
                foreach (string target in entry.Phase2Targets)
                {
                    if (!tx.Participants.TryGetValue(target, out ParticipantState? p))
                    {
                        p = new ParticipantState(target);
                        tx.Participants[target] = p;
                        tx.ParticipantOrder.Add(target);
                    }
                    p.NeedsPhase2Delivery = true;
                    p.Phase2Acknowledged = false;
                }

                bool hasPending = tx.Participants.Values.Any(static p => p.NeedsPhase2Delivery && !p.Phase2Acknowledged);
                tx.State = entry.Decision == TwoPhaseCommitDecision.Commit
                    ? (hasPending ? TwoPhaseCoordinatorState.Committing : TwoPhaseCoordinatorState.Committed)
                    : (hasPending ? TwoPhaseCoordinatorState.Aborting : TwoPhaseCoordinatorState.Aborted);
                _decisionLog.Add(entry);
                if (entry.SequenceNumber > _nextLogSeq)
                {
                    _nextLogSeq = entry.SequenceNumber;
                }
                recovered += 1;
            }
            return recovered;
        }
    }

    public CoordinatorTransactionSnapshot GetTransactionSnapshot(string globalTxId)
    {
        string txKey = ValidateNonEmptyId(globalTxId, nameof(globalTxId), "ST8220");
        lock (_sync)
        {
            return BuildSnapshot(GetTxOrThrow(txKey));
        }
    }

    public IReadOnlyList<CoordinatorTransactionSnapshot> GetInFlightTransactions()
    {
        lock (_sync)
        {
            return _transactions.Values
                .Where(static tx => tx.State != TwoPhaseCoordinatorState.Committed && tx.State != TwoPhaseCoordinatorState.Aborted)
                .Select(BuildSnapshot)
                .ToArray();
        }
    }

    public IReadOnlyList<CoordinatorLogEntry> GetDecisionLog()
    {
        lock (_sync)
        {
            return _decisionLog.ToArray();
        }
    }

    public TwoPhaseCommitMetrics GetMetrics()
    {
        lock (_sync)
        {
            int inFlight = _transactions.Values.Count(
                static tx => tx.State != TwoPhaseCoordinatorState.Committed && tx.State != TwoPhaseCoordinatorState.Aborted);
            return new TwoPhaseCommitMetrics(
                _totalStarted,
                _totalCommitted,
                _totalAborted,
                _totalReadOnlyFastCommits,
                _totalPrepareTimeouts,
                _totalPresumedAbortQueries,
                inFlight);
        }
    }

    private void TransitionAfterAllNonAbortVotes(CoordinatorTxState tx)
    {
        DateTimeOffset now = _clock();
        tx.Decision = TwoPhaseCommitDecision.Commit;
        tx.DecisionLoggedAtUtc = now;

        List<string> targets = new();
        foreach (string id in tx.ParticipantOrder)
        {
            ParticipantState p = tx.Participants[id];
            if (p.NeedsPhase2Delivery)
            {
                targets.Add(id);
            }
        }

        _decisionLog.Add(new CoordinatorLogEntry(
            ++_nextLogSeq,
            tx.GlobalTxId,
            TwoPhaseCommitDecision.Commit,
            targets.ToArray(),
            now));

        if (targets.Count == 0)
        {
            tx.State = TwoPhaseCoordinatorState.Committed;
            _totalReadOnlyFastCommits += 1;
            _totalCommitted += 1;
        }
        else
        {
            tx.State = TwoPhaseCoordinatorState.Committing;
        }
    }

    private void TransitionToAbort(CoordinatorTxState tx, string? abortingVoterId)
    {
        DateTimeOffset now = _clock();
        tx.Decision = TwoPhaseCommitDecision.Abort;
        tx.DecisionLoggedAtUtc = now;

        List<string> targets = new();
        foreach (string id in tx.ParticipantOrder)
        {
            ParticipantState p = tx.Participants[id];
            if (string.Equals(id, abortingVoterId, StringComparison.Ordinal) || p.Vote == TwoPhaseParticipantVote.ReadOnly)
            {
                p.NeedsPhase2Delivery = false;
                p.Phase2Acknowledged = true;
            }
            else if (p.Vote == TwoPhaseParticipantVote.PreparedCommit || !p.HasVoted)
            {
                p.NeedsPhase2Delivery = true;
                p.Phase2Acknowledged = false;
                targets.Add(id);
            }
        }

        _decisionLog.Add(new CoordinatorLogEntry(
            ++_nextLogSeq,
            tx.GlobalTxId,
            TwoPhaseCommitDecision.Abort,
            targets.ToArray(),
            now));

        if (targets.Count == 0)
        {
            tx.State = TwoPhaseCoordinatorState.Aborted;
            _totalAborted += 1;
        }
        else
        {
            tx.State = TwoPhaseCoordinatorState.Aborting;
        }
    }

    private static void AddParticipantCore(CoordinatorTxState tx, string rawParticipantId)
    {
        string participantId = ValidateNonEmptyId(rawParticipantId, nameof(rawParticipantId), "ST8224");
        if (tx.Participants.ContainsKey(participantId))
        {
            throw new StrataStorageException(
                "ST8224",
                $"Participant '{participantId}' is already enlisted in transaction '{tx.GlobalTxId}'.");
        }
        tx.Participants[participantId] = new ParticipantState(participantId);
        tx.ParticipantOrder.Add(participantId);
    }

    private CoordinatorTxState GetTxOrThrow(string globalTxId)
    {
        if (!_transactions.TryGetValue(globalTxId, out CoordinatorTxState? tx))
        {
            throw new StrataStorageException(
                "ST8226",
                $"Distributed transaction '{globalTxId}' was not found on coordinator.");
        }
        return tx;
    }

    private static CoordinatorTransactionSnapshot BuildSnapshot(CoordinatorTxState tx)
    {
        ParticipantVoteStatus[] participants = new ParticipantVoteStatus[tx.ParticipantOrder.Count];
        for (int i = 0; i < tx.ParticipantOrder.Count; i++)
        {
            ParticipantState p = tx.Participants[tx.ParticipantOrder[i]];
            participants[i] = new ParticipantVoteStatus(
                p.ParticipantId,
                p.HasVoted,
                p.Vote,
                p.PreparedLsn,
                p.NeedsPhase2Delivery,
                p.Phase2Acknowledged);
        }

        return new CoordinatorTransactionSnapshot(
            tx.GlobalTxId,
            tx.State,
            tx.Decision,
            tx.CreatedAtUtc,
            tx.PrepareStartedAtUtc,
            tx.DecisionLoggedAtUtc,
            participants);
    }

    private static string ValidateNonEmptyId(string value, string paramName, string errorCode)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new StrataStorageException(errorCode, $"Identifier '{paramName}' cannot be null or whitespace.");
        }
        return value.Trim();
    }
}
