using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Strata.Core.Analytics.Grouping
{
    public enum PivotAggregate
    {
        Sum,
        Count,
        Min,
        Max,
        Average,
        First,
        Last
    }

    public sealed record PivotOptions(
        IReadOnlyList<string> RowKeyColumns,
        string PivotColumn,
        string ValueColumn,
        PivotAggregate Aggregate = PivotAggregate.Sum,
        IReadOnlyList<string>? ExplicitPivotValues = null,
        string ColumnPrefix = "",
        string ColumnSuffix = "",
        object? DefaultValue = null,
        bool IncludeRowTotal = false,
        string RowTotalColumnName = "Total",
        string? NullPivotLabel = null,
        int MaxPivotColumns = 256);

    public sealed record PivotStatistics(
        int InputRowCount,
        int OutputRowCount,
        int PopulatedCells,
        int MissingCells,
        int CollidedSourceCells);

    public sealed record PivotResult(
        IReadOnlyList<string> OutputColumns,
        IReadOnlyList<string> PivotValues,
        IReadOnlyList<IReadOnlyDictionary<string, object?>> Rows,
        PivotStatistics Statistics);

    public sealed class PivotColumnTransformer
    {
        private readonly StringComparer _comparer;

        public PivotColumnTransformer(StringComparer? comparer = null)
        {
            _comparer = comparer ?? StringComparer.OrdinalIgnoreCase;
        }

        public PivotResult Transform(
            IReadOnlyList<IReadOnlyDictionary<string, object?>> rows,
            PivotOptions options)
        {
            ArgumentNullException.ThrowIfNull(rows);
            ArgumentNullException.ThrowIfNull(options);
            ValidateOptions(options);

            List<string> pivotValues = ResolvePivotValues(rows, options);
            if (pivotValues.Count > options.MaxPivotColumns)
            {
                throw new InvalidOperationException(
                    $"Pivot column count {pivotValues.Count} exceeds limit of {options.MaxPivotColumns}.");
            }

            Dictionary<string, string> valueToOutputColumn = BuildOutputColumnMap(pivotValues, options);
            var outputColumns = new List<string>(options.RowKeyColumns);
            outputColumns.AddRange(pivotValues.Select(v => valueToOutputColumn[v]));
            if (options.IncludeRowTotal)
            {
                if (outputColumns.Contains(options.RowTotalColumnName, _comparer))
                {
                    throw new InvalidOperationException(
                        $"Row total column '{options.RowTotalColumnName}' collides with an existing output column.");
                }
                outputColumns.Add(options.RowTotalColumnName);
            }

            var grouped = new Dictionary<string, (Dictionary<string, object?> Keys, Dictionary<string, List<object?>> Cells)>(StringComparer.Ordinal);
            var keyOrder = new List<string>();
            int collided = 0;

            foreach (IReadOnlyDictionary<string, object?> row in rows)
            {
                string? pivotLabel = ExtractPivotLabel(row, options);
                if (pivotLabel is null || !valueToOutputColumn.ContainsKey(pivotLabel))
                {
                    continue;
                }

                string rowKey = BuildRowKey(row, options.RowKeyColumns);
                if (!grouped.TryGetValue(rowKey, out var bucket))
                {
                    var keyValues = new Dictionary<string, object?>(_comparer);
                    foreach (string kCol in options.RowKeyColumns)
                    {
                        keyValues[kCol] = row.TryGetValue(kCol, out object? kv) ? kv : null;
                    }
                    bucket = (keyValues, new Dictionary<string, List<object?>>(_comparer));
                    grouped[rowKey] = bucket;
                    keyOrder.Add(rowKey);
                }

                if (!bucket.Cells.TryGetValue(pivotLabel, out List<object?>? values))
                {
                    values = new List<object?>();
                    bucket.Cells[pivotLabel] = values;
                }
                else
                {
                    collided++;
                }

                object? val = row.TryGetValue(options.ValueColumn, out object? raw) ? raw : null;
                values.Add(val);
            }

            int populated = 0;
            int missing = 0;
            var outputRows = new List<IReadOnlyDictionary<string, object?>>(keyOrder.Count);

            foreach (string rk in keyOrder)
            {
                var bucket = grouped[rk];
                var outRow = new Dictionary<string, object?>(_comparer);
                foreach (string kCol in options.RowKeyColumns)
                {
                    outRow[kCol] = bucket.Keys[kCol];
                }

                double rowTotal = 0.0;
                bool hasNumericTotal = false;

                foreach (string pv in pivotValues)
                {
                    string colName = valueToOutputColumn[pv];
                    if (bucket.Cells.TryGetValue(pv, out List<object?>? cellValues))
                    {
                        object? aggregated = AggregateCell(cellValues, options.Aggregate);
                        outRow[colName] = aggregated ?? options.DefaultValue;
                        populated++;
                        if (options.IncludeRowTotal && aggregated is not null && IsNumericAggregate(options.Aggregate))
                        {
                            rowTotal += Convert.ToDouble(aggregated, CultureInfo.InvariantCulture);
                            hasNumericTotal = true;
                        }
                    }
                    else
                    {
                        outRow[colName] = options.DefaultValue;
                        missing++;
                    }
                }

                if (options.IncludeRowTotal)
                {
                    outRow[options.RowTotalColumnName] = hasNumericTotal ? rowTotal : options.DefaultValue;
                }

                outputRows.Add(outRow);
            }

            var stats = new PivotStatistics(rows.Count, outputRows.Count, populated, missing, collided);
            return new PivotResult(outputColumns.ToArray(), pivotValues.ToArray(), outputRows, stats);
        }

        private List<string> ResolvePivotValues(
            IReadOnlyList<IReadOnlyDictionary<string, object?>> rows,
            PivotOptions options)
        {
            if (options.ExplicitPivotValues is not null)
            {
                var explicitList = new List<string>(options.ExplicitPivotValues.Count);
                var seen = new HashSet<string>(_comparer);
                foreach (string val in options.ExplicitPivotValues)
                {
                    if (string.IsNullOrEmpty(val))
                    {
                        throw new ArgumentException("Explicit pivot value cannot be null or empty.", nameof(options));
                    }
                    if (!seen.Add(val))
                    {
                        throw new ArgumentException($"Duplicate explicit pivot value '{val}'.", nameof(options));
                    }
                    explicitList.Add(val);
                }
                return explicitList;
            }

            var discovered = new HashSet<string>(_comparer);
            foreach (IReadOnlyDictionary<string, object?> row in rows)
            {
                string? label = ExtractPivotLabel(row, options);
                if (label is not null)
                {
                    discovered.Add(label);
                }
            }
            return discovered.OrderBy(v => v, StringComparer.Ordinal).ToList();
        }

        private Dictionary<string, string> BuildOutputColumnMap(List<string> pivotValues, PivotOptions options)
        {
            var map = new Dictionary<string, string>(_comparer);
            var used = new HashSet<string>(options.RowKeyColumns, _comparer);

            foreach (string pv in pivotValues)
            {
                string colName = $"{options.ColumnPrefix}{pv}{options.ColumnSuffix}";
                if (!used.Add(colName))
                {
                    throw new InvalidOperationException($"Generated pivot column '{colName}' collides with another column.");
                }
                map[pv] = colName;
            }
            return map;
        }

        private static string? ExtractPivotLabel(IReadOnlyDictionary<string, object?> row, PivotOptions options)
        {
            if (!row.TryGetValue(options.PivotColumn, out object? raw) || raw is null)
            {
                return options.NullPivotLabel;
            }
            return Convert.ToString(raw, CultureInfo.InvariantCulture);
        }

        private static object? AggregateCell(List<object?> values, PivotAggregate aggregate)
        {
            if (values.Count == 0)
            {
                return null;
            }

            if (aggregate == PivotAggregate.Count)
            {
                return values.Count(v => v is not null);
            }
            if (aggregate == PivotAggregate.First)
            {
                return values.FirstOrDefault(v => v is not null);
            }
            if (aggregate == PivotAggregate.Last)
            {
                return values.LastOrDefault(v => v is not null);
            }

            var nums = new List<double>(values.Count);
            foreach (object? val in values)
            {
                if (val is not null)
                {
                    nums.Add(Convert.ToDouble(val, CultureInfo.InvariantCulture));
                }
            }
            if (nums.Count == 0)
            {
                return null;
            }

            return aggregate switch
            {
                PivotAggregate.Sum => nums.Sum(),
                PivotAggregate.Min => nums.Min(),
                PivotAggregate.Max => nums.Max(),
                PivotAggregate.Average => nums.Average(),
                _ => throw new InvalidOperationException($"Unsupported pivot aggregate: {aggregate}.")
            };
        }

        private static bool IsNumericAggregate(PivotAggregate aggregate) =>
            aggregate is PivotAggregate.Sum or PivotAggregate.Count or PivotAggregate.Min or PivotAggregate.Max or PivotAggregate.Average;

        private static string BuildRowKey(IReadOnlyDictionary<string, object?> row, IReadOnlyList<string> keyColumns)
        {
            var parts = new string[keyColumns.Count];
            for (int i = 0; i < keyColumns.Count; i++)
            {
                object? val = row.TryGetValue(keyColumns[i], out object? v) ? v : null;
                parts[i] = val is null ? "\0NULL" : "V:" + (Convert.ToString(val, CultureInfo.InvariantCulture) ?? string.Empty);
            }
            return string.Join("\u001f", parts);
        }

        private void ValidateOptions(PivotOptions options)
        {
            if (options.RowKeyColumns is null || options.RowKeyColumns.Count == 0)
            {
                throw new ArgumentException("At least one row key column is required.", nameof(options));
            }
            var seenKeys = new HashSet<string>(_comparer);
            foreach (string col in options.RowKeyColumns)
            {
                if (string.IsNullOrWhiteSpace(col))
                {
                    throw new ArgumentException("Row key column name cannot be null or whitespace.", nameof(options));
                }
                if (!seenKeys.Add(col))
                {
                    throw new ArgumentException($"Duplicate row key column '{col}'.", nameof(options));
                }
            }
            if (string.IsNullOrWhiteSpace(options.PivotColumn))
            {
                throw new ArgumentException("Pivot column name cannot be null or whitespace.", nameof(options));
            }
            if (string.IsNullOrWhiteSpace(options.ValueColumn))
            {
                throw new ArgumentException("Value column name cannot be null or whitespace.", nameof(options));
            }
            if (options.MaxPivotColumns <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(options), "MaxPivotColumns must be positive.");
            }
        }
    }
}
