using System;
using System.Collections.Generic;

namespace Strata.Core.Execution.LoopAndSet
{
    public sealed class UnionDistinctSetOperator
    {
        public enum UnionMode
        {
            Distinct,
            All
        }

        public readonly record struct UnionMetrics(
            long BranchesProcessed,
            long RowsConsumed,
            long DuplicatesEliminated,
            long NullRowsSeen,
            long OutputRows);

        private readonly long _maxDistinctEntries;

        public UnionDistinctSetOperator(long maxDistinctEntries = long.MaxValue)
        {
            if (maxDistinctEntries < 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(maxDistinctEntries),
                    "Max distinct entries cannot be negative.");
            }

            _maxDistinctEntries = maxDistinctEntries;
        }

        public long MaxDistinctEntries => _maxDistinctEntries;

        public UnionMetrics LastMetrics { get; private set; }

        public List<T> Execute<T>(
            IEnumerable<T> left,
            IEnumerable<T> right,
            UnionMode mode = UnionMode.Distinct,
            IEqualityComparer<T>? comparer = null)
        {
            ArgumentNullException.ThrowIfNull(left);
            ArgumentNullException.ThrowIfNull(right);

            return ExecuteMany(new[] { left, right }, mode, comparer);
        }

        public List<T> ExecuteMany<T>(
            IEnumerable<IEnumerable<T>> branches,
            UnionMode mode = UnionMode.Distinct,
            IEqualityComparer<T>? comparer = null)
        {
            ArgumentNullException.ThrowIfNull(branches);

            var results = new List<T>();
            long branchesProcessed = 0;
            long rowsConsumed = 0;
            long duplicatesEliminated = 0;
            long nullRowsSeen = 0;

            if (mode == UnionMode.All)
            {
                foreach (var branch in branches)
                {
                    ArgumentNullException.ThrowIfNull(branch);
                    branchesProcessed++;
                    foreach (var item in branch)
                    {
                        rowsConsumed++;
                        if (item is null)
                        {
                            nullRowsSeen++;
                        }

                        results.Add(item);
                    }
                }

                LastMetrics = new UnionMetrics(branchesProcessed, rowsConsumed, 0, nullRowsSeen, results.Count);
                return results;
            }

            var seen = new HashSet<T>(comparer ?? EqualityComparer<T>.Default);
            bool nullEmitted = false;

            foreach (var branch in branches)
            {
                ArgumentNullException.ThrowIfNull(branch);
                branchesProcessed++;
                foreach (var item in branch)
                {
                    rowsConsumed++;
                    if (item is null)
                    {
                        nullRowsSeen++;
                        if (nullEmitted)
                        {
                            duplicatesEliminated++;
                            continue;
                        }

                        EnsureCapacity(seen.Count);
                        nullEmitted = true;
                        results.Add(item);
                        continue;
                    }

                    if (!seen.Add(item))
                    {
                        duplicatesEliminated++;
                        continue;
                    }

                    EnsureCapacity(seen.Count);
                    results.Add(item);
                }
            }

            LastMetrics = new UnionMetrics(
                branchesProcessed,
                rowsConsumed,
                duplicatesEliminated,
                nullRowsSeen,
                results.Count);

            return results;
        }

        public List<T> ExecuteWithKey<T, TKey>(
            IEnumerable<T> left,
            IEnumerable<T> right,
            Func<T, TKey> keySelector,
            IEqualityComparer<TKey>? keyComparer = null)
        {
            ArgumentNullException.ThrowIfNull(left);
            ArgumentNullException.ThrowIfNull(right);
            ArgumentNullException.ThrowIfNull(keySelector);

            var results = new List<T>();
            var seenKeys = new HashSet<TKey>(keyComparer ?? EqualityComparer<TKey>.Default);
            bool nullKeyEmitted = false;

            long branchesProcessed = 0;
            long rowsConsumed = 0;
            long duplicatesEliminated = 0;
            long nullRowsSeen = 0;

            var branches = new[] { left, right };
            for (int b = 0; b < branches.Length; b++)
            {
                branchesProcessed++;
                foreach (var item in branches[b])
                {
                    rowsConsumed++;
                    var key = keySelector(item);
                    if (key is null)
                    {
                        nullRowsSeen++;
                        if (nullKeyEmitted)
                        {
                            duplicatesEliminated++;
                            continue;
                        }

                        EnsureCapacity(seenKeys.Count);
                        nullKeyEmitted = true;
                        results.Add(item);
                        continue;
                    }

                    if (!seenKeys.Add(key))
                    {
                        duplicatesEliminated++;
                        continue;
                    }

                    EnsureCapacity(seenKeys.Count);
                    results.Add(item);
                }
            }

            LastMetrics = new UnionMetrics(
                branchesProcessed,
                rowsConsumed,
                duplicatesEliminated,
                nullRowsSeen,
                results.Count);

            return results;
        }

        public List<T> ExecuteOrdered<T>(
            IEnumerable<T> left,
            IEnumerable<T> right,
            UnionMode mode = UnionMode.Distinct,
            IEqualityComparer<T>? equalityComparer = null,
            IComparer<T>? sortComparer = null)
        {
            var combined = Execute(left, right, mode, equalityComparer);
            combined.Sort(sortComparer ?? Comparer<T>.Default);
            return combined;
        }

        private void EnsureCapacity(long currentCount)
        {
            if (currentCount > _maxDistinctEntries)
            {
                throw new InvalidOperationException(
                    $"UNION DISTINCT exceeded maximum distinct entry limit of {_maxDistinctEntries}.");
            }
        }
    }
}
