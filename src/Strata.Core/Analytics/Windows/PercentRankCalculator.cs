using System;
using System.Collections.Generic;

namespace Strata.Core.Analytics.Windows
{
    public readonly record struct PercentRankEntry<T>(
        T Value,
        int RowIndex,
        int Rank,
        int TotalRows,
        double PercentRank);

    public sealed class PercentRankCalculator
    {
        public double ComputeFromRank(int rank, int totalRows)
        {
            if (totalRows < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(totalRows), totalRows, "Total rows must be at least 1.");
            }

            if (rank < 1 || rank > totalRows)
            {
                throw new ArgumentOutOfRangeException(nameof(rank), rank, "Rank must be between 1 and totalRows inclusive.");
            }

            if (totalRows == 1)
            {
                return 0.0;
            }

            return (double)(rank - 1) / (totalRows - 1);
        }

        public int[] ComputeRanks<T>(IReadOnlyList<T> orderedValues, IEqualityComparer<T>? peerComparer = null)
        {
            ArgumentNullException.ThrowIfNull(orderedValues);
            int count = orderedValues.Count;
            if (count == 0)
            {
                return Array.Empty<int>();
            }

            IEqualityComparer<T> equality = peerComparer ?? EqualityComparer<T>.Default;
            int[] ranks = new int[count];
            int currentRank = 1;
            ranks[0] = 1;

            for (int i = 1; i < count; i++)
            {
                if (!equality.Equals(orderedValues[i - 1], orderedValues[i]))
                {
                    currentRank = i + 1;
                }

                ranks[i] = currentRank;
            }

            return ranks;
        }

        public double[] Evaluate<T>(IReadOnlyList<T> orderedValues, IEqualityComparer<T>? peerComparer = null)
        {
            ArgumentNullException.ThrowIfNull(orderedValues);
            int count = orderedValues.Count;
            if (count == 0)
            {
                return Array.Empty<double>();
            }

            if (count == 1)
            {
                return new[] { 0.0 };
            }

            int[] ranks = ComputeRanks(orderedValues, peerComparer);
            double denominator = count - 1;
            double[] results = new double[count];
            for (int i = 0; i < count; i++)
            {
                results[i] = (ranks[i] - 1) / denominator;
            }

            return results;
        }

        public IReadOnlyList<PercentRankEntry<T>> EvaluateWithDetails<T>(
            IReadOnlyList<T> orderedValues,
            IEqualityComparer<T>? peerComparer = null)
        {
            ArgumentNullException.ThrowIfNull(orderedValues);
            int count = orderedValues.Count;
            if (count == 0)
            {
                return Array.Empty<PercentRankEntry<T>>();
            }

            int[] ranks = ComputeRanks(orderedValues, peerComparer);
            PercentRankEntry<T>[] entries = new PercentRankEntry<T>[count];
            double denominator = count == 1 ? 1.0 : count - 1;

            for (int i = 0; i < count; i++)
            {
                double pct = count == 1 ? 0.0 : (ranks[i] - 1) / denominator;
                entries[i] = new PercentRankEntry<T>(orderedValues[i], i, ranks[i], count, pct);
            }

            return entries;
        }

        public double[] EvaluateUnsorted<T>(IReadOnlyList<T> values, IComparer<T>? comparer = null)
        {
            ArgumentNullException.ThrowIfNull(values);
            int count = values.Count;
            if (count == 0)
            {
                return Array.Empty<double>();
            }

            if (count == 1)
            {
                return new[] { 0.0 };
            }

            IComparer<T> order = comparer ?? Comparer<T>.Default;
            int[] indices = new int[count];
            for (int i = 0; i < count; i++)
            {
                indices[i] = i;
            }

            Array.Sort(indices, (left, right) =>
            {
                int cmp = order.Compare(values[left], values[right]);
                return cmp != 0 ? cmp : left.CompareTo(right);
            });

            double[] results = new double[count];
            double denominator = count - 1;
            int currentRank = 1;
            results[indices[0]] = 0.0;

            for (int i = 1; i < count; i++)
            {
                if (order.Compare(values[indices[i - 1]], values[indices[i]]) != 0)
                {
                    currentRank = i + 1;
                }

                results[indices[i]] = (currentRank - 1) / denominator;
            }

            return results;
        }

        public double[] EvaluateByPartition<T, TKey>(
            IReadOnlyList<T> values,
            Func<T, TKey> partitionKeySelector,
            IComparer<T>? orderComparer = null,
            IEqualityComparer<TKey>? keyComparer = null)
            where TKey : notnull
        {
            ArgumentNullException.ThrowIfNull(values);
            ArgumentNullException.ThrowIfNull(partitionKeySelector);

            int count = values.Count;
            if (count == 0)
            {
                return Array.Empty<double>();
            }

            IComparer<T> order = orderComparer ?? Comparer<T>.Default;
            Dictionary<TKey, List<int>> partitions = new Dictionary<TKey, List<int>>(keyComparer);
            for (int i = 0; i < count; i++)
            {
                TKey key = partitionKeySelector(values[i]);
                if (!partitions.TryGetValue(key, out List<int>? indices))
                {
                    indices = new List<int>();
                    partitions[key] = indices;
                }

                indices.Add(i);
            }

            double[] results = new double[count];
            foreach (List<int> indices in partitions.Values)
            {
                int partCount = indices.Count;
                if (partCount == 1)
                {
                    results[indices[0]] = 0.0;
                    continue;
                }

                indices.Sort((left, right) =>
                {
                    int cmp = order.Compare(values[left], values[right]);
                    return cmp != 0 ? cmp : left.CompareTo(right);
                });

                double denominator = partCount - 1;
                int currentRank = 1;
                results[indices[0]] = 0.0;

                for (int i = 1; i < partCount; i++)
                {
                    if (order.Compare(values[indices[i - 1]], values[indices[i]]) != 0)
                    {
                        currentRank = i + 1;
                    }

                    results[indices[i]] = (currentRank - 1) / denominator;
                }
            }

            return results;
        }

        public double EvaluateHypotheticalProbe(IReadOnlyList<double> sortedValues, double probeValue)
        {
            ArgumentNullException.ThrowIfNull(sortedValues);
            if (double.IsNaN(probeValue))
            {
                throw new ArgumentException("Probe value cannot be NaN.", nameof(probeValue));
            }

            int count = sortedValues.Count;
            if (count == 0)
            {
                return 0.0;
            }

            int low = 0;
            int high = count;
            while (low < high)
            {
                int mid = low + ((high - low) / 2);
                if (double.IsNaN(sortedValues[mid]))
                {
                    throw new ArgumentException("Sorted values cannot contain NaN.", nameof(sortedValues));
                }

                if (sortedValues[mid] < probeValue)
                {
                    low = mid + 1;
                }
                else
                {
                    high = mid;
                }
            }

            int totalRowsWithProbe = count + 1;
            int rank = low + 1;
            return ComputeFromRank(rank, totalRowsWithProbe);
        }
    }
}
