using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Index.Bitmap;
using Xunit;

namespace Strata.Core.Tests.Index.Bitmap;

public sealed class BitmapIndexesTests
{
    [Fact]
    public void RoaringBitmapLite_AddContainsRemove_AndContainerPromotionDemotion()
    {
        var bitmap = new RoaringBitmapLite();
        Assert.True(bitmap.IsEmpty);
        Assert.Equal(0, bitmap.Cardinality);

        for (uint i = 0; i <= RoaringBitmapLite.ArrayToBitmapThreshold; i++)
        {
            Assert.True(bitmap.Add(i));
        }

        Assert.False(bitmap.Add(10));
        Assert.Equal(RoaringBitmapLite.ArrayToBitmapThreshold + 1, bitmap.Cardinality);
        Assert.Equal((0, 1), bitmap.GetContainerStats());

        Assert.True(bitmap.Remove(0));
        Assert.False(bitmap.Contains(0));
        Assert.False(bitmap.Remove(0));
        Assert.Equal((1, 0), bitmap.GetContainerStats());
        Assert.Equal(RoaringBitmapLite.ArrayToBitmapThreshold, bitmap.Cardinality);
    }

    [Fact]
    public void RoaringBitmapLite_SetOperations_AcrossMultipleContainers()
    {
        var left = RoaringBitmapLite.FromValues(new uint[] { 1, 3, 5, 70_000, 140_000 });
        var right = RoaringBitmapLite.FromValues(new uint[] { 3, 4, 70_000, 210_000 });

        Assert.Equal(new uint[] { 3, 70_000 }, left.And(right).ToArray());
        Assert.Equal(new uint[] { 1, 3, 4, 5, 70_000, 140_000, 210_000 }, left.Or(right).ToArray());
        Assert.Equal(new uint[] { 1, 5, 140_000 }, left.AndNot(right).ToArray());
        Assert.Equal(new uint[] { 1, 4, 5, 140_000, 210_000 }, left.Xor(right).ToArray());

        Assert.Throws<ArgumentNullException>(() => left.And(null!));
        Assert.Throws<ArgumentNullException>(() => left.Or(null!));
        Assert.Throws<ArgumentNullException>(() => left.AndNot(null!));
        Assert.Throws<ArgumentNullException>(() => left.Xor(null!));
    }

    [Fact]
    public void CompressedBitmapIndex_WahEncodeDecodeAndBitwiseOps()
    {
        var index = new CompressedBitmapIndex();
        for (int i = 0; i < 200; i++)
        {
            string? value = (i % 10 == 0) ? null : (i < 100 ? "active" : "inactive");
            index.Add(i, value);
        }

        index.Compact();
        Assert.True(index.IsCompacted);
        Assert.Equal(200, index.TotalRows);
        Assert.Equal(2, index.DistinctCount);
        Assert.True(index.HasNulls);
        Assert.True(index.GetCompressionRatio() > 1.0);

        uint[] activeWords = index.GetCompressedWords("active");
        uint[] inactiveWords = index.GetCompressedWords("inactive");
        RoaringBitmapLite decodedActive = CompressedBitmapIndex.DecodeToRoaring(activeWords, index.TotalRows);
        Assert.Equal(index.GetBitmap("active").ToArray(), decodedActive.ToArray());

        RoaringBitmapLite wahOr = CompressedBitmapIndex.DecodeToRoaring(
            CompressedBitmapIndex.WahOr(activeWords, inactiveWords),
            index.TotalRows);
        Assert.Equal(180, wahOr.Cardinality);

        RoaringBitmapLite wahAnd = CompressedBitmapIndex.DecodeToRoaring(
            CompressedBitmapIndex.WahAnd(activeWords, inactiveWords),
            index.TotalRows);
        Assert.True(wahAnd.IsEmpty);
    }

    [Fact]
    public void CompressedBitmapIndex_UpdateRemoveAndErrorPaths()
    {
        var index = new CompressedBitmapIndex();
        index.Add(0, "open");
        index.Add(1, "closed");
        index.Update(0, "open", "closed");

        Assert.Equal(1, index.DistinctCount);
        Assert.Equal(new uint[] { 0, 1 }, index.GetBitmap("closed").ToArray());
        Assert.True(index.Remove(1, "closed"));
        Assert.False(index.Remove(99, "missing"));

        Assert.Throws<ArgumentOutOfRangeException>(() => index.Add(-1, "bad"));
        Assert.Throws<ArgumentOutOfRangeException>(() => index.Remove(-1, "bad"));
        Assert.Throws<ArgumentNullException>(() => CompressedBitmapIndex.DecodeToRoaring(null!, 10));
    }

    [Fact]
    public void BitmapFilterEvaluator_EvaluatesAllOperatorsAndCompounds()
    {
        var statusIndex = new CompressedBitmapIndex();
        var regionIndex = new CompressedBitmapIndex();
        var universe = new RoaringBitmapLite();

        var rows = new (string? Status, string? Region)[]
        {
            ("active", "us-east"),
            ("active", "us-west"),
            ("pending", "eu-west"),
            ("closed", "ap-south"),
            (null, "us-east"),
            ("archived", "eu-central")
        };

        for (int i = 0; i < rows.Length; i++)
        {
            universe.Add((uint)i);
            statusIndex.Add(i, rows[i].Status);
            regionIndex.Add(i, rows[i].Region);
        }

        var evaluator = new BitmapFilterEvaluator();
        evaluator.RegisterIndex("status", statusIndex);
        evaluator.RegisterIndex("region", regionIndex);
        Assert.True(evaluator.HasIndex("STATUS"));

        Assert.Equal(new uint[] { 0, 1 }, evaluator.Evaluate(BitmapPredicate.Eq("status", "active"), universe).ToArray());
        Assert.Equal(new uint[] { 2, 3, 5 }, evaluator.Evaluate(BitmapPredicate.Neq("status", "active"), universe).ToArray());
        Assert.Equal(new uint[] { 4 }, evaluator.Evaluate(BitmapPredicate.IsNull("status"), universe).ToArray());
        Assert.Equal(new uint[] { 0, 1, 2, 3, 5 }, evaluator.Evaluate(BitmapPredicate.IsNotNull("status"), universe).ToArray());
        Assert.Equal(new uint[] { 0, 1, 2 }, evaluator.Evaluate(BitmapPredicate.In("status", new[] { "active", "pending" }), universe).ToArray());
        Assert.Equal(new uint[] { 3, 5 }, evaluator.Evaluate(BitmapPredicate.NotIn("status", new[] { "active", "pending" }), universe).ToArray());
        Assert.Equal(new uint[] { 0, 1, 4 }, evaluator.Evaluate(BitmapPredicate.Prefix("region", "us-"), universe).ToArray());
        Assert.Equal(new uint[] { 3, 5 }, evaluator.Evaluate(BitmapPredicate.Range("status", "archived", "closed"), universe).ToArray());

        RoaringBitmapLite compound = evaluator.EvaluateAll(
            new[]
            {
                BitmapPredicate.Eq("status", "active"),
                BitmapPredicate.Prefix("region", "us-e")
            },
            universe);
        Assert.Equal(new uint[] { 0 }, compound.ToArray());

        Assert.Throws<KeyNotFoundException>(() => evaluator.Evaluate(BitmapPredicate.Eq("unknown", "x"), universe));
        Assert.Throws<ArgumentException>(() => BitmapPredicate.Range("status", "z", "a"));
    }

    [Fact]
    public void MultiPredicateBitmapMerge_OrdersSmallestFirstAndEarlyTerminates()
    {
        var large = RoaringBitmapLite.FromValues(Enumerable.Range(0, 1000).Select(i => (uint)i));
        var small = RoaringBitmapLite.FromValues(new uint[] { 5, 10, 15 });
        var disjoint = RoaringBitmapLite.FromValues(new uint[] { 2000, 2001 });

        var merger = new MultiPredicateBitmapMerge();
        BitmapMergePlan intersect = merger.IntersectOrdered(new[]
        {
            ("large", large),
            ("small", small)
        });
        Assert.Equal("small", intersect.Steps[0].Label);
        Assert.Equal(new uint[] { 5, 10, 15 }, intersect.Result.ToArray());
        Assert.False(intersect.EarlyTerminated);

        BitmapMergePlan earlyStop = merger.IntersectOrdered(new[]
        {
            ("small", small),
            ("disjoint", disjoint),
            ("large", large)
        });
        Assert.True(earlyStop.EarlyTerminated);
        Assert.Equal(0, earlyStop.FinalCardinality);

        BitmapMergePlan union = merger.UnionOrdered(new[]
        {
            ("small", small),
            ("disjoint", disjoint)
        });
        Assert.Equal(5, union.FinalCardinality);

        BitmapMergePlan diff = merger.SubtractAll("large", large, new[] { ("small", small) });
        Assert.Equal(997, diff.FinalCardinality);

        var tree = new BitmapCompositeNode(
            "root",
            BitmapMergeOperation.And,
            new BitmapMergeNode[]
            {
                new BitmapLeafNode("large", large),
                new BitmapCompositeNode(
                    "or",
                    BitmapMergeOperation.Or,
                    new BitmapMergeNode[]
                    {
                        new BitmapLeafNode("small", small),
                        new BitmapLeafNode("disjoint", disjoint)
                    })
            });
        Assert.Equal(new uint[] { 5, 10, 15 }, merger.ExecuteTree(tree).Result.ToArray());
    }

    [Fact]
    public void CardinalityEstimatorBitmap_EstimatesMergeAndSerialization()
    {
        int bitCount = CardinalityEstimatorBitmap.GetRecommendedBitCount(500);
        var left = new CardinalityEstimatorBitmap(bitCount);
        var right = new CardinalityEstimatorBitmap(bitCount);

        for (int i = 0; i < 400; i++)
        {
            left.Add($"user-{i}");
        }
        for (int i = 200; i < 600; i++)
        {
            right.Add($"user-{i}");
        }

        long leftEst = left.EstimateDistinctCount();
        Assert.InRange(leftEst, 320, 480);

        long overlap = left.EstimateOverlap(right);
        Assert.InRange(overlap, 120, 280);
        Assert.InRange(left.EstimateJaccardSimilarity(right), 0.15, 0.55);

        byte[] serialized = left.Serialize();
        CardinalityEstimatorBitmap restored = CardinalityEstimatorBitmap.Deserialize(serialized);
        Assert.Equal(left.SetBitCount, restored.SetBitCount);
        Assert.Equal(left.EstimateDistinctCount(), restored.EstimateDistinctCount());

        var mismatch = new CardinalityEstimatorBitmap(64);
        Assert.Throws<ArgumentException>(() => left.Merge(mismatch));
        Assert.Throws<ArgumentException>(() => new CardinalityEstimatorBitmap(100));
        Assert.Throws<ArgumentOutOfRangeException>(() => CardinalityEstimatorBitmap.GetRecommendedBitCount(0));
    }
}
