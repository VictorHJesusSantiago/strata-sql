using System;
using System.Collections.Generic;

namespace Strata.Core.Execution.LoopAndSet
{
    public sealed class BlockNestedLoopJoin
    {
        public enum BlockJoinType
        {
            Inner,
            LeftOuter,
            LeftSemi,
            LeftAnti
        }

        public readonly record struct BlockJoinMetrics(
            long OuterRowsRead,
            long BlocksProcessed,
            long InnerScans,
            long InnerRowsScanned,
            long ComparisonsPerformed,
            long OutputRows);

        private readonly int _blockSize;
        private readonly long _maxBlockBytes;

        public BlockNestedLoopJoin(int blockSize = 64, long maxBlockBytes = 0)
        {
            if (blockSize < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(blockSize), "Block size must be at least 1 row.");
            }

            if (maxBlockBytes < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxBlockBytes), "Max block bytes cannot be negative.");
            }

            _blockSize = blockSize;
            _maxBlockBytes = maxBlockBytes;
        }

        public int BlockSize => _blockSize;

        public long MaxBlockBytes => _maxBlockBytes;

        public BlockJoinMetrics LastMetrics { get; private set; }

        public List<TResult> Execute<TOuter, TInner, TResult>(
            IEnumerable<TOuter> outerRows,
            IReadOnlyCollection<TInner> innerRows,
            Func<TOuter, TInner, bool> predicate,
            Func<TOuter, TInner?, bool, TResult> resultSelector,
            BlockJoinType joinType = BlockJoinType.Inner,
            Func<TOuter, int>? outerRowSizeEstimator = null)
        {
            ArgumentNullException.ThrowIfNull(outerRows);
            ArgumentNullException.ThrowIfNull(innerRows);
            ArgumentNullException.ThrowIfNull(predicate);
            ArgumentNullException.ThrowIfNull(resultSelector);

            if (_maxBlockBytes > 0 && outerRowSizeEstimator is null)
            {
                throw new ArgumentException(
                    "An outer row size estimator is required when maxBlockBytes is specified.",
                    nameof(outerRowSizeEstimator));
            }

            var results = new List<TResult>();
            var block = new List<TOuter>(_blockSize);
            var matchedFlags = new List<bool>(_blockSize);
            long currentBlockBytes = 0;

            long outerRead = 0;
            long blocksProcessed = 0;
            long innerScans = 0;
            long innerRowsScanned = 0;
            long comparisons = 0;

            foreach (var outer in outerRows)
            {
                outerRead++;
                int rowBytes = outerRowSizeEstimator is not null ? Math.Max(0, outerRowSizeEstimator(outer)) : 0;

                bool exceedsRowLimit = block.Count >= _blockSize;
                bool exceedsByteLimit = _maxBlockBytes > 0 && block.Count > 0 && (currentBlockBytes + rowBytes) > _maxBlockBytes;

                if (exceedsRowLimit || exceedsByteLimit)
                {
                    ProcessBlock(
                        block,
                        matchedFlags,
                        innerRows,
                        predicate,
                        resultSelector,
                        joinType,
                        results,
                        ref innerScans,
                        ref innerRowsScanned,
                        ref comparisons);

                    blocksProcessed++;
                    block.Clear();
                    matchedFlags.Clear();
                    currentBlockBytes = 0;
                }

                block.Add(outer);
                matchedFlags.Add(false);
                currentBlockBytes += rowBytes;
            }

            if (block.Count > 0)
            {
                ProcessBlock(
                    block,
                    matchedFlags,
                    innerRows,
                    predicate,
                    resultSelector,
                    joinType,
                    results,
                    ref innerScans,
                    ref innerRowsScanned,
                    ref comparisons);

                blocksProcessed++;
            }

            LastMetrics = new BlockJoinMetrics(
                outerRead,
                blocksProcessed,
                innerScans,
                innerRowsScanned,
                comparisons,
                results.Count);

            return results;
        }

        public List<TResult> ExecuteEquiJoin<TOuter, TInner, TKey, TResult>(
            IEnumerable<TOuter> outerRows,
            IReadOnlyCollection<TInner> innerRows,
            Func<TOuter, TKey> outerKeySelector,
            Func<TInner, TKey> innerKeySelector,
            Func<TOuter, TInner?, bool, TResult> resultSelector,
            BlockJoinType joinType = BlockJoinType.Inner,
            IEqualityComparer<TKey>? keyComparer = null)
        {
            ArgumentNullException.ThrowIfNull(outerRows);
            ArgumentNullException.ThrowIfNull(innerRows);
            ArgumentNullException.ThrowIfNull(outerKeySelector);
            ArgumentNullException.ThrowIfNull(innerKeySelector);
            ArgumentNullException.ThrowIfNull(resultSelector);

            var comparer = keyComparer ?? EqualityComparer<TKey>.Default;
            return Execute(
                outerRows,
                innerRows,
                (outer, inner) =>
                {
                    var leftKey = outerKeySelector(outer);
                    var rightKey = innerKeySelector(inner);
                    if (leftKey is null || rightKey is null)
                    {
                        return false;
                    }

                    return comparer.Equals(leftKey, rightKey);
                },
                resultSelector,
                joinType);
        }

        public long EstimateInnerScans(long outerRowCount, int averageRowBytes = 0)
        {
            if (outerRowCount < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(outerRowCount));
            }

            if (outerRowCount == 0)
            {
                return 0;
            }

            int effectiveRowsPerBlock = _blockSize;
            if (_maxBlockBytes > 0 && averageRowBytes > 0)
            {
                long byBytes = Math.Max(1, _maxBlockBytes / averageRowBytes);
                effectiveRowsPerBlock = (int)Math.Min(_blockSize, byBytes);
            }

            return (outerRowCount + effectiveRowsPerBlock - 1) / effectiveRowsPerBlock;
        }

        private static void ProcessBlock<TOuter, TInner, TResult>(
            List<TOuter> block,
            List<bool> matchedFlags,
            IReadOnlyCollection<TInner> innerRows,
            Func<TOuter, TInner, bool> predicate,
            Func<TOuter, TInner?, bool, TResult> resultSelector,
            BlockJoinType joinType,
            List<TResult> results,
            ref long innerScans,
            ref long innerRowsScanned,
            ref long comparisons)
        {
            innerScans++;
            foreach (var inner in innerRows)
            {
                innerRowsScanned++;
                for (int i = 0; i < block.Count; i++)
                {
                    if ((joinType == BlockJoinType.LeftSemi || joinType == BlockJoinType.LeftAnti) && matchedFlags[i])
                    {
                        continue;
                    }

                    comparisons++;
                    if (!predicate(block[i], inner))
                    {
                        continue;
                    }

                    matchedFlags[i] = true;
                    if (joinType == BlockJoinType.Inner || joinType == BlockJoinType.LeftOuter)
                    {
                        results.Add(resultSelector(block[i], inner, true));
                    }
                    else if (joinType == BlockJoinType.LeftSemi)
                    {
                        results.Add(resultSelector(block[i], default, true));
                    }
                }
            }

            if (joinType == BlockJoinType.LeftOuter || joinType == BlockJoinType.LeftAnti)
            {
                for (int i = 0; i < block.Count; i++)
                {
                    if (!matchedFlags[i])
                    {
                        results.Add(resultSelector(block[i], default, false));
                    }
                }
            }
        }
    }
}
