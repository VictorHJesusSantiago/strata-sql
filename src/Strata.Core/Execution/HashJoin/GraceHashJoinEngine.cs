using System;
using System.Collections.Generic;

namespace Strata.Core.Execution.HashJoin
{
    public enum GraceJoinType
    {
        Inner,
        LeftOuter,
        RightOuter,
        FullOuter
    }

    public sealed record GraceHashJoinResult(
        List<Dictionary<string, object?>> Rows,
        int PartitionCount,
        int MatchedCount,
        int UnmatchedLeftCount,
        int UnmatchedRightCount,
        SpillStats SpillStats,
        double SkewRatio);

    public sealed class GraceHashJoinEngine
    {
        public int PartitionCount { get; }
        public long PartitionMemoryBudgetBytes { get; }
        public int MaxRecursionDepth { get; }

        public GraceHashJoinEngine(
            int partitionCount = 8,
            long partitionMemoryBudgetBytes = 64 * 1024,
            int maxRecursionDepth = 4)
        {
            if (partitionCount <= 0 || (partitionCount & (partitionCount - 1)) != 0)
            {
                throw new ArgumentOutOfRangeException(nameof(partitionCount), "Partition count must be a positive power of two.");
            }
            if (partitionMemoryBudgetBytes <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(partitionMemoryBudgetBytes), "Partition memory budget must be positive.");
            }
            if (maxRecursionDepth < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxRecursionDepth), "Max recursion depth cannot be negative.");
            }

            PartitionCount = partitionCount;
            PartitionMemoryBudgetBytes = partitionMemoryBudgetBytes;
            MaxRecursionDepth = maxRecursionDepth;
        }

        public GraceHashJoinResult Execute(
            IReadOnlyList<IReadOnlyDictionary<string, object?>> leftRows,
            IReadOnlyList<IReadOnlyDictionary<string, object?>> rightRows,
            IReadOnlyList<string> leftKeyColumns,
            IReadOnlyList<string> rightKeyColumns,
            GraceJoinType joinType = GraceJoinType.Inner,
            bool nullSafe = false,
            Func<IReadOnlyDictionary<string, object?>, IReadOnlyDictionary<string, object?>, bool>? residualPredicate = null,
            string rightPrefix = "right.")
        {
            ArgumentNullException.ThrowIfNull(leftRows);
            ArgumentNullException.ThrowIfNull(rightRows);
            ArgumentNullException.ThrowIfNull(leftKeyColumns);
            ArgumentNullException.ThrowIfNull(rightKeyColumns);
            ArgumentNullException.ThrowIfNull(rightPrefix);

            if (leftKeyColumns.Count == 0 || leftKeyColumns.Count != rightKeyColumns.Count)
            {
                throw new ArgumentException("Left and right key column lists must be non-empty and of equal length.");
            }

            bool emitUnmatchedLeft = joinType is GraceJoinType.LeftOuter or GraceJoinType.FullOuter;
            bool emitUnmatchedRight = joinType is GraceJoinType.RightOuter or GraceJoinType.FullOuter;

            HashSet<string> leftSchema = CollectSchema(leftRows);
            HashSet<string> rightSchema = CollectSchema(rightRows);

            PartitionedHashBuilder partitioner = new PartitionedHashBuilder(PartitionCount);
            PartitionedBatch leftBatch = partitioner.PartitionRows(leftRows, leftKeyColumns, includeNullKeys: emitUnmatchedLeft || nullSafe);
            PartitionedBatch rightBatch = partitioner.PartitionRows(rightRows, rightKeyColumns, includeNullKeys: emitUnmatchedRight || nullSafe);

            List<int> rightBucketSizes = new List<int>(PartitionCount);
            for (int p = 0; p < PartitionCount; p++)
            {
                rightBucketSizes.Add(rightBatch.Partitions[p].Count);
            }
            double skewRatio = ComputeSkewRatio(rightBucketSizes);

            List<Dictionary<string, object?>> output = new List<Dictionary<string, object?>>();
            int matchedCount = 0;
            int unmatchedLeftCount = 0;
            int unmatchedRightCount = 0;
            int totalSpillCount = 0;
            long totalSpilledRows = 0;
            long totalSpilledBytes = 0;
            int maxDepthReached = 0;
            int totalRecursiveSplits = 0;

            SpillBucketHashJoin spillJoiner = new SpillBucketHashJoin(PartitionMemoryBudgetBytes, subPartitionCount: 4, MaxRecursionDepth);

            for (int p = 0; p < PartitionCount; p++)
            {
                List<IReadOnlyDictionary<string, object?>> leftPart = leftBatch.Partitions[p];
                List<IReadOnlyDictionary<string, object?>> rightPart = rightBatch.Partitions[p];

                if (!emitUnmatchedLeft && !emitUnmatchedRight)
                {
                    SpillJoinResult partResult = spillJoiner.ExecutePartitionJoin(
                        leftPart,
                        rightPart,
                        leftKeyColumns,
                        rightKeyColumns,
                        nullSafe,
                        rightPrefix,
                        residualPredicate);
                    output.AddRange(partResult.Rows);
                    matchedCount += partResult.Rows.Count;
                    totalSpillCount += partResult.Stats.SpillCount;
                    totalSpilledRows += partResult.Stats.SpilledRows;
                    totalSpilledBytes += partResult.Stats.SpilledBytes;
                    if (partResult.Stats.MaxDepthReached > maxDepthReached)
                    {
                        maxDepthReached = partResult.Stats.MaxDepthReached;
                    }
                    totalRecursiveSplits += partResult.Stats.RecursiveSplits;
                    continue;
                }

                Dictionary<CompositeJoinKey, List<(int Index, IReadOnlyDictionary<string, object?> Row)>> buildTable =
                    new Dictionary<CompositeJoinKey, List<(int, IReadOnlyDictionary<string, object?>)>>();
                bool[] rightMatched = new bool[rightPart.Count];

                for (int r = 0; r < rightPart.Count; r++)
                {
                    object?[] rKeyVals = PartitionedHashBuilder.ExtractKeyValues(rightPart[r], rightKeyColumns);
                    if (!nullSafe && PartitionedHashBuilder.HasNullComponent(rKeyVals))
                    {
                        continue;
                    }
                    CompositeJoinKey rKey = new CompositeJoinKey(rKeyVals, nullSafe);
                    if (!buildTable.TryGetValue(rKey, out List<(int, IReadOnlyDictionary<string, object?>)>? bucket))
                    {
                        bucket = new List<(int, IReadOnlyDictionary<string, object?>)>();
                        buildTable[rKey] = bucket;
                    }
                    bucket.Add((r, rightPart[r]));
                }

                for (int l = 0; l < leftPart.Count; l++)
                {
                    IReadOnlyDictionary<string, object?> leftRow = leftPart[l];
                    object?[] lKeyVals = PartitionedHashBuilder.ExtractKeyValues(leftRow, leftKeyColumns);
                    bool leftHasNull = PartitionedHashBuilder.HasNullComponent(lKeyVals);
                    bool rowMatched = false;

                    if ((nullSafe || !leftHasNull) &&
                        buildTable.TryGetValue(new CompositeJoinKey(lKeyVals, nullSafe), out List<(int Index, IReadOnlyDictionary<string, object?> Row)>? candidates))
                    {
                        for (int c = 0; c < candidates.Count; c++)
                        {
                            (int rIndex, IReadOnlyDictionary<string, object?> rightRow) = candidates[c];
                            if (residualPredicate is not null && !residualPredicate(leftRow, rightRow))
                            {
                                continue;
                            }
                            output.Add(SpillBucketHashJoin.MergeRows(leftRow, rightRow, rightPrefix));
                            rightMatched[rIndex] = true;
                            matchedCount++;
                            rowMatched = true;
                        }
                    }

                    if (!rowMatched && emitUnmatchedLeft)
                    {
                        output.Add(BuildNullExtendedRow(leftRow, null, leftSchema, rightSchema, rightPrefix));
                        unmatchedLeftCount++;
                    }
                }

                if (emitUnmatchedRight)
                {
                    for (int r = 0; r < rightPart.Count; r++)
                    {
                        if (!rightMatched[r])
                        {
                            output.Add(BuildNullExtendedRow(null, rightPart[r], leftSchema, rightSchema, rightPrefix));
                            unmatchedRightCount++;
                        }
                    }
                }
            }

            SpillStats aggregateStats = new SpillStats(
                totalSpillCount,
                totalSpilledRows,
                totalSpilledBytes,
                maxDepthReached,
                totalRecursiveSplits);

            return new GraceHashJoinResult(
                output,
                PartitionCount,
                matchedCount,
                unmatchedLeftCount,
                unmatchedRightCount,
                aggregateStats,
                skewRatio);
        }

        public static double ComputeSkewRatio(IReadOnlyList<int> bucketSizes)
        {
            ArgumentNullException.ThrowIfNull(bucketSizes);
            if (bucketSizes.Count == 0)
            {
                return 0.0;
            }
            long sum = 0;
            int max = 0;
            for (int i = 0; i < bucketSizes.Count; i++)
            {
                int size = bucketSizes[i];
                sum += size;
                if (size > max)
                {
                    max = size;
                }
            }
            if (sum == 0)
            {
                return 0.0;
            }
            double mean = (double)sum / bucketSizes.Count;
            return max / mean;
        }

        public static int ChooseOptimalPartitionCount(long estimatedBuildBytes, long memoryBudgetBytes)
        {
            if (memoryBudgetBytes <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(memoryBudgetBytes), "Memory budget must be positive.");
            }
            if (estimatedBuildBytes <= memoryBudgetBytes)
            {
                return 2;
            }
            long needed = (estimatedBuildBytes + memoryBudgetBytes - 1) / memoryBudgetBytes;
            int count = 2;
            while (count < needed && count < 1024)
            {
                count <<= 1;
            }
            return count;
        }

        public static Dictionary<string, object?> BuildNullExtendedRow(
            IReadOnlyDictionary<string, object?>? left,
            IReadOnlyDictionary<string, object?>? right,
            IReadOnlyCollection<string> leftSchema,
            IReadOnlyCollection<string> rightSchema,
            string rightPrefix = "right.")
        {
            ArgumentNullException.ThrowIfNull(leftSchema);
            ArgumentNullException.ThrowIfNull(rightSchema);
            ArgumentNullException.ThrowIfNull(rightPrefix);

            Dictionary<string, object?> row = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (string col in leftSchema)
            {
                row[col] = left is not null && left.TryGetValue(col, out object? val) ? val : null;
            }
            foreach (string col in rightSchema)
            {
                string targetCol = row.ContainsKey(col) ? rightPrefix + col : col;
                row[targetCol] = right is not null && right.TryGetValue(col, out object? val) ? val : null;
            }
            return row;
        }

        private static HashSet<string> CollectSchema(IReadOnlyList<IReadOnlyDictionary<string, object?>> rows)
        {
            HashSet<string> schema = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < rows.Count; i++)
            {
                foreach (string key in rows[i].Keys)
                {
                    schema.Add(key);
                }
            }
            return schema;
        }
    }
}
