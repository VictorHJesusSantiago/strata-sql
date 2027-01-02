using System;
using System.Collections.Generic;
using Strata.Core.Distributed.Consensus;
using Xunit;

namespace Strata.Core.Tests.Distributed.Consensus;

public sealed class ConsensusLiteTests
{
    [Fact]
    public void RaftElectionTimer_OptionsValidation_RejectsInvalidBounds()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new RaftElectionTimer(new ElectionTimerOptions(0, 100, 10)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RaftElectionTimer(new ElectionTimerOptions(200, 100, 50)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RaftElectionTimer(new ElectionTimerOptions(100, 200, 100)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RaftElectionTimer(new ElectionTimerOptions(100, 200, 20, MaxBackoffExponent: 11)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RaftElectionTimer(new ElectionTimerOptions(100, 200, 20, BackoffMultiplier: 0.5)));
    }

    [Fact]
    public void RaftElectionTimer_TickBackoffPauseResumeAndHeartbeat_WorkDeterministically()
    {
        var timer = new RaftElectionTimer(new ElectionTimerOptions(100, 200, 25, 3, 2.0), () => 0.5);
        Assert.Throws<InvalidOperationException>(() => timer.Tick(0));

        timer.Start(1000);
        Assert.Equal(150, timer.CurrentTimeoutMs);
        Assert.Equal(1150, timer.DeadlineMs);

        ElectionTickResult early = timer.Tick(1100);
        Assert.False(early.TimedOut);
        Assert.Equal(50, early.RemainingMs);

        timer.Pause(1120);
        Assert.True(timer.IsPaused);
        Assert.Equal(30, timer.Tick(1500).RemainingMs);
        timer.Resume(2000);
        Assert.Equal(2030, timer.DeadlineMs);

        ElectionTickResult expired = timer.Tick(2030);
        Assert.True(expired.TimedOut);
        Assert.Equal(1, timer.ConsecutiveTimeouts);
        Assert.Equal(300, timer.CurrentTimeoutMs);

        timer.RecordHeartbeatReceived(2100);
        Assert.Equal(0, timer.ConsecutiveTimeouts);
        Assert.Equal(ElectionRole.Follower, timer.Role);

        timer.TransitionTo(ElectionRole.Leader, 2200);
        Assert.True(timer.Tick(2200).ShouldSendHeartbeat);
        timer.RecordHeartbeatSent(2200);
        Assert.False(timer.Tick(2210).ShouldSendHeartbeat);
        Assert.True(timer.Tick(2225).ShouldSendHeartbeat);
    }

    [Fact]
    public void TermVoteLedger_EnforcesMonotonicTermsSingleVoteAndLogUpToDate()
    {
        var ledger = new TermVoteLedger(maxHistoryEntries: 8);
        long electionTerm = ledger.StartElectionTerm("node-a", 100);
        Assert.Equal(1, electionTerm);
        Assert.Equal("node-a", ledger.VotedFor);

        VoteDecision stale = ledger.EvaluateVote(new VoteRequest(0, "node-b", new LogPosition(0, 1)), LogPosition.Empty, 110);
        Assert.False(stale.Granted);

        VoteDecision conflict = ledger.EvaluateVote(new VoteRequest(1, "node-b", new LogPosition(1, 5)), new LogPosition(1, 2), 120);
        Assert.False(conflict.Granted);
        Assert.False(conflict.StepDownRequired);

        VoteDecision preVoteBehind = ledger.EvaluateVote(new VoteRequest(2, "node-b", new LogPosition(1, 1), IsPreVote: true), new LogPosition(1, 3), 130);
        Assert.False(preVoteBehind.Granted);
        Assert.Equal(1, ledger.CurrentTerm);

        VoteDecision preVoteOk = ledger.EvaluateVote(new VoteRequest(2, "node-b", new LogPosition(2, 1), IsPreVote: true), new LogPosition(1, 3), 135);
        Assert.True(preVoteOk.Granted);
        Assert.Equal(1, ledger.CurrentTerm);

        VoteDecision granted = ledger.EvaluateVote(new VoteRequest(3, "node-b", new LogPosition(2, 4)), new LogPosition(1, 9), 140);
        Assert.True(granted.Granted);
        Assert.True(granted.StepDownRequired);
        Assert.Equal(3, ledger.CurrentTerm);
        Assert.Equal("node-b", ledger.VotedFor);

        VoteDecision repeatSame = ledger.EvaluateVote(new VoteRequest(3, "node-b", new LogPosition(2, 4)), new LogPosition(1, 9), 145);
        Assert.True(repeatSame.Granted);

        TermVoteSnapshot snapshot = ledger.CreateSnapshot();
        var restored = new TermVoteLedger(maxHistoryEntries: 8);
        restored.RestoreFromSnapshot(snapshot);
        Assert.Equal(3, restored.CurrentTerm);
        Assert.Equal("node-b", restored.GetVoteForTerm(3));
        Assert.True(restored.HasVotedInTerm(1));
    }

    [Fact]
    public void TermVoteLedger_RejectsCorruptSnapshotAndRegressions()
    {
        var ledger = new TermVoteLedger();
        ledger.StartElectionTerm("node-a", 10);
        ledger.MarkTermAsLeader(20);
        Assert.True(ledger.WasLeaderInCurrentTerm);
        Assert.Throws<InvalidOperationException>(() => ledger.AdvanceTerm(0, null, 30));
        Assert.Throws<InvalidOperationException>(() => ledger.AdvanceTerm(1, "node-b", 30));

        var badSnapshot = new TermVoteSnapshot(
            CurrentTerm: 2,
            VotedFor: "node-a",
            History: [new TermVoteRecord(2, "node-b", 10, false)]);
        Assert.Throws<FormatException>(() => ledger.RestoreFromSnapshot(badSnapshot));
    }

    [Fact]
    public void AppendEntriesValidator_HandlesHeartbeatsConflictsTruncationAndChecksums()
    {
        var validator = new AppendEntriesValidator();
        List<LogEntryHeader> localLog =
        [
            new(1, 1, 16, AppendEntriesValidator.ComputeHeaderChecksum(1, 1, 16)),
            new(2, 1, 20, AppendEntriesValidator.ComputeHeaderChecksum(2, 1, 20)),
            new(3, 2, 12, AppendEntriesValidator.ComputeHeaderChecksum(3, 2, 12))
        ];

        AppendEntriesRequest hb = AppendEntriesValidator.BuildHeartbeat(2, "leader-1", 3, 2, 2);
        AppendValidationResult hbResult = validator.Validate(hb, 2, "leader-1", localLog, 1);
        Assert.True(hbResult.Accepted);
        Assert.Equal(2, hbResult.NewCommitIndex);

        AppendValidationResult conflictLeader = validator.Validate(
            AppendEntriesValidator.BuildHeartbeat(2, "leader-2", 3, 2, 2), 2, "leader-1", localLog, 1);
        Assert.Equal(AppendRejectionReason.ConflictingLeader, conflictLeader.Reason);

        AppendValidationResult missingPrev = validator.Validate(
            AppendEntriesValidator.BuildHeartbeat(3, "leader-2", 5, 2, 2), 2, null, localLog, 1);
        Assert.Equal(AppendRejectionReason.PrevLogMissing, missingPrev.Reason);
        Assert.Equal(4, missingPrev.ConflictIndex);

        AppendValidationResult mismatch = validator.Validate(
            AppendEntriesValidator.BuildHeartbeat(3, "leader-2", 2, 9, 1), 2, null, localLog, 1);
        Assert.Equal(AppendRejectionReason.PrevLogTermMismatch, mismatch.Reason);
        Assert.Equal(1, mismatch.ConflictIndex);
        Assert.Equal(1, mismatch.ConflictTerm);

        LogEntryHeader replacement = new(3, 3, 24, AppendEntriesValidator.ComputeHeaderChecksum(3, 3, 24));
        LogEntryHeader appended = new(4, 3, 32, AppendEntriesValidator.ComputeHeaderChecksum(4, 3, 32));
        AppendValidationResult accepted = validator.Validate(
            new AppendEntriesRequest(3, "leader-2", 2, 1, 4, [replacement, appended]),
            2,
            null,
            localLog,
            1,
            verifyChecksum: true);
        Assert.True(accepted.Accepted);
        Assert.Equal(2, accepted.TruncateFromIndex);
        Assert.Equal(4, accepted.MatchIndex);
        Assert.Equal(4, accepted.NewCommitIndex);

        LogEntryHeader badChecksum = replacement with { Checksum = 0xDEADBEEFU };
        AppendValidationResult checksumFail = validator.Validate(
            new AppendEntriesRequest(3, "leader-2", 2, 1, 2, [badChecksum]),
            3,
            "leader-2",
            localLog,
            1,
            verifyChecksum: true);
        Assert.Equal(AppendRejectionReason.InvalidEntryMetadata, checksumFail.Reason);
    }

    [Fact]
    public void QuorumCommitCalculator_ComputesMajorityCurrentTermRuleAndJointConsensus()
    {
        Assert.Equal(2, QuorumCommitCalculator.ComputeMajoritySize(3));
        Assert.Equal(3, QuorumCommitCalculator.ComputeMajoritySize(4));
        Assert.Equal(3, QuorumCommitCalculator.ComputeMajoritySize(5));
        Assert.Throws<ArgumentOutOfRangeException>(() => QuorumCommitCalculator.ComputeMajoritySize(0));

        var calc = new QuorumCommitCalculator();
        calc.RegisterPeer("n1", initialMatchIndex: 10);
        calc.RegisterPeer("n2", initialMatchIndex: 8);
        calc.RegisterPeer("n3", initialMatchIndex: 3);
        calc.RegisterPeer("learner-1", initialMatchIndex: 10, isVotingMember: false);

        // Term 1 entry at index 8 must not commit directly in term 2.
        long blocked = calc.CalculateCommitIndex(2, 2, idx => idx <= 8 ? 1 : 2);
        Assert.Equal(2, blocked);

        // Once majority replicates index 9 in term 2, commit advances.
        calc.UpdateMatchIndex("n2", 9);
        long advanced = calc.CalculateCommitIndex(2, 2, idx => idx <= 8 ? 1 : 2);
        Assert.Equal(9, advanced);

        calc.SetReachability("n3", false);
        QuorumStatus status = calc.GetStatus(9);
        Assert.True(status.HasQuorum);
        Assert.Equal(3, status.VotingMembers);
        Assert.Equal(2, status.ReachableVoters);
        Assert.Single(status.LaggingPeers);
        Assert.Equal("n3", status.LaggingPeers[0]);

        calc.RegisterPeer("n4", initialMatchIndex: 6);
        JointCommitResult joint = calc.CalculateJointCommit(
            ["n1", "n2", "n3"],
            ["n2", "n3", "n4"],
            currentTerm: 2,
            currentCommitIndex: 2,
            termOfIndex: _ => 2);
        Assert.Equal(9, joint.OldCommitIndex);
        Assert.Equal(6, joint.NewCommitIndex);
        Assert.Equal(6, joint.CommitIndex);
    }

    [Fact]
    public void SplitBrainFencingToken_IssuesValidatesRevokesAndRoundTripsBinaryHeader()
    {
        var fencing = new SplitBrainFencingToken();
        FencingToken t1 = fencing.Issue("shard-0", "node-1", epoch: 5, nowMs: 1000, leaseDurationMs: 500);
        FencingToken t2 = fencing.Issue("shard-0", "node-1", epoch: 5, nowMs: 1050, leaseDurationMs: 500);
        Assert.True(t2.CompareTo(t1) > 0);

        FencingCheckResult staleSeq = fencing.CheckReadOnly(t1, 1100);
        Assert.False(staleSeq.Allowed);

        FencingCheckResult valid = fencing.ValidateAndAdvance(t2, 1200);
        Assert.True(valid.Allowed);

        FencingCheckResult expired = fencing.CheckReadOnly(t2, 1600);
        Assert.False(expired.Allowed);

        fencing.RevokeEpoch("shard-0", 5);
        Assert.True(fencing.IsEpochRevoked("shard-0", 5));
        Assert.Throws<InvalidOperationException>(() => fencing.Issue("shard-0", "node-2", 5, 1300, 500));
        Assert.Throws<InvalidOperationException>(() => fencing.Issue("shard-0", "node-2", 4, 1300, 500));

        FencingToken t3 = fencing.Issue("shard-0", "node-2", epoch: 6, nowMs: 1300, leaseDurationMs: 500);
        byte[] buffer = new byte[SplitBrainFencingToken.EncodedHeaderSize];
        SplitBrainFencingToken.EncodeHeader(t3, buffer);
        FencingToken decoded = SplitBrainFencingToken.DecodeHeader(buffer, "shard-0", "node-2");
        Assert.Equal(t3, decoded);

        buffer[10] ^= 0xFF;
        Assert.Throws<FormatException>(() => SplitBrainFencingToken.DecodeHeader(buffer, "shard-0", "node-2"));

        int pruned = fencing.PruneRevocationsBelow("shard-0", 6);
        Assert.Equal(1, pruned);
        Assert.False(fencing.IsEpochRevoked("shard-0", 5));
    }
}
