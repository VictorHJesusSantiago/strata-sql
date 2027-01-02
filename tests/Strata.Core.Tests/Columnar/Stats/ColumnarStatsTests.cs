using System;
using System.Collections.Generic;
using Strata.Core.Columnar.Stats;
using Xunit;

namespace Strata.Core.Tests.Columnar.Stats
{
    public sealed class ColumnarStatsTests
    {
        [Fact]
        public void RowGroupMinMaxIndex_TracksBoundsAndPrunesCorrectly()
        {
            var index = new RowGroupMinMaxIndex();
            index.BuildFromValues(0, "Price", new object?[] { 10, 25, null, 50 });
            index.BuildFromValues(1, "Price", new object?[] { 60, 75, 100 });
            index.BuildFromValues(2, "Price", new object?[] { null, null });

            Assert.True(index.CanPruneEquals(0, "price", 5));
            Assert.True(index.CanPruneEquals(0, "price", 51));
            Assert.False(index.CanPruneEquals(0, "price", 25));
            Assert.True(index.CanPruneEquals(2, "price", 10));

            Assert.True(index.CanPruneLessThan(1, "price", 60, inclusive: false));
            Assert.False(index.CanPruneLessThan(1, "price", 60, inclusive: true));
            Assert.True(index.CanPruneGreaterThan(0, "price", 50, inclusive: false));
            Assert.False(index.CanPruneGreaterThan(0, "price", 50, inclusive: true));

            IReadOnlyList<int> candidates = index.FindCandidateRowGroups("price", 40, true, 65, true);
            Assert.Equal(new[] { 0, 1 }, candidates);

            double selectivity = index.EstimateRangeSelectivity(0, "price", 10.0, 30.0);
            Assert.True(selectivity > 0.3 && selectivity < 0.45);
        }

        [Fact]
        public void RowGroupMinMaxIndex_HandlesNotEqualsAndValidationErrors()
        {
            var index = new RowGroupMinMaxIndex();
            index.RecordEntry(new ZoneMapEntry(0, "Status", "OPEN", "OPEN", 100, 100));
            index.RecordEntry(new ZoneMapEntry(1, "Status", "OPEN", "OPEN", 100, 95));

            Assert.True(index.CanPruneNotEquals(0, "status", "OPEN"));
            Assert.False(index.CanPruneNotEquals(0, "status", "CLOSED"));
            Assert.False(index.CanPruneNotEquals(1, "status", "OPEN"));

            Assert.Throws<ArgumentException>(() =>
                index.RecordEntry(new ZoneMapEntry(2, "Age", 50, 10, 10, 10)));
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                index.RecordEntry(new ZoneMapEntry(3, "Age", 1, 2, 5, 6)));
            Assert.Throws<ArgumentException>(() =>
                index.CanPruneRange(0, "status", "Z", true, "A", true));
        }

        [Fact]
        public void ColumnNullDensityStats_ComputesProfilesAndPruning()
        {
            var stats = new ColumnNullDensityStats();
            RowGroupNullStat rg0 = stats.RecordValues(0, "Email", new object?[] { "a@b", null, null, null, "c@d" });
            stats.RecordValues(1, "Email", new object?[] { "x@y", "z@w" });
            stats.RecordValues(2, "Email", new object?[] { null, null });
            stats.RecordRowGroup(0, "Id", 100, 0);

            Assert.Equal(3, rg0.MaxConsecutiveNulls);
            Assert.Equal(0.6, rg0.NullDensity, 6);
            Assert.True(stats.CanPruneIsNull(1, "email"));
            Assert.False(stats.CanPruneIsNull(0, "email"));
            Assert.True(stats.CanPruneIsNotNull(2, "email"));
            Assert.False(stats.CanPruneIsNotNull(0, "email"));

            ColumnNullProfile profile = stats.GetProfile("email");
            Assert.Equal(9, profile.TotalRows);
            Assert.Equal(5, profile.NullCount);
            Assert.Equal(1, profile.AllNullRowGroups);
            Assert.Equal(1, profile.NoNullRowGroups);
            Assert.Equal(1, profile.PartialNullRowGroups);
            Assert.Equal(2, stats.EstimateNullBitmapBytes("email"));
            Assert.Equal(0, stats.EstimateNullBitmapBytes("id"));

            IReadOnlyList<ColumnNullProfile> ranked = stats.RankColumnsByNullDensity(descending: true);
            Assert.Equal("email", ranked[0].ColumnName);
            Assert.Equal("id", ranked[1].ColumnName);
        }

        [Fact]
        public void ColumnNullDensityStats_ValidatesArgumentsAndSparseThreshold()
        {
            var stats = new ColumnNullDensityStats();
            stats.RecordRowGroup(0, "Notes", 1000, 20, 4);

            Assert.True(stats.ShouldEncodeAsSparseNullBitmap("notes", 0.05));
            Assert.False(stats.ShouldEncodeAsSparseNullBitmap("notes", 0.01));
            Assert.Equal(0.98, stats.EstimateEffectiveSelectivity(0, "notes", isNullPredicate: false), 6);

            Assert.Throws<ArgumentOutOfRangeException>(() => stats.RecordRowGroup(0, "Notes", 10, 11));
            Assert.Throws<ArgumentOutOfRangeException>(() => stats.RecordRowGroup(0, "Notes", 10, 2, 3));
            Assert.Throws<ArgumentOutOfRangeException>(() => stats.ShouldEncodeAsSparseNullBitmap("notes", 1.5));
            Assert.Throws<KeyNotFoundException>(() => stats.GetRowGroupNullDensity(9, "notes"));
        }

        [Fact]
        public void BloomFilterRowGroupGuard_SupportsMembershipUnionAndSerialization()
        {
            var guard = new BloomFilterRowGroupGuard();
            guard.CreateFilter(0, "TenantId", expectedItems: 200, falsePositiveRate: 0.01);
            guard.CreateFilter(1, "TenantId", expectedItems: 200, falsePositiveRate: 0.01);

            for (int i = 0; i < 100; i++)
            {
                guard.Add(0, "tenantid", $"rg0-user-{i}");
                guard.Add(1, "tenantid", $"rg1-user-{i}");
            }

            for (int i = 0; i < 100; i++)
            {
                Assert.True(guard.MightContain(0, "tenantid", $"rg0-user-{i}"));
            }

            int pruned = 0;
            for (int i = 0; i < 50; i++)
            {
                if (guard.CanPruneEquals(0, "tenantid", $"definitely-missing-{i}"))
                {
                    pruned++;
                }
            }
            Assert.True(pruned >= 45);

            Assert.True(guard.CanPruneIn(0, "tenantid", new[] { "absent-a", "absent-b", "absent-c" }));
            Assert.False(guard.CanPruneIn(0, "tenantid", new[] { "absent-a", "rg0-user-10" }));
            Assert.True(guard.EstimateFalsePositiveRate(0, "tenantid") < 0.05);

            guard.UnionFilters(2, "tenantid", 0, 1);
            Assert.True(guard.MightContain(2, "tenantid", "rg0-user-42"));
            Assert.True(guard.MightContain(2, "tenantid", "rg1-user-42"));

            byte[] serialized = guard.SerializeFilter(2, "tenantid");
            var restored = new BloomFilterRowGroupGuard();
            restored.DeserializeFilter(5, "tenantid", serialized);
            Assert.True(restored.MightContain(5, "tenantid", "rg0-user-42"));
            Assert.True(restored.MightContain(5, "tenantid", "rg1-user-42"));
        }

        [Fact]
        public void BloomFilterRowGroupGuard_ValidatesErrorsAndCorruptPayloads()
        {
            var guard = new BloomFilterRowGroupGuard();
            guard.CreateFilter(0, "Code", 100, 0.01);
            guard.CreateFilter(1, "Code", 500, 0.01);

            Assert.Throws<ArgumentOutOfRangeException>(() => guard.CreateFilter(2, "Code", 0));
            Assert.Throws<ArgumentOutOfRangeException>(() => guard.CreateFilter(2, "Code", 100, 1.0));
            Assert.Throws<InvalidOperationException>(() => guard.UnionFilters(3, "Code", 0, 1));
            Assert.Throws<FormatException>(() => guard.DeserializeFilter(4, "Code", new byte[30]));
            Assert.True(guard.MightContain(99, "Code", "missing-filter-is-conservative"));
        }

        [Fact]
        public void ColumnCardinalitySketch_EstimatesMergesAndRecommendsEncoding()
        {
            var sketchA = new ColumnCardinalitySketch(precision: 10);
            var sketchB = new ColumnCardinalitySketch(precision: 10);

            for (long i = 0; i < 1000; i++)
            {
                sketchA.Add(i);
            }
            for (long i = 500; i < 1500; i++)
            {
                sketchB.Add(i);
            }

            long estA = sketchA.EstimateCardinality();
            Assert.InRange(estA, 850, 1150);

            long overlap = sketchA.EstimateOverlapCardinality(sketchB);
            Assert.InRange(overlap, 300, 700);
            double jaccard = sketchA.EstimateJaccardSimilarity(sketchB);
            Assert.InRange(jaccard, 0.15, 0.55);

            sketchA.Merge(sketchB);
            long merged = sketchA.EstimateCardinality();
            Assert.InRange(merged, 1250, 1750);

            Assert.Equal(ColumnEncodingRecommendation.Dictionary, sketchA.RecommendEncoding(10000));
            Assert.Equal(ColumnEncodingRecommendation.Plain, sketchA.RecommendEncoding(1800));

            var lowCard = new ColumnCardinalitySketch(precision: 8);
            lowCard.Add("ACTIVE");
            lowCard.Add("INACTIVE");
            Assert.Equal(ColumnEncodingRecommendation.RunLength, lowCard.RecommendEncoding(10000));

            lowCard.Reset();
            Assert.Equal(0, lowCard.EstimateCardinality());
            Assert.Equal(0, lowCard.GetRegisterFillCount());
            Assert.Throws<InvalidOperationException>(() => sketchA.Merge(lowCard));
            Assert.Throws<ArgumentOutOfRangeException>(() => new ColumnCardinalitySketch(precision: 3));
        }

        [Fact]
        public void PredicatePushdownColumnar_CoordinatesAllStatsInPlan()
        {
            var minMax = new RowGroupMinMaxIndex();
            var nullStats = new ColumnNullDensityStats();
            var bloom = new BloomFilterRowGroupGuard();
            var sketch = new ColumnCardinalitySketch(precision: 10);

            minMax.RecordEntry(new ZoneMapEntry(0, "Amount", 10, 50, 100, 100));
            minMax.RecordEntry(new ZoneMapEntry(1, "Amount", 60, 120, 100, 100));
            minMax.RecordEntry(new ZoneMapEntry(2, "Amount", 80, 200, 100, 0));

            nullStats.RecordRowGroup(0, "Region", 100, 0);
            nullStats.RecordRowGroup(1, "Region", 100, 10);
            nullStats.RecordRowGroup(2, "Region", 100, 100);

            bloom.CreateFilter(0, "Region", 50, 0.01);
            bloom.CreateFilter(1, "Region", 50, 0.01);
            bloom.Add(0, "Region", "us-east");
            bloom.Add(1, "Region", "eu-west");

            sketch.Add("us-east");
            sketch.Add("eu-west");

            var evaluator = new PredicatePushdownColumnar(minMax, nullStats, bloom);
            evaluator.RegisterCardinalitySketch("Region", sketch);

            var andPredicates = new[]
            {
                new ColumnPredicate("Amount", ColumnPredicateOp.Between, Value: 70, UpperValue: 100),
                new ColumnPredicate("Region", ColumnPredicateOp.Equals, Value: "eu-west")
            };

            PushdownPlan andPlan = evaluator.BuildPlan(new[] { 0, 1, 2, 1 }, andPredicates, LogicalCombine.And);
            Assert.Equal(new[] { 1 }, andPlan.SurvivingRowGroups);
            Assert.Equal(new[] { 0, 2 }, andPlan.SkippedRowGroups);
            Assert.Equal(2.0 / 3.0, andPlan.PruneRatio, 6);

            var orPredicates = new[]
            {
                new ColumnPredicate("Region", ColumnPredicateOp.IsNull),
                new ColumnPredicate("Region", ColumnPredicateOp.In, Values: new object?[] { "us-east", "ap-south" })
            };
            PushdownPlan orPlan = evaluator.BuildPlan(new[] { 0, 1, 2 }, orPredicates, LogicalCombine.Or);
            Assert.Equal(new[] { 0, 1, 2 }, orPlan.SurvivingRowGroups);
            Assert.Empty(orPlan.SkippedRowGroups);

            Assert.Throws<ArgumentException>(() =>
                evaluator.EvaluateRowGroup(0, new ColumnPredicate("Amount", ColumnPredicateOp.Between, Value: 10)));
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                evaluator.EvaluateRowGroup(-1, new ColumnPredicate("Amount", ColumnPredicateOp.IsNull)));
        }
    }
}
