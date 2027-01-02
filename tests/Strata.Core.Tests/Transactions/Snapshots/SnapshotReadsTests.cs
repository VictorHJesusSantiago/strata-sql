using System;
using Strata.Core.Transactions.Snapshots;
using Xunit;

namespace Strata.Core.Tests.Transactions.Snapshots;

public sealed class SnapshotReadsTests
{
    [Fact]
    public void ActiveTxSnapshotArray_SortsDeduplicatesAndSearches()
    {
        var snapshot = new ActiveTxSnapshotArray(new long[] { 15, 3, 9, 3, 15, 7 });

        Assert.Equal(4, snapshot.Count);
        Assert.False(snapshot.IsEmpty);
        Assert.Equal(3, snapshot.MinTxId);
        Assert.Equal(15, snapshot.MaxTxId);
        Assert.Equal(new long[] { 3, 7, 9, 15 }, snapshot.ToArray());
        Assert.True(snapshot.Contains(7));
        Assert.False(snapshot.Contains(8));
        Assert.False(snapshot.Contains(1));
        Assert.False(snapshot.Contains(20));
        Assert.Equal(2, snapshot.CountBelow(9));
        Assert.Equal(2, snapshot.CountAtOrAbove(9));
        Assert.Equal(0, snapshot.CountBelow(3));
        Assert.Equal(4, snapshot.CountBelow(16));
    }

    [Fact]
    public void ActiveTxSnapshotArray_SetOperationsAndEqualityWork()
    {
        var left = new ActiveTxSnapshotArray(new long[] { 2, 4, 6, 8 });
        var right = new ActiveTxSnapshotArray(new long[] { 4, 5, 8, 10 });

        Assert.Equal(new long[] { 4, 8 }, left.Intersect(right).ToArray());
        Assert.Equal(new long[] { 2, 6 }, left.Except(right).ToArray());
        Assert.Equal(new long[] { 2, 4, 5, 6, 8, 10 }, left.Union(right).ToArray());
        Assert.Equal(left, new ActiveTxSnapshotArray(new long[] { 8, 2, 6, 4 }));
        Assert.Equal(left.GetHashCode(), new ActiveTxSnapshotArray(new long[] { 8, 2, 6, 4 }).GetHashCode());

        Span<long> buffer = stackalloc long[4];
        left.CopyTo(buffer);
        Assert.Equal(6, buffer[2]);
    }

    [Fact]
    public void ActiveTxSnapshotArray_RejectsInvalidInputsAndBounds()
    {
        Assert.Throws<ArgumentNullException>(() => new ActiveTxSnapshotArray(null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ActiveTxSnapshotArray(new long[] { 0, 5 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ActiveTxSnapshotArray(new long[] { -2 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => ActiveTxSnapshotArray.Empty[0]);

        var snap = new ActiveTxSnapshotArray(new long[] { 10, 20 });
        Assert.Throws<ArgumentException>(() => snap.CopyTo(new long[1]));
    }

    [Fact]
    public void ReadViewWaterline_ClassifiesVisibilityCorrectly()
    {
        var active = new ActiveTxSnapshotArray(new long[] { 10, 14 });
        var view = new ReadViewWaterline(creatorTxId: 12, highLimitTxId: 20, activeTransactions: active, snapshotSequence: 5);

        Assert.Equal(10, view.LowLimitTxId);
        Assert.Equal(ReadViewVisibility.BootstrapVisible, view.ClassifyVisibility(0));
        Assert.Equal(ReadViewVisibility.OwnWriteVisible, view.ClassifyVisibility(12));
        Assert.Equal(ReadViewVisibility.CommittedBeforeSnapshot, view.ClassifyVisibility(9));
        Assert.Equal(ReadViewVisibility.CommittedBeforeSnapshot, view.ClassifyVisibility(11));
        Assert.Equal(ReadViewVisibility.UncommittedAtSnapshot, view.ClassifyVisibility(10));
        Assert.Equal(ReadViewVisibility.UncommittedAtSnapshot, view.ClassifyVisibility(14));
        Assert.Equal(ReadViewVisibility.StartedAfterSnapshot, view.ClassifyVisibility(20));

        Assert.True(view.IsVisible(0));
        Assert.True(view.IsVisible(12));
        Assert.True(view.IsVisible(11));
        Assert.False(view.IsVisible(10));
        Assert.False(view.IsVisible(20));
        Assert.True(view.CanPurgeVersion(9));
        Assert.False(view.CanPurgeVersion(10));
        Assert.Equal(2, view.EstimateConcurrentWriterCount(10, 15));
        Assert.Equal(1, view.EstimateConcurrentWriterCount(11, 15));
    }

    [Fact]
    public void ReadViewWaterline_ValidatesInvariantsAndAdvancement()
    {
        var active = new ActiveTxSnapshotArray(new long[] { 5, 9 });
        Assert.Throws<ArgumentException>(() => new ReadViewWaterline(creatorTxId: 5, highLimitTxId: 12, active));
        Assert.Throws<ArgumentException>(() => new ReadViewWaterline(creatorTxId: 12, highLimitTxId: 12, active));
        Assert.Throws<ArgumentException>(() => new ReadViewWaterline(creatorTxId: 3, highLimitTxId: 9, active));

        var normalized = ReadViewWaterline.CreateNormalized(creatorTxId: 5, highLimitTxId: 10, new long[] { 5, 7, 10, 12 }, 2);
        Assert.Equal(new long[] { 7 }, normalized.ActiveTransactions.ToArray());

        var advanced = normalized.WithAdvancedHighLimit(15, 3);
        Assert.Equal(15, advanced.HighLimitTxId);
        Assert.True(normalized.IsStricterThan(advanced));
        Assert.Throws<ArgumentOutOfRangeException>(() => advanced.WithAdvancedHighLimit(14, 4));
    }

    [Fact]
    public void LowWatermarkTracker_TracksMinimumAdvanceAndPurgeSafety()
    {
        var tracker = new LowWatermarkTracker(initialIdleWatermark: 50);
        Assert.Equal(50, tracker.CurrentLowWatermark);
        Assert.True(tracker.IsSafeToPurge(49));
        Assert.False(tracker.IsSafeToPurge(50));

        long h1 = tracker.Register(20);
        long h2 = tracker.Register(12);
        long h3 = tracker.Register(35);

        Assert.Equal(3, tracker.ActiveSnapshotCount);
        Assert.Equal(12, tracker.CurrentLowWatermark);
        Assert.Equal(2, tracker.CountBlockingSnapshots(25));

        var oldest = tracker.GetOldestSnapshots(2);
        Assert.Equal(new (long, long)[] { (h2, 12), (h1, 20) }, oldest);

        tracker.Advance(h2, 28);
        Assert.Equal(20, tracker.CurrentLowWatermark);
        Assert.Throws<InvalidOperationException>(() => tracker.Advance(h2, 27));
        Assert.Throws<ArgumentException>(() => tracker.Advance(999, 30));

        var summary = tracker.CaptureSummary();
        Assert.Equal(3, summary.ActiveCount);
        Assert.Equal(20, summary.LowWatermark);
        Assert.Equal(35, summary.HighestPinnedTxId);

        Assert.True(tracker.Unregister(h1));
        Assert.True(tracker.Unregister(h2));
        Assert.True(tracker.Unregister(h3));
        Assert.False(tracker.Unregister(h3));
        Assert.Equal(50, tracker.CurrentLowWatermark);

        tracker.UpdateIdleWatermark(60);
        Assert.Equal(60, tracker.CurrentLowWatermark);
        Assert.Throws<InvalidOperationException>(() => tracker.UpdateIdleWatermark(55));
    }

    [Fact]
    public void RepeatableReadGuard_EnforcesPinnedSnapshotAndWriteConflicts()
    {
        var view = new ReadViewWaterline(
            creatorTxId: 12,
            highLimitTxId: 20,
            new ActiveTxSnapshotArray(new long[] { 10, 15 }),
            snapshotSequence: 1);

        var guard = new RepeatableReadGuard(transactionId: 12, maxTrackedKeys: 2);
        Assert.Throws<InvalidOperationException>(() => guard.RequireSnapshot());

        guard.PinSnapshot(view);
        guard.PinSnapshot(view);
        Assert.True(guard.HasSnapshot);

        var otherView = new ReadViewWaterline(12, 21, ActiveTxSnapshotArray.Empty, 2);
        Assert.Throws<InvalidOperationException>(() => guard.PinSnapshot(otherView));

        guard.RecordRead("users:1", 8);
        Assert.True(guard.HasRead("users:1"));
        Assert.True(guard.TryGetObservedVersion("users:1", out long seen));
        Assert.Equal(8, seen);

        Assert.Throws<InvalidOperationException>(() => guard.RecordRead("users:1", 9));
        Assert.Throws<InvalidOperationException>(() => guard.RecordRead("users:2", 10));
        Assert.Throws<InvalidOperationException>(() => guard.ValidateWrite("users:1", 10));
        Assert.Throws<InvalidOperationException>(() => guard.ValidateWrite("users:1", 9));
        guard.ValidateWrite("users:1", 8);

        Assert.Equal(ReadDriftStatus.Stable, guard.EvaluateReadDrift("users:1", 8));
        Assert.Equal(ReadDriftStatus.NewerVersionVisible, guard.EvaluateReadDrift("users:1", 9));
        Assert.Equal(ReadDriftStatus.ConcurrentModificationDetected, guard.EvaluateReadDrift("users:1", 15));

        guard.RecordRead("users:3", 12);
        Assert.Throws<InvalidOperationException>(() => guard.RecordRead("users:4", 5));

        guard.ClearReadSet();
        Assert.Equal(0, guard.TrackedKeyCount);
        Assert.True(guard.HasSnapshot);

        guard.Reset();
        Assert.False(guard.HasSnapshot);
    }

    [Fact]
    public void StatementSnapshotFactory_CoordinatesWritersSnapshotsAndWatermarks()
    {
        var factory = new StatementSnapshotFactory(initialNextTxId: 1);
        long w1 = factory.BeginWriter();
        long w2 = factory.BeginWriter();
        long w3 = factory.BeginWriter();

        Assert.Equal(3, factory.ActiveWriterCount);
        Assert.Equal(new long[] { 1, 2, 3 }, factory.GetActiveWritersSnapshot());

        ReadViewWaterline rrView = factory.AcquireStatementSnapshot(
            w2,
            SnapshotIsolationMode.RepeatableRead,
            null,
            out long rrHandle);

        Assert.Equal(new long[] { 1, 3 }, rrView.ActiveTransactions.ToArray());
        Assert.Equal(4, rrView.HighLimitTxId);
        Assert.Equal(1, rrView.LowLimitTxId);
        Assert.True(rrHandle > 0);

        ReadViewWaterline reused = factory.AcquireStatementSnapshot(
            w2,
            SnapshotIsolationMode.RepeatableRead,
            rrView,
            out long reusedHandle);
        Assert.Same(rrView, reused);
        Assert.Equal(0, reusedHandle);

        factory.CompleteWriter(w1);
        Assert.Throws<InvalidOperationException>(() => factory.CompleteWriter(w1));

        ReadViewWaterline rcView = factory.AcquireStatementSnapshot(
            w2,
            SnapshotIsolationMode.ReadCommitted,
            rrView,
            out long rcHandle);
        Assert.Equal(new long[] { 3 }, rcView.ActiveTransactions.ToArray());
        Assert.True(rcView.IsVisible(w1));
        Assert.False(rrView.IsVisible(w1));

        var (guard, guardHandle) = factory.BuildGuardedSession(w3, maxTrackedKeys: 16);
        Assert.True(guard.HasSnapshot);
        Assert.True(guardHandle > 0);

        Assert.True(factory.ReleaseSnapshot(rrHandle));
        Assert.True(factory.ReleaseSnapshot(rcHandle));
        Assert.True(factory.ReleaseSnapshot(guardHandle));
        Assert.False(factory.ReleaseSnapshot(0));
    }
}
