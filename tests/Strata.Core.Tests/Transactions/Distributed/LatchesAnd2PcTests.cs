using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Strata.Core.Storage;
using Strata.Core.Transactions.Distributed;
using Xunit;

namespace Strata.Core.Tests.Transactions.Distributed;

public sealed class LatchesAnd2PcTests
{
    [Fact]
    public async Task ReaderWriterSpinGuard_EnforcesCompatibilityWriterPreferenceUpgradeAndDowngrade()
    {
        ReaderWriterSpinGuard guard = new(spinBudgetBeforeYield: 8, writerPreference: true);

        Assert.True(guard.TryAcquireShared());
        Assert.True(guard.TryAcquireShared());
        Assert.Equal(2, guard.ActiveReaderCount);
        Assert.False(guard.TryAcquireExclusive(ownerId: 10));
        Assert.False(guard.TryUpgradeSharedToExclusive(ownerId: 10));

        Task<bool> waitingWriter = Task.Run(
            () => guard.AcquireExclusive(ownerId: 20, TimeSpan.FromSeconds(5)));

        Assert.True(SpinWait.SpinUntil(() => guard.WaitingWriterCount == 1, TimeSpan.FromSeconds(5)));
        Assert.False(guard.TryAcquireShared());

        guard.ReleaseShared();
        guard.ReleaseShared();

        Assert.True(await waitingWriter);
        Assert.True(guard.IsWriterActive);
        Assert.Equal(20L, guard.CurrentExclusiveOwnerId);

        guard.DowngradeExclusiveToShared(ownerId: 20);
        Assert.False(guard.IsWriterActive);
        Assert.Null(guard.CurrentExclusiveOwnerId);
        Assert.Equal(1, guard.ActiveReaderCount);

        Assert.True(guard.TryAcquireShared());
        Task<bool> waitingUpgrade = Task.Run(
            () => guard.UpgradeSharedToExclusive(ownerId: 30, TimeSpan.FromSeconds(5)));

        Assert.True(SpinWait.SpinUntil(() => guard.IsUpgradeReserved, TimeSpan.FromSeconds(5)));
        Assert.False(guard.TryAcquireShared());
        Assert.Throws<StrataStorageException>(() =>
        {
            _ = guard.UpgradeSharedToExclusive(ownerId: 40, TimeSpan.FromMilliseconds(50));
        });

        guard.ReleaseShared();
        Assert.True(await waitingUpgrade);
        Assert.True(guard.IsWriterActive);
        Assert.Equal(30L, guard.CurrentExclusiveOwnerId);
        guard.ReleaseExclusive(ownerId: 30);

        using (SpinGuardLease lease = guard.EnterShared(TimeSpan.FromSeconds(1), ownerId: 50))
        {
            Assert.Equal(SpinGuardMode.Shared, lease.Mode);
            Assert.True(lease.TryUpgradeToExclusive());
            Assert.Equal(SpinGuardMode.Exclusive, lease.Mode);
            lease.DowngradeToShared();
            Assert.Equal(SpinGuardMode.Shared, lease.Mode);
        }

        SpinGuardSnapshot snap = guard.GetSnapshot();
        Assert.Equal(0, snap.ActiveReaders);
        Assert.False(snap.IsWriterActive);
        Assert.Equal(2L, snap.TotalUpgrades);
        Assert.Equal(2L, snap.TotalDowngrades);
    }

    [Fact]
    public async Task ReaderWriterSpinGuard_DetectsSelfDeadlockInvalidReleaseTimeoutsAndConcurrentLoad()
    {
        ReaderWriterSpinGuard guard = new(spinBudgetBeforeYield: 4);

        Assert.True(guard.TryAcquireExclusive(ownerId: 99));
        StrataStorageException selfDeadlock = Assert.Throws<StrataStorageException>(
            () => { _ = guard.TryAcquireExclusive(ownerId: 99); });
        Assert.Equal("ST8212", selfDeadlock.Code);

        StrataStorageException wrongOwner = Assert.Throws<StrataStorageException>(
            () => guard.ReleaseExclusive(ownerId: 100));
        Assert.Equal("ST8211", wrongOwner.Code);

        Assert.False(guard.AcquireShared(TimeSpan.Zero));
        Assert.False(guard.AcquireExclusive(ownerId: 100, TimeSpan.FromMilliseconds(15)));
        Assert.Throws<StrataStorageException>(() => guard.AcquireSharedOrThrow(TimeSpan.Zero));

        guard.ReleaseExclusive(ownerId: 99);

        Assert.Throws<StrataStorageException>(() => guard.ReleaseShared());
        Assert.Throws<StrataStorageException>(() => guard.ReleaseExclusive(ownerId: 99));
        Assert.Throws<StrataStorageException>(() => { _ = guard.TryUpgradeSharedToExclusive(ownerId: 99); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = new ReaderWriterSpinGuard(0); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = guard.TryAcquireExclusive(0); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = guard.AcquireShared(TimeSpan.FromMilliseconds(-5)); });

        long protectedCounter = 0;
        long observedInvariants = 0;
        Task[] tasks = Enumerable.Range(1, 6).Select(worker => Task.Run(() =>
        {
            for (int i = 0; i < 100; i++)
            {
                if ((i + worker) % 3 == 0)
                {
                    guard.AcquireExclusiveOrThrow(worker, TimeSpan.FromSeconds(5));
                    protectedCounter += 1;
                    guard.ReleaseExclusive(worker);
                }
                else
                {
                    guard.AcquireSharedOrThrow(TimeSpan.FromSeconds(5));
                    long val = Volatile.Read(ref protectedCounter);
                    if (val >= 0)
                    {
                        Interlocked.Increment(ref observedInvariants);
                    }
                    guard.ReleaseShared();
                }
            }
        })).ToArray();

        await Task.WhenAll(tasks);
        Assert.Equal(200L, protectedCounter);
        Assert.Equal(400L, observedInvariants);
    }

    [Fact]
    public async Task CrabbingBTreeLatchProtocol_PerformsReadOptimisticPessimisticAndRootSplitCrabbing()
    {
        CrabbingBTreeLatchProtocol protocol = new(
            rootPageId: new PageId(1),
            defaultMaxKeys: 3,
            defaultMinKeys: 1,
            initialRootKeys: 3);

        using (CrabbingLease rootSplitLease = protocol.DescendForWriteOptimistic(15, txId: 1, CrabbingTraversalIntent.Insert))
        {
            Assert.True(rootSplitLease.Stats.FellBackToPessimistic);
            protocol.ApplyLeafSplit(
                rootSplitLease,
                fullLeafId: new PageId(1),
                newRightLeafId: new PageId(2),
                separatorKey: 20,
                leftKeyCount: 2,
                rightKeyCount: 1,
                newRootPageId: new PageId(10));
        }

        Assert.Equal(new PageId(10), protocol.RootPageId);
        Assert.Equal(2L, protocol.GetMetrics().TreeEpoch);

        using (CrabbingLease readLease = protocol.TraverseForRead(25, txId: 2))
        {
            Assert.Equal(2, readLease.Stats.NodesLatched);
            Assert.Equal(1, readLease.Stats.AncestorsReleasedEarly);
            Assert.Equal(new PageId(2), readLease.Stats.LeafPageId);
            IReadOnlyList<CrabbingHeldNode> held = protocol.GetHeldNodes(readLease);
            Assert.Single(held);
            Assert.Equal(CrabbingLatchMode.Shared, held[0].Mode);
            Assert.Equal(new PageId(2), held[0].PageId);
        }

        using (CrabbingLease optLease = protocol.DescendForWriteOptimistic(25, txId: 3, CrabbingTraversalIntent.Insert))
        {
            Assert.True(optLease.Stats.UsedOptimisticPath);
            Assert.False(optLease.Stats.FellBackToPessimistic);
            Assert.Equal(new PageId(2), optLease.Stats.LeafPageId);
            IReadOnlyList<CrabbingHeldNode> held = protocol.GetHeldNodes(optLease);
            Assert.Single(held);
            Assert.Equal(CrabbingLatchMode.Exclusive, held[0].Mode);
            protocol.RecordLeafMutation(optLease, keyCountDelta: 1);
            Assert.Equal(2, protocol.GetNodeSnapshot(new PageId(2)).KeyCount);
        }

        protocol.SeedTree(
            new PageId(100),
            new[]
            {
                new BTreeLatchNodeSpec(new PageId(100), false, 1, 3, 1, new long[] { 50 }, new[] { new PageId(101), new PageId(102) }),
                new BTreeLatchNodeSpec(new PageId(101), false, 2, 3, 1, new long[] { 10, 30 }, new[] { new PageId(201), new PageId(202), new PageId(203) }),
                new BTreeLatchNodeSpec(new PageId(102), false, 1, 3, 1, new long[] { 70 }, new[] { new PageId(204), new PageId(205) }),
                new BTreeLatchNodeSpec(new PageId(201), true, 3, 3, 1),
                new BTreeLatchNodeSpec(new PageId(202), true, 2, 3, 1),
                new BTreeLatchNodeSpec(new PageId(203), true, 1, 3, 1),
                new BTreeLatchNodeSpec(new PageId(204), true, 2, 3, 1),
                new BTreeLatchNodeSpec(new PageId(205), true, 1, 3, 1)
            });

        using (CrabbingLease pessLease = protocol.DescendForWritePessimistic(5, txId: 4, CrabbingTraversalIntent.Insert))
        {
            IReadOnlyList<CrabbingHeldNode> held = protocol.GetHeldNodes(pessLease);
            Assert.Equal(3, held.Count);
            Assert.Equal(new PageId(100), held[0].PageId);
            Assert.Equal(new PageId(101), held[1].PageId);
            Assert.Equal(new PageId(201), held[2].PageId);

            protocol.ApplyLeafSplit(
                pessLease,
                fullLeafId: new PageId(201),
                newRightLeafId: new PageId(206),
                separatorKey: 5,
                leftKeyCount: 2,
                rightKeyCount: 2);
        }

        CrabbingNodeSnapshot internalParent = protocol.GetNodeSnapshot(new PageId(101));
        Assert.Equal(3, internalParent.KeyCount);
        Assert.Equal(new long[] { 5, 10, 30 }, internalParent.SeparatorKeys);
        Assert.Equal(4, internalParent.ChildPageIds.Count);

        using (CrabbingLease deleteUnsafeLease = protocol.DescendForWritePessimistic(75, txId: 5, CrabbingTraversalIntent.Delete))
        {
            IReadOnlyList<CrabbingHeldNode> held = protocol.GetHeldNodes(deleteUnsafeLease);
            Assert.Equal(3, held.Count);
            Assert.Equal(new PageId(205), held[2].PageId);
        }

        Task[] concurrentReaders = Enumerable.Range(10, 4).Select(id => Task.Run(() =>
        {
            for (int k = 0; k < 25; k++)
            {
                using CrabbingLease lease = protocol.TraverseForRead(k * 4, txId: id);
                Assert.True(protocol.GetHeldNodes(lease).Count == 1);
            }
        })).ToArray();
        await Task.WhenAll(concurrentReaders);

        CrabbingLatchMetrics metrics = protocol.GetMetrics();
        Assert.Equal(0, metrics.ActiveLeases);
        Assert.Equal(2L, metrics.TotalSplitsCoordinated);
        Assert.True(metrics.TotalReadTraversals >= 101L);
    }

    [Fact]
    public void CrabbingBTreeLatchProtocol_ValidatesInvariantsAndErrorPaths()
    {
        CrabbingBTreeLatchProtocol protocol = new(
            rootPageId: new PageId(1),
            defaultMaxKeys: 2,
            defaultMinKeys: 1,
            initialRootKeys: 2);

        Assert.Throws<StrataStorageException>(
            () => { _ = protocol.DescendForWriteOptimistic(1, txId: 1, CrabbingTraversalIntent.Read); });

        using CrabbingLease heldRoot = protocol.DescendForWritePessimistic(1, txId: 1, CrabbingTraversalIntent.Insert);

        StrataStorageException overflowEx = Assert.Throws<StrataStorageException>(
            () => protocol.RecordLeafMutation(heldRoot, keyCountDelta: 1));
        Assert.Equal("ST8206", overflowEx.Code);

        StrataStorageException seedBusyEx = Assert.Throws<StrataStorageException>(
            () => protocol.SeedTree(new PageId(1), new[] { new BTreeLatchNodeSpec(new PageId(1), true, 0, 2, 1) }));
        Assert.Equal("ST8208", seedBusyEx.Code);

        StrataStorageException timeoutEx = Assert.Throws<StrataStorageException>(
            () => { _ = protocol.TraverseForRead(1, txId: 2, TimeSpan.Zero); });
        Assert.Equal("ST8214", timeoutEx.Code);

        heldRoot.Dispose();
        Assert.Throws<StrataStorageException>(() => protocol.RecordLeafMutation(heldRoot, keyCountDelta: -1));
    }

    [Fact]
    public void TwoPhaseCommitCoordinator_HandlesCommitReadOnlyAbortTimeoutPresumedAbortAndRecovery()
    {
        DateTimeOffset now = new(2026, 12, 21, 10, 0, 0, TimeSpan.Zero);
        TwoPhaseCommitCoordinator coordinator = new(TimeSpan.FromSeconds(10), () => now);

        coordinator.BeginTransaction("gtx-1", new[] { "shard-a", "shard-b" });
        coordinator.EnlistParticipant("gtx-1", "shard-ro");
        coordinator.BeginPrepare("gtx-1");

        coordinator.RecordVote("gtx-1", "shard-a", TwoPhaseParticipantVote.PreparedCommit, preparedLsn: 101L);
        coordinator.RecordVote("gtx-1", "shard-ro", TwoPhaseParticipantVote.ReadOnly);
        CoordinatorTransactionSnapshot committingSnap = coordinator.RecordVote(
            "gtx-1",
            "shard-b",
            TwoPhaseParticipantVote.PreparedCommit,
            preparedLsn: 205L);

        Assert.Equal(TwoPhaseCoordinatorState.Committing, committingSnap.State);
        Assert.Equal(TwoPhaseCommitDecision.Commit, committingSnap.Decision);
        Assert.Equal(new[] { "shard-a", "shard-b" }, coordinator.GetPendingPhase2Participants("gtx-1"));

        coordinator.AcknowledgePhase2("gtx-1", "shard-a");
        CoordinatorTransactionSnapshot committedSnap = coordinator.AcknowledgePhase2("gtx-1", "shard-b");
        Assert.Equal(TwoPhaseCoordinatorState.Committed, committedSnap.State);
        Assert.Empty(coordinator.GetPendingPhase2Participants("gtx-1"));

        coordinator.BeginTransaction("gtx-ro", new[] { "shard-a", "shard-b" });
        coordinator.BeginPrepare("gtx-ro");
        coordinator.RecordVote("gtx-ro", "shard-a", TwoPhaseParticipantVote.ReadOnly);
        CoordinatorTransactionSnapshot roDone = coordinator.RecordVote("gtx-ro", "shard-b", TwoPhaseParticipantVote.ReadOnly);
        Assert.Equal(TwoPhaseCoordinatorState.Committed, roDone.State);

        coordinator.BeginTransaction("gtx-abort", new[] { "shard-a", "shard-b", "shard-c" });
        coordinator.BeginPrepare("gtx-abort");
        coordinator.RecordVote("gtx-abort", "shard-a", TwoPhaseParticipantVote.PreparedCommit, preparedLsn: 300L);
        CoordinatorTransactionSnapshot abortingSnap = coordinator.RecordVote("gtx-abort", "shard-b", TwoPhaseParticipantVote.Abort);
        Assert.Equal(TwoPhaseCoordinatorState.Aborting, abortingSnap.State);
        Assert.Equal(new[] { "shard-a", "shard-c" }, coordinator.GetPendingPhase2Participants("gtx-abort"));
        coordinator.AcknowledgePhase2("gtx-abort", "shard-a");
        coordinator.AcknowledgePhase2("gtx-abort", "shard-c");
        Assert.Equal(TwoPhaseCoordinatorState.Aborted, coordinator.GetTransactionSnapshot("gtx-abort").State);

        coordinator.BeginTransaction("gtx-timeout", new[] { "shard-a" });
        coordinator.BeginPrepare("gtx-timeout");
        now = now.AddSeconds(12);
        IReadOnlyList<string> timedOut = coordinator.EvaluatePrepareTimeouts();
        Assert.Single(timedOut);
        Assert.Equal("gtx-timeout", timedOut[0]);
        Assert.Equal(TwoPhaseCoordinatorState.Aborting, coordinator.GetTransactionSnapshot("gtx-timeout").State);

        coordinator.ForgetCompletedTransaction("gtx-1");
        DecisionQueryResult presumedAbort = coordinator.QueryDecision("gtx-1");
        Assert.True(presumedAbort.IsPresumedAbort);
        Assert.Equal(TwoPhaseCommitDecision.Abort, presumedAbort.Decision);

        IReadOnlyList<CoordinatorLogEntry> savedLog = coordinator.GetDecisionLog();
        TwoPhaseCommitCoordinator restarted = new(TimeSpan.FromSeconds(10), () => now);
        Assert.Equal(savedLog.Count, restarted.RecoverFromLog(savedLog));
        Assert.Equal(TwoPhaseCoordinatorState.Aborting, restarted.GetTransactionSnapshot("gtx-timeout").State);

        TwoPhaseCommitMetrics metrics = coordinator.GetMetrics();
        Assert.Equal(4L, metrics.TotalTransactionsStarted);
        Assert.Equal(2L, metrics.TotalCommitted);
        Assert.Equal(1L, metrics.TotalAborted);
        Assert.Equal(1L, metrics.TotalReadOnlyFastCommits);
        Assert.Equal(1L, metrics.TotalPrepareTimeouts);
        Assert.Equal(1L, metrics.TotalPresumedAbortQueries);
    }

    [Fact]
    public void TwoPhaseCommitCoordinator_RejectsInvalidStatesDuplicateVotesAndPrematureForget()
    {
        TwoPhaseCommitCoordinator coordinator = new();
        coordinator.BeginTransaction("gtx-err", new[] { "p1" });

        Assert.Throws<StrataStorageException>(() => coordinator.BeginTransaction("gtx-err"));
        Assert.Throws<StrataStorageException>(
            () => coordinator.RecordVote("gtx-err", "p1", TwoPhaseParticipantVote.ReadOnly));

        coordinator.BeginTransaction("gtx-empty");
        Assert.Throws<StrataStorageException>(() => coordinator.BeginPrepare("gtx-empty"));

        coordinator.BeginPrepare("gtx-err");
        Assert.Throws<ArgumentOutOfRangeException>(
            () => coordinator.RecordVote("gtx-err", "p1", TwoPhaseParticipantVote.PreparedCommit, preparedLsn: 0L));
        Assert.Throws<StrataStorageException>(
            () => coordinator.RecordVote("gtx-err", "missing", TwoPhaseParticipantVote.Abort));
        Assert.Throws<StrataStorageException>(() => coordinator.AcknowledgePhase2("gtx-err", "p1"));

        coordinator.RecordVote("gtx-err", "p1", TwoPhaseParticipantVote.PreparedCommit, preparedLsn: 77L);
        Assert.Throws<StrataStorageException>(
            () => coordinator.RecordVote("gtx-err", "p1", TwoPhaseParticipantVote.Abort));
        Assert.Throws<StrataStorageException>(() => coordinator.ForgetCompletedTransaction("gtx-err"));
    }

    [Fact]
    public void PreparedTxParticipantLog_PersistsCompactsDetectsCorruptionAndRecoversTruncatedTail()
    {
        DateTimeOffset now = new(2026, 12, 21, 11, 0, 0, TimeSpan.Zero);
        PreparedTxParticipantLog log = new(() => now);

        PreparedParticipantEntry e1 = log.LogPrepare(
            "gtx-10",
            "coord-1",
            localTxId: 501L,
            Encoding.UTF8.GetBytes("undo-a"),
            new[] { "users#1", "orders#9" });
        now = now.AddSeconds(5);
        _ = log.LogPrepare("gtx-11", "coord-1", localTxId: 502L, Encoding.UTF8.GetBytes("undo-b"));
        now = now.AddSeconds(5);
        _ = log.LogPrepare("gtx-12", "coord-1", localTxId: 503L, Encoding.UTF8.GetBytes("undo-c"));

        Assert.Equal(1L, e1.PrepareLsn);
        _ = log.LogCommit("gtx-10");
        _ = log.LogHeuristicDecision("gtx-12", commitDecision: false);

        IReadOnlyList<PreparedParticipantEntry> inDoubt = log.GetInDoubtTransactions();
        Assert.Single(inDoubt);
        Assert.Equal("gtx-11", inDoubt[0].GlobalTxId);
        Assert.Single(log.GetInDoubtOlderThan(TimeSpan.FromSeconds(4)));

        string tempDir = Path.Combine(Path.GetTempPath(), $"strata-2pc-test-{Guid.NewGuid():N}");
        string filePath = Path.Combine(tempDir, "participant.wal");
        try
        {
            log.SaveToFile(filePath);
            PreparedTxParticipantLog reloaded = PreparedTxParticipantLog.LoadFromFile(
                filePath,
                out ParticipantRecoverySummary fileSummary);
            Assert.Equal(5, fileSummary.RecordsReplayed);
            Assert.Equal(1, fileSummary.RecoveredPreparedCount);
            Assert.Equal(1, fileSummary.CommittedCount);
            Assert.Equal(1, fileSummary.HeuristicCount);
            Assert.Equal("undo-b", Encoding.UTF8.GetString(reloaded.GetEntryOrThrow("gtx-11").PreparedPayload));
            Assert.Equal(new[] { "users#1", "orders#9" }, reloaded.GetEntryOrThrow("gtx-10").LockResources);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }

        byte[] serialized = log.SerializeToBytes();
        byte[] corrupted = (byte[])serialized.Clone();
        corrupted[30] ^= 0x44;
        StrataStorageException crcEx = Assert.Throws<StrataStorageException>(
            () => { _ = PreparedTxParticipantLog.RecoverFromBytes(corrupted, out _); });
        Assert.Equal("ST8235", crcEx.Code);

        byte[] truncated = serialized.AsSpan(0, serialized.Length - 6).ToArray();
        Assert.Throws<StrataStorageException>(
            () => { _ = PreparedTxParticipantLog.RecoverFromBytes(truncated, out _, allowTruncatedTail: false); });

        PreparedTxParticipantLog tailRecovered = PreparedTxParticipantLog.RecoverFromBytes(
            truncated,
            out ParticipantRecoverySummary tailSummary,
            allowTruncatedTail: true);
        Assert.True(tailSummary.TruncatedTailSkipped);
        Assert.Equal(4, tailSummary.RecordsReplayed);
        Assert.Equal(ParticipantTxPhase.Prepared, tailRecovered.GetEntryOrThrow("gtx-12").Phase);

        int compacted = log.CompactResolvedEntries(includeHeuristicResolved: false);
        Assert.Equal(1, compacted);
        Assert.False(log.TryGetEntry("gtx-10", out _));
        Assert.Equal(ParticipantTxPhase.Prepared, log.GetEntryOrThrow("gtx-11").Phase);
        Assert.Equal(ParticipantTxPhase.HeuristicAborted, log.GetEntryOrThrow("gtx-12").Phase);

        Assert.Throws<StrataStorageException>(
            () => { _ = log.LogPrepare("gtx-11", "coord-1", 600L, Array.Empty<byte>()); });
        Assert.Throws<StrataStorageException>(() => { _ = log.LogCommit("gtx-12"); });
        Assert.Throws<StrataStorageException>(() => { _ = log.LogAbort("missing"); });
        Assert.Throws<StrataStorageException>(
            () => { _ = PreparedTxParticipantLog.RecoverFromBytes(new byte[20], out _); });
    }

    [Fact]
    public void HeuristicTxResolver_AppliesPoliciesResolvesManuallyAndDetectsCoordinatorConflicts()
    {
        DateTimeOffset now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
        PreparedTxParticipantLog participantLog = new(() => now);
        HeuristicPolicyConfig policy = new(
            HeuristicResolutionPolicy.ImpactAwareAbort,
            GracePeriod: TimeSpan.FromSeconds(10),
            HardTimeout: TimeSpan.FromSeconds(60),
            BlockedWaitersThreshold: 2,
            HeldLocksThreshold: 4);
        HeuristicTxResolver resolver = new(policy, () => now);

        _ = participantLog.LogPrepare("gtx-hot", "c1", 1L, new byte[] { 1 }, new[] { "t#1" });
        _ = participantLog.LogPrepare("gtx-calm", "c1", 2L, new byte[] { 2 }, new[] { "t#2" });
        _ = participantLog.LogPrepare("gtx-manual", "c1", 3L, new byte[] { 3 }, new[] { "t#3" });
        _ = participantLog.LogPrepare("gtx-clean", "c1", 4L, new byte[] { 4 });

        now = now.AddSeconds(15);
        Dictionary<string, int> waiters = new() { ["gtx-hot"] = 3, ["gtx-calm"] = 0 };

        IReadOnlyList<InDoubtCandidateAssessment> assessed = resolver.AssessInDoubtTransactions(participantLog, waiters);
        Assert.Equal(4, assessed.Count);
        Assert.Equal("gtx-hot", assessed[0].GlobalTxId);
        Assert.Equal(HeuristicRecommendationAction.RecommendAbort, assessed[0].RecommendedAction);
        Assert.Equal(HeuristicRecommendationAction.Wait, assessed.Single(a => a.GlobalTxId == "gtx-calm").RecommendedAction);

        IReadOnlyList<HeuristicResolutionAuditEntry> autoApplied = resolver.ApplyPolicyResolutions(participantLog, waiters);
        Assert.Single(autoApplied);
        Assert.Equal("gtx-hot", autoApplied[0].GlobalTxId);
        Assert.Equal(ParticipantTxPhase.HeuristicAborted, participantLog.GetEntryOrThrow("gtx-hot").Phase);

        HeuristicResolutionAuditEntry manualEntry = resolver.ResolveManually(
            participantLog,
            "gtx-manual",
            HeuristicDecisionKind.Commit,
            "DBA verified replica write durability");
        Assert.False(manualEntry.IsAutomatic);
        Assert.Equal(ParticipantTxPhase.HeuristicCommitted, participantLog.GetEntryOrThrow("gtx-manual").Phase);

        HeuristicReconciliationResult clean = resolver.ReconcileWithCoordinator(
            "gtx-clean",
            TwoPhaseCommitDecision.Commit,
            participantLog);
        Assert.Equal(HeuristicReconciliationOutcome.CleanCoordinatorResolution, clean.Outcome);
        Assert.Equal(ParticipantTxPhase.Committed, participantLog.GetEntryOrThrow("gtx-clean").Phase);

        HeuristicReconciliationResult matched = resolver.ReconcileWithCoordinator(
            "gtx-hot",
            TwoPhaseCommitDecision.Abort,
            participantLog);
        Assert.Equal(HeuristicReconciliationOutcome.MatchedHeuristic, matched.Outcome);
        Assert.Null(matched.Conflict);

        StrataStorageException conflictEx = Assert.Throws<StrataStorageException>(
            () => { _ = resolver.ReconcileWithCoordinatorOrThrow("gtx-manual", TwoPhaseCommitDecision.Abort, participantLog); });
        Assert.Equal("ST8244", conflictEx.Code);

        IReadOnlyList<HeuristicConflictRecord> pendingConflicts = resolver.GetPendingConflicts();
        Assert.Single(pendingConflicts);
        Assert.Equal("gtx-manual", pendingConflicts[0].GlobalTxId);
        Assert.Equal(HeuristicDecisionKind.Commit, pendingConflicts[0].HeuristicDecision);
        Assert.Equal(TwoPhaseCommitDecision.Abort, pendingConflicts[0].CoordinatorDecision);

        HeuristicConflictRecord acked = resolver.AcknowledgeConflict(
            "gtx-manual",
            "Applied compensating ledger entry #8841");
        Assert.True(acked.IsAcknowledged);
        Assert.Empty(resolver.GetPendingConflicts());

        HeuristicResolverMetrics metrics = resolver.GetMetrics();
        Assert.Equal(1L, metrics.TotalAutoResolutions);
        Assert.Equal(1L, metrics.TotalManualResolutions);
        Assert.Equal(1L, metrics.TotalMatchedReconciliations);
        Assert.Equal(1L, metrics.TotalMismatchConflicts);
        Assert.Equal(0, metrics.PendingUnacknowledgedConflicts);

        Assert.Throws<StrataStorageException>(
            () => resolver.ResolveManually(participantLog, "gtx-manual", HeuristicDecisionKind.Abort, "retry"));
        Assert.Throws<StrataStorageException>(
            () => resolver.AcknowledgeConflict("gtx-manual", "duplicate ack"));
        Assert.Throws<StrataStorageException>(
            () => resolver.ReconcileWithCoordinator("gtx-calm", TwoPhaseCommitDecision.Undecided, participantLog));
    }
}
