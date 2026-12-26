using System;
using System.Collections.Generic;
using Strata.Core.Buffer.Eviction;
using Strata.Core.Storage;
using Xunit;

namespace Strata.Core.Tests.Buffer.Eviction;

public sealed class EvictionPoliciesTests
{
    [Fact]
    public void TwoQueueReplacer_ResistsSequentialScanAndPromotesGhostPages()
    {
        TwoQueueReplacer replacer = new(capacity: 4, a1InCapacity: 2, a1OutCapacity: 3);

        TwoQueueAccessResult r1 = replacer.Access(1);
        TwoQueueAccessResult r2 = replacer.Access(2);
        Assert.Equal(TwoQueueAccessOutcome.InsertedToA1In, r1.Outcome);
        Assert.Equal(TwoQueueAccessOutcome.InsertedToA1In, r2.Outcome);

        TwoQueueAccessResult hitInA1 = replacer.Access(1);
        Assert.Equal(TwoQueueAccessOutcome.HitA1In, hitInA1.Outcome);
        Assert.Equal(0, replacer.AmCount);

        replacer.Access(3);
        replacer.Access(4);
        Assert.Equal(4, replacer.ResidentCount);

        TwoQueueAccessResult scan10 = replacer.Access(10);
        Assert.True(scan10.EvictedVictim);
        Assert.Equal(1, scan10.EvictedPageId);

        TwoQueueAccessResult scan11 = replacer.Access(11);
        Assert.Equal(2, scan11.EvictedPageId);

        TwoQueueAccessResult scan12 = replacer.Access(12);
        Assert.Equal(3, scan12.EvictedPageId);
        Assert.Equal(TwoQueueTier.A1Out, replacer.GetTier(1));
        Assert.Equal<int>(new[] { 1, 2, 3 }, replacer.SnapshotA1Out());

        TwoQueueAccessResult promoted1 = replacer.Access(1);
        Assert.Equal(TwoQueueAccessOutcome.PromotedFromGhost, promoted1.Outcome);
        Assert.Equal(TwoQueueTier.Am, promoted1.CurrentTier);
        Assert.Equal(4, promoted1.EvictedPageId);

        TwoQueueAccessResult promoted2 = replacer.Access(2);
        Assert.Equal(TwoQueueAccessOutcome.PromotedFromGhost, promoted2.Outcome);
        Assert.Equal(10, promoted2.EvictedPageId);

        TwoQueueAccessResult hitAm = replacer.Access(1);
        Assert.Equal(TwoQueueAccessOutcome.HitAm, hitAm.Outcome);
        Assert.Equal<int>(new[] { 1, 2 }, replacer.SnapshotAm());

        replacer.Access(20);
        replacer.Access(21);
        replacer.Access(22);

        Assert.True(replacer.ContainsResident(1));
        Assert.True(replacer.ContainsResident(2));
        Assert.Equal(TwoQueueTier.Am, replacer.GetTier(1));
        Assert.Equal(TwoQueueTier.Am, replacer.GetTier(2));

        TwoQueueStats stats = replacer.GetStats();
        Assert.Equal(2, stats.GhostPromotions);
        Assert.Equal(8, stats.Evictions);
        Assert.Equal(2, stats.Hits);
    }

    [Fact]
    public void TwoQueueReplacer_RespectsPinsAndValidatesErrorPaths()
    {
        TwoQueueReplacer replacer = new(capacity: 2, a1InCapacity: 1, a1OutCapacity: 2);
        replacer.Access(10, pinOnAccess: true);
        replacer.Access(20, pinOnAccess: false);

        Assert.Equal(1, replacer.EvictableCount);
        Assert.True(replacer.IsPinned(10));
        Assert.Equal(1, replacer.GetPinCount(10));

        TwoQueueAccessResult r30 = replacer.Access(30);
        Assert.True(r30.EvictedVictim);
        Assert.Equal(20, r30.EvictedPageId);
        Assert.True(replacer.ContainsResident(10));

        replacer.Pin(30);
        Assert.Equal(0, replacer.EvictableCount);
        Assert.False(replacer.TryAccess(40, out TwoQueueAccessResult rejected));
        Assert.Equal(TwoQueueAccessOutcome.RejectedAllPinned, rejected.Outcome);
        Assert.Throws<StrataStorageException>(() => { _ = replacer.Access(40); });
        Assert.False(replacer.TryPickVictim(out _));

        replacer.Unpin(10);
        Assert.True(replacer.TryPickVictim(out int victim));
        Assert.Equal(10, victim);
        Assert.True(replacer.Remove(30));
        Assert.False(replacer.Remove(30));

        replacer.Reset();
        Assert.Equal(0, replacer.ResidentCount);
        Assert.Equal(0, replacer.A1OutCount);

        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = new TwoQueueReplacer(0); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = new TwoQueueReplacer(4, a1InCapacity: 5); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = new TwoQueueReplacer(4, a1InCapacity: 1, a1OutCapacity: 0); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = replacer.Access(-1); });
        Assert.Throws<StrataStorageException>(() => replacer.Pin(999));
        Assert.Throws<StrataStorageException>(() => replacer.Unpin(999));

        replacer.Access(55);
        Assert.Throws<StrataStorageException>(() => replacer.Unpin(55));
    }

    [Fact]
    public void LruKReplacer_EvictsInfinityBeforeFiniteAndUsesBackwardKDistance()
    {
        LruKReplacer replacer = new(frameCount: 4, k: 2);

        replacer.RecordAccess(0);
        replacer.RecordAccess(1);
        replacer.RecordAccess(2);
        replacer.RecordAccess(2);
        replacer.RecordAccess(3);
        replacer.RecordAccess(3);
        replacer.RecordAccess(2);

        Assert.Equal(long.MaxValue, replacer.GetBackwardKDistance(0));
        Assert.Equal(3L, replacer.GetBackwardKDistance(2));
        Assert.Equal(2L, replacer.GetBackwardKDistance(3));
        Assert.Equal<int>(new[] { 0, 1, 2, 3 }, replacer.GetEvictionOrderSnapshot());

        replacer.Pin(0);
        Assert.Equal(3, replacer.EvictableCount);

        Assert.Equal(1, replacer.Evict());
        Assert.Equal(2, replacer.Evict());
        Assert.Equal(2, replacer.OccupiedCount);
        Assert.Equal(1, replacer.EvictableCount);

        replacer.Unpin(0);
        Assert.Equal(0, replacer.Evict());
        Assert.Equal(3, replacer.Evict());
        Assert.False(replacer.TryPickVictim(out _));
    }

    [Fact]
    public void LruKReplacer_FiltersCorrelatedReferencesAndValidatesErrors()
    {
        LruKReplacer replacer = new(frameCount: 3, k: 2, correlatedReferencePeriod: 5);

        replacer.RecordAccess(0, timestamp: 10);
        replacer.RecordAccess(0, timestamp: 12);
        replacer.RecordAccess(0, timestamp: 15);
        Assert.Equal(1, replacer.GetFrameInfo(0).AccessCount);
        Assert.Equal(long.MaxValue, replacer.GetBackwardKDistance(0));

        replacer.RecordAccess(0, timestamp: 16);
        LruKFrameInfo info = replacer.GetFrameInfo(0);
        Assert.Equal(2, info.AccessCount);
        Assert.Equal(10L, info.EarliestTrackedTick);
        Assert.Equal(6L, info.BackwardKDistance);

        LruKStats stats = replacer.GetStats();
        Assert.Equal(4L, stats.TotalAccesses);
        Assert.Equal(2L, stats.IgnoredCorrelatedAccesses);

        replacer.SetEvictable(0, false);
        Assert.False(replacer.GetFrameInfo(0).IsEvictable);
        Assert.Throws<StrataStorageException>(() => { _ = replacer.Evict(); });

        Assert.True(replacer.Remove(0));
        Assert.False(replacer.Remove(0));
        replacer.Reset();
        Assert.Equal(0L, replacer.CurrentTick);

        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = new LruKReplacer(0); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = new LruKReplacer(4, k: 0); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = new LruKReplacer(4, k: 2, correlatedReferencePeriod: -1); });
        Assert.Throws<ArgumentOutOfRangeException>(() => replacer.RecordAccess(5));
        replacer.RecordAccess(1, timestamp: 20);
        Assert.Throws<ArgumentOutOfRangeException>(() => replacer.RecordAccess(1, timestamp: 19));
        Assert.Throws<StrataStorageException>(() => replacer.Unpin(2));
        Assert.Throws<StrataStorageException>(() => replacer.SetEvictable(2, true));
        Assert.Throws<StrataStorageException>(() => { _ = replacer.GetBackwardKDistance(2); });
    }

    [Fact]
    public void ArcCacheReplacer_AdaptsTargetPBetweenRecencyAndFrequency()
    {
        ArcCacheReplacer arc = new(capacity: 4);

        arc.Access(1);
        arc.Access(2);
        arc.Access(3);
        arc.Access(4);
        Assert.Equal(0, arc.TargetT1Size);
        Assert.Equal(4, arc.T1Count);

        ArcAccessResult hit1 = arc.Access(1);
        ArcAccessResult hit2 = arc.Access(2);
        Assert.Equal(ArcAccessOutcome.HitT1PromotedToT2, hit1.Outcome);
        Assert.Equal(ArcAccessOutcome.HitT1PromotedToT2, hit2.Outcome);
        Assert.Equal(2, arc.T2Count);

        ArcAccessResult miss5 = arc.Access(5);
        Assert.Equal(ArcAccessOutcome.ColdMissInsertedT1, miss5.Outcome);
        Assert.Equal(3, miss5.EvictedPageId);
        Assert.Equal(ArcListKind.B1, arc.GetList(3));

        ArcAccessResult ghostB1 = arc.Access(3);
        Assert.Equal(ArcAccessOutcome.GhostHitB1, ghostB1.Outcome);
        Assert.Equal(1, arc.TargetT1Size);
        Assert.Equal(4, ghostB1.EvictedPageId);

        ArcAccessResult miss6 = arc.Access(6);
        Assert.Equal(1, miss6.EvictedPageId);
        Assert.Equal(ArcListKind.B2, arc.GetList(1));

        ArcAccessResult ghostB2 = arc.Access(1);
        Assert.Equal(ArcAccessOutcome.GhostHitB2, ghostB2.Outcome);
        Assert.Equal(0, arc.TargetT1Size);
        Assert.Equal(5, ghostB2.EvictedPageId);
        Assert.Equal<int>(new[] { 1, 3, 2 }, arc.SnapshotList(ArcListKind.T2));

        ArcCacheStats stats = arc.GetStats();
        Assert.Equal(1L, stats.B1Adaptations);
        Assert.Equal(1L, stats.B2Adaptations);
        Assert.True(stats.T1Count + stats.T2Count <= stats.Capacity);
        Assert.True(stats.T1Count + stats.B1Count <= stats.Capacity);
        Assert.True(stats.T1Count + stats.T2Count + stats.B1Count + stats.B2Count <= stats.Capacity * 2);
    }

    [Fact]
    public void ArcCacheReplacer_RespectsPinsAndValidatesErrorPaths()
    {
        ArcCacheReplacer arc = new(capacity: 2);
        arc.Access(10, pinOnAccess: true);
        arc.Access(20);

        ArcAccessResult r30 = arc.Access(30);
        Assert.True(r30.EvictedVictim);
        Assert.Equal(20, r30.EvictedPageId);
        Assert.True(arc.IsPinned(10));
        Assert.Equal(1, arc.GetPinCount(10));

        arc.Pin(30);
        Assert.False(arc.TryAccess(40, out ArcAccessResult rejected));
        Assert.Equal(ArcAccessOutcome.RejectedAllPinned, rejected.Outcome);
        Assert.Throws<StrataStorageException>(() => { _ = arc.Access(40); });
        Assert.False(arc.TryPickVictim(out _));

        arc.Unpin(10);
        Assert.True(arc.TryPickVictim(out int victim));
        Assert.Equal(10, victim);
        Assert.True(arc.Remove(30));
        Assert.False(arc.Remove(30));

        arc.Reset();
        Assert.Equal(0, arc.ResidentCount);
        Assert.Empty(arc.SnapshotList(ArcListKind.None));

        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = new ArcCacheReplacer(0); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = arc.Access(-2); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = arc.SnapshotList((ArcListKind)99); });
        Assert.Throws<StrataStorageException>(() => arc.Pin(123));
        Assert.Throws<StrataStorageException>(() => arc.Unpin(123));

        arc.Access(77);
        Assert.Throws<StrataStorageException>(() => arc.Unpin(77));
    }

    [Fact]
    public void LfuTinyLfuSketch_DoorkeeperSaturationAgingAndAdmissionWork()
    {
        LfuTinyLfuSketch sketch = new(expectedCapacity: 16, depth: 4, sampleMultiplier: 2, useDoorkeeper: true);
        Assert.Equal(16, sketch.Width);
        Assert.Equal(32, sketch.SampleLimit);

        int firstTouch = sketch.Increment(100);
        Assert.Equal(1, firstTouch);
        Assert.Equal(0.0, sketch.GetStats().ActiveCounterRatio);

        for (int i = 0; i < 20; i++)
        {
            sketch.Increment(200);
        }

        int hotFreq = sketch.EstimateFrequency(200);
        Assert.Equal(16, hotFreq);
        Assert.Equal(0, sketch.EstimateFrequency(201));

        TinyLfuAdmissionDecision rejectCold = sketch.EvaluateAdmission(100, 200);
        Assert.False(rejectCold.ShouldAdmit);

        TinyLfuAdmissionDecision admitHot = sketch.EvaluateAdmission(200, 100);
        Assert.True(admitHot.ShouldAdmit);
        Assert.True(sketch.ShouldAdmit(200, 100));

        long[] victims = { 200, 100, 999 };
        Assert.Equal(999L, sketch.SelectLowestFrequencyVictim(victims));

        for (int i = 0; i < 11; i++)
        {
            sketch.Increment(500 + i);
        }

        TinyLfuSketchStats agedStats = sketch.GetStats();
        Assert.Equal(1L, agedStats.AgingResets);
        Assert.Equal(7, sketch.EstimateFrequency(200));

        sketch.Clear();
        Assert.Equal(0, sketch.EstimateFrequency(200));
        Assert.Equal(0L, sketch.GetStats().AgingResets);

        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = new LfuTinyLfuSketch(0); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = new LfuTinyLfuSketch(16, depth: 9); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = new LfuTinyLfuSketch(16, depth: 4, sampleMultiplier: 0); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = sketch.EvaluateAdmission(1, 2, minAdmissionFrequency: -1); });
        Assert.Throws<StrataStorageException>(() => { _ = sketch.SelectLowestFrequencyVictim(ReadOnlySpan<long>.Empty); });
    }

    [Fact]
    public void PriorityFramePinnedPool_OrdersVictimsByPriorityDirtyPenaltyAndQuotas()
    {
        PriorityFramePinnedPool pool = new(capacity: 5, maxPinnedFrames: 4, dirtyPenaltyTicks: 10);

        pool.PinFrame(0, pageId: 100, FramePriority.CatalogMetadata, ownerId: 1);
        pool.PinFrame(1, pageId: 101, FramePriority.UserHeap, ownerId: 1);
        pool.PinFrame(2, pageId: 102, FramePriority.UserHeap, ownerId: 1);
        pool.PinFrame(3, pageId: 103, FramePriority.BulkScan, ownerId: 1);

        pool.UnpinFrame(0, markDirty: false, ownerId: 1);
        pool.UnpinFrame(1, markDirty: true, ownerId: 1);
        pool.UnpinFrame(2, markDirty: false, ownerId: 1);
        pool.UnpinFrame(3, markDirty: true, ownerId: 1);

        IReadOnlyList<EvictionCandidateScore> ranked = pool.RankEvictionCandidates();
        Assert.Equal(new[] { 3, 2, 1, 0 }, new[] { ranked[0].FrameId, ranked[1].FrameId, ranked[2].FrameId, ranked[3].FrameId });

        Assert.Equal(3, pool.PickVictim(FramePriority.UserHeap).FrameId);
        Assert.Equal(2, pool.PickVictim(FramePriority.UserHeap).FrameId);
        Assert.Equal(1, pool.PickVictim(FramePriority.UserHeap).FrameId);
        Assert.False(pool.TryPickVictim(out _, FramePriority.UserHeap));
        Assert.Equal(0, pool.PickVictim().FrameId);

        PriorityFramePinnedPool quotaPool = new(capacity: 4, maxPinnedFrames: 3, dirtyPenaltyTicks: 4);
        quotaPool.SetPriorityPinQuota(FramePriority.BulkScan, 1);

        quotaPool.PinFrame(0, pageId: 10, FramePriority.BulkScan, ownerId: 77);
        Assert.False(quotaPool.TryPinFrame(1, pageId: 11, FramePriority.BulkScan, out _, ownerId: 77));
        Assert.Throws<StrataStorageException>(() => { _ = quotaPool.PinFrame(1, 11, FramePriority.BulkScan, ownerId: 77); });

        quotaPool.PinFrame(1, pageId: 11, FramePriority.UserHeap, ownerId: 77);
        quotaPool.PinFrame(2, pageId: 12, FramePriority.IndexInternal, ownerId: 88);
        Assert.False(quotaPool.TryPinFrame(3, pageId: 13, FramePriority.IndexLeaf, out _, ownerId: 88));

        IReadOnlyList<PinnedFrameSnapshot> stale = quotaPool.FindStalePins(maxPinAgeTicks: 2);
        Assert.Single(stale);
        Assert.Equal(0, stale[0].FrameId);

        int released = quotaPool.ReleaseAllPinsForOwner(77);
        Assert.Equal(2, released);
        Assert.Equal(1, quotaPool.PinnedFrames);

        Assert.Throws<StrataStorageException>(() => { _ = quotaPool.UnpinFrame(2, ownerId: 99); });
        Assert.Throws<StrataStorageException>(() => { _ = quotaPool.FreeUnpinnedFrame(2); });

        quotaPool.UnpinFrame(2, markDirty: true, ownerId: 88);
        Assert.True(quotaPool.GetFrame(2).IsDirty);
        Assert.Throws<StrataStorageException>(() => { _ = quotaPool.UnpinFrame(2); });
        Assert.True(quotaPool.FreeUnpinnedFrame(2));
        Assert.False(quotaPool.FreeUnpinnedFrame(2));

        PriorityPoolStats stats = quotaPool.GetStats();
        Assert.Equal(2, stats.OccupiedFrames);
        Assert.Equal(3L, stats.PinRejections);

        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = new PriorityFramePinnedPool(0); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = new PriorityFramePinnedPool(4, maxPinnedFrames: 5); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = new PriorityFramePinnedPool(4, dirtyPenaltyTicks: -1); });
    }
}
