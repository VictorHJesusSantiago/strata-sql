using System;
using System.Collections.Generic;

namespace Strata.Core.Analytics.Windows
{
    public enum WindowFrameBoundKind
    {
        UnboundedPreceding,
        Preceding,
        CurrentRow,
        Following,
        UnboundedFollowing
    }

    public readonly record struct WindowFrameBound(WindowFrameBoundKind Kind, int Offset)
    {
        public static WindowFrameBound UnboundedPreceding => new WindowFrameBound(WindowFrameBoundKind.UnboundedPreceding, 0);

        public static WindowFrameBound CurrentRow => new WindowFrameBound(WindowFrameBoundKind.CurrentRow, 0);

        public static WindowFrameBound UnboundedFollowing => new WindowFrameBound(WindowFrameBoundKind.UnboundedFollowing, 0);

        public static WindowFrameBound Preceding(int offset)
        {
            if (offset < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(offset), offset, "Frame preceding offset cannot be negative.");
            }

            return new WindowFrameBound(WindowFrameBoundKind.Preceding, offset);
        }

        public static WindowFrameBound Following(int offset)
        {
            if (offset < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(offset), offset, "Frame following offset cannot be negative.");
            }

            return new WindowFrameBound(WindowFrameBoundKind.Following, offset);
        }
    }

    public readonly record struct WindowFrameSpec(WindowFrameBound Start, WindowFrameBound End)
    {
        public static WindowFrameSpec DefaultRows =>
            new WindowFrameSpec(WindowFrameBound.UnboundedPreceding, WindowFrameBound.CurrentRow);

        public static WindowFrameSpec EntirePartition =>
            new WindowFrameSpec(WindowFrameBound.UnboundedPreceding, WindowFrameBound.UnboundedFollowing);

        public static WindowFrameSpec RollingRows(int preceding, int following) =>
            new WindowFrameSpec(WindowFrameBound.Preceding(preceding), WindowFrameBound.Following(following));
    }

    public sealed class FirstLastValueFrame
    {
        public (int Start, int End, bool IsEmpty) ResolveBounds(int currentIndex, int rowCount, WindowFrameSpec frame)
        {
            ValidateFrame(frame);
            if (rowCount < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(rowCount), rowCount, "Row count cannot be negative.");
            }

            if (currentIndex < 0 || currentIndex >= rowCount)
            {
                throw new ArgumentOutOfRangeException(nameof(currentIndex), currentIndex, "Current index is out of range.");
            }

            long rawStart = frame.Start.Kind switch
            {
                WindowFrameBoundKind.UnboundedPreceding => 0L,
                WindowFrameBoundKind.Preceding => currentIndex - (long)frame.Start.Offset,
                WindowFrameBoundKind.CurrentRow => currentIndex,
                WindowFrameBoundKind.Following => currentIndex + (long)frame.Start.Offset,
                WindowFrameBoundKind.UnboundedFollowing => rowCount - 1L,
                _ => throw new ArgumentOutOfRangeException(nameof(frame), "Unsupported frame start kind.")
            };

            long rawEnd = frame.End.Kind switch
            {
                WindowFrameBoundKind.UnboundedPreceding => 0L,
                WindowFrameBoundKind.Preceding => currentIndex - (long)frame.End.Offset,
                WindowFrameBoundKind.CurrentRow => currentIndex,
                WindowFrameBoundKind.Following => currentIndex + (long)frame.End.Offset,
                WindowFrameBoundKind.UnboundedFollowing => rowCount - 1L,
                _ => throw new ArgumentOutOfRangeException(nameof(frame), "Unsupported frame end kind.")
            };

            if (rawStart > rawEnd || rawEnd < 0L || rawStart >= rowCount)
            {
                return (0, -1, true);
            }

            int clampedStart = (int)Math.Max(0L, rawStart);
            int clampedEnd = (int)Math.Min(rowCount - 1L, rawEnd);
            return clampedStart <= clampedEnd ? (clampedStart, clampedEnd, false) : (0, -1, true);
        }

        public T?[] EvaluateFirstValue<T>(IReadOnlyList<T?> values, WindowFrameSpec frame, bool ignoreNulls = false)
        {
            ArgumentNullException.ThrowIfNull(values);
            ValidateFrame(frame);

            int count = values.Count;
            T?[] results = new T?[count];
            for (int i = 0; i < count; i++)
            {
                (int start, int end, bool isEmpty) = ResolveBounds(i, count, frame);
                if (isEmpty)
                {
                    results[i] = default;
                    continue;
                }

                if (!ignoreNulls)
                {
                    results[i] = values[start];
                    continue;
                }

                T? found = default;
                for (int j = start; j <= end; j++)
                {
                    if (values[j] is not null)
                    {
                        found = values[j];
                        break;
                    }
                }

                results[i] = found;
            }

            return results;
        }

        public T?[] EvaluateLastValue<T>(IReadOnlyList<T?> values, WindowFrameSpec frame, bool ignoreNulls = false)
        {
            ArgumentNullException.ThrowIfNull(values);
            ValidateFrame(frame);

            int count = values.Count;
            T?[] results = new T?[count];
            for (int i = 0; i < count; i++)
            {
                (int start, int end, bool isEmpty) = ResolveBounds(i, count, frame);
                if (isEmpty)
                {
                    results[i] = default;
                    continue;
                }

                if (!ignoreNulls)
                {
                    results[i] = values[end];
                    continue;
                }

                T? found = default;
                for (int j = end; j >= start; j--)
                {
                    if (values[j] is not null)
                    {
                        found = values[j];
                        break;
                    }
                }

                results[i] = found;
            }

            return results;
        }

        public T?[] EvaluateNthValue<T>(IReadOnlyList<T?> values, int nth, WindowFrameSpec frame, bool ignoreNulls = false)
        {
            ArgumentNullException.ThrowIfNull(values);
            ValidateFrame(frame);
            if (nth < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(nth), nth, "Nth position must be at least 1.");
            }

            int count = values.Count;
            T?[] results = new T?[count];
            for (int i = 0; i < count; i++)
            {
                (int start, int end, bool isEmpty) = ResolveBounds(i, count, frame);
                if (isEmpty)
                {
                    results[i] = default;
                    continue;
                }

                if (!ignoreNulls)
                {
                    int targetIndex = start + (nth - 1);
                    results[i] = targetIndex <= end ? values[targetIndex] : default;
                    continue;
                }

                int seen = 0;
                T? found = default;
                for (int j = start; j <= end; j++)
                {
                    if (values[j] is null)
                    {
                        continue;
                    }

                    seen++;
                    if (seen == nth)
                    {
                        found = values[j];
                        break;
                    }
                }

                results[i] = found;
            }

            return results;
        }

        public T?[] EvaluateFirstValueByPartition<T, TKey>(
            IReadOnlyList<T?> values,
            Func<T?, TKey> partitionKeySelector,
            WindowFrameSpec frame,
            bool ignoreNulls = false,
            IEqualityComparer<TKey>? keyComparer = null)
            where TKey : notnull
        {
            return EvaluateByPartitionCore(values, partitionKeySelector, frame, ignoreNulls, isFirst: true, keyComparer);
        }

        public T?[] EvaluateLastValueByPartition<T, TKey>(
            IReadOnlyList<T?> values,
            Func<T?, TKey> partitionKeySelector,
            WindowFrameSpec frame,
            bool ignoreNulls = false,
            IEqualityComparer<TKey>? keyComparer = null)
            where TKey : notnull
        {
            return EvaluateByPartitionCore(values, partitionKeySelector, frame, ignoreNulls, isFirst: false, keyComparer);
        }

        private T?[] EvaluateByPartitionCore<T, TKey>(
            IReadOnlyList<T?> values,
            Func<T?, TKey> partitionKeySelector,
            WindowFrameSpec frame,
            bool ignoreNulls,
            bool isFirst,
            IEqualityComparer<TKey>? keyComparer)
            where TKey : notnull
        {
            ArgumentNullException.ThrowIfNull(values);
            ArgumentNullException.ThrowIfNull(partitionKeySelector);
            ValidateFrame(frame);

            int count = values.Count;
            T?[] results = new T?[count];
            if (count == 0)
            {
                return results;
            }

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

            foreach (List<int> indices in partitions.Values)
            {
                T?[] partitionValues = new T?[indices.Count];
                for (int i = 0; i < indices.Count; i++)
                {
                    partitionValues[i] = values[indices[i]];
                }

                T?[] evaluated = isFirst
                    ? EvaluateFirstValue(partitionValues, frame, ignoreNulls)
                    : EvaluateLastValue(partitionValues, frame, ignoreNulls);

                for (int i = 0; i < indices.Count; i++)
                {
                    results[indices[i]] = evaluated[i];
                }
            }

            return results;
        }

        private static void ValidateFrame(WindowFrameSpec frame)
        {
            if (frame.Start.Kind == WindowFrameBoundKind.UnboundedFollowing)
            {
                throw new ArgumentException("Frame start cannot be UNBOUNDED FOLLOWING.", nameof(frame));
            }

            if (frame.End.Kind == WindowFrameBoundKind.UnboundedPreceding)
            {
                throw new ArgumentException("Frame end cannot be UNBOUNDED PRECEDING.", nameof(frame));
            }

            if (frame.Start.Kind == WindowFrameBoundKind.Preceding && frame.Start.Offset < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(frame), "Start preceding offset cannot be negative.");
            }

            if (frame.Start.Kind == WindowFrameBoundKind.Following && frame.Start.Offset < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(frame), "Start following offset cannot be negative.");
            }

            if (frame.End.Kind == WindowFrameBoundKind.Preceding && frame.End.Offset < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(frame), "End preceding offset cannot be negative.");
            }

            if (frame.End.Kind == WindowFrameBoundKind.Following && frame.End.Offset < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(frame), "End following offset cannot be negative.");
            }

            if (frame.Start.Kind == WindowFrameBoundKind.Following && frame.End.Kind == WindowFrameBoundKind.Preceding)
            {
                throw new ArgumentException("Frame start FOLLOWING cannot precede frame end PRECEDING.", nameof(frame));
            }

            if (frame.Start.Kind == WindowFrameBoundKind.Following && frame.End.Kind == WindowFrameBoundKind.CurrentRow && frame.Start.Offset > 0)
            {
                throw new ArgumentException("Frame start FOLLOWING cannot be after CURRENT ROW end.", nameof(frame));
            }

            if (frame.Start.Kind == WindowFrameBoundKind.CurrentRow && frame.End.Kind == WindowFrameBoundKind.Preceding && frame.End.Offset > 0)
            {
                throw new ArgumentException("Frame start CURRENT ROW cannot be after PRECEDING end.", nameof(frame));
            }
        }
    }
}
