using System;
using System.Collections.Generic;

namespace Strata.Core.Analytics.Windows
{
    public readonly record struct NtileAssignment<T>(
        T Item,
        int RowIndex,
        int Bucket,
        int PositionInBucket);

    public readonly record struct NtileBucketStats(
        int Bucket,
        int Count,
        double Min,
        double Max,
        double Sum,
        double Mean);

    public sealed class NtileBucketDistributor
    {
        public int[] ComputeBucketSizes(int rowCount, int bucketCount)
        {
            ValidateCounts(rowCount, bucketCount);
            int[] sizes = new int[bucketCount];
            if (rowCount == 0)
            {
                return sizes;
            }

            int baseSize = rowCount / bucketCount;
            int remainder = rowCount % bucketCount;
            for (int i = 0; i < bucketCount; i++)
            {
                sizes[i] = i < remainder ? baseSize + 1 : baseSize;
            }

            return sizes;
        }

        public (int StartIndex, int Count) GetBucketRange(int rowCount, int bucketCount, int bucketIndex)
        {
            ValidateCounts(rowCount, bucketCount);
            if (bucketIndex < 1 || bucketIndex > bucketCount)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(bucketIndex),
                    bucketIndex,
                    "Bucket index must be between 1 and bucketCount inclusive.");
            }

            int baseSize = rowCount / bucketCount;
            int remainder = rowCount % bucketCount;
            int zeroBased = bucketIndex - 1;
            int count = zeroBased < remainder ? baseSize + 1 : baseSize;
            int startIndex = zeroBased < remainder
                ? zeroBased * (baseSize + 1)
                : remainder * (baseSize + 1) + (zeroBased - remainder) * baseSize;
            return (startIndex, count);
        }

        public int ComputeBucketForRow(int zeroBasedRowIndex, int rowCount, int bucketCount)
        {
            ValidateCounts(rowCount, bucketCount);
            if (zeroBasedRowIndex < 0 || zeroBasedRowIndex >= rowCount)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(zeroBasedRowIndex),
                    zeroBasedRowIndex,
                    "Row index must be between 0 and rowCount - 1 inclusive.");
            }

            int baseSize = rowCount / bucketCount;
            int remainder = rowCount % bucketCount;
            int largeBucketThreshold = remainder * (baseSize + 1);
            if (zeroBasedRowIndex < largeBucketThreshold)
            {
                return (zeroBasedRowIndex / (baseSize + 1)) + 1;
            }

            int offset = zeroBasedRowIndex - largeBucketThreshold;
            return remainder + (offset / baseSize) + 1;
        }

        public int[] AssignBuckets(int rowCount, int bucketCount)
        {
            ValidateCounts(rowCount, bucketCount);
            int[] buckets = new int[rowCount];
            if (rowCount == 0)
            {
                return buckets;
            }

            int baseSize = rowCount / bucketCount;
            int remainder = rowCount % bucketCount;
            int cursor = 0;
            for (int bucket = 1; bucket <= bucketCount; bucket++)
            {
                int size = bucket <= remainder ? baseSize + 1 : baseSize;
                for (int offset = 0; offset < size; offset++)
                {
                    buckets[cursor++] = bucket;
                }
            }

            return buckets;
        }

        public IReadOnlyList<NtileAssignment<T>> AssignBuckets<T>(IReadOnlyList<T> items, int bucketCount)
        {
            ArgumentNullException.ThrowIfNull(items);
            ValidateBucketCount(bucketCount);
            int rowCount = items.Count;
            if (rowCount == 0)
            {
                return Array.Empty<NtileAssignment<T>>();
            }

            NtileAssignment<T>[] result = new NtileAssignment<T>[rowCount];
            int baseSize = rowCount / bucketCount;
            int remainder = rowCount % bucketCount;
            int cursor = 0;
            for (int bucket = 1; bucket <= bucketCount; bucket++)
            {
                int size = bucket <= remainder ? baseSize + 1 : baseSize;
                for (int position = 0; position < size; position++)
                {
                    result[cursor] = new NtileAssignment<T>(items[cursor], cursor, bucket, position + 1);
                    cursor++;
                }
            }

            return result;
        }

        public int[] AssignBucketsByPartition<T, TKey>(
            IReadOnlyList<T> items,
            Func<T, TKey> partitionKeySelector,
            IComparer<T>? orderComparer,
            int bucketCount,
            IEqualityComparer<TKey>? keyComparer = null)
            where TKey : notnull
        {
            ArgumentNullException.ThrowIfNull(items);
            ArgumentNullException.ThrowIfNull(partitionKeySelector);
            ValidateBucketCount(bucketCount);

            int[] result = new int[items.Count];
            if (items.Count == 0)
            {
                return result;
            }

            IComparer<T> comparer = orderComparer ?? Comparer<T>.Default;
            Dictionary<TKey, List<int>> partitions = new Dictionary<TKey, List<int>>(keyComparer);
            for (int i = 0; i < items.Count; i++)
            {
                TKey key = partitionKeySelector(items[i]);
                if (!partitions.TryGetValue(key, out List<int>? indices))
                {
                    indices = new List<int>();
                    partitions[key] = indices;
                }

                indices.Add(i);
            }

            foreach (List<int> indices in partitions.Values)
            {
                indices.Sort((left, right) =>
                {
                    int cmp = comparer.Compare(items[left], items[right]);
                    return cmp != 0 ? cmp : left.CompareTo(right);
                });

                int[] bucketIds = AssignBuckets(indices.Count, bucketCount);
                for (int i = 0; i < indices.Count; i++)
                {
                    result[indices[i]] = bucketIds[i];
                }
            }

            return result;
        }

        public IReadOnlyList<NtileBucketStats> ComputeBucketStatistics(
            IReadOnlyList<double> orderedValues,
            int bucketCount)
        {
            ArgumentNullException.ThrowIfNull(orderedValues);
            ValidateBucketCount(bucketCount);

            int rowCount = orderedValues.Count;
            if (rowCount == 0)
            {
                return Array.Empty<NtileBucketStats>();
            }

            List<NtileBucketStats> stats = new List<NtileBucketStats>(Math.Min(rowCount, bucketCount));
            int baseSize = rowCount / bucketCount;
            int remainder = rowCount % bucketCount;
            int cursor = 0;

            for (int bucket = 1; bucket <= bucketCount; bucket++)
            {
                int size = bucket <= remainder ? baseSize + 1 : baseSize;
                if (size == 0)
                {
                    continue;
                }

                double min = double.PositiveInfinity;
                double max = double.NegativeInfinity;
                double sum = 0.0;
                for (int i = 0; i < size; i++)
                {
                    double value = orderedValues[cursor++];
                    if (double.IsNaN(value))
                    {
                        throw new ArgumentException("Input values cannot contain NaN.", nameof(orderedValues));
                    }

                    if (value < min)
                    {
                        min = value;
                    }

                    if (value > max)
                    {
                        max = value;
                    }

                    sum += value;
                }

                stats.Add(new NtileBucketStats(bucket, size, min, max, sum, sum / size));
            }

            return stats;
        }

        private static void ValidateCounts(int rowCount, int bucketCount)
        {
            if (rowCount < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(rowCount), rowCount, "Row count cannot be negative.");
            }

            ValidateBucketCount(bucketCount);
        }

        private static void ValidateBucketCount(int bucketCount)
        {
            if (bucketCount <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(bucketCount), bucketCount, "Bucket count must be positive.");
            }
        }
    }
}
