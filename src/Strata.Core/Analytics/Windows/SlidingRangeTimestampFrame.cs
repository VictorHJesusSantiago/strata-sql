using System;
using System.Collections.Generic;

namespace Strata.Core.Analytics.Windows
{
    public readonly record struct TimestampedValue<T>(DateTimeOffset Timestamp, T Value);

    public readonly record struct TimestampFrameWindow(
        int StartIndex,
        int EndIndex,
        int Count,
        DateTimeOffset WindowStart,
        DateTimeOffset WindowEnd);

    public readonly record struct TimestampAggregateResult(
        DateTimeOffset Timestamp,
        int Count,
        double Sum,
        double Average,
        double Min,
        double Max);

    public sealed class SlidingRangeTimestampFrame
    {
        public TimestampFrameWindow[] ComputeWindows<T>(
            IReadOnlyList<TimestampedValue<T>> orderedRows,
            TimeSpan preceding,
            TimeSpan following)
        {
            ArgumentNullException.ThrowIfNull(orderedRows);
            ValidateDurations(preceding, following);
            ValidateMonotonicTimestamps(orderedRows);

            int count = orderedRows.Count;
            if (count == 0)
            {
                return Array.Empty<TimestampFrameWindow>();
            }

            TimestampFrameWindow[] windows = new TimestampFrameWindow[count];
            int left = 0;
            int right = 0;

            for (int i = 0; i < count; i++)
            {
                DateTimeOffset current = orderedRows[i].Timestamp;
                DateTimeOffset windowStart = SafeSubtract(current, preceding);
                DateTimeOffset windowEnd = SafeAdd(current, following);

                while (left < count && orderedRows[left].Timestamp < windowStart)
                {
                    left++;
                }

                if (right < left)
                {
                    right = left;
                }

                while (right < count && orderedRows[right].Timestamp <= windowEnd)
                {
                    right++;
                }

                int endIndex = right - 1;
                int windowCount = endIndex >= left ? (endIndex - left + 1) : 0;
                windows[i] = new TimestampFrameWindow(left, endIndex, windowCount, windowStart, windowEnd);
            }

            return windows;
        }

        public int[] ComputeRollingCount<T>(
            IReadOnlyList<TimestampedValue<T>> orderedRows,
            TimeSpan preceding,
            TimeSpan following)
        {
            TimestampFrameWindow[] windows = ComputeWindows(orderedRows, preceding, following);
            int[] counts = new int[windows.Length];
            for (int i = 0; i < windows.Length; i++)
            {
                counts[i] = windows[i].Count;
            }

            return counts;
        }

        public double[] ComputeRollingSum(
            IReadOnlyList<TimestampedValue<double>> orderedRows,
            TimeSpan preceding,
            TimeSpan following)
        {
            TimestampAggregateResult[] aggregates = ComputeRollingAggregates(orderedRows, preceding, following);
            double[] sums = new double[aggregates.Length];
            for (int i = 0; i < aggregates.Length; i++)
            {
                sums[i] = aggregates[i].Sum;
            }

            return sums;
        }

        public double[] ComputeRollingAverage(
            IReadOnlyList<TimestampedValue<double>> orderedRows,
            TimeSpan preceding,
            TimeSpan following)
        {
            TimestampAggregateResult[] aggregates = ComputeRollingAggregates(orderedRows, preceding, following);
            double[] averages = new double[aggregates.Length];
            for (int i = 0; i < aggregates.Length; i++)
            {
                averages[i] = aggregates[i].Average;
            }

            return averages;
        }

        public TimestampAggregateResult[] ComputeRollingAggregates(
            IReadOnlyList<TimestampedValue<double>> orderedRows,
            TimeSpan preceding,
            TimeSpan following)
        {
            ArgumentNullException.ThrowIfNull(orderedRows);
            ValidateDurations(preceding, following);
            ValidateMonotonicTimestamps(orderedRows);

            int count = orderedRows.Count;
            if (count == 0)
            {
                return Array.Empty<TimestampAggregateResult>();
            }

            for (int i = 0; i < count; i++)
            {
                if (double.IsNaN(orderedRows[i].Value))
                {
                    throw new ArgumentException("Row values cannot contain NaN.", nameof(orderedRows));
                }
            }

            TimestampAggregateResult[] results = new TimestampAggregateResult[count];
            LinkedList<int> minDeque = new LinkedList<int>();
            LinkedList<int> maxDeque = new LinkedList<int>();
            double runningSum = 0.0;
            int left = 0;
            int right = 0;

            for (int i = 0; i < count; i++)
            {
                DateTimeOffset current = orderedRows[i].Timestamp;
                DateTimeOffset windowStart = SafeSubtract(current, preceding);
                DateTimeOffset windowEnd = SafeAdd(current, following);

                while (right < count && orderedRows[right].Timestamp <= windowEnd)
                {
                    double value = orderedRows[right].Value;
                    runningSum += value;

                    while (minDeque.Last is not null && orderedRows[minDeque.Last.Value].Value >= value)
                    {
                        minDeque.RemoveLast();
                    }

                    minDeque.AddLast(right);

                    while (maxDeque.Last is not null && orderedRows[maxDeque.Last.Value].Value <= value)
                    {
                        maxDeque.RemoveLast();
                    }

                    maxDeque.AddLast(right);
                    right++;
                }

                while (left < right && orderedRows[left].Timestamp < windowStart)
                {
                    runningSum -= orderedRows[left].Value;
                    if (minDeque.First is not null && minDeque.First.Value == left)
                    {
                        minDeque.RemoveFirst();
                    }

                    if (maxDeque.First is not null && maxDeque.First.Value == left)
                    {
                        maxDeque.RemoveFirst();
                    }

                    left++;
                }

                int windowCount = right - left;
                double avg = windowCount > 0 ? runningSum / windowCount : 0.0;
                double min = minDeque.First is not null ? orderedRows[minDeque.First.Value].Value : 0.0;
                double max = maxDeque.First is not null ? orderedRows[maxDeque.First.Value].Value : 0.0;
                results[i] = new TimestampAggregateResult(current, windowCount, runningSum, avg, min, max);
            }

            return results;
        }

        public (T? First, T? Last)[] ComputeRollingFirstLast<T>(
            IReadOnlyList<TimestampedValue<T?>> orderedRows,
            TimeSpan preceding,
            TimeSpan following,
            bool ignoreNulls = false)
        {
            TimestampFrameWindow[] windows = ComputeWindows(orderedRows, preceding, following);
            (T? First, T? Last)[] results = new (T? First, T? Last)[windows.Length];

            for (int i = 0; i < windows.Length; i++)
            {
                TimestampFrameWindow window = windows[i];
                if (window.Count == 0)
                {
                    results[i] = (default, default);
                    continue;
                }

                if (!ignoreNulls)
                {
                    results[i] = (orderedRows[window.StartIndex].Value, orderedRows[window.EndIndex].Value);
                    continue;
                }

                T? first = default;
                for (int j = window.StartIndex; j <= window.EndIndex; j++)
                {
                    if (orderedRows[j].Value is not null)
                    {
                        first = orderedRows[j].Value;
                        break;
                    }
                }

                T? last = default;
                for (int j = window.EndIndex; j >= window.StartIndex; j--)
                {
                    if (orderedRows[j].Value is not null)
                    {
                        last = orderedRows[j].Value;
                        break;
                    }
                }

                results[i] = (first, last);
            }

            return results;
        }

        private static void ValidateDurations(TimeSpan preceding, TimeSpan following)
        {
            if (preceding < TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(preceding), preceding, "Preceding range cannot be negative.");
            }

            if (following < TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(following), following, "Following range cannot be negative.");
            }
        }

        private static void ValidateMonotonicTimestamps<T>(IReadOnlyList<TimestampedValue<T>> orderedRows)
        {
            for (int i = 1; i < orderedRows.Count; i++)
            {
                if (orderedRows[i].Timestamp < orderedRows[i - 1].Timestamp)
                {
                    throw new ArgumentException(
                        $"Rows must be ordered by non-decreasing timestamp. Violation at index {i}.",
                        nameof(orderedRows));
                }
            }
        }

        private static DateTimeOffset SafeSubtract(DateTimeOffset timestamp, TimeSpan delta)
        {
            long minTicks = DateTimeOffset.MinValue.UtcTicks;
            long currentTicks = timestamp.UtcTicks;
            if (currentTicks - minTicks <= delta.Ticks)
            {
                return DateTimeOffset.MinValue;
            }

            return timestamp.Subtract(delta);
        }

        private static DateTimeOffset SafeAdd(DateTimeOffset timestamp, TimeSpan delta)
        {
            long maxTicks = DateTimeOffset.MaxValue.UtcTicks;
            long currentTicks = timestamp.UtcTicks;
            if (maxTicks - currentTicks <= delta.Ticks)
            {
                return DateTimeOffset.MaxValue;
            }

            return timestamp.Add(delta);
        }
    }
}
