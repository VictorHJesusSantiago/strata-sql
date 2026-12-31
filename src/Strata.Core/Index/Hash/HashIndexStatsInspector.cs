using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Index.Hash
{
    public enum HealthStatus
    {
        Healthy = 0,
        Warning = 1,
        Critical = 2
    }

    public sealed record BucketDistributionStats(
        int BucketCount,
        int EmptyBucketCount,
        int MinEntries,
        int MaxEntries,
        double AverageEntries,
        double StandardDeviation,
        double P95Entries,
        double SkewFactor);

    public sealed record HashIndexHealthReport(
        string IndexType,
        HealthStatus Status,
        int TotalEntries,
        int BucketCount,
        double LoadFactor,
        double OverflowBucketRatio,
        int MaxOverflowChainLength,
        double DirectoryEfficiency,
        BucketDistributionStats Distribution,
        IReadOnlyDictionary<int, int> DepthHistogram,
        IReadOnlyList<string> Recommendations);

    public sealed record PageUtilizationReport(
        int BucketId,
        int PageSizeBytes,
        int EncodedBytes,
        int FreeBytes,
        double FillRatio,
        int EntryCount,
        bool HasOverflow);

    public sealed class HashIndexStatsInspector
    {
        public HashIndexHealthReport InspectExtendible(ExtendibleHashIndex index)
        {
            if (index is null)
            {
                throw new ArgumentNullException(nameof(index));
            }

            var snapshots = index.GetBucketSnapshots();
            var sizes = snapshots.Select(s => s.EntryCount).ToList();
            var distribution = ComputeDistribution(sizes);

            int overflowBuckets = snapshots.Count(s => s.OverflowCount > 0);
            double overflowRatio = snapshots.Count == 0 ? 0.0 : (double)overflowBuckets / snapshots.Count;
            int maxOverflowChain = snapshots.Count == 0 ? 0 : snapshots.Max(s => (s.OverflowCount + index.BucketCapacity - 1) / index.BucketCapacity);
            double directoryEfficiency = index.DirectorySize == 0 ? 1.0 : (double)index.BucketCount / index.DirectorySize;
            double loadFactor = (index.BucketCount * index.BucketCapacity) == 0 ? 0.0 : (double)index.Count / (index.BucketCount * index.BucketCapacity);

            var depthHistogram = new SortedDictionary<int, int>();
            for (int i = 0; i < snapshots.Count; i++)
            {
                int depth = snapshots[i].LocalDepth;
                depthHistogram[depth] = depthHistogram.TryGetValue(depth, out int existing) ? existing + 1 : 1;
            }

            var recommendations = BuildRecommendations(loadFactor, overflowRatio, maxOverflowChain, distribution.SkewFactor, directoryEfficiency);
            var status = EvaluateHealth(overflowRatio, maxOverflowChain, distribution.SkewFactor, directoryEfficiency);

            return new HashIndexHealthReport(
                "Extendible",
                status,
                index.Count,
                index.BucketCount,
                loadFactor,
                overflowRatio,
                maxOverflowChain,
                directoryEfficiency,
                distribution,
                depthHistogram,
                recommendations);
        }

        public HashIndexHealthReport InspectLinear(LinearHashingDirectory index)
        {
            if (index is null)
            {
                throw new ArgumentNullException(nameof(index));
            }

            var snapshots = index.GetBucketSnapshots();
            var sizes = snapshots.Select(s => s.PrimaryCount + s.OverflowCount).ToList();
            var distribution = ComputeDistribution(sizes);

            int overflowBuckets = snapshots.Count(s => s.OverflowCount > 0);
            double overflowRatio = snapshots.Count == 0 ? 0.0 : (double)overflowBuckets / snapshots.Count;
            int maxOverflowChain = snapshots.Count == 0 ? 0 : snapshots.Max(s => s.OverflowChainLength);

            var depthHistogram = new SortedDictionary<int, int>
            {
                [index.Level] = snapshots.Count
            };

            var recommendations = BuildRecommendations(index.LoadFactor, overflowRatio, maxOverflowChain, distribution.SkewFactor, 1.0);
            var status = EvaluateHealth(overflowRatio, maxOverflowChain, distribution.SkewFactor, 1.0);

            return new HashIndexHealthReport(
                "Linear",
                status,
                index.Count,
                index.BucketCount,
                index.LoadFactor,
                overflowRatio,
                maxOverflowChain,
                1.0,
                distribution,
                depthHistogram,
                recommendations);
        }

        public PageUtilizationReport InspectBucketPage(BucketPageData page, int pageSizeBytes)
        {
            if (page is null)
            {
                throw new ArgumentNullException(nameof(page));
            }
            if (pageSizeBytes < HashBucketPageCodec.HeaderSize)
            {
                throw new ArgumentOutOfRangeException(nameof(pageSizeBytes), $"Page size must be at least {HashBucketPageCodec.HeaderSize} bytes.");
            }

            int encoded = HashBucketPageCodec.EstimateEncodedSize(page);
            int free = Math.Max(0, pageSizeBytes - encoded);
            double fillRatio = (double)encoded / pageSizeBytes;
            bool hasOverflow = page.OverflowPageId >= 0 || (page.Flags & HashBucketPageCodec.FlagOverflowPage) != 0;

            return new PageUtilizationReport(page.BucketId, pageSizeBytes, encoded, free, fillRatio, page.Entries.Count, hasOverflow);
        }

        public BucketDistributionStats ComputeDistribution(IReadOnlyList<int> bucketSizes)
        {
            if (bucketSizes is null)
            {
                throw new ArgumentNullException(nameof(bucketSizes));
            }
            if (bucketSizes.Count == 0)
            {
                return new BucketDistributionStats(0, 0, 0, 0, 0.0, 0.0, 0.0, 1.0);
            }

            var sorted = bucketSizes.OrderBy(x => x).ToList();
            int empty = sorted.Count(x => x == 0);
            int min = sorted[0];
            int max = sorted[sorted.Count - 1];
            double avg = sorted.Average();

            double variance = 0.0;
            for (int i = 0; i < sorted.Count; i++)
            {
                double diff = sorted[i] - avg;
                variance += diff * diff;
            }
            double stdDev = Math.Sqrt(variance / sorted.Count);
            double p95 = ComputePercentile(sorted, 0.95);
            double skew = ComputeSkewFactor(sorted);

            return new BucketDistributionStats(sorted.Count, empty, min, max, avg, stdDev, p95, skew);
        }

        public static double ComputeSkewFactor(IReadOnlyList<int> bucketSizes)
        {
            if (bucketSizes is null || bucketSizes.Count == 0)
            {
                return 1.0;
            }

            double sum = 0.0;
            int max = 0;
            for (int i = 0; i < bucketSizes.Count; i++)
            {
                int value = bucketSizes[i];
                sum += value;
                if (value > max)
                {
                    max = value;
                }
            }

            double average = sum / bucketSizes.Count;
            if (average <= 0.0)
            {
                return 1.0;
            }
            return max / average;
        }

        public static double ComputePercentile(IReadOnlyList<int> sortedValues, double percentile)
        {
            if (sortedValues is null || sortedValues.Count == 0)
            {
                return 0.0;
            }
            if (percentile < 0.0 || percentile > 1.0)
            {
                throw new ArgumentOutOfRangeException(nameof(percentile), "Percentile must be between 0.0 and 1.0.");
            }

            double rank = percentile * (sortedValues.Count - 1);
            int low = (int)Math.Floor(rank);
            int high = (int)Math.Ceiling(rank);
            if (low == high)
            {
                return sortedValues[low];
            }

            double fraction = rank - low;
            return sortedValues[low] + ((sortedValues[high] - sortedValues[low]) * fraction);
        }

        private static HealthStatus EvaluateHealth(double overflowRatio, int maxOverflowChain, double skewFactor, double directoryEfficiency)
        {
            if (maxOverflowChain >= 3 || overflowRatio >= 0.40 || skewFactor >= 4.0)
            {
                return HealthStatus.Critical;
            }
            if (overflowRatio >= 0.15 || maxOverflowChain >= 1 || skewFactor >= 2.2 || directoryEfficiency < 0.25)
            {
                return HealthStatus.Warning;
            }
            return HealthStatus.Healthy;
        }

        private static List<string> BuildRecommendations(double loadFactor, double overflowRatio, int maxOverflowChain, double skewFactor, double directoryEfficiency)
        {
            var recommendations = new List<string>();
            if (overflowRatio >= 0.15 || maxOverflowChain >= 1)
            {
                recommendations.Add("Overflow chains detected; consider increasing bucket capacity or lowering the split threshold.");
            }
            if (skewFactor >= 2.2)
            {
                recommendations.Add("High bucket skew detected; evaluate key distribution and hash function quality.");
            }
            if (directoryEfficiency < 0.25)
            {
                recommendations.Add("Low extendible directory efficiency; directory doubling is dominated by skewed buckets.");
            }
            if (loadFactor < 0.30 && overflowRatio == 0.0)
            {
                recommendations.Add("Low load factor; consider compacting or merging underutilized buckets.");
            }
            if (recommendations.Count == 0)
            {
                recommendations.Add("Index distribution and utilization are within healthy thresholds.");
            }
            return recommendations;
        }
    }
}
