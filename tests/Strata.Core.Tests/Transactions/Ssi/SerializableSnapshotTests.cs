using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Strata.Core.Storage;
using Strata.Core.Transactions.Ssi;
using Xunit;

namespace Strata.Core.Tests.Transactions.Ssi;

public sealed class SerializableSnapshotTests
{
    [Fact]
    public void CommitTimestampOracle_TracksSnapshotsMonotonicCommitsConcurrencyAndPruning()
    {
        CommitTimestampOracle oracle = new(initialTimestamp: 10, maxExternalAdvanceJump: 500);
        Assert.Equal(10, oracle.CurrentTimestamp);
        Assert.Equal(10, oracle.HighWaterMark);

        SsiSnapshotWatermark w1 = oracle.BeginSnapshot(1);
        Assert.Equal(10, w1.ReadTimestamp);
        Assert.Equal(1, w1.OldestActiveTxId);
        Assert.Equal(1, w1.ActiveTransactionCount);

        SsiSnapshotWatermark w2 = oracle.BeginSnapshot(2);
        Assert.Equal(10, w2.ReadTimestamp);
        Assert.Equal(1, w2.OldestActiveTxId);
        Assert.Equal(2, w2.ActiveTransactionCount);

        Assert.True(oracle.AreConcurrent(1, 2));
        Assert.False(oracle.AreConcurrent(1, 1));

        CommitTimestampAllocation alloc1 = oracle.AllocateCommitTimestamp(1);
        Assert.Equal(11, alloc1.CommitTimestamp);
        Assert.Equal(10, alloc1.SnapshotTimestamp);
        Assert.Equal(1, alloc1.LifetimeSpan);

        SsiSnapshotWatermark w3 = oracle.BeginSnapshot(3);
        Assert.Equal(11, w3.ReadTimestamp);
        Assert.Equal(2, w3.OldestActiveTxId);

        Assert.True(oracle.AreConcurrent(1, 2));
        Assert.False(oracle.AreConcurrent(1, 3));
        Assert.True(oracle.AreConcurrent(2, 3));

        Assert.False(oracle.IsCommittedVisibleTo(1, 2));
        Assert.True(oracle.IsCommittedVisibleTo(1, 3));
        Assert.True(oracle.IsCommittedVisibleTo(2, 2));

        Assert.Equal(10, oracle.GetOldestActiveSnapshotTimestamp());
        Assert.Equal(10, oracle.GetSafeGarbageCollectionWatermark());

        StrataStorageException pruneEx = Assert.Throws<StrataStorageException>(
            () => oracle.PruneCommittedBefore(11, enforceSafeWatermark: true));
        Assert.Equal("ST8106", pruneEx.Code);

        Assert.True(oracle.MarkAborted(2));
        Assert.False(oracle.MarkAborted(2));
        Assert.False(oracle.AreConcurrent(2, 3));

        CommitTimestampAllocation alloc3 = oracle.AllocateCommitTimestamp(3, minRequiredTimestamp: 20);
        Assert.Equal(20, alloc3.CommitTimestamp);
        Assert.Equal(25, oracle.AdvanceToAtLeast(25));
        Assert.Equal(25, oracle.AdvanceToAtLeast(18));

        Assert.Equal(25, oracle.GetSafeGarbageCollectionWatermark());
        Assert.Equal(2, oracle.PruneCommittedBefore(20));
        Assert.Equal(0, oracle.RetainedCommitCount);

        CommitOracleSnapshot diag = oracle.GetDiagnostics();
        Assert.Equal(25, diag.CurrentTimestamp);
        Assert.Equal(2, diag.TotalCommitted);
        Assert.Equal(1, diag.TotalAborted);
        Assert.Equal(1, diag.ExternalSyncAdvances);

        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = new CommitTimestampOracle(0); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = new CommitTimestampOracle(1, 0); });
        Assert.Throws<ArgumentOutOfRangeException>(() => oracle.BeginSnapshot(0));
        Assert.Equal("ST8101", Assert.Throws<StrataStorageException>(() => oracle.BeginSnapshot(1)).Code);
        Assert.Equal("ST8102", Assert.Throws<StrataStorageException>(() => oracle.MarkAborted(1)).Code);
        Assert.Equal("ST8103", Assert.Throws<StrataStorageException>(() => oracle.AllocateCommitTimestamp(2)).Code);
        Assert.Equal("ST8104", Assert.Throws<StrataStorageException>(() => oracle.AllocateCommitTimestamp(999)).Code);
        Assert.Equal("ST8105", Assert.Throws<StrataStorageException>(() => oracle.AdvanceToAtLeast(1000)).Code);
    }

    [Fact]
    public void RwAntidependencyGraph_TracksPointAndRangePredicatesCommitUpdatesAndRemoval()
    {
        RwAntidependencyGraph graph = new();

        Assert.Empty(graph.RecordRead(1, "Accounts", "k100"));
        Assert.Empty(graph.RecordRangeRead(1, "orders", "a010", "a050"));

        HashSet<long> concurrentWith2 = new() { 1, 3 };
        IReadOnlyList<RwConflictEdge> write1Edges = graph.RecordWrite(2, "accounts", "k100", concurrentWith2);
        Assert.Single(write1Edges);
        Assert.Equal(1, write1Edges[0].ReaderTxId);
        Assert.Equal(2, write1Edges[0].WriterTxId);
        Assert.False(write1Edges[0].WriterCommitted);

        Assert.Empty(graph.RecordWrite(2, "orders", "a009", concurrentWith2));
        Assert.Empty(graph.RecordWrite(2, "orders", "a051", concurrentWith2));
        IReadOnlyList<RwConflictEdge> rangeHit = graph.RecordWrite(2, "Orders", "a025", concurrentWith2);
        Assert.Single(rangeHit);
        Assert.Equal("a025", rangeHit[0].ResourceKey);

        IReadOnlyList<RwConflictEdge> readAfterWrite = graph.RecordRead(3, "orders", "a025", new HashSet<long> { 2 });
        Assert.Single(readAfterWrite);
        Assert.Equal(3, readAfterWrite[0].ReaderTxId);
        Assert.Equal(2, readAfterWrite[0].WriterTxId);

        Assert.Empty(graph.RecordRead(4, "orders", "a025", new HashSet<long>()));

        IReadOnlyList<RwConflictEdge> secondReadAfterWrite = graph.RecordRead(3, "accounts", "k100", new HashSet<long> { 2 });
        Assert.Single(secondReadAfterWrite);
        Assert.Empty(graph.RecordRead(3, "accounts", "k100", new HashSet<long> { 2 }));
        Assert.True(graph.AddRwConflict(2, 3, "ledger", "l1"));
        Assert.False(graph.AddRwConflict(2, 3, "ledger", "l1"));
        Assert.True(graph.HasInAndOutConflicts(2));

        int updated = graph.MarkWriterCommitted(2, commitTimestamp: 42);
        Assert.Equal(4, updated);
        Assert.All(graph.GetIncomingEdges(2), static e =>
        {
            Assert.True(e.WriterCommitted);
            Assert.Equal(42, e.WriterCommitTimestamp);
        });

        TransactionConflictSummary summary2 = graph.GetTransactionSummary(2);
        Assert.Equal(4, summary2.InConflictCount);
        Assert.Equal(1, summary2.OutConflictCount);
        Assert.Equal(3, summary2.WriteCount);

        TransactionConflictSummary summary1 = graph.GetTransactionSummary(1);
        Assert.Equal(1, summary1.PointReadCount);
        Assert.Equal(1, summary1.RangeReadCount);

        int removedEdges = graph.RemoveTransaction(2);
        Assert.Equal(5, removedEdges);
        Assert.Equal(0, graph.EdgeCount);
        Assert.False(graph.HasEdge(1, 2));

        Assert.Equal("ST8110", Assert.Throws<StrataStorageException>(() => graph.RecordRangeRead(1, "t", "z", "a")).Code);
        Assert.Equal("ST8111", Assert.Throws<StrataStorageException>(() => graph.AddRwConflict(5, 5, "t", "k")).Code);
        Assert.Throws<ArgumentException>(() => graph.RecordRead(1, "  ", "k1"));
        Assert.Throws<ArgumentOutOfRangeException>(() => graph.MarkWriterCommitted(2, 0));
    }

    [Fact]
    public void DangerousStructureDetector_DistinguishesCommitOrderRefinedVsStrictPolicyAndLateEdges()
    {
        RwAntidependencyGraph graph = new();
        graph.AddRwConflict(1, 2, "t", "y");
        graph.AddRwConflict(2, 3, "t", "z");

        Dictionary<long, SsiLifecycleInfo> states = new()
        {
            [1] = new SsiLifecycleInfo(SsiTransactionStatus.Active, 1, null),
            [2] = new SsiLifecycleInfo(SsiTransactionStatus.Active, 1, null),
            [3] = new SsiLifecycleInfo(SsiTransactionStatus.Active, 1, null)
        };

        DangerousStructureDetector refined = new(SsiDetectionPolicy.CommitOrderRefined);
        DangerousStructureDetector strict = new(SsiDetectionPolicy.StrictCahillPivot);

        SsiCommitValidationResult refinedT2Early = refined.EvaluateCommit(2, graph, id => states[id]);
        Assert.True(refinedT2Early.AllowedToCommit);

        SsiCommitValidationResult strictT2Early = strict.EvaluateCommit(2, graph, id => states[id]);
        Assert.False(strictT2Early.AllowedToCommit);
        Assert.Equal(2, strictT2Early.RecommendedAbortTxId);
        Assert.Single(strictT2Early.DangerousStructures);

        states[3] = new SsiLifecycleInfo(SsiTransactionStatus.Committed, 1, 5);
        SsiCommitValidationResult refinedT2AfterT3 = refined.EvaluateCommit(2, graph, id => states[id]);
        Assert.False(refinedT2AfterT3.AllowedToCommit);
        Assert.Equal(2, refinedT2AfterT3.RecommendedAbortTxId);
        Assert.Equal(1, refined.TotalRejectedCommits);

        states[2] = new SsiLifecycleInfo(SsiTransactionStatus.Committed, 1, 8);
        SsiCommitValidationResult lateT1Validation = refined.EvaluateCommit(1, graph, id => states[id]);
        Assert.False(lateT1Validation.AllowedToCommit);
        Assert.Equal(1, lateT1Validation.RecommendedAbortTxId);
        Assert.Equal("late_edge_with_t3_committed_before_pivot", lateT1Validation.DangerousStructures[0].TriggerReason);

        states[2] = new SsiLifecycleInfo(SsiTransactionStatus.Committed, 1, 4);
        states[3] = new SsiLifecycleInfo(SsiTransactionStatus.Committed, 1, 9);
        Assert.True(refined.EvaluateCommit(1, graph, id => states[id]).AllowedToCommit);

        IReadOnlyList<DangerousStructureMatch> strictScan = strict.ScanDangerousStructures(graph, id => states[id]);
        Assert.Single(strictScan);
        Assert.Equal(1, strict.SelectVictimForStructure(strictScan[0], id => states[id]));

        states[3] = new SsiLifecycleInfo(SsiTransactionStatus.Aborted, 1, null);
        Assert.Empty(strict.ScanDangerousStructures(graph, id => states[id]));

        states[2] = new SsiLifecycleInfo(SsiTransactionStatus.Committed, 1, 4);
        Assert.Equal("ST8120", Assert.Throws<StrataStorageException>(() => refined.EvaluateCommit(2, graph, id => states[id])).Code);
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = new DangerousStructureDetector((SsiDetectionPolicy)99); });
    }

    [Fact]
    public void EpochGarbageCollector_EnforcesTwoHopClusterBarrierBeforeReclaimingCommittedTransactions()
    {
        RwAntidependencyGraph graph = new();
        EpochGarbageCollector gcWithBarrier = new(highWatermarkRetainedCount: 2, requireClusterBarrierForReclaim: true);

        gcWithBarrier.RegisterActiveTransaction(10, startTimestamp: 1);
        gcWithBarrier.RegisterActiveTransaction(20, startTimestamp: 2);
        gcWithBarrier.RegisterActiveTransaction(30, startTimestamp: 1);
        gcWithBarrier.RegisterActiveTransaction(40, startTimestamp: 6);

        graph.AddRwConflict(20, 10, "acct", "k1");
        graph.AddRwConflict(40, 20, "acct", "k2");

        gcWithBarrier.MarkTransactionCommitted(10, commitTimestamp: 5);
        gcWithBarrier.MarkTransactionCommitted(30, commitTimestamp: 4);
        gcWithBarrier.MarkTransactionCommitted(20, commitTimestamp: 8);
        graph.MarkWriterCommitted(10, 5);
        graph.MarkWriterCommitted(20, 8);

        Assert.True(gcWithBarrier.GetDiagnostics().IsUnderPressure);

        EpochCollectionResult firstCollect = gcWithBarrier.Collect(graph);
        Assert.Equal(6, firstCollect.SafeHorizonTimestamp);
        Assert.Single(firstCollect.ReclaimedTransactionIds);
        Assert.Equal(30, firstCollect.ReclaimedTransactionIds[0]);
        Assert.Equal(2, firstCollect.RetainedCommittedCount);

        IReadOnlyList<CommittedTransactionRetention> retained = gcWithBarrier.GetRetainedTransactions(graph);
        Assert.Equal(2, retained.Count);
        Assert.All(retained, static r => Assert.True(r.HasActiveConcurrentNeighbors));

        gcWithBarrier.MarkTransactionCommitted(40, commitTimestamp: 12);
        EpochCollectionResult secondCollect = gcWithBarrier.Collect(graph, oracle: null, maxReclaimCount: 2);
        Assert.Equal(2, secondCollect.ReclaimedTransactionCount);
        Assert.Equal(2, secondCollect.ReclaimedGraphEdges);
        Assert.Equal(1, gcWithBarrier.RetainedCommittedCount);

        EpochCollectionResult finalCollect = gcWithBarrier.Collect(graph);
        Assert.Equal(1, finalCollect.ReclaimedTransactionCount);
        Assert.Equal(0, graph.EdgeCount);

        EpochGarbageCollector gcNoBarrier = new(highWatermarkRetainedCount: 10, requireClusterBarrierForReclaim: false);
        RwAntidependencyGraph unbarrieredGraph = new();
        gcNoBarrier.RegisterActiveTransaction(100, 1);
        gcNoBarrier.RegisterActiveTransaction(200, 2);
        gcNoBarrier.RegisterActiveTransaction(300, 6);
        unbarrieredGraph.AddRwConflict(200, 100, "t", "x");
        gcNoBarrier.MarkTransactionCommitted(100, 5);
        gcNoBarrier.MarkTransactionCommitted(200, 8);
        EpochCollectionResult unbarrieredResult = gcNoBarrier.Collect(unbarrieredGraph);
        Assert.Equal(new long[] { 100 }, unbarrieredResult.ReclaimedTransactionIds);

        gcWithBarrier.RegisterActiveTransaction(500, 1);
        Assert.Equal("ST8140", Assert.Throws<StrataStorageException>(() => gcWithBarrier.RegisterActiveTransaction(500, 1)).Code);
        Assert.Equal("ST8142", Assert.Throws<StrataStorageException>(() => gcWithBarrier.MarkTransactionCommitted(999, 10)).Code);
        gcWithBarrier.RegisterActiveTransaction(501, 15);
        Assert.Equal("ST8143", Assert.Throws<StrataStorageException>(() => gcWithBarrier.MarkTransactionCommitted(501, 10)).Code);
        Assert.True(gcWithBarrier.MarkTransactionAborted(501));
    }

    [Fact]
    public void SerializableSnapshotTracker_PreventsTwoTxWriteSkewAndPhantomRangeSkew()
    {
        SerializableSnapshotTracker tracker = new();

        SsiTransactionHandle t1 = tracker.BeginTransaction();
        SsiTransactionHandle t2 = tracker.BeginTransaction();

        tracker.RecordRead(t1.TransactionId, "doctors", "alice");
        tracker.RecordRead(t1.TransactionId, "doctors", "bob");
        tracker.RecordRead(t2.TransactionId, "doctors", "alice");
        tracker.RecordRead(t2.TransactionId, "doctors", "bob");

        tracker.RecordWrite(t1.TransactionId, "doctors", "alice");
        tracker.RecordWrite(t2.TransactionId, "doctors", "bob");

        SsiCommitOutcome c1 = tracker.TryCommit(t1.TransactionId);
        Assert.True(c1.Committed);
        Assert.NotNull(c1.CommitTimestamp);

        SsiCommitOutcome c2 = tracker.TryCommit(t2.TransactionId);
        Assert.False(c2.Committed);
        Assert.Equal(t2.TransactionId, c2.AbortedVictimTxId);
        Assert.Single(c2.DangerousStructures);
        Assert.Equal(SsiTransactionStatus.Aborted, tracker.GetTransaction(t2.TransactionId).Status);

        SsiTransactionHandle p1 = tracker.BeginTransaction();
        SsiTransactionHandle p2 = tracker.BeginTransaction();
        tracker.RecordRangeRead(p1.TransactionId, "shifts", "2026-12-01", "2026-12-31");
        tracker.RecordRangeRead(p2.TransactionId, "shifts", "2026-12-01", "2026-12-31");
        tracker.RecordWrite(p1.TransactionId, "shifts", "2026-12-10");
        tracker.RecordWrite(p2.TransactionId, "shifts", "2026-12-11");

        Assert.True(tracker.TryCommit(p1.TransactionId).Committed);
        StrataStorageException ex = Assert.Throws<StrataStorageException>(() => tracker.CommitOrThrow(p2.TransactionId));
        Assert.Equal("ST8134", ex.Code);

        EpochCollectionResult gcResult = tracker.RunGarbageCollection();
        Assert.Equal(2, gcResult.ReclaimedTransactionCount);
        Assert.Equal(0, tracker.ConflictGraph.EdgeCount);
    }

    [Fact]
    public void SerializableSnapshotTracker_PreventsFeketeReadOnlyAnomalyAndFirstCommitterWins()
    {
        SerializableSnapshotTracker tracker = new();

        SsiTransactionHandle t3 = tracker.BeginTransaction();
        SsiTransactionHandle t2 = tracker.BeginTransaction();

        tracker.RecordRead(t2.TransactionId, "balances", "x");
        tracker.RecordWrite(t3.TransactionId, "balances", "x");
        long t3Commit = tracker.CommitOrThrow(t3.TransactionId);

        tracker.RecordWrite(t2.TransactionId, "balances", "y");

        SsiTransactionHandle t1ReadOnly = tracker.BeginTransaction(isReadOnly: true);
        Assert.True(tracker.CanReadVersion(t1ReadOnly.TransactionId, t3.TransactionId, t3Commit));
        Assert.False(tracker.CanReadVersion(t1ReadOnly.TransactionId, t2.TransactionId, writerCommitTimestamp: null));

        long t2Commit = tracker.CommitOrThrow(t2.TransactionId);
        Assert.False(tracker.CanReadVersion(t1ReadOnly.TransactionId, t2.TransactionId, t2Commit));

        tracker.RecordRead(t1ReadOnly.TransactionId, "balances", "x");
        tracker.RecordRead(t1ReadOnly.TransactionId, "balances", "y");

        SsiCommitOutcome roOutcome = tracker.TryCommit(t1ReadOnly.TransactionId);
        Assert.False(roOutcome.Committed);
        Assert.Equal(t1ReadOnly.TransactionId, roOutcome.AbortedVictimTxId);

        SsiTransactionHandle w1 = tracker.BeginTransaction();
        SsiTransactionHandle w2 = tracker.BeginTransaction();
        tracker.RecordWrite(w1.TransactionId, "inventory", "sku-1");
        tracker.RecordWrite(w2.TransactionId, "inventory", "sku-1");
        Assert.True(tracker.TryCommit(w1.TransactionId).Committed);
        SsiCommitOutcome fcwFail = tracker.TryCommit(w2.TransactionId);
        Assert.False(fcwFail.Committed);
        Assert.Contains("First-committer-wins", fcwFail.FailureReason);

        SsiTransactionHandle w3 = tracker.BeginTransaction(explicitTxId: 500);
        SsiTransactionHandle w4 = tracker.BeginTransaction();
        tracker.RecordWrite(w3.TransactionId, "inventory", "sku-2");
        tracker.CommitOrThrow(w3.TransactionId);
        StrataStorageException immediateFcw = Assert.Throws<StrataStorageException>(
            () => tracker.RecordWrite(w4.TransactionId, "inventory", "sku-2"));
        Assert.Equal("ST8132", immediateFcw.Code);
        Assert.True(tracker.Abort(w4.TransactionId));
        Assert.False(tracker.Abort(w4.TransactionId));

        SsiTransactionHandle roViolation = tracker.BeginTransaction(isReadOnly: true);
        Assert.Equal("ST8131", Assert.Throws<StrataStorageException>(() => tracker.RecordWrite(roViolation.TransactionId, "t", "k")).Code);
        Assert.Equal("ST8133", Assert.Throws<StrataStorageException>(() => tracker.Abort(w3.TransactionId)).Code);
        Assert.Equal("ST8130", Assert.Throws<StrataStorageException>(() => tracker.GetTransaction(99999)).Code);
    }

    [Fact]
    public async Task SerializableSnapshotTracker_HandlesConcurrentMultiThreadTransactionsAndGcCleanly()
    {
        SerializableSnapshotTracker tracker = new();

        Task[] workers = Enumerable.Range(0, 8).Select(workerId => Task.Run(() =>
        {
            for (int iter = 0; iter < 25; iter++)
            {
                SsiTransactionHandle tx = tracker.BeginTransaction();
                string keyA = $"row-{(workerId + iter) % 6}";
                string keyB = $"row-{(workerId + iter + 1) % 6}";
                tracker.RecordRead(tx.TransactionId, "accounts", keyA);
                tracker.RecordRead(tx.TransactionId, "accounts", keyB);
                try
                {
                    tracker.RecordWrite(tx.TransactionId, "accounts", keyA);
                    _ = tracker.TryCommit(tx.TransactionId);
                }
                catch (StrataStorageException)
                {
                    _ = tracker.Abort(tx.TransactionId);
                }
            }
        })).ToArray();

        await Task.WhenAll(workers);

        EpochCollectionResult gc = tracker.RunGarbageCollection();
        SsiTrackerMetrics metrics = tracker.GetMetrics();

        Assert.Equal(200, metrics.TotalBegun);
        Assert.Equal(0, metrics.ActiveTransactionCount);
        Assert.Equal(0, metrics.RetainedCommittedCount);
        Assert.Equal(0, metrics.GraphEdgeCount);
        Assert.Equal(metrics.TotalBegun, metrics.TotalCommitted + metrics.TotalAbortedByClient + metrics.TotalAbortedByConflict);
        Assert.True(gc.ReclaimedTransactionCount > 0);
    }
}
