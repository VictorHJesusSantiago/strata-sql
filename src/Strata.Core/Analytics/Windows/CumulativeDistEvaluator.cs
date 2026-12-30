using System;
using System.Collections.Generic;

namespace Strata.Core.Analytics.Windows
{
    public readonly record struct CumulativeDistEntry<T>(
        T Value,
        int RowIndex,
        int PeerGroupStart,
        int PeerGroupEnd,
        int CumulativeCount,
        int TotalRows,
        double CumeDist);

    public sealed class CumulativeDistEvaluator
    {
        public double[] Evaluate<T>(IReadOnlyList<T> orderedValues, IEqualityComparer<T>? peerComparer = null)
        {
            ArgumentNullException.ThrowIfNull(orderedValues);
            int count = orderedValues.Count;
            if (count == 0)
            {
                return Array.Empty<double>();
            }

            IEqualityComparer<T> equality = peerComparer ?? EqualityComparer<T>.Default;
            double[] results = new double[count];
            int groupStart = 0;

            while (groupStart < count)
            {
                int groupEnd = groupStart;
                while (groupEnd + 1 < count && equality.Equals(orderedValues[groupStart], orderedValues[groupEnd + 1]))
                {
                    groupEnd++;
                }

                double cumeDist = (double)(groupEnd + 1) / count;
                for (int i = groupStart; i <= groupEnd; i++)
                {
                    results[i] = cumeDist;
                }

                groupStart = groupEnd + 1;
            }

            return results;
        }

        public IReadOnlyList<CumulativeDistEntry<T>> EvaluateWithDetails<T>(
            IReadOnlyList<T> orderedValues,
            IEqualityComparer<T>? peerComparer = null)
        {
            ArgumentNullException.ThrowIfNull(orderedValues);
            int count = orderedValues.Count;
            if (count == 0)
            {
                return Array.Empty<CumulativeDistEntry<T>>();
            }

            IEqualityComparer<T> equality = peerComparer ?? EqualityComparer<T>.Default;
            CumulativeDistEntry<T>[] entries = new CumulativeDistEntry<T>[count];
            int groupStart = 0;

            while (groupStart < count)
            {
                int groupEnd = groupStart;
                while (groupEnd + 1 < count && equality.Equals(orderedValues[groupStart], orderedValues[groupEnd + 1]))
                {
                    groupEnd++;
                }

                int cumulativeCount = groupEnd + 1;
                double cumeDist = (double)cumulativeCount / count;
                for (int i = groupStart; i <= groupEnd; i++)
                {
                    entries[i] = new CumulativeDistEntry<T>(
                        orderedValues[i],
                        i,
                        groupStart,
                        groupEnd,
                        cumulativeCount,
                        count,
                        cumeDist);
                }

                groupStart = groupEnd + 1;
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
            int groupStart = 0;
            while (groupStart < count)
            {
                int groupEnd = groupStart;
                while (groupEnd + 1 < count && order.Compare(values[indices[groupStart]], values[indices[groupEnd + 1]]) == 0)
                {
                    groupEnd++;
                }

                double cumeDist = (double)(groupEnd + 1) / count;
                for (int i = groupStart; i <= groupEnd; i++)
                {
                    results[indices[i]] = cumeDist;
                }

                groupStart = groupEnd + 1;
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
                indices.Sort((left, right) =>
                {
                    int cmp = order.Compare(values[left], values[right]);
                    return cmp != 0 ? cmp : left.CompareTo(right);
                });

                int groupStart = 0;
                while (groupStart < partCount)
                {
                    int groupEnd = groupStart;
                    while (groupEnd + 1 < partCount && order.Compare(values[indices[groupStart]], values[indices[groupEnd + 1]]) == 0)
                    {
                        groupEnd++;
                    }

                    double cumeDist = (double)(groupEnd + 1) / partCount;
                    for (int i = groupStart; i <= groupEnd; i++)
                    {
                        results[indices[i]] = cumeDist;
                    }

                    groupStart = groupEnd + 1;
                }
            }

            return results;
        }

        public double EvaluateProbe(IReadOnlyList<double> sortedValues, double probeValue)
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

                if (sortedValues[mid] <= probeValue)
                {
                    low = mid + 1;
                }
                else
                {
                    high = mid;
                }
            }

            return (double)low / count;
        }

        public bool TryFindValueAtOrAboveThreshold<T>(
            IReadOnlyList<T> orderedValues,
            double threshold,
            out T value,
            IEqualityComparer<T>? peerComparer = null)
        {
            ArgumentNullException.ThrowIfNull(orderedValues);
            if (double.IsNaN(threshold) || threshold < 0.0 || threshold > 1.0)
            {
                throw new ArgumentOutOfRangeException(nameof(threshold), threshold, "Threshold must be between 0.0 and 1.0 inclusive.");
            }

            if (orderedValues.Count == 0)
            {
                value = default!;
                return false;
            }

            double[] cumeDists = Evaluate(orderedValues, peerComparer);
            for (int i = 0; i < cumeDists.Length; i++)
            {
                if (cumeDists[i] >= threshold)
                {
                    value = orderedValues[i];
                    return true;
                }
            }

            value = default!;
            return false;
        }

        public double EvaluateInverseDistribution(IReadOnlyList<double> sortedValues, double targetProbability)
        {
            ArgumentNullException.ThrowIfNull(sortedValues);
            if (sortedValues.Count == 0)
            {
                throw new ArgumentException("Sorted values cannot be empty.", nameof(sortedValues));
            }

            if (double.IsNaN(targetProbability) || targetProbability <= 0.0 || targetProbability > 1.0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(targetProbability),
                    targetProbability,
                    "Target probability must be in the range (0.0, 1.0].");
            }

            int requiredCount = (int)Math.Ceiling(targetProbability * sortedValues.Count);
            int index = Math.Clamp(requiredCount - 1, 0, sortedValues.Count - 1);
            return sortedValues[index];
        }
    }
}
