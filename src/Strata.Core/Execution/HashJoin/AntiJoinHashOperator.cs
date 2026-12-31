using System;
using System.Collections.Generic;

namespace Strata.Core.Execution.HashJoin
{
    public enum AntiJoinMode
    {
        NotExists,
        NullAwareNotIn
    }

    public sealed record AntiJoinResult(
        List<IReadOnlyDictionary<string, object?>> Rows,
        int EmittedCount,
        int EliminatedByMatch,
        int EliminatedByNullRule,
        bool RightHadNullKey,
        int DistinctRightKeys);

    public sealed class AntiJoinHashOperator
    {
        public AntiJoinMode DefaultMode { get; }

        public AntiJoinHashOperator(AntiJoinMode defaultMode = AntiJoinMode.NotExists)
        {
            DefaultMode = defaultMode;
        }

        public AntiJoinResult Execute(
            IReadOnlyList<IReadOnlyDictionary<string, object?>> leftRows,
            IReadOnlyList<IReadOnlyDictionary<string, object?>> rightRows,
            IReadOnlyList<string> leftKeyColumns,
            IReadOnlyList<string> rightKeyColumns,
            AntiJoinMode? modeOverride = null,
            bool nullSafe = false,
            Func<IReadOnlyDictionary<string, object?>, IReadOnlyDictionary<string, object?>, bool>? residualPredicate = null)
        {
            ArgumentNullException.ThrowIfNull(leftRows);
            ArgumentNullException.ThrowIfNull(rightRows);
            ArgumentNullException.ThrowIfNull(leftKeyColumns);
            ArgumentNullException.ThrowIfNull(rightKeyColumns);
            if (leftKeyColumns.Count == 0 || leftKeyColumns.Count != rightKeyColumns.Count)
            {
                throw new ArgumentException("Left and right key column lists must be non-empty and of equal length.");
            }

            AntiJoinMode mode = modeOverride ?? DefaultMode;
            bool rightHadNull = ContainsAnyNullKey(rightRows, rightKeyColumns);

            if (mode == AntiJoinMode.NullAwareNotIn && !nullSafe && rightHadNull)
            {
                return new AntiJoinResult(
                    new List<IReadOnlyDictionary<string, object?>>(),
                    EmittedCount: 0,
                    EliminatedByMatch: 0,
                    EliminatedByNullRule: leftRows.Count,
                    RightHadNullKey: true,
                    DistinctRightKeys: 0);
            }

            Dictionary<CompositeJoinKey, List<IReadOnlyDictionary<string, object?>>> buildTable =
                BuildRightTable(rightRows, rightKeyColumns, nullSafe);

            return mode == AntiJoinMode.NullAwareNotIn
                ? EvaluateNullAwareNotIn(leftRows, leftKeyColumns, buildTable, nullSafe, rightHadNull, residualPredicate)
                : EvaluateNotExists(leftRows, leftKeyColumns, buildTable, nullSafe, rightHadNull, residualPredicate);
        }

        public static bool ContainsAnyNullKey(
            IEnumerable<IReadOnlyDictionary<string, object?>> rows,
            IReadOnlyList<string> keyColumns)
        {
            ArgumentNullException.ThrowIfNull(rows);
            ArgumentNullException.ThrowIfNull(keyColumns);

            foreach (IReadOnlyDictionary<string, object?> row in rows)
            {
                ArgumentNullException.ThrowIfNull(row);
                object?[] values = PartitionedHashBuilder.ExtractKeyValues(row, keyColumns);
                if (PartitionedHashBuilder.HasNullComponent(values))
                {
                    return true;
                }
            }
            return false;
        }

        private static Dictionary<CompositeJoinKey, List<IReadOnlyDictionary<string, object?>>> BuildRightTable(
            IReadOnlyList<IReadOnlyDictionary<string, object?>> rightRows,
            IReadOnlyList<string> rightKeyColumns,
            bool nullSafe)
        {
            Dictionary<CompositeJoinKey, List<IReadOnlyDictionary<string, object?>>> table =
                new Dictionary<CompositeJoinKey, List<IReadOnlyDictionary<string, object?>>>();

            for (int r = 0; r < rightRows.Count; r++)
            {
                IReadOnlyDictionary<string, object?> row = rightRows[r];
                object?[] values = PartitionedHashBuilder.ExtractKeyValues(row, rightKeyColumns);
                if (!nullSafe && PartitionedHashBuilder.HasNullComponent(values))
                {
                    continue;
                }

                CompositeJoinKey key = new CompositeJoinKey(values, nullSafe);
                if (!table.TryGetValue(key, out List<IReadOnlyDictionary<string, object?>>? bucket))
                {
                    bucket = new List<IReadOnlyDictionary<string, object?>>();
                    table[key] = bucket;
                }
                bucket.Add(row);
            }

            return table;
        }

        private static AntiJoinResult EvaluateNotExists(
            IReadOnlyList<IReadOnlyDictionary<string, object?>> leftRows,
            IReadOnlyList<string> leftKeyColumns,
            Dictionary<CompositeJoinKey, List<IReadOnlyDictionary<string, object?>>> buildTable,
            bool nullSafe,
            bool rightHadNull,
            Func<IReadOnlyDictionary<string, object?>, IReadOnlyDictionary<string, object?>, bool>? residualPredicate)
        {
            List<IReadOnlyDictionary<string, object?>> output = new List<IReadOnlyDictionary<string, object?>>();
            int eliminatedByMatch = 0;

            for (int l = 0; l < leftRows.Count; l++)
            {
                IReadOnlyDictionary<string, object?> leftRow = leftRows[l];
                object?[] keyVals = PartitionedHashBuilder.ExtractKeyValues(leftRow, leftKeyColumns);
                if (!nullSafe && PartitionedHashBuilder.HasNullComponent(keyVals))
                {
                    output.Add(leftRow);
                    continue;
                }

                if (MatchesAnyCandidate(leftRow, keyVals, buildTable, nullSafe, residualPredicate))
                {
                    eliminatedByMatch++;
                    continue;
                }

                output.Add(leftRow);
            }

            return new AntiJoinResult(
                output,
                output.Count,
                eliminatedByMatch,
                EliminatedByNullRule: 0,
                rightHadNull,
                buildTable.Count);
        }

        private static AntiJoinResult EvaluateNullAwareNotIn(
            IReadOnlyList<IReadOnlyDictionary<string, object?>> leftRows,
            IReadOnlyList<string> leftKeyColumns,
            Dictionary<CompositeJoinKey, List<IReadOnlyDictionary<string, object?>>> buildTable,
            bool nullSafe,
            bool rightHadNull,
            Func<IReadOnlyDictionary<string, object?>, IReadOnlyDictionary<string, object?>, bool>? residualPredicate)
        {
            List<IReadOnlyDictionary<string, object?>> output = new List<IReadOnlyDictionary<string, object?>>();
            int eliminatedByMatch = 0;
            int eliminatedByNullRule = 0;

            for (int l = 0; l < leftRows.Count; l++)
            {
                IReadOnlyDictionary<string, object?> leftRow = leftRows[l];
                object?[] keyVals = PartitionedHashBuilder.ExtractKeyValues(leftRow, leftKeyColumns);
                if (!nullSafe && PartitionedHashBuilder.HasNullComponent(keyVals))
                {
                    eliminatedByNullRule++;
                    continue;
                }

                if (MatchesAnyCandidate(leftRow, keyVals, buildTable, nullSafe, residualPredicate))
                {
                    eliminatedByMatch++;
                    continue;
                }

                output.Add(leftRow);
            }

            return new AntiJoinResult(
                output,
                output.Count,
                eliminatedByMatch,
                eliminatedByNullRule,
                rightHadNull,
                buildTable.Count);
        }

        private static bool MatchesAnyCandidate(
            IReadOnlyDictionary<string, object?> leftRow,
            IReadOnlyList<object?> keyValues,
            Dictionary<CompositeJoinKey, List<IReadOnlyDictionary<string, object?>>> buildTable,
            bool nullSafe,
            Func<IReadOnlyDictionary<string, object?>, IReadOnlyDictionary<string, object?>, bool>? residualPredicate)
        {
            CompositeJoinKey key = new CompositeJoinKey(keyValues, nullSafe);
            if (!buildTable.TryGetValue(key, out List<IReadOnlyDictionary<string, object?>>? candidates))
            {
                return false;
            }
            for (int c = 0; c < candidates.Count; c++)
            {
                if (residualPredicate is null || residualPredicate(leftRow, candidates[c]))
                {
                    return true;
                }
            }
            return false;
        }
    }
}
