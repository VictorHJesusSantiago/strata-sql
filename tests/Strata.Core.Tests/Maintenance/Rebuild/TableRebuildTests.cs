using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Maintenance.Rebuild;
using Xunit;

namespace Strata.Core.Tests.Maintenance.Rebuild;

public sealed class TableRebuildTests
{
    [Fact]
    public void OnlineIndexRebuilder_ReplaysDeltasAndPacksSortedPages()
    {
        OnlineIndexRebuilder rebuilder = new();
        IndexEntry[] snapshot =
        [
            new("m", 1, 32),
            new("b", 2, 32),
            new("f", 3, 32)
        ];

        rebuilder.BeginRebuild("idx_users_name", snapshot, fillFactor: 0.75, pageCapacityBytes: 128);
        rebuilder.CaptureDelta(new IndexDelta(1, IndexDeltaOperation.Insert, "a", 4, 32));
        rebuilder.CaptureDelta(new IndexDelta(2, IndexDeltaOperation.Update, "f", 30, 32));
        rebuilder.CaptureDelta(new IndexDelta(3, IndexDeltaOperation.Delete, "m", 1, 32));
        rebuilder.CaptureDelta(new IndexDelta(2, IndexDeltaOperation.Insert, "stale", 99, 32));

        Assert.Equal(4, rebuilder.PendingDeltaCount);
        int firstBatch = rebuilder.ApplyDeltaBatch(2);
        Assert.Equal(2, firstBatch);

        IndexRebuildResult result = rebuilder.CommitRebuild();
        Assert.False(rebuilder.IsRebuildActive);
        Assert.Equal(1, result.Generation);
        Assert.Equal(3, result.Metrics.EntryCount);
        Assert.Equal(3, result.Metrics.DeltaAppliedCount);
        Assert.Equal(1, result.Metrics.StaleEntryCount);
        Assert.Equal(new[] { "a", "b", "f" }, result.FinalEntries.Select(e => e.Key).ToArray());
        Assert.Equal(30, result.FinalEntries.Single(e => e.Key == "f").RowId);
        Assert.True(result.Pages.Count >= 1);
        Assert.Equal(0.0, result.Metrics.FragmentationRatio);
    }

    [Fact]
    public void OnlineIndexRebuilder_DetectsFragmentationAndValidatesErrors()
    {
        IndexPage[] fragmented =
        [
            new(1, [new("z", 1, 16), new("a", 2, 16)], 32, 128),
            new(2, [new("c", 3, 16)], 16, 128)
        ];
        double ratio = OnlineIndexRebuilder.ComputeFragmentation(fragmented);
        Assert.True(ratio > 0.2);

        OnlineIndexRebuilder rebuilder = new();
        Assert.Throws<InvalidOperationException>(() => rebuilder.CommitRebuild());
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            rebuilder.BeginRebuild("idx_bad", [], fillFactor: 0.05, pageCapacityBytes: 128));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            rebuilder.BeginRebuild("idx_bad", [], fillFactor: 0.8, pageCapacityBytes: 32));

        rebuilder.BeginRebuild("idx_big", [new("k", 1, 200)], fillFactor: 0.9, pageCapacityBytes: 128);
        Assert.Throws<InvalidOperationException>(() => rebuilder.CommitRebuild());
        Assert.True(rebuilder.IsRebuildActive);
        rebuilder.AbortRebuild();
        Assert.False(rebuilder.IsRebuildActive);
    }

    [Fact]
    public void ShadowTableSwapper_PerformsValidatedAtomicSwapAndCleanup()
    {
        ShadowTableSwapper swapper = new();
        TableSchemaSignature schema = new(["id", "name"], "sha256:abc123");

        swapper.PrepareShadow("orders", "orders_shadow", schema, schema);
        int backfilled = swapper.BackfillBatch(
        [
            new(1, "alpha", 1),
            new(2, "beta", 1)
        ]);
        Assert.Equal(2, backfilled);

        swapper.StageLiveChange(new ShadowRow(2, "beta-v2", 2));
        swapper.StageLiveChange(new ShadowRow(3, "gamma", 1));
        swapper.StageLiveChange(new ShadowRow(1, "alpha", 2), isDelete: true);

        SwapValidationReport beforeSync = swapper.ValidateSwap();
        Assert.False(beforeSync.IsValid);
        Assert.Equal(3, beforeSync.PendingDeltas);

        Assert.Equal(3, swapper.SyncDeltas());
        SwapValidationReport afterSync = swapper.ValidateSwap();
        Assert.True(afterSync.IsValid);
        Assert.Equal(afterSync.LiveChecksum, afterSync.ShadowChecksum);

        SwapAuditRecord audit = swapper.ExecuteAtomicSwap();
        Assert.Equal(SwapPhase.Swapped, audit.FinalPhase);
        Assert.Equal(1, audit.Generation);
        Assert.Equal(2, swapper.GetLiveRows().Count);
        Assert.Equal("beta-v2", swapper.GetLiveRows().Single(r => r.RowId == 2).Payload);

        swapper.DropOldShadow();
        Assert.Equal(SwapPhase.CleanedUp, swapper.Phase);
        Assert.Single(swapper.GetAuditHistory());
    }

    [Fact]
    public void ShadowTableSwapper_HandlesRollbackAndSchemaMismatch()
    {
        ShadowTableSwapper swapper = new();
        TableSchemaSignature liveSchema = new(["id", "email"], "fp-1");
        TableSchemaSignature badSchema = new(["id", "email"], "fp-2");

        Assert.Throws<InvalidOperationException>(() =>
            swapper.PrepareShadow("users", "users_shadow", liveSchema, badSchema));
        Assert.Throws<ArgumentException>(() =>
            swapper.PrepareShadow("users", "users", liveSchema, liveSchema));

        swapper.PrepareShadow("users", "users_shadow", liveSchema, liveSchema);
        swapper.BackfillBatch([new(1, "a@b.com", 1)]);
        Assert.True(swapper.ValidateSwap().IsValid);
        swapper.ExecuteAtomicSwap();

        SwapAuditRecord rollback = swapper.Rollback("post-swap latency regression");
        Assert.Equal(SwapPhase.RolledBack, rollback.FinalPhase);
        Assert.Equal(SwapPhase.RolledBack, swapper.Phase);
    }

    [Fact]
    public void HeapClusterReorderer_SortsLiveTuplesRemovesDeadAndImprovesCorrelation()
    {
        HeapPage[] pages =
        [
            new(1, [new(1, 50, 40), new(2, 10, 40, IsDead: true), new(3, 40, 40)], 120, 128),
            new(2, [new(4, 30, 40), new(5, 20, 40), new(6, 10, 40)], 120, 128)
        ];

        HeapClusterReorderer reorderer = new(pageCapacityBytes: 128, fillFactor: 0.9);
        Assert.True(reorderer.NeedsClustering(pages, minCorrelationThreshold: 0.5));

        ClusterReorderResult result = reorderer.Reorder(pages);
        Assert.Equal(6, result.Plan.TotalTuples);
        Assert.Equal(5, result.Plan.LiveTuples);
        Assert.Equal(1, result.Plan.DeadTuplesRemoved);
        Assert.True(result.Plan.CorrelationAfter > 0.99);
        Assert.True(result.Plan.CorrelationAfter > result.Plan.CorrelationBefore);
        Assert.Equal(5, result.TupleToPageMap.Count);

        long[] physicalOrder = result.Pages.SelectMany(p => p.Tuples).Select(t => t.Key).ToArray();
        Assert.Equal(new[] { 10L, 20L, 30L, 40L, 50L }, physicalOrder);
    }

    [Fact]
    public void HeapClusterReorderer_RejectsDuplicateIdsAndOversizedTuples()
    {
        HeapClusterReorderer reorderer = new(pageCapacityBytes: 100, fillFactor: 0.8);
        HeapPage[] duplicatePages =
        [
            new(1, [new(42, 1, 20), new(42, 2, 20)], 40, 100)
        ];
        Assert.Throws<InvalidOperationException>(() => reorderer.Reorder(duplicatePages));

        HeapPage[] oversized =
        [
            new(1, [new(1, 1, 150)], 150, 200)
        ];
        Assert.Throws<InvalidOperationException>(() => reorderer.Reorder(oversized));
        Assert.Equal(1.0, HeapClusterReorderer.ComputePhysicalCorrelation([]));
    }

    [Fact]
    public void PageFillFactorTuner_TunesForWriteHeavyAndAppendOnlyWorkloads()
    {
        PageFillFactorTuner tuner = new(
            minFillFactor: 50,
            maxFillFactor: 100,
            smoothingAlpha: 0.5,
            hysteresisStep: 2,
            minWritesThreshold: 100,
            maxAdjustmentPerStep: 15);

        FillFactorRecommendation lowWrites = tuner.Recommend(
            new TableWorkloadSample("tiny", 0.30, 0.80, 0.10, 0.10, 0.20, 40),
            currentFillFactor: 90);
        Assert.False(lowWrites.Changed);
        Assert.Equal(90, lowWrites.RecommendedFillFactor);

        FillFactorRecommendation hotUpdates = tuner.Recommend(
            new TableWorkloadSample("sessions", 0.25, 0.70, 0.05, 0.10, 0.20, 500),
            currentFillFactor: 95);
        Assert.True(hotUpdates.Changed);
        Assert.Equal(80, hotUpdates.RecommendedFillFactor);

        FillFactorRecommendation appendOnly = tuner.Recommend(
            new TableWorkloadSample("events", 0.01, 0.05, 0.95, 0.05, 0.85, 1000),
            currentFillFactor: 85);
        Assert.True(appendOnly.Changed);
        Assert.True(appendOnly.RecommendedFillFactor > 85);

        Assert.True(tuner.TryGetCumulativeWrites("events", out long writes));
        Assert.Equal(1000, writes);
        Assert.True(tuner.ResetTable("events"));
        Assert.False(tuner.TryGetCumulativeWrites("events", out _));
    }

    [Fact]
    public void OrphanOverflowCollector_RespectsGracePeriodAndDetectsAnomalies()
    {
        OverflowChunk[] chunks =
        [
            new(1, 1024, 100, NextChunkId: 2),
            new(2, 512, 100, NextChunkId: null),
            new(3, 2048, 120, NextChunkId: null),
            new(4, 2048, 190, NextChunkId: null),
            new(5, 256, 100, NextChunkId: 6),
            new(6, 256, 100, NextChunkId: 5)
        ];

        MainTupleReference[] refs =
        [
            new(10, 1),
            new(20, 5),
            new(30, 999)
        ];

        OrphanOverflowCollector collector = new(gracePeriodSeconds: 60);
        OrphanScanReport scan = collector.Scan(chunks, refs, currentEpochSeconds: 200);

        Assert.Equal(6, scan.TotalChunks);
        Assert.Equal(4, scan.ReachableChunks);
        Assert.Equal(2, scan.OrphanChunks);
        Assert.Equal(1, scan.EligibleForReclaim);
        Assert.Equal(1, scan.DeferredByGracePeriod);
        Assert.Equal(1, scan.BrokenLinkCount);
        Assert.Equal(1, scan.CycleCount);
        Assert.Equal(new[] { 3L }, scan.ReclaimableChunkIds);

        OrphanReclaimResult reclaimed = collector.Collect(chunks, refs, currentEpochSeconds: 200);
        Assert.Equal(1, reclaimed.ReclaimedCount);
        Assert.Equal(2048, reclaimed.ReclaimedBytes);
        Assert.Equal(5, reclaimed.RemainingChunks);

        IReadOnlyList<long> validChain = collector.ValidateChainIntegrity(chunks, 1);
        Assert.Equal(new[] { 1L, 2L }, validChain);
        Assert.Throws<InvalidOperationException>(() => collector.ValidateChainIntegrity(chunks, 5));
        Assert.Throws<InvalidOperationException>(() => collector.ValidateChainIntegrity(chunks, 999));

        double waste = collector.ComputeWasteRatio(chunks, refs, currentEpochSeconds: 200);
        Assert.True(waste > 0.3 && waste < 0.4);
    }
}
