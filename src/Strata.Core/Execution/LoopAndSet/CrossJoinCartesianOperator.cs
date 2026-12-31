using System;
using System.Collections.Generic;

namespace Strata.Core.Execution.LoopAndSet
{
    public sealed class CrossJoinCartesianOperator
    {
        public readonly record struct CartesianMetrics(
            long LeftRowsRead,
            long RightRowsRead,
            long PairsGenerated,
            long PairsFiltered,
            long OutputRows,
            bool LimitTriggered);

        private readonly long _maxOutputRows;
        private readonly bool _throwOnLimitExceeded;

        public CrossJoinCartesianOperator(long maxOutputRows = 1_000_000, bool throwOnLimitExceeded = true)
        {
            if (maxOutputRows < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxOutputRows), "Max output rows cannot be negative.");
            }

            _maxOutputRows = maxOutputRows;
            _throwOnLimitExceeded = throwOnLimitExceeded;
        }

        public long MaxOutputRows => _maxOutputRows;

        public bool ThrowOnLimitExceeded => _throwOnLimitExceeded;

        public CartesianMetrics LastMetrics { get; private set; }

        public List<TResult> Execute<TLeft, TRight, TResult>(
            IEnumerable<TLeft> leftRows,
            IReadOnlyCollection<TRight> rightRows,
            Func<TLeft, TRight, TResult> resultSelector,
            Func<TLeft, TRight, bool>? predicate = null)
        {
            ArgumentNullException.ThrowIfNull(leftRows);
            ArgumentNullException.ThrowIfNull(rightRows);
            ArgumentNullException.ThrowIfNull(resultSelector);

            var results = new List<TResult>();
            long leftRead = 0;
            long rightRead = 0;
            long pairsGenerated = 0;
            long pairsFiltered = 0;
            bool limitTriggered = false;

            if (rightRows.Count == 0)
            {
                LastMetrics = new CartesianMetrics(0, 0, 0, 0, 0, false);
                return results;
            }

            foreach (var left in leftRows)
            {
                leftRead++;
                foreach (var right in rightRows)
                {
                    rightRead++;
                    pairsGenerated++;

                    if (predicate is not null && !predicate(left, right))
                    {
                        pairsFiltered++;
                        continue;
                    }

                    if (results.Count >= _maxOutputRows)
                    {
                        limitTriggered = true;
                        if (_throwOnLimitExceeded)
                        {
                            throw new InvalidOperationException(
                                $"Cross join exceeded maximum output row limit of {_maxOutputRows}.");
                        }

                        LastMetrics = new CartesianMetrics(
                            leftRead,
                            rightRead,
                            pairsGenerated,
                            pairsFiltered,
                            results.Count,
                            true);
                        return results;
                    }

                    results.Add(resultSelector(left, right));
                }
            }

            LastMetrics = new CartesianMetrics(
                leftRead,
                rightRead,
                pairsGenerated,
                pairsFiltered,
                results.Count,
                limitTriggered);

            return results;
        }

        public List<TResult> ExecutePaged<TLeft, TRight, TResult>(
            IReadOnlyList<TLeft> leftRows,
            IReadOnlyList<TRight> rightRows,
            long offset,
            int count,
            Func<TLeft, TRight, TResult> resultSelector)
        {
            ArgumentNullException.ThrowIfNull(leftRows);
            ArgumentNullException.ThrowIfNull(rightRows);
            ArgumentNullException.ThrowIfNull(resultSelector);

            if (offset < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(offset), "Offset cannot be negative.");
            }

            if (count < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(count), "Count cannot be negative.");
            }

            var results = new List<TResult>();
            if (leftRows.Count == 0 || rightRows.Count == 0 || count == 0)
            {
                LastMetrics = new CartesianMetrics(0, 0, 0, 0, 0, false);
                return results;
            }

            if (TryEstimateCardinality(leftRows.Count, rightRows.Count, out long total) && offset >= total)
            {
                LastMetrics = new CartesianMetrics(0, 0, 0, 0, 0, false);
                return results;
            }

            long startLeft = offset / rightRows.Count;
            long startRight = offset % rightRows.Count;
            long leftVisited = 0;
            long rightVisited = 0;
            bool limitTriggered = false;

            for (long i = startLeft; i < leftRows.Count && results.Count < count; i++)
            {
                leftVisited++;
                long jStart = i == startLeft ? startRight : 0;
                for (long j = jStart; j < rightRows.Count && results.Count < count; j++)
                {
                    if (results.Count >= _maxOutputRows)
                    {
                        limitTriggered = true;
                        if (_throwOnLimitExceeded)
                        {
                            throw new InvalidOperationException(
                                $"Paged cross join exceeded maximum output row limit of {_maxOutputRows}.");
                        }

                        LastMetrics = new CartesianMetrics(leftVisited, rightVisited, rightVisited, 0, results.Count, true);
                        return results;
                    }

                    rightVisited++;
                    results.Add(resultSelector(leftRows[(int)i], rightRows[(int)j]));
                }
            }

            LastMetrics = new CartesianMetrics(leftVisited, rightVisited, rightVisited, 0, results.Count, limitTriggered);
            return results;
        }

        public List<IReadOnlyList<TResult>> ExecuteChunked<TLeft, TRight, TResult>(
            IEnumerable<TLeft> leftRows,
            IReadOnlyCollection<TRight> rightRows,
            int chunkSize,
            Func<TLeft, TRight, TResult> resultSelector,
            Func<TLeft, TRight, bool>? predicate = null)
        {
            if (chunkSize < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(chunkSize), "Chunk size must be at least 1.");
            }

            var flat = Execute(leftRows, rightRows, resultSelector, predicate);
            var chunks = new List<IReadOnlyList<TResult>>();
            for (int i = 0; i < flat.Count; i += chunkSize)
            {
                int size = Math.Min(chunkSize, flat.Count - i);
                chunks.Add(flat.GetRange(i, size));
            }

            return chunks;
        }

        public static bool TryEstimateCardinality(long leftRows, long rightRows, out long product)
        {
            if (leftRows < 0 || rightRows < 0)
            {
                throw new ArgumentOutOfRangeException(leftRows < 0 ? nameof(leftRows) : nameof(rightRows));
            }

            if (leftRows == 0 || rightRows == 0)
            {
                product = 0;
                return true;
            }

            if (leftRows > long.MaxValue / rightRows)
            {
                product = long.MaxValue;
                return false;
            }

            product = leftRows * rightRows;
            return true;
        }
    }
}
