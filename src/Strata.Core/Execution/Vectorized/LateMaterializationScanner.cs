using System;
using System.Collections.Generic;

namespace Strata.Core.Execution.Vectorized
{
    public sealed class LateMaterializationResult
    {
        public int[] RowIds { get; }
        public VectorizedBatchBuffer MaterializedBatch { get; }
        public int RowsScanned { get; }
        public int RowsMatched { get; }
        public int ColumnsDeferred { get; }
        public long BytesAvoidedEstimate { get; }
        public double Selectivity => RowsScanned == 0 ? 0.0 : (double)RowsMatched / RowsScanned;

        public LateMaterializationResult(
            int[] rowIds,
            VectorizedBatchBuffer materializedBatch,
            int rowsScanned,
            int rowsMatched,
            int columnsDeferred,
            long bytesAvoidedEstimate)
        {
            RowIds = rowIds;
            MaterializedBatch = materializedBatch;
            RowsScanned = rowsScanned;
            RowsMatched = rowsMatched;
            ColumnsDeferred = columnsDeferred;
            BytesAvoidedEstimate = bytesAvoidedEstimate;
        }
    }

    public sealed class LateMaterializationScanner
    {
        private readonly SimdFilterBatchEvaluator _evaluator;

        public LateMaterializationScanner(SimdFilterBatchEvaluator? evaluator = null)
        {
            _evaluator = evaluator ?? new SimdFilterBatchEvaluator();
        }

        public IReadOnlyList<FilterPredicate> PlanPredicateOrder(
            IReadOnlyList<FilterPredicate> predicates,
            IReadOnlyDictionary<string, double> estimatedSelectivities)
        {
            ArgumentNullException.ThrowIfNull(predicates);
            ArgumentNullException.ThrowIfNull(estimatedSelectivities);

            var ordered = new List<FilterPredicate>(predicates);
            ordered.Sort((a, b) =>
            {
                double selA = estimatedSelectivities.TryGetValue(a.ColumnName, out double va) ? va : 1.0;
                double selB = estimatedSelectivities.TryGetValue(b.ColumnName, out double vb) ? vb : 1.0;
                int cmp = selA.CompareTo(selB);
                return cmp != 0 ? cmp : string.Compare(a.ColumnName, b.ColumnName, StringComparison.OrdinalIgnoreCase);
            });

            return ordered;
        }

        public LateMaterializationResult Scan(
            VectorizedBatchBuffer source,
            IReadOnlyList<FilterPredicate> predicates,
            IReadOnlyList<string> projectionColumns)
        {
            ArgumentNullException.ThrowIfNull(source);
            ArgumentNullException.ThrowIfNull(predicates);
            ArgumentNullException.ThrowIfNull(projectionColumns);

            if (projectionColumns.Count == 0)
            {
                throw new ArgumentException("At least one projection column must be requested.", nameof(projectionColumns));
            }

            var filterColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < predicates.Count; i++)
            {
                string colName = predicates[i].ColumnName;
                if (!source.ContainsColumn(colName))
                {
                    throw new KeyNotFoundException($"Filter column '{colName}' not found in source batch.");
                }

                filterColumns.Add(colName);
            }

            for (int i = 0; i < projectionColumns.Count; i++)
            {
                string projName = projectionColumns[i];
                if (!source.ContainsColumn(projName))
                {
                    throw new KeyNotFoundException($"Projection column '{projName}' not found in source batch.");
                }
            }

            int rowsScanned = source.RowCount;
            int[] matchingRowIds;

            if (predicates.Count == 0)
            {
                matchingRowIds = new int[rowsScanned];
                for (int i = 0; i < rowsScanned; i++)
                {
                    matchingRowIds[i] = i;
                }
            }
            else
            {
                var filterView = new VectorizedBatchBuffer(Math.Max(1, rowsScanned));
                foreach (string colName in filterColumns)
                {
                    VectorColumn srcCol = source.GetColumn(colName);
                    VectorColumn dstCol = filterView.AddColumn(srcCol.Name, srcCol.Type);
                    CopyColumnAll(srcCol, dstCol, rowsScanned);
                }

                filterView.SetRowCount(rowsScanned);
                int matched = _evaluator.EvaluateBatch(filterView, predicates);
                matchingRowIds = matched == 0 ? Array.Empty<int>() : filterView.GetSelectionSpan().ToArray();
            }

            int rowsMatched = matchingRowIds.Length;
            int skippedRows = rowsScanned - rowsMatched;
            int columnsDeferred = 0;
            long bytesAvoided = 0;

            var materialized = new VectorizedBatchBuffer(Math.Max(1, rowsMatched));
            var seenProjection = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < projectionColumns.Count; i++)
            {
                string colName = projectionColumns[i];
                if (!seenProjection.Add(colName))
                {
                    continue;
                }

                VectorColumn srcCol = source.GetColumn(colName);
                VectorColumn dstCol = materialized.AddColumn(srcCol.Name, srcCol.Type);
                if (!filterColumns.Contains(colName))
                {
                    columnsDeferred++;
                    if (skippedRows > 0 && rowsScanned > 0)
                    {
                        bytesAvoided += EstimateAverageRowSize(srcCol, rowsScanned) * skippedRows;
                    }
                }

                GatherColumn(srcCol, dstCol, matchingRowIds);
            }

            materialized.SetRowCount(rowsMatched);
            return new LateMaterializationResult(
                matchingRowIds,
                materialized,
                rowsScanned,
                rowsMatched,
                columnsDeferred,
                bytesAvoided);
        }

        public void GatherColumn(VectorColumn source, VectorColumn target, ReadOnlySpan<int> rowIds)
        {
            ArgumentNullException.ThrowIfNull(source);
            ArgumentNullException.ThrowIfNull(target);

            if (source.Type != target.Type)
            {
                throw new InvalidOperationException($"Cannot gather from {source.Type} column '{source.Name}' into {target.Type} column '{target.Name}'.");
            }

            if (rowIds.Length > target.Capacity)
            {
                throw new ArgumentException("Target column capacity is insufficient for gathered rows.", nameof(target));
            }

            for (int i = 0; i < rowIds.Length; i++)
            {
                int srcRow = rowIds[i];
                if (source.IsNull(srcRow))
                {
                    target.SetNull(i);
                    continue;
                }

                switch (source.Type)
                {
                    case VectorColumnType.Int64:
                        target.SetInt64(i, source.GetInt64(srcRow));
                        break;
                    case VectorColumnType.Float64:
                        target.SetFloat64(i, source.GetFloat64(srcRow));
                        break;
                    case VectorColumnType.String:
                        target.SetString(i, source.GetString(srcRow));
                        break;
                    case VectorColumnType.Boolean:
                        target.SetBoolean(i, source.GetBoolean(srcRow));
                        break;
                }
            }
        }

        private static void CopyColumnAll(VectorColumn source, VectorColumn target, int rowCount)
        {
            for (int i = 0; i < rowCount; i++)
            {
                if (source.IsNull(i))
                {
                    target.SetNull(i);
                    continue;
                }

                switch (source.Type)
                {
                    case VectorColumnType.Int64:
                        target.SetInt64(i, source.GetInt64(i));
                        break;
                    case VectorColumnType.Float64:
                        target.SetFloat64(i, source.GetFloat64(i));
                        break;
                    case VectorColumnType.String:
                        target.SetString(i, source.GetString(i));
                        break;
                    case VectorColumnType.Boolean:
                        target.SetBoolean(i, source.GetBoolean(i));
                        break;
                }
            }
        }

        private static long EstimateAverageRowSize(VectorColumn col, int rowCount)
        {
            long total = col.EstimateMemoryBytes(rowCount);
            return Math.Max(1L, (total + rowCount - 1) / rowCount);
        }
    }
}
