using System;
using System.Collections.Generic;

namespace Strata.Core.Execution.LoopAndSet
{
    public sealed class IntersectExceptOperator
    {
        public enum SetOperationKind
        {
            Intersect,
            IntersectAll,
            Except,
            ExceptAll
        }

        public readonly record struct SetOpMetrics(
            long LeftRowsRead,
            long RightRowsRead,
            long DistinctRightKeys,
            long MatchedRows,
            long SuppressedRows,
            long OutputRows);

        private readonly long _maxBuildRows;

        public IntersectExceptOperator(long maxBuildRows = long.MaxValue)
        {
            if (maxBuildRows < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxBuildRows), "Max build rows cannot be negative.");
            }

            _maxBuildRows = maxBuildRows;
        }

        public long MaxBuildRows => _maxBuildRows;

        public SetOpMetrics LastMetrics { get; private set; }

        public List<T> Execute<T>(
            IEnumerable<T> left,
            IEnumerable<T> right,
            SetOperationKind operation,
            IEqualityComparer<T>? comparer = null)
        {
            ArgumentNullException.ThrowIfNull(left);
            ArgumentNullException.ThrowIfNull(right);

            var eqComparer = comparer ?? EqualityComparer<T>.Default;
            var rightCounts = new Dictionary<object, long>(new BoxedEqualityComparer<T>(eqComparer));
            long rightNullCount = 0;
            long rightRead = 0;

            foreach (var item in right)
            {
                rightRead++;
                if (item is null)
                {
                    rightNullCount++;
                    continue;
                }

                object box = item;
                if (rightCounts.TryGetValue(box, out long existing))
                {
                    rightCounts[box] = existing + 1;
                }
                else
                {
                    if (rightCounts.Count >= _maxBuildRows)
                    {
                        throw new InvalidOperationException(
                            $"Right-side build table exceeded limit of {_maxBuildRows} distinct rows.");
                    }

                    rightCounts[box] = 1;
                }
            }

            var results = new List<T>();
            var emittedDistinct = operation == SetOperationKind.Intersect || operation == SetOperationKind.Except
                ? new HashSet<T>(eqComparer)
                : null;
            bool nullEmitted = false;

            long leftRead = 0;
            long matchedRows = 0;
            long suppressedRows = 0;

            foreach (var item in left)
            {
                leftRead++;
                bool isNull = item is null;
                long availableRight = isNull
                    ? rightNullCount
                    : (rightCounts.TryGetValue(item!, out long cnt) ? cnt : 0);

                bool emit = EvaluateRow(
                    operation,
                    item,
                    isNull,
                    availableRight,
                    rightCounts,
                    ref rightNullCount,
                    emittedDistinct,
                    ref nullEmitted,
                    ref matchedRows);

                if (emit)
                {
                    results.Add(item);
                }
                else
                {
                    suppressedRows++;
                }
            }

            long distinctRightKeys = rightCounts.Count + (rightNullCount > 0 ? 1 : 0);
            LastMetrics = new SetOpMetrics(
                leftRead,
                rightRead,
                distinctRightKeys,
                matchedRows,
                suppressedRows,
                results.Count);

            return results;
        }

        public List<T> ExecuteMulti<T>(
            IEnumerable<T> initial,
            IEnumerable<IEnumerable<T>> subsequentBranches,
            SetOperationKind operation,
            IEqualityComparer<T>? comparer = null)
        {
            ArgumentNullException.ThrowIfNull(initial);
            ArgumentNullException.ThrowIfNull(subsequentBranches);

            var current = new List<T>(initial);
            foreach (var branch in subsequentBranches)
            {
                ArgumentNullException.ThrowIfNull(branch);
                current = Execute(current, branch, operation, comparer);
            }

            return current;
        }

        public List<T> ExecuteSymmetricDifference<T>(
            IEnumerable<T> left,
            IEnumerable<T> right,
            bool distinct = true,
            IEqualityComparer<T>? comparer = null)
        {
            ArgumentNullException.ThrowIfNull(left);
            ArgumentNullException.ThrowIfNull(right);

            var leftList = new List<T>(left);
            var rightList = new List<T>(right);
            var mode = distinct ? SetOperationKind.Except : SetOperationKind.ExceptAll;

            var leftOnly = Execute(leftList, rightList, mode, comparer);
            var leftMetrics = LastMetrics;
            var rightOnly = Execute(rightList, leftList, mode, comparer);
            var rightMetrics = LastMetrics;

            leftOnly.AddRange(rightOnly);
            LastMetrics = new SetOpMetrics(
                leftMetrics.LeftRowsRead,
                rightMetrics.LeftRowsRead,
                leftMetrics.DistinctRightKeys,
                leftMetrics.MatchedRows + rightMetrics.MatchedRows,
                leftMetrics.SuppressedRows + rightMetrics.SuppressedRows,
                leftOnly.Count);

            return leftOnly;
        }

        private static bool EvaluateRow<T>(
            SetOperationKind operation,
            T item,
            bool isNull,
            long availableRight,
            Dictionary<object, long> rightCounts,
            ref long rightNullCount,
            HashSet<T>? emittedDistinct,
            ref bool nullEmitted,
            ref long matchedRows)
        {
            switch (operation)
            {
                case SetOperationKind.Intersect:
                    if (availableRight <= 0)
                    {
                        return false;
                    }

                    matchedRows++;
                    if (isNull)
                    {
                        if (nullEmitted)
                        {
                            return false;
                        }

                        nullEmitted = true;
                        return true;
                    }

                    return emittedDistinct!.Add(item);

                case SetOperationKind.IntersectAll:
                    if (availableRight <= 0)
                    {
                        return false;
                    }

                    matchedRows++;
                    DecrementCount(item, isNull, rightCounts, ref rightNullCount);
                    return true;

                case SetOperationKind.Except:
                    if (availableRight > 0)
                    {
                        matchedRows++;
                        return false;
                    }

                    if (isNull)
                    {
                        if (nullEmitted)
                        {
                            return false;
                        }

                        nullEmitted = true;
                        return true;
                    }

                    return emittedDistinct!.Add(item);

                case SetOperationKind.ExceptAll:
                    if (availableRight > 0)
                    {
                        matchedRows++;
                        DecrementCount(item, isNull, rightCounts, ref rightNullCount);
                        return false;
                    }

                    return true;

                default:
                    throw new ArgumentOutOfRangeException(nameof(operation), operation, "Unsupported set operation.");
            }
        }

        private static void DecrementCount<T>(
            T item,
            bool isNull,
            Dictionary<object, long> rightCounts,
            ref long rightNullCount)
        {
            if (isNull)
            {
                rightNullCount--;
                return;
            }

            object box = item!;
            long remaining = rightCounts[box] - 1;
            if (remaining <= 0)
            {
                rightCounts.Remove(box);
            }
            else
            {
                rightCounts[box] = remaining;
            }
        }

        private sealed class BoxedEqualityComparer<T> : IEqualityComparer<object>
        {
            private readonly IEqualityComparer<T> _inner;

            public BoxedEqualityComparer(IEqualityComparer<T> inner)
            {
                _inner = inner;
            }

            public new bool Equals(object? x, object? y)
            {
                if (ReferenceEquals(x, y))
                {
                    return true;
                }

                if (x is not T left || y is not T right)
                {
                    return false;
                }

                return _inner.Equals(left, right);
            }

            public int GetHashCode(object obj)
            {
                return obj is T value ? _inner.GetHashCode(value) : obj.GetHashCode();
            }
        }
    }
}
