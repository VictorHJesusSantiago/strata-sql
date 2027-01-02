using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Strata.Core.Transactions.Sync;
using Xunit;

namespace Strata.Core.Tests.Transactions.Sync;

public sealed class ConcurrencyUtilsTests
{
    [Fact]
    public void StripedLockTable_RoundsStripeCountAndValidatesArguments()
    {
        using var table = new StripedLockTable(10);
        Assert.Equal(16, table.StripeCount);

        Assert.Throws<ArgumentOutOfRangeException>(() => new StripedLockTable(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new StripedLockTable(1 << 17));
        Assert.Throws<ArgumentNullException>(() => table.GetStripeIndex((string)null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => table.GetStripeReadCount(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => table.GetStripeWriteCount(16));
    }

    [Fact]
    public void StripedLockTable_ReadWriteGuardsAndTimeoutsBehaveCorrectly()
    {
        using var table = new StripedLockTable(8);
        int stripe = table.GetStripeIndex(42L);
        Assert.Equal(stripe, table.GetStripeIndex(42L));

        using (IDisposable read1 = table.AcquireRead(42L))
        {
            bool secondReadSucceeded = false;
            Exception? workerError = null;
            var worker = new Thread(() =>
            {
                try
                {
                    using (IDisposable? read2 = table.TryAcquireRead(42L, TimeSpan.FromMilliseconds(50)))
                    {
                        if (read2 is null)
                        {
                            return;
                        }
                    }

                    IDisposable? blockedWrite = table.TryAcquireWrite(42L, TimeSpan.FromMilliseconds(20));
                    Assert.Null(blockedWrite);
                    secondReadSucceeded = true;
                }
                catch (Exception ex)
                {
                    workerError = ex;
                }
            });
            worker.Start();
            worker.Join();

            Assert.Null(workerError);
            Assert.True(secondReadSucceeded);
            read1.Dispose();
            read1.Dispose();
        }

        using (IDisposable write = table.AcquireWrite(42L))
        {
            Assert.NotNull(write);
            Assert.Equal(1, table.GetStripeWriteCount(stripe));
        }

        Assert.Equal(2, table.TotalReadAcquisitions);
        Assert.Equal(1, table.TotalWriteAcquisitions);
        Assert.Equal(1, table.TotalTimeouts);
        Assert.True(table.TotalContendedAttempts >= 1);
    }

    [Fact]
    public void StripedLockTable_AcquireManyWriteDeduplicatesAndDisposeGuards()
    {
        using var table = new StripedLockTable(16);
        long[] keys = [100L, 100L, 200L, 300L, 200L];
        using (IDisposable guard = table.AcquireManyWrite(keys))
        {
            Assert.NotNull(guard);
            Assert.True(table.TotalWriteAcquisitions >= 1);
            Assert.True(table.TotalWriteAcquisitions <= 3);
        }

        using (IDisposable? tryGuard = table.TryAcquireManyWrite(keys, TimeSpan.FromMilliseconds(50)))
        {
            Assert.NotNull(tryGuard);
        }

        using (IDisposable readGuard = table.AcquireManyRead(ReadOnlySpan<long>.Empty))
        {
            Assert.NotNull(readGuard);
        }

        table.Dispose();
        Assert.True(table.IsDisposed);
        Assert.Throws<ObjectDisposedException>(() => table.AcquireRead(1L));
    }

    [Fact]
    public void EpochBasedReclaimer_DelaysReclamationUntilSafeEpoch()
    {
        var reclaimer = new EpochBasedReclaimer();
        long p1 = reclaimer.RegisterParticipant();
        int reclaimed = 0;

        using (reclaimer.Pin(p1))
        {
            reclaimer.Retire(() => Interlocked.Increment(ref reclaimed));
            Assert.Equal(1, reclaimer.PendingReclamations);
            Assert.True(reclaimer.TryAdvanceEpoch());
            Assert.Equal(0, reclaimed);
            Assert.False(reclaimer.TryAdvanceEpoch());
        }

        Assert.True(reclaimer.TryAdvanceEpoch());
        Assert.Equal(1, reclaimed);
        Assert.Equal(0, reclaimer.PendingReclamations);

        EpochReclaimerStats stats = reclaimer.GetStatistics();
        Assert.Equal(2, stats.GlobalEpoch);
        Assert.Equal(1, stats.ActiveParticipants);
        Assert.Equal(0, stats.PinnedParticipants);
        Assert.Equal(1, stats.TotalRetired);
        Assert.Equal(1, stats.TotalReclaimed);

        reclaimer.UnregisterParticipant(p1);
        Assert.Throws<KeyNotFoundException>(() => reclaimer.UnregisterParticipant(p1));
    }

    [Fact]
    public void EpochBasedReclaimer_ValidatesPinErrorsAndForceReclaim()
    {
        var reclaimer = new EpochBasedReclaimer();
        long p1 = reclaimer.RegisterParticipant();

        Assert.Throws<InvalidOperationException>(() => reclaimer.ExitCriticalSection(p1));
        Assert.Throws<ArgumentNullException>(() => reclaimer.Retire(null!));

        using (reclaimer.Pin(p1))
        {
            reclaimer.Retire(() => { });
            Assert.Throws<InvalidOperationException>(() => reclaimer.UnregisterParticipant(p1));
            Assert.Throws<InvalidOperationException>(() => reclaimer.ForceReclaimAll());
        }

        int forced = reclaimer.ForceReclaimAll();
        Assert.Equal(1, forced);

        reclaimer.Retire(() => throw new InvalidOperationException("boom"));
        Assert.Throws<AggregateException>(() => reclaimer.ForceReclaimAll());
    }

    [Fact]
    public void HazardPointerRegistry_ProtectsAgainstPrematureReclamation()
    {
        var registry = new HazardPointerRegistry(maxSlots: 2, reclaimThreshold: 2);
        object nodeA = new();
        object nodeB = new();
        var reclaimed = new List<object>();

        using (registry.AcquireSlotGuard(out int slotA))
        {
            registry.ProtectReference(slotA, nodeA);
            Assert.True(registry.IsProtected(nodeA));
            Assert.False(registry.IsProtected(nodeB));
            Assert.Equal(1, registry.GetActiveProtectionCount());

            registry.Retire(nodeA, obj => reclaimed.Add(obj));
            registry.Retire(nodeB, obj => reclaimed.Add(obj));

            Assert.Single(reclaimed);
            Assert.Same(nodeB, reclaimed[0]);
            Assert.Equal(1, registry.GetRetiredCount());

            registry.Clear(slotA);
            Assert.False(registry.IsProtected(nodeA));
        }

        int afterRelease = registry.ScanAndReclaim();
        Assert.Equal(1, afterRelease);
        Assert.Equal(2, registry.TotalReclaimed);
        Assert.Equal(0, registry.GetRetiredCount());
    }

    [Fact]
    public void HazardPointerRegistry_SlotExhaustionAndProtectLoop()
    {
        var registry = new HazardPointerRegistry(maxSlots: 1, reclaimThreshold: 4);
        int slot = registry.AcquireSlot();
        Assert.Throws<InvalidOperationException>(() => registry.AcquireSlot());
        Assert.Throws<ArgumentOutOfRangeException>(() => registry.ReleaseSlot(-1));

        object target = new();
        int reads = 0;
        object? current = new();
        object? protectedObj = registry.Protect(slot, () =>
        {
            reads++;
            if (reads == 1)
            {
                current = target;
                return new object();
            }

            return current;
        });

        Assert.Same(target, protectedObj);
        Assert.True(reads >= 3);
        IReadOnlyList<HazardSlotSnapshot> snapshot = registry.GetSlotSnapshot();
        Assert.Single(snapshot);
        Assert.True(snapshot[0].IsAllocated);
        Assert.Same(target, snapshot[0].ProtectedReference);

        registry.ReleaseSlot(slot);
        Assert.Throws<InvalidOperationException>(() => registry.ReleaseSlot(slot));
    }

    [Fact]
    public void TicketSpinLockCounter_EnforcesFifoAndTelemetry()
    {
        var lockCounter = new TicketSpinLockCounter();
        Assert.False(lockCounter.IsHeld);

        Assert.True(lockCounter.TryAcquire(out TicketSpinLockCounter.TicketLease? lease0));
        Assert.NotNull(lease0);
        Assert.Equal(0, lease0.Ticket);
        Assert.True(lockCounter.IsHeld);
        Assert.False(lockCounter.TryAcquire(out TicketSpinLockCounter.TicketLease? failedTry));
        Assert.Null(failedTry);
        Assert.False(lockCounter.TryAcquire(TimeSpan.FromMilliseconds(15), out TicketSpinLockCounter.TicketLease? timedOut));
        Assert.Null(timedOut);

        Assert.Throws<InvalidOperationException>(() => lockCounter.Release(1));
        Assert.Throws<ArgumentOutOfRangeException>(() => lockCounter.Release(-1));

        lease0.Dispose();
        lease0.Dispose();
        Assert.True(lease0.IsReleased);
        Assert.False(lockCounter.IsHeld);

        TicketLockSnapshot snapshot = lockCounter.GetSnapshot();
        Assert.Equal(1, snapshot.TotalAcquisitions);
        Assert.Equal(1, snapshot.TotalReleases);

        lockCounter.ResetTelemetry();
        Assert.Equal(0, lockCounter.TotalAcquisitions);
        Assert.Equal(0, lockCounter.TotalReleases);
    }

    [Fact]
    public async Task TicketSpinLockCounter_ProvidesMutualExclusionUnderContention()
    {
        var lockCounter = new TicketSpinLockCounter();
        int sharedCounter = 0;
        const int workers = 4;
        const int iterationsPerWorker = 250;

        Task[] tasks = new Task[workers];
        for (int w = 0; w < workers; w++)
        {
            tasks[w] = Task.Run(() =>
            {
                for (int i = 0; i < iterationsPerWorker; i++)
                {
                    using TicketSpinLockCounter.TicketLease lease = lockCounter.Acquire();
                    sharedCounter++;
                }
            });
        }

        await Task.WhenAll(tasks);
        Assert.Equal(workers * iterationsPerWorker, sharedCounter);
        Assert.False(lockCounter.IsHeld);
        Assert.Equal(workers * iterationsPerWorker, lockCounter.TotalAcquisitions);
        Assert.Equal(workers * iterationsPerWorker, lockCounter.TotalReleases);
    }

    [Fact]
    public void DeadlockBackoffJitter_ComputesAllStrategiesAndPreventsOverflow()
    {
        var baseDelay = TimeSpan.FromMilliseconds(10);
        var maxDelay = TimeSpan.FromMilliseconds(100);

        var none = new DeadlockBackoffJitter(baseDelay, maxDelay, 2.0, 6, JitterStrategy.None);
        Assert.Equal(TimeSpan.FromMilliseconds(10), none.NextDelay(0));
        Assert.Equal(TimeSpan.FromMilliseconds(20), none.NextDelay(1));
        Assert.Equal(TimeSpan.FromMilliseconds(40), none.NextDelay(2));
        Assert.Equal(TimeSpan.FromMilliseconds(80), none.NextDelay(3));
        Assert.Equal(maxDelay, none.NextDelay(4));
        Assert.Equal(maxDelay, none.NextDelay(500));

        var full = new DeadlockBackoffJitter(baseDelay, maxDelay, 2.0, 5, JitterStrategy.Full, seed: 7);
        for (int i = 0; i < 10; i++)
        {
            TimeSpan d = full.NextDelay(i);
            Assert.InRange(d, TimeSpan.Zero, maxDelay);
        }

        var equal = new DeadlockBackoffJitter(baseDelay, maxDelay, 2.0, 5, JitterStrategy.Equal, seed: 7);
        TimeSpan equalCap = DeadlockBackoffJitter.ComputeOverflowSafeCap(baseDelay, maxDelay, 2.0, 2);
        TimeSpan equalDelay = equal.NextDelay(2);
        Assert.InRange(equalDelay, equalCap * 0.5, equalCap);

        var decorrelated = new DeadlockBackoffJitter(baseDelay, maxDelay, 2.0, 5, JitterStrategy.Decorrelated, seed: 42);
        IReadOnlyList<TimeSpan> schedule = decorrelated.ComputeSchedule(6);
        Assert.Equal(6, schedule.Count);
        foreach (TimeSpan item in schedule)
        {
            Assert.InRange(item, baseDelay, maxDelay);
        }
    }

    [Fact]
    public void DeadlockBackoffJitter_ValidatesInputsAndTracksTelemetry()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new DeadlockBackoffJitter(TimeSpan.Zero, TimeSpan.FromMilliseconds(10)));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new DeadlockBackoffJitter(TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(10)));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new DeadlockBackoffJitter(TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(50), multiplier: 0.5));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new DeadlockBackoffJitter(TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(50), maxAttempts: 0));

        var backoff = new DeadlockBackoffJitter(TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(80), maxAttempts: 3);
        Assert.True(backoff.ShouldRetry(0));
        Assert.True(backoff.ShouldRetry(2));
        Assert.False(backoff.ShouldRetry(3));
        Assert.False(backoff.ShouldRetry(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => backoff.NextDelay(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => backoff.RecordFailure(TimeSpan.FromMilliseconds(-1)));

        backoff.RecordFailure(TimeSpan.FromMilliseconds(15));
        backoff.RecordFailure(TimeSpan.FromMilliseconds(35));
        Assert.Equal(2, backoff.TotalRetries);
        Assert.Equal(2, backoff.ConsecutiveFailures);
        Assert.Equal(TimeSpan.FromMilliseconds(50), backoff.TotalDelayAccumulated);
        Assert.Equal(TimeSpan.FromMilliseconds(35), backoff.PeakDelay);

        backoff.RecordSuccess();
        Assert.Equal(0, backoff.ConsecutiveFailures);
        Assert.Equal(2, backoff.TotalRetries);

        backoff.Reset();
        Assert.Equal(0, backoff.TotalRetries);
        Assert.Equal(TimeSpan.Zero, backoff.TotalDelayAccumulated);
        Assert.Equal(TimeSpan.Zero, backoff.PeakDelay);
    }
}
