using System;
using System.Collections.Generic;
using Strata.Core.Analytics.Windows;
using Xunit;

namespace Strata.Core.Tests.Analytics.Windows
{
    public sealed class WindowAnalyticsTests
    {
        [Fact]
        public void NtileDistributesRemainderAcrossLeadingBuckets()
        {
            NtileBucketDistributor distributor = new NtileBucketDistributor();
            int[] buckets = distributor.AssignBuckets(10, 4);
            Assert.Equal(new[] { 1, 1, 1, 2, 2, 2, 3, 3, 4, 4 }, buckets);
            Assert.Equal(new[] { 3, 3, 2, 2 }, distributor.ComputeBucketSizes(10, 4));
            Assert.Equal((0, 3), distributor.GetBucketRange(10, 4, 1));
            Assert.Equal((6, 2), distributor.GetBucketRange(10, 4, 3));
            for (int i = 0; i < 10; i++)
            {
                Assert.Equal(buckets[i], distributor.ComputeBucketForRow(i, 10, 4));
            }
        }

        [Fact]
        public void NtileHandlesMoreBucketsThanRowsAndPartitions()
        {
            NtileBucketDistributor distributor = new NtileBucketDistributor();
            Assert.Equal(new[] { 1, 2, 3 }, distributor.AssignBuckets(3, 5));
            Assert.Equal(new[] { 1, 1, 1, 0, 0 }, distributor.ComputeBucketSizes(3, 5));

            var rows = new[]
            {
                (Dept: "A", Salary: 300),
                (Dept: "B", Salary: 500),
                (Dept: "A", Salary: 100),
                (Dept: "A", Salary: 200),
                (Dept: "B", Salary: 400)
            };

            int[] partitioned = distributor.AssignBucketsByPartition(
                rows,
                r => r.Dept,
                Comparer<(string Dept, int Salary)>.Create((x, y) => x.Salary.CompareTo(y.Salary)),
                2);

            Assert.Equal(new[] { 2, 2, 1, 1, 1 }, partitioned);
            Assert.Throws<ArgumentOutOfRangeException>(() => distributor.AssignBuckets(5, 0));
            Assert.Throws<ArgumentOutOfRangeException>(() => distributor.GetBucketRange(5, 2, 3));
        }

        [Fact]
        public void NtileComputesBucketStatisticsAndRejectsNaN()
        {
            NtileBucketDistributor distributor = new NtileBucketDistributor();
            IReadOnlyList<NtileBucketStats> stats = distributor.ComputeBucketStatistics(new[] { 10.0, 20.0, 30.0, 40.0, 50.0 }, 2);
            Assert.Equal(2, stats.Count);
            Assert.Equal(3, stats[0].Count);
            Assert.Equal(10.0, stats[0].Min);
            Assert.Equal(30.0, stats[0].Max);
            Assert.Equal(20.0, stats[0].Mean, 6);
            Assert.Equal(2, stats[1].Count);
            Assert.Equal(45.0, stats[1].Mean, 6);
            Assert.Throws<ArgumentException>(() => distributor.ComputeBucketStatistics(new[] { 1.0, double.NaN }, 2));
        }

        [Fact]
        public void PercentRankHandlesTiesSingleRowAndUnsorted()
        {
            PercentRankCalculator calculator = new PercentRankCalculator();
            Assert.Equal(new[] { 0.0 }, calculator.Evaluate(new[] { 42 }));
            double[] ranked = calculator.Evaluate(new[] { 10, 20, 20, 40, 50 });
            Assert.Equal(new[] { 0.0, 0.25, 0.25, 0.75, 1.0 }, ranked);

            double[] unsorted = calculator.EvaluateUnsorted(new[] { 50, 20, 10, 40, 20 });
            Assert.Equal(new[] { 1.0, 0.25, 0.0, 0.75, 0.25 }, unsorted);

            IReadOnlyList<PercentRankEntry<int>> details = calculator.EvaluateWithDetails(new[] { 10, 20, 20, 40 });
            Assert.Equal(2, details[2].Rank);
            Assert.Equal(1.0 / 3.0, details[2].PercentRank, 6);
        }

        [Fact]
        public void PercentRankPartitionsProbeAndValidation()
        {
            PercentRankCalculator calculator = new PercentRankCalculator();
            var rows = new[]
            {
                (Group: "X", Score: 30),
                (Group: "Y", Score: 100),
                (Group: "X", Score: 10),
                (Group: "X", Score: 20)
            };

            double[] partRanks = calculator.EvaluateByPartition(
                rows,
                r => r.Group,
                Comparer<(string Group, int Score)>.Create((a, b) => a.Score.CompareTo(b.Score)));

            Assert.Equal(1.0, partRanks[0], 6);
            Assert.Equal(0.0, partRanks[1], 6);
            Assert.Equal(0.0, partRanks[2], 6);
            Assert.Equal(0.5, partRanks[3], 6);
            Assert.Equal(0.5, calculator.EvaluateHypotheticalProbe(new[] { 10.0, 20.0, 30.0, 40.0 }, 25.0), 6);
            Assert.Throws<ArgumentOutOfRangeException>(() => calculator.ComputeFromRank(0, 5));
            Assert.Throws<ArgumentOutOfRangeException>(() => calculator.ComputeFromRank(6, 5));
        }

        [Fact]
        public void CumulativeDistEvaluatesPeerGroupsAndDetails()
        {
            CumulativeDistEvaluator evaluator = new CumulativeDistEvaluator();
            double[] cume = evaluator.Evaluate(new[] { 10, 20, 20, 40, 50 });
            Assert.Equal(new[] { 0.2, 0.6, 0.6, 0.8, 1.0 }, cume);

            double[] unsorted = evaluator.EvaluateUnsorted(new[] { 50, 20, 10, 40, 20 });
            Assert.Equal(new[] { 1.0, 0.6, 0.2, 0.8, 0.6 }, unsorted);

            IReadOnlyList<CumulativeDistEntry<int>> details = evaluator.EvaluateWithDetails(new[] { 10, 20, 20, 40 });
            Assert.Equal(1, details[1].PeerGroupStart);
            Assert.Equal(2, details[1].PeerGroupEnd);
            Assert.Equal(3, details[1].CumulativeCount);
            Assert.Equal(0.75, details[1].CumeDist, 6);
        }

        [Fact]
        public void CumulativeDistProbeThresholdAndInverse()
        {
            CumulativeDistEvaluator evaluator = new CumulativeDistEvaluator();
            double[] sorted = new[] { 10.0, 20.0, 20.0, 40.0, 50.0 };
            Assert.Equal(0.6, evaluator.EvaluateProbe(sorted, 20.0), 6);
            Assert.Equal(0.0, evaluator.EvaluateProbe(sorted, 5.0), 6);
            Assert.Equal(1.0, evaluator.EvaluateProbe(sorted, 100.0), 6);

            bool found = evaluator.TryFindValueAtOrAboveThreshold(sorted, 0.65, out double value);
            Assert.True(found);
            Assert.Equal(40.0, value);
            Assert.Equal(20.0, evaluator.EvaluateInverseDistribution(sorted, 0.5));
            Assert.Throws<ArgumentOutOfRangeException>(() => evaluator.EvaluateInverseDistribution(sorted, 0.0));
            Assert.Throws<ArgumentOutOfRangeException>(() => evaluator.TryFindValueAtOrAboveThreshold(sorted, 1.5, out _));
        }

        [Fact]
        public void FirstLastNthValueSupportsIgnoreNullsAndBounds()
        {
            FirstLastValueFrame frameEval = new FirstLastValueFrame();
            string?[] data = new[] { null, "a", null, "b", "c" };

            Assert.Equal(new string?[] { null, null, null, null, null }, frameEval.EvaluateFirstValue(data, WindowFrameSpec.EntirePartition, false));
            Assert.Equal(new string?[] { "a", "a", "a", "a", "a" }, frameEval.EvaluateFirstValue(data, WindowFrameSpec.EntirePartition, true));
            Assert.Equal(new string?[] { null, "a", "a", "b", "c" }, frameEval.EvaluateLastValue(data, WindowFrameSpec.DefaultRows, true));
            Assert.Equal(new string?[] { "b", "b", "b", "b", "b" }, frameEval.EvaluateNthValue(data, 2, WindowFrameSpec.EntirePartition, true));

            WindowFrameSpec rolling = WindowFrameSpec.RollingRows(1, 1);
            Assert.Equal(new string?[] { "a", "a", "b", "c", "c" }, frameEval.EvaluateLastValue(data, rolling, true));
            Assert.Throws<ArgumentOutOfRangeException>(() => frameEval.EvaluateNthValue(data, 0, WindowFrameSpec.EntirePartition));
            Assert.Throws<ArgumentException>(() => frameEval.ResolveBounds(0, 3, new WindowFrameSpec(WindowFrameBound.UnboundedFollowing, WindowFrameBound.UnboundedFollowing)));
        }

        [Fact]
        public void SlidingRangeTimestampFrameComputesRollingAggregatesAndPeers()
        {
            DateTimeOffset t0 = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            var rows = new[]
            {
                new TimestampedValue<double>(t0, 10.0),
                new TimestampedValue<double>(t0.AddSeconds(10), 20.0),
                new TimestampedValue<double>(t0.AddSeconds(10), 30.0),
                new TimestampedValue<double>(t0.AddSeconds(25), 40.0),
                new TimestampedValue<double>(t0.AddSeconds(50), 50.0)
            };

            SlidingRangeTimestampFrame frame = new SlidingRangeTimestampFrame();
            TimestampAggregateResult[] results = frame.ComputeRollingAggregates(rows, TimeSpan.FromSeconds(15), TimeSpan.Zero);

            Assert.Equal(1, results[0].Count);
            Assert.Equal(10.0, results[0].Sum, 6);
            Assert.Equal(3, results[1].Count);
            Assert.Equal(60.0, results[1].Sum, 6);
            Assert.Equal(results[1].Sum, results[2].Sum, 6);
            Assert.Equal(10.0, results[2].Min, 6);
            Assert.Equal(30.0, results[2].Max, 6);
            Assert.Equal(3, results[3].Count);
            Assert.Equal(90.0, results[3].Sum, 6);
            Assert.Equal(1, results[4].Count);
            Assert.Equal(50.0, results[4].Average, 6);
        }

        [Fact]
        public void SlidingRangeTimestampFrameFirstLastAndValidation()
        {
            DateTimeOffset t0 = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            var rows = new[]
            {
                new TimestampedValue<string?>(t0, null),
                new TimestampedValue<string?>(t0.AddSeconds(5), "x"),
                new TimestampedValue<string?>(t0.AddSeconds(20), "y")
            };

            SlidingRangeTimestampFrame frame = new SlidingRangeTimestampFrame();
            (string? First, string? Last)[] fl = frame.ComputeRollingFirstLast(rows, TimeSpan.FromSeconds(10), TimeSpan.Zero, ignoreNulls: true);
            Assert.Equal((null, null), fl[0]);
            Assert.Equal(("x", "x"), fl[1]);
            Assert.Equal(("y", "y"), fl[2]);

            var unordered = new[]
            {
                new TimestampedValue<double>(t0.AddSeconds(10), 1.0),
                new TimestampedValue<double>(t0, 2.0)
            };

            Assert.Throws<ArgumentException>(() => frame.ComputeWindows(unordered, TimeSpan.Zero, TimeSpan.Zero));
            Assert.Throws<ArgumentOutOfRangeException>(() => frame.ComputeWindows(rows, TimeSpan.FromSeconds(-1), TimeSpan.Zero));
        }
    }
}
