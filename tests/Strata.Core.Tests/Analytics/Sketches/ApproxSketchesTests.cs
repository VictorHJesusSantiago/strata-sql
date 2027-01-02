using System;
using System.Linq;
using Strata.Core.Analytics.Sketches;
using Xunit;

namespace Strata.Core.Tests.Analytics.Sketches
{
    public sealed class ApproxSketchesTests
    {
        [Fact]
        public void HyperLogLog_EstimatesDistinctCardinalityWithinTolerance()
        {
            HyperLogLogCardinality hll = new HyperLogLogCardinality(12);
            const int distinctCount = 20_000;

            for (int i = 0; i < distinctCount; i++)
            {
                hll.Add($"user-{i}");
                hll.Add($"user-{i}");
            }

            long estimate = hll.EstimateCardinality();
            double error = Math.Abs(estimate - distinctCount) / (double)distinctCount;

            Assert.Equal(distinctCount * 2L, hll.ObservedCount);
            Assert.True(error < 0.05, $"Expected error < 5%, got {error:P2} (estimate={estimate}).");
        }

        [Fact]
        public void HyperLogLog_MergeUnionIntersectionAndRoundTrip()
        {
            HyperLogLogCardinality left = new HyperLogLogCardinality(12);
            HyperLogLogCardinality right = new HyperLogLogCardinality(12);

            for (int i = 0; i < 4_000; i++)
            {
                left.AddInt64(i);
            }

            for (int i = 2_000; i < 6_000; i++)
            {
                right.AddInt64(i);
            }

            long union = left.EstimateUnionCardinality(right);
            long intersection = left.EstimateIntersectionCardinality(right);
            double jaccard = left.EstimateJaccard(right);

            Assert.InRange(union, 5_500, 6_500);
            Assert.InRange(intersection, 1_500, 2_500);
            Assert.InRange(jaccard, 0.25, 0.42);

            byte[] exported = left.ExportRegisters();
            HyperLogLogCardinality restored = HyperLogLogCardinality.FromRegisters(left.Precision, exported);
            Assert.Equal(left.EstimateCardinality(), restored.EstimateCardinality());

            left.Merge(right);
            Assert.Equal(union, left.EstimateCardinality());

            left.Reset();
            Assert.Equal(0L, left.EstimateCardinality());
            Assert.Equal(0L, left.ObservedCount);
        }

        [Fact]
        public void HyperLogLog_ValidatesArguments()
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new HyperLogLogCardinality(3));
            Assert.Throws<ArgumentOutOfRangeException>(() => new HyperLogLogCardinality(19));

            HyperLogLogCardinality p10 = new HyperLogLogCardinality(10);
            HyperLogLogCardinality p12 = new HyperLogLogCardinality(12);

            Assert.Throws<ArgumentNullException>(() => p10.Add((string)null!));
            Assert.Throws<ArgumentException>(() => p10.Merge(p12));
            Assert.Throws<ArgumentException>(() => HyperLogLogCardinality.FromRegisters(10, new byte[12]));
        }

        [Fact]
        public void CountMinSketch_NeverUnderestimatesAndConservativeIsTighter()
        {
            CountMinSketchFreq standard = CountMinSketchFreq.CreateForErrorBounds(0.01, 0.01);
            CountMinSketchFreq conservative = CountMinSketchFreq.CreateForErrorBounds(0.01, 0.01);

            for (int i = 0; i < 500; i++)
            {
                standard.Add("hot-key", 1);
                conservative.AddConservative("hot-key", 1);
            }

            for (int i = 0; i < 1_000; i++)
            {
                string key = $"noise-{i}";
                standard.Add(key, 1);
                conservative.AddConservative(key, 1);
            }

            long stdHot = standard.EstimateFrequency("hot-key");
            long consHot = conservative.EstimateFrequency("hot-key");

            Assert.True(stdHot >= 500);
            Assert.True(consHot >= 500);
            Assert.True(consHot <= stdHot);
            Assert.Equal(1_500L, standard.TotalWeight);
            Assert.InRange(standard.EstimateRelativeFrequency("hot-key"), 0.30, 0.40);
        }

        [Fact]
        public void CountMinSketch_MergeDecayInnerProductAndErrors()
        {
            CountMinSketchFreq a = new CountMinSketchFreq(128, 4);
            CountMinSketchFreq b = new CountMinSketchFreq(128, 4);

            a.Add("alpha", 10);
            a.Add("beta", 5);
            b.Add("alpha", 4);
            b.Add("gamma", 3);

            long dot = a.EstimateInnerProduct(b);
            Assert.True(dot >= 40L);

            a.Merge(b);
            Assert.True(a.EstimateFrequency("alpha") >= 14L);
            Assert.Equal(22L, a.TotalWeight);

            a.Decay(0.5);
            Assert.True(a.TotalWeight <= 11L);

            Assert.Throws<ArgumentOutOfRangeException>(() => CountMinSketchFreq.CreateForErrorBounds(0.0, 0.1));
            Assert.Throws<ArgumentOutOfRangeException>(() => a.Add("x", -1));
            Assert.Throws<ArgumentOutOfRangeException>(() => a.Decay(1.5));
            Assert.Throws<ArgumentException>(() => a.Merge(new CountMinSketchFreq(64, 4)));
        }

        [Fact]
        public void TDigest_AccuratelyEstimatesQuantilesCdfAndTrimmedMean()
        {
            TDigestQuantileEstimator digest = new TDigestQuantileEstimator(150.0);
            for (int i = 1; i <= 10_000; i++)
            {
                digest.Add(i);
            }

            Assert.Equal(1.0, digest.Min);
            Assert.Equal(10_000.0, digest.Max);
            Assert.InRange(digest.Quantile(0.50), 4_850.0, 5_150.0);
            Assert.InRange(digest.Quantile(0.95), 9_350.0, 9_650.0);
            Assert.InRange(digest.Quantile(0.99), 9_800.0, 10_000.0);
            Assert.InRange(digest.Cdf(5_000.0), 0.47, 0.53);
            Assert.InRange(digest.TrimmedMean(0.1, 0.9), 4_700.0, 5_300.0);
        }

        [Fact]
        public void TDigest_MergeAndErrorPaths()
        {
            TDigestQuantileEstimator empty = new TDigestQuantileEstimator();
            Assert.True(empty.IsEmpty);
            Assert.True(double.IsNaN(empty.Min));
            Assert.Throws<InvalidOperationException>(() => empty.Quantile(0.5));
            Assert.Throws<InvalidOperationException>(() => empty.Cdf(1.0));

            TDigestQuantileEstimator low = new TDigestQuantileEstimator(100.0);
            TDigestQuantileEstimator high = new TDigestQuantileEstimator(100.0);
            low.AddRange(Enumerable.Range(0, 500).Select(x => (double)x));
            high.AddRange(Enumerable.Range(500, 500).Select(x => (double)x));

            low.Merge(high);
            Assert.Equal(1_000.0, low.TotalWeight);
            Assert.InRange(low.Quantile(0.5), 460.0, 540.0);

            Assert.Throws<ArgumentOutOfRangeException>(() => new TDigestQuantileEstimator(5.0));
            Assert.Throws<ArgumentOutOfRangeException>(() => low.Add(double.NaN));
            Assert.Throws<ArgumentOutOfRangeException>(() => low.Add(1.0, 0.0));
            Assert.Throws<ArgumentOutOfRangeException>(() => low.Quantile(1.2));
            Assert.Throws<ArgumentException>(() => low.TrimmedMean(0.8, 0.2));
        }

        [Fact]
        public void ReservoirSampling_DeterministicAndWeightedSelection()
        {
            ReservoirSamplingCollector<int> s1 = new ReservoirSamplingCollector<int>(50, seed: 42);
            ReservoirSamplingCollector<int> s2 = new ReservoirSamplingCollector<int>(50, seed: 42);

            for (int i = 0; i < 10_000; i++)
            {
                s1.Add(i);
                s2.Add(i);
            }

            Assert.True(s1.IsFull);
            Assert.Equal(10_000L, s1.TotalSeen);
            Assert.Equal(s1.GetSample(), s2.GetSample());
            Assert.Equal(0.005, s1.InclusionProbability(), 6);

            ReservoirSamplingCollector<string> weighted = new ReservoirSamplingCollector<string>(10, seed: 7);
            for (int i = 0; i < 200; i++)
            {
                weighted.AddWeighted($"low-{i}", 0.1);
            }

            weighted.AddWeighted("heavy", 1_000.0);
            Assert.Contains("heavy", weighted.GetSample());
            Assert.True(weighted.IsWeighted);
        }

        [Fact]
        public void ReservoirSampling_MergeAndModeValidation()
        {
            ReservoirSamplingCollector<int> a = new ReservoirSamplingCollector<int>(20, seed: 1);
            ReservoirSamplingCollector<int> b = new ReservoirSamplingCollector<int>(20, seed: 2);
            a.AddRange(Enumerable.Range(0, 100));
            b.AddRange(Enumerable.Range(100, 100));

            a.Merge(b);
            Assert.Equal(20, a.SampleCount);
            Assert.Equal(200L, a.TotalSeen);

            ReservoirSamplingCollector<int> weighted = new ReservoirSamplingCollector<int>(10, seed: 3);
            weighted.AddWeighted(1, 5.0);

            Assert.Throws<ArgumentOutOfRangeException>(() => new ReservoirSamplingCollector<int>(0));
            Assert.Throws<ArgumentOutOfRangeException>(() => weighted.AddWeighted(2, -1.0));
            Assert.Throws<InvalidOperationException>(() => weighted.Add(3));
            Assert.Throws<InvalidOperationException>(() => a.Merge(weighted));
        }

        [Fact]
        public void BloomJoinSketch_ZeroFalseNegativesAndJoinEstimation()
        {
            BloomJoinCardinalitySketch build = BloomJoinCardinalitySketch.CreateForCapacity(10_000, 0.01);
            BloomJoinCardinalitySketch probe = new BloomJoinCardinalitySketch(build.BitCount, build.HashCount);

            for (int i = 0; i < 5_000; i++)
            {
                build.AddKey($"k-{i}");
            }

            for (int i = 2_500; i < 7_500; i++)
            {
                probe.AddKey($"k-{i}");
            }

            for (int i = 0; i < 5_000; i++)
            {
                Assert.True(build.MightContain($"k-{i}"));
            }

            long joinEst = build.EstimateInnerJoinCardinality(probe);
            double selectivity = build.EstimateJoinSelectivity(probe);

            Assert.InRange(joinEst, 2_100, 2_900);
            Assert.InRange(selectivity, 0.42, 0.58);
            Assert.True(build.EstimateFalsePositiveRate() < 0.02);

            BloomJoinCardinalitySketch union = build.Union(probe);
            Assert.InRange(union.EstimateDistinctCount(), 7_000, 8_000);

            BloomJoinCardinalitySketch other = BloomJoinCardinalitySketch.CreateForCapacity(100, 0.05);
            Assert.Throws<ArgumentOutOfRangeException>(() => new BloomJoinCardinalitySketch(32, 3));
            Assert.Throws<ArgumentOutOfRangeException>(() => BloomJoinCardinalitySketch.CreateForCapacity(0));
            Assert.Throws<ArgumentException>(() => build.Merge(other));
        }
    }
}
