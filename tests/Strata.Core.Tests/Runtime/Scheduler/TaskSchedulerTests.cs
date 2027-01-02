using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Strata.Core.Runtime.Scheduler;
using Xunit;

namespace Strata.Core.Tests.Runtime.Scheduler;

public sealed class TaskSchedulerTests
{
    [Fact]
    public async Task CooperativePool_ExecutesMultiStepAndYieldsFairly()
    {
        using var pool = new CooperativeQueryWorkerPool(workerCount: 1, maxSlicesPerTurn: 1);
        pool.Pause();

        var trace = new List<string>();
        int stepsA = 0;
        int stepsB = 0;

        CooperativeWorkItem a = pool.Enqueue("interactive", priority: 10, _ =>
        {
            trace.Add($"A{++stepsA}");
            return stepsA < 3;
        });

        CooperativeWorkItem b = pool.Enqueue("interactive", priority: 10, _ =>
        {
            trace.Add($"B{++stepsB}");
            return stepsB < 3;
        });

        pool.Resume();
        Assert.Equal(QueryWorkState.Completed, await a.Completion);
        Assert.Equal(QueryWorkState.Completed, await b.Completion);
        Assert.Equal(new[] { "A1", "B1", "A2", "B2", "A3", "B3" }, trace);
        Assert.Equal(3, a.ExecutedSlices);
        Assert.Equal(6, pool.GetSnapshot().TotalSlicesExecuted);
    }

    [Fact]
    public async Task CooperativePool_IsolatesFaultsAndSupportsCancellation()
    {
        using var pool = new CooperativeQueryWorkerPool(workerCount: 2, maxSlicesPerTurn: 2);
        pool.Pause();

        CooperativeWorkItem failing = pool.Enqueue("etl", priority: 1, _ => throw new InvalidOperationException("boom"));
        CooperativeWorkItem cancelled = pool.Enqueue("etl", priority: 1, _ => true);
        CooperativeWorkItem ok = pool.Enqueue("etl", priority: 1, _ => false);

        Assert.True(pool.TryCancel(cancelled.WorkId));
        Assert.False(pool.TryCancel(cancelled.WorkId));

        pool.Resume();
        Assert.Equal(QueryWorkState.Faulted, await failing.Completion);
        Assert.IsType<InvalidOperationException>(failing.LastError);
        Assert.Equal(QueryWorkState.Cancelled, await cancelled.Completion);
        Assert.Equal(QueryWorkState.Completed, await ok.Completion);
        Assert.True(await pool.DrainAsync(TimeSpan.FromSeconds(2)));
        Assert.Throws<InvalidOperationException>(() => pool.Enqueue("etl", 1, _ => false));
    }

    [Fact]
    public void CooperativePool_ValidatesArguments()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new CooperativeQueryWorkerPool(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CooperativeQueryWorkerPool(1, 0));

        using var pool = new CooperativeQueryWorkerPool(1);
        Assert.Throws<ArgumentException>(() => pool.Enqueue(" ", 1, _ => false));
        Assert.Throws<ArgumentNullException>(() => pool.Enqueue("g", 1, null!));
    }

    [Fact]
    public void PriorityQueue_SchedulesWithWeightedDeficitRoundRobin()
    {
        var queue = new PriorityResourceGroupQueue();
        queue.RegisterGroup("interactive", weight: 3, quantum: 1, maxQueued: 10);
        queue.RegisterGroup("batch", weight: 1, quantum: 1, maxQueued: 10);

        for (int i = 0; i < 6; i++)
        {
            queue.Enqueue("interactive", $"i{i}", cost: 1);
            queue.Enqueue("batch", $"b{i}", cost: 1);
        }

        var order = new List<string>();
        while (queue.TryDequeue(out ScheduledResourceTask? task))
        {
            order.Add(task!.GroupName);
        }

        Assert.Equal(12, order.Count);
        Assert.Equal("interactive", order[0]);
        Assert.Equal("interactive", order[1]);
        Assert.Equal("interactive", order[2]);
        Assert.Equal("batch", order[3]);
    }

    [Fact]
    public void PriorityQueue_HandlesCapacityRemovePeekAndErrors()
    {
        var queue = new PriorityResourceGroupQueue();
        queue.RegisterGroup("g1", weight: 1, quantum: 2, maxQueued: 2);

        Assert.Throws<InvalidOperationException>(() => queue.RegisterGroup("g1", 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => queue.RegisterGroup("bad", 0));

        queue.Enqueue("g1", "t1", cost: 4);
        Assert.True(queue.Peek(out ScheduledResourceTask? head));
        Assert.Equal("t1", head!.TaskId);

        Assert.True(queue.TryEnqueue("g1", "t2", 1, "payload", out _, out _));
        Assert.False(queue.TryEnqueue("g1", "t3", 1, null, out _, out string? err));
        Assert.Contains("capacity", err, StringComparison.OrdinalIgnoreCase);

        Assert.True(queue.TryRemove("t2"));
        Assert.False(queue.TryRemove("t2"));
        Assert.Equal(1, queue.GetGroupDepth("g1"));

        Assert.True(queue.TryDequeue(out ScheduledResourceTask? dequeued));
        Assert.Equal("t1", dequeued!.TaskId);
        Assert.Equal(0, queue.TotalCount);
        Assert.True(queue.TryUpdateGroupWeight("g1", 4));
        Assert.False(queue.TryUpdateGroupWeight("missing", 4));
    }

    [Fact]
    public void CancellationWatcher_SweepsExpiredExtendsAndInvokesCallbackOnce()
    {
        DateTimeOffset now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        using var watcher = new CancellationTokenWatcher(() => now);
        int callbackCount = 0;
        CancellationReason observed = CancellationReason.None;

        WatchedQueryHandle handle = watcher.Register("q1", TimeSpan.FromSeconds(10), onCancel: (_, reason) =>
        {
            callbackCount++;
            observed = reason;
        });

        Assert.True(watcher.ExtendDeadline("q1", TimeSpan.FromSeconds(5)));
        now = now.AddSeconds(12);
        Assert.Equal(0, watcher.SweepExpired());
        Assert.False(handle.IsCancellationRequested);

        now = now.AddSeconds(4);
        Assert.Equal(1, watcher.SweepExpired());
        Assert.True(handle.IsCancellationRequested);
        Assert.Equal(CancellationReason.Timeout, observed);
        Assert.Equal(1, callbackCount);
        Assert.False(watcher.Cancel("q1", CancellationReason.Manual));
        Assert.Equal(1, callbackCount);
        Assert.True(watcher.Unregister("q1"));
        Assert.Equal(0, watcher.ActiveCount);
    }

    [Fact]
    public void CancellationWatcher_PropagatesLinkedParentAndValidates()
    {
        using var parentCts = new CancellationTokenSource();
        using var watcher = new CancellationTokenWatcher();

        WatchedQueryHandle handle = watcher.Register("q-linked", linkedToken: parentCts.Token);
        parentCts.Cancel();

        Assert.True(handle.IsCancellationRequested);
        Assert.True(watcher.TryGetReason("q-linked", out CancellationReason reason));
        Assert.Equal(CancellationReason.LinkedParent, reason);
        Assert.Throws<InvalidOperationException>(() => watcher.Register("q-linked"));
        Assert.Throws<ArgumentOutOfRangeException>(() => watcher.Register("q-bad", TimeSpan.Zero));
    }

    [Fact]
    public void LatencyHistogram_ComputesStatsPercentilesAndMerge()
    {
        var h1 = new StatementLatencyHistogram(new[] { 1.0, 5.0, 10.0, 50.0 });
        var h2 = new StatementLatencyHistogram(new[] { 1.0, 5.0, 10.0, 50.0 });

        h1.RecordMs(0.5);
        h1.RecordMs(2.0);
        h1.RecordMs(8.0);
        h2.Record(TimeSpan.FromMilliseconds(20.0));
        int measured = h2.Measure(() => 42);
        Assert.Equal(42, measured);

        h1.MergeFrom(h2);
        LatencySnapshot snap = h1.GetSnapshot();
        Assert.Equal(5, snap.Count);
        Assert.True(snap.MinMs <= snap.P50Ms && snap.P50Ms <= snap.P99Ms && snap.P99Ms <= snap.MaxMs);
        Assert.True(snap.StdDevMs > 0.0);

        Assert.Throws<ArgumentOutOfRangeException>(() => h1.RecordMs(-1.0));
        Assert.Throws<ArgumentOutOfRangeException>(() => h1.RecordMs(double.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => h1.GetPercentile(101.0));

        var incompatible = new StatementLatencyHistogram(new[] { 2.0, 10.0 });
        Assert.Throws<ArgumentException>(() => h1.MergeFrom(incompatible));

        h1.Reset();
        Assert.Equal(0, h1.Count);
        Assert.Equal(0.0, h1.GetPercentile(95.0));
    }

    [Fact]
    public async Task ConcurrentGate_EnforcesLimitQueueTimeoutAndDynamicScale()
    {
        using var gate = new ConcurrentLimiterGate(maxConcurrency: 1, maxQueueDepth: 1);
        Assert.True(gate.TryAcquire("sql", out GateLease? lease1));
        Assert.NotNull(lease1);
        Assert.False(gate.TryAcquire("sql", out _));

        Task<GateLease> waiter = gate.AcquireAsync("sql", TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<InvalidOperationException>(() => gate.AcquireAsync("sql", TimeSpan.FromSeconds(1)));

        gate.SetMaxConcurrency(2);
        GateLease lease2 = await waiter;
        Assert.Equal(2, gate.CurrentInUse);

        lease1!.Dispose();
        lease1.Dispose();
        Assert.Equal(1, gate.CurrentInUse);

        gate.SetCategoryLimit("analytics", 1);
        Assert.True(gate.TryAcquire("analytics", out GateLease? a1));
        Assert.False(gate.TryAcquire("analytics", out _));
        Assert.Equal(1, gate.GetCategoryInUse("analytics"));

        await Assert.ThrowsAsync<TimeoutException>(() => gate.AcquireAsync("analytics", TimeSpan.FromMilliseconds(40)));
        a1!.Dispose();
        lease2.Dispose();

        GateStats stats = gate.GetStats();
        Assert.Equal(0, stats.CurrentInUse);
        Assert.Equal(3, stats.TotalReleased);
        Assert.True(stats.TotalTimedOut >= 1);
    }
}
