using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Strata.Core.Transactions.Pipeline;
using Xunit;

namespace Strata.Core.Tests.Transactions.Pipeline;

public sealed class CommitPipelineTests
{
    [Fact]
    public void CommitGroupLeader_CoalescesLeaderAndFollowersAndAdvancesDurableLsn()
    {
        CommitGroupLeader leader = new(maxPendingRequests: 8, initialDurableLsn: 10);

        GroupCommitAssignment first = leader.Submit(new GroupCommitRequest(101, 20, 128, 100));
        GroupCommitAssignment second = leader.Submit(new GroupCommitRequest(102, 30, 256, 105));
        GroupCommitAssignment third = leader.Submit(new GroupCommitRequest(103, 40, 256, 110));

        Assert.Equal(CommitParticipantRole.Leader, first.Role);
        Assert.Equal(CommitParticipantRole.Follower, second.Role);
        Assert.Equal(CommitParticipantRole.Follower, third.Role);

        Assert.False(leader.TryFormBatch(maxBatchCount: 4, maxBatchBytes: 1024, nowTicks: 115, maxCoalesceTicks: 50, out _));
        Assert.True(leader.TryFormBatch(maxBatchCount: 2, maxBatchBytes: 1024, nowTicks: 160, maxCoalesceTicks: 50, out GroupCommitBatch? batch));
        Assert.NotNull(batch);
        Assert.Equal(2, batch!.Requests.Count);
        Assert.Equal(30, batch.MaxLsn);
        Assert.Equal(384, batch.TotalBytes);

        GroupCommitBatchOutcome outcome = leader.CompleteBatch(batch.BatchId, succeeded: true);
        Assert.True(outcome.Succeeded);
        Assert.Equal(30, outcome.FlushedLsn);

        CommitGroupLeaderSnapshot snap = leader.Snapshot();
        Assert.Equal(CommitLeaderState.Collecting, snap.State);
        Assert.Equal(30, snap.LastDurableLsn);
        Assert.Equal(1, snap.PendingCount);
        Assert.Equal(2, snap.TotalFollowersCoalesced);
        Assert.Equal(2.0, snap.AverageBatchSize);
    }

    [Fact]
    public void CommitGroupLeader_RejectsDuplicateAndHandlesFailedBatch()
    {
        CommitGroupLeader leader = new(maxPendingRequests: 2, initialDurableLsn: 5);
        leader.Submit(new GroupCommitRequest(1, 10, 64, 0, Urgent: true));

        Assert.Throws<InvalidOperationException>(() =>
            leader.Submit(new GroupCommitRequest(1, 12, 64, 1)));

        Assert.True(leader.TryFormBatch(maxBatchCount: 4, maxBatchBytes: 512, nowTicks: 1, maxCoalesceTicks: 100, out GroupCommitBatch? batch));
        GroupCommitBatchOutcome failed = leader.CompleteBatch(batch!.BatchId, succeeded: false, errorMessage: "disk full");

        Assert.False(failed.Succeeded);
        Assert.Equal(5, failed.FlushedLsn);
        Assert.Equal("disk full", failed.ErrorMessage);
        Assert.Equal(1, leader.Snapshot().TotalBatchesFailed);
    }

    [Fact]
    public async Task FlushTicketWaiter_ResolvesOutOfOrderAndHandlesCancellation()
    {
        FlushTicketWaiter waiter = new(initialDurableLsn: 10);

        FlushTicket alreadyDone = waiter.IssueTicket(1, 10);
        FlushTicket t20 = waiter.IssueTicket(2, 20);
        FlushTicket t30 = waiter.IssueTicket(3, 30);
        FlushTicket t40 = waiter.IssueTicket(4, 40);

        Assert.Equal(FlushTicketStatus.Flushed, waiter.GetTicketStatus(alreadyDone.TicketId));

        int woken = waiter.MarkFlushedUpTo(25);
        Assert.Equal(1, woken);
        FlushWaitResult res20 = waiter.Wait(t20.TicketId, TimeSpan.FromMilliseconds(50));
        Assert.Equal(FlushTicketStatus.Flushed, res20.Status);

        using CancellationTokenSource cts = new();
        Task<FlushWaitResult> cancelTask = waiter.WaitAsync(t40.TicketId, cts.Token);
        cts.Cancel();
        FlushWaitResult cancelled = await cancelTask;
        Assert.Equal(FlushTicketStatus.Cancelled, cancelled.Status);

        int failedCount = waiter.FailUpTo(30, "I/O error");
        Assert.Equal(1, failedCount);
        Assert.Equal(FlushTicketStatus.Failed, waiter.GetTicketStatus(t30.TicketId));

        FlushWaiterSnapshot snap = waiter.Snapshot();
        Assert.Equal(0, snap.PendingWaiterCount);
        Assert.Equal(2, snap.FlushedCount);
        Assert.Equal(1, snap.FailedCount);
        Assert.Equal(1, snap.CancelledCount);
    }

    [Fact]
    public void WriteAheadBatchQueue_EnforcesCapacityMonotonicityAndFlushTriggers()
    {
        WriteAheadBatchQueue queue = new(maxItems: 3, maxBytes: 300, requireMonotonicLsn: true);

        Assert.True(queue.TryEnqueue(1, 10, 100, 1000, out _));
        Assert.False(queue.TryEnqueue(2, 10, 50, 1001, out _));
        Assert.True(queue.TryEnqueue(2, 20, 150, 1002, out _));
        Assert.False(queue.TryEnqueue(3, 30, 100, 1003, out _));

        Assert.False(queue.ShouldTriggerFlush(countThreshold: 5, byteThreshold: 400, maxAgeTicks: 50, nowTicks: 1020));
        Assert.True(queue.ShouldTriggerFlush(countThreshold: 5, byteThreshold: 400, maxAgeTicks: 50, nowTicks: 1060));

        IReadOnlyList<WalBatchItem> batch = queue.DequeueBatch(maxCount: 5, maxBytes: 200);
        Assert.Single(batch);
        Assert.Equal(10, batch[0].Lsn);

        int dropped = queue.DropTransaction(2);
        Assert.Equal(1, dropped);
        Assert.Equal(0, queue.Snapshot().Count);
        Assert.Equal(2, queue.Snapshot().RejectedCount);
    }

    [Fact]
    public void DurabilityFsyncMetrics_TracksPercentilesStdDevAndSla()
    {
        DurabilityFsyncMetrics metrics = new();

        metrics.RecordFsync(80, commitCount: 2, bytesFlushed: 512, succeeded: true);
        metrics.RecordFsync(200, commitCount: 4, bytesFlushed: 1024, succeeded: true);
        metrics.RecordFsync(900, commitCount: 3, bytesFlushed: 768, succeeded: true);
        metrics.RecordFsync(4_000, commitCount: 0, bytesFlushed: 0, succeeded: false);
        metrics.RecordWaiterDelay(1_200);

        DurabilityMetricsSnapshot snap = metrics.BuildSnapshot();
        Assert.Equal(4, snap.TotalFsyncCount);
        Assert.Equal(1, snap.FailedFsyncCount);
        Assert.Equal(9, snap.TotalCommitsFlushed);
        Assert.Equal(2304, snap.TotalBytesFlushed);
        Assert.Equal(3.0, snap.AverageCommitsPerFsync);
        Assert.Equal(0.25, snap.FailureRate);
        Assert.True(snap.StdDevFsyncMicros > 0);
        Assert.Equal(1200, snap.MaxWaiterMicros);

        DurabilitySlaEvaluation sla = metrics.EvaluateSla(targetP99Micros: 1_000, maxFailureRate: 0.05);
        Assert.False(sla.Passed);
        Assert.Equal(2, sla.Violations.Count);
    }

    [Fact]
    public void TransactionReceiptLedger_SupportsIdempotencyInDoubtProtectionAndChecksums()
    {
        TransactionReceiptLedger ledger = new(maxReceipts: 2);

        TransactionReceipt r1 = ledger.RecordCommit(10, batchId: 1, startLsn: 100, commitLsn: 120, payloadBytes: 256, recordedAtTicks: 10);
        TransactionReceipt r1Dup = ledger.RecordCommit(10, batchId: 1, startLsn: 100, commitLsn: 120, payloadBytes: 256, recordedAtTicks: 20);
        Assert.Equal(r1, r1Dup);
        Assert.True(ledger.VerifyReceipt(10));

        Assert.Throws<InvalidOperationException>(() =>
            ledger.RecordAbort(10, batchId: 1, startLsn: 100, abortLsn: 120, payloadBytes: 256, recordedAtTicks: 25));

        ledger.RecordInDoubt(11, batchId: 2, startLsn: 130, lastLsn: 140, payloadBytes: 128, recordedAtTicks: 30);
        Assert.Equal(1, ledger.PruneThroughLsn(150));
        Assert.False(ledger.TryGetReceipt(10, out _));
        Assert.True(ledger.TryGetReceipt(11, out _));

        TransactionReceipt resolved = ledger.ResolveInDoubt(11, resolutionLsn: 145, committed: true, resolvedAtTicks: 40);
        Assert.Equal(ReceiptStatus.Committed, resolved.Status);
        Assert.True(ledger.VerifyReceipt(11));

        ReceiptLedgerSummary summary = ledger.GetSummary();
        Assert.Equal(1, summary.CommittedCount);
        Assert.Equal(0, summary.InDoubtCount);
        Assert.Equal(1, summary.PrunedCount);
    }
}
