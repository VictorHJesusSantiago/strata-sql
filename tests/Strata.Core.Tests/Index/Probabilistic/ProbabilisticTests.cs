using System;
using System.Collections.Generic;
using Strata.Core.Index.Probabilistic;
using Xunit;

namespace Strata.Core.Tests.Index.Probabilistic;

public sealed class ProbabilisticTests
{
    [Fact]
    public void BloomFilter_ZeroFalseNegatives_AndBoundedFalsePositives()
    {
        BloomFilterIndexGuard filter = BloomFilterIndexGuard.CreateOptimal(500, 0.02);
        for (int i = 0; i < 500; i++)
        {
            filter.Add($"user-{i}");
        }

        for (int i = 0; i < 500; i++)
        {
            Assert.True(filter.MayContain($"user-{i}"));
        }

        int falsePositives = 0;
        for (int i = 500; i < 1500; i++)
        {
            if (filter.MayContain($"user-{i}"))
            {
                falsePositives++;
            }
        }

        Assert.True(falsePositives < 60);
        Assert.Equal(1500, filter.LookupCount);
        Assert.True(filter.DefiniteMissCount > 900);
        Assert.True(filter.MissRate > 0.6);
        Assert.True(filter.EstimateFalsePositiveRate() > 0.0);
    }

    [Fact]
    public void BloomFilter_MergeAndSnapshot_PreserveMembership()
    {
        BloomFilterIndexGuard left = new BloomFilterIndexGuard(512, 5);
        BloomFilterIndexGuard right = new BloomFilterIndexGuard(512, 5);

        left.Add(101L);
        right.Add(202L);
        left.MergeFrom(right);

        Assert.True(left.MayContain(101L));
        Assert.True(left.MayContain(202L));

        ulong[] bits = left.ExportBits();
        BloomFilterIndexGuard restored = BloomFilterIndexGuard.FromSnapshot(
            left.BitCount,
            left.HashCount,
            left.InsertedCount,
            bits);

        Assert.True(restored.MayContain(101L));
        Assert.True(restored.MayContain(202L));
        Assert.Equal(left.SetBitCount, restored.SetBitCount);

        left.Clear();
        Assert.Equal(0, left.InsertedCount);
        Assert.Equal(0, left.SetBitCount);
        Assert.False(left.MayContain(101L));
    }

    [Fact]
    public void BloomFilter_InvalidArguments_Throw()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new BloomFilterIndexGuard(32, 3));
        Assert.Throws<ArgumentOutOfRangeException>(() => new BloomFilterIndexGuard(128, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => BloomFilterIndexGuard.CreateOptimal(0, 0.01));
        Assert.Throws<ArgumentOutOfRangeException>(() => BloomFilterIndexGuard.CreateOptimal(100, 1.0));

        BloomFilterIndexGuard a = new BloomFilterIndexGuard(128, 4);
        BloomFilterIndexGuard b = new BloomFilterIndexGuard(256, 4);
        Assert.Throws<ArgumentException>(() => a.MergeFrom(b));
    }

    [Fact]
    public void CountingBloomFilter_AddEstimateRemove_WorksAccurately()
    {
        CountingBloomFilter filter = CountingBloomFilter.CreateOptimal(200, 0.01);
        filter.Add("alpha");
        filter.Add("alpha");
        filter.Add("beta");

        Assert.True(filter.MayContain("alpha"));
        Assert.True(filter.MayContain("beta"));
        Assert.Equal(2, filter.EstimateCount("alpha"));
        Assert.Equal(1, filter.EstimateCount("beta"));

        Assert.True(filter.Remove("alpha"));
        Assert.Equal(1, filter.EstimateCount("alpha"));
        Assert.True(filter.MayContain("alpha"));

        Assert.True(filter.Remove("alpha"));
        Assert.False(filter.Remove("non-existent"));
        Assert.Equal(1, filter.ActiveItemCount);
        Assert.True(filter.MayContain("beta"));
        Assert.True(filter.EstimateFillRatio() > 0.0);
    }

    [Fact]
    public void CountingBloomFilter_SaturationProtection_PreventsWrapAround()
    {
        CountingBloomFilter filter = new CountingBloomFilter(64, 3);
        for (int i = 0; i < 20; i++)
        {
            filter.Add("hot-key");
        }

        Assert.True(filter.OverflowCount > 0);
        Assert.True(filter.SaturatedBucketCount > 0);
        Assert.Equal(CountingBloomFilter.MaxCounterValue, filter.EstimateCount("hot-key"));

        for (int i = 0; i < 20; i++)
        {
            filter.Remove("hot-key");
        }

        Assert.True(filter.MayContain("hot-key"));
        Assert.Equal(CountingBloomFilter.MaxCounterValue, filter.EstimateCount("hot-key"));
    }

    [Fact]
    public void CuckooFilter_AddQueryRemove_AndFullHandling()
    {
        CuckooFilterMembership filter = new CuckooFilterMembership(128, slotsPerBucket: 4, maxKicks: 500, seed: 42UL);
        for (int i = 0; i < 80; i++)
        {
            Assert.True(filter.TryAdd($"order-{i}"));
        }

        for (int i = 0; i < 80; i++)
        {
            Assert.True(filter.MayContain($"order-{i}"));
        }

        Assert.True(filter.Remove("order-10"));
        Assert.False(filter.Remove("never-inserted"));
        Assert.Equal(79, filter.Count);
        Assert.True(filter.LoadFactor > 0.5);

        CuckooFilterMembership tiny = new CuckooFilterMembership(8, slotsPerBucket: 2, maxKicks: 20, seed: 7UL);
        bool hitFull = false;
        for (int i = 0; i < 64; i++)
        {
            if (!tiny.TryAdd($"item-{i}"))
            {
                hitFull = true;
                break;
            }
        }

        Assert.True(hitFull);
        Assert.True(tiny.HasPendingVictim);
        Assert.Throws<InvalidOperationException>(() => tiny.Add("overflow-item"));
    }

    [Fact]
    public void ZoneMapMinMaxIndex_PrunesEqualsRangeAndNulls()
    {
        ZoneMapMinMaxIndex<int> index = new ZoneMapMinMaxIndex<int>();
        index.RecordBlock(0, new[] { 10, 20, 30 }, nullCount: 0);
        index.RecordBlock(1, new[] { 40, 35, 60 }, nullCount: 2);
        index.RecordAllNullBlock(2, rowCount: 5);
        index.RecordSummary(3, 100, 200, rowCount: 10, nullCount: 0, isSortedAscending: true);

        Assert.Equal(new[] { 1 }, index.FindCandidateBlocksForEquals(50));
        Assert.Equal(new[] { 0, 1 }, index.FindCandidateBlocksForRange(25, 45));
        Assert.Equal(new[] { 1, 3 }, index.FindCandidateBlocksForGreaterThan(30, inclusive: false));
        Assert.Equal(new[] { 0 }, index.FindCandidateBlocksForLessThan(35, inclusive: false));
        Assert.Equal(new[] { 1, 2 }, index.FindCandidateBlocksForIsNull());
        Assert.Equal(new[] { 0, 1, 3 }, index.FindCandidateBlocksForIsNotNull());

        (bool hasValues, int min, int max) = index.GetGlobalBounds();
        Assert.True(hasValues);
        Assert.Equal(10, min);
        Assert.Equal(200, max);

        Assert.True(index.TryGetEntry(0, out ZoneMapEntry<int>? entry0));
        Assert.True(entry0!.IsSortedAscending);
        Assert.True(index.TryGetEntry(1, out ZoneMapEntry<int>? entry1));
        Assert.False(entry1!.IsSortedAscending);

        IReadOnlyList<int> eq = index.FindCandidateBlocksForEquals(150);
        Assert.Equal(0.75, index.CalculatePruningRatio(eq), 2);
        Assert.True(index.RemoveBlock(2));
        Assert.Equal(3, index.BlockCount);
    }

    [Fact]
    public void SkipIndexBlockPruner_CompoundPredicates_TrackPruneReasons()
    {
        SkipIndexBlockPruner pruner = new SkipIndexBlockPruner();

        pruner.RegisterBlock(0, 4);
        pruner.AddNumericColumnStats(0, "id", new long[] { 1, 3, 5, 7 });
        pruner.AddStringColumnStats(0, "region", new[] { "east", "north" });

        pruner.RegisterBlock(1, 4);
        pruner.AddNumericColumnStats(1, "id", new long[] { 10, 20, 30, 40 }, nullCount: 1);
        pruner.AddStringColumnStats(1, "region", new[] { "south", "west" });

        pruner.RegisterBlock(2, 3);
        pruner.AddNumericColumnStats(2, "id", Array.Empty<long>(), nullCount: 3);
        pruner.AddStringColumnStats(2, "region", new[] { "west" });

        SkipPruneResult bloomResult = pruner.PruneBlocks(new SkipEqualsNumeric("id", 4));
        Assert.Empty(bloomResult.CandidateBlockIds);
        Assert.Equal(1, bloomResult.PrunedByBloom);
        Assert.Equal(1, bloomResult.PrunedByZoneMap);
        Assert.Equal(1, bloomResult.PrunedByNullStats);
        Assert.Equal(1.0, bloomResult.PruningRatio, 2);

        SkipPredicate compound = new SkipAnd(
            new SkipRangeNumeric("id", 15, 35),
            new SkipEqualsString("region", "south"));
        SkipPruneResult compoundResult = pruner.PruneBlocks(compound);
        Assert.Equal(new[] { 1 }, compoundResult.CandidateBlockIds);

        SkipPredicate orPred = new SkipOr(
            new SkipEqualsNumeric("id", 1),
            new SkipIsNull("id"));
        SkipPruneResult orResult = pruner.PruneBlocks(orPred);
        Assert.Equal(new[] { 0, 1, 2 }, orResult.CandidateBlockIds);

        SkipPruneResult inSetResult = pruner.PruneBlocks(new SkipInSetString("region", new[] { "north", "missing" }));
        Assert.Equal(new[] { 0 }, inSetResult.CandidateBlockIds);
    }

    [Fact]
    public void SkipIndexBlockPruner_UnregisteredBlock_Throws()
    {
        SkipIndexBlockPruner pruner = new SkipIndexBlockPruner();
        Assert.Throws<KeyNotFoundException>(() => pruner.EvaluateBlock(99, new SkipIsNull("id")));
    }
}
