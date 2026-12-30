using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Analytics.Grouping
{
    public sealed record UnpivotColumnGroup(
        string CategoryLabel,
        IReadOnlyList<string> SourceColumns);

    public sealed record UnpivotOptions(
        IReadOnlyList<string> KeyColumns,
        string NameColumn,
        IReadOnlyList<string> ValueColumns,
        IReadOnlyList<string>? SourceColumns = null,
        bool IncludeNulls = false,
        bool StrictMissingColumns = false,
        IReadOnlyDictionary<string, string>? ColumnLabelMap = null);

    public sealed record UnpivotStatistics(
        int InputRowCount,
        int OutputRowCount,
        int NullEntriesSkipped,
        int UnpivotedColumnCount);

    public sealed record UnpivotResult(
        IReadOnlyList<string> OutputColumns,
        IReadOnlyList<IReadOnlyDictionary<string, object?>> Rows,
        UnpivotStatistics Statistics);

    public sealed class UnpivotRowNormalizer
    {
        private readonly StringComparer _comparer;

        public UnpivotRowNormalizer(StringComparer? comparer = null)
        {
            _comparer = comparer ?? StringComparer.OrdinalIgnoreCase;
        }

        public UnpivotResult Normalize(
            IReadOnlyList<IReadOnlyDictionary<string, object?>> rows,
            UnpivotOptions options)
        {
            ArgumentNullException.ThrowIfNull(rows);
            ArgumentNullException.ThrowIfNull(options);
            ValidateSingleMeasureOptions(options);

            List<string> sourceColumns = ResolveSourceColumns(rows, options);
            var groups = new List<UnpivotColumnGroup>(sourceColumns.Count);
            foreach (string col in sourceColumns)
            {
                string label = options.ColumnLabelMap is not null && options.ColumnLabelMap.TryGetValue(col, out string? mapped)
                    ? mapped
                    : col;
                groups.Add(new UnpivotColumnGroup(label, new[] { col }));
            }

            return NormalizeGroups(
                rows,
                options.KeyColumns,
                options.NameColumn,
                options.ValueColumns,
                groups,
                options.IncludeNulls,
                options.StrictMissingColumns);
        }

        public UnpivotResult NormalizeGroups(
            IReadOnlyList<IReadOnlyDictionary<string, object?>> rows,
            IReadOnlyList<string> keyColumns,
            string nameColumn,
            IReadOnlyList<string> targetValueColumns,
            IReadOnlyList<UnpivotColumnGroup> columnGroups,
            bool includeNulls = false,
            bool strictMissingColumns = false)
        {
            ArgumentNullException.ThrowIfNull(rows);
            ArgumentNullException.ThrowIfNull(keyColumns);
            ArgumentException.ThrowIfNullOrWhiteSpace(nameColumn);
            ArgumentNullException.ThrowIfNull(targetValueColumns);
            ArgumentNullException.ThrowIfNull(columnGroups);

            ValidateHeaderAndTargets(keyColumns, nameColumn, targetValueColumns);
            if (columnGroups.Count == 0)
            {
                throw new ArgumentException("At least one unpivot column group is required.", nameof(columnGroups));
            }
            foreach (UnpivotColumnGroup group in columnGroups)
            {
                ArgumentNullException.ThrowIfNull(group);
                if (group.SourceColumns.Count != targetValueColumns.Count)
                {
                    throw new ArgumentException(
                        $"Column group '{group.CategoryLabel}' defines {group.SourceColumns.Count} source columns, " +
                        $"expected {targetValueColumns.Count}.",
                        nameof(columnGroups));
                }
            }

            var outputColumns = new List<string>(keyColumns.Count + 1 + targetValueColumns.Count);
            outputColumns.AddRange(keyColumns);
            outputColumns.Add(nameColumn);
            outputColumns.AddRange(targetValueColumns);

            var outputRows = new List<IReadOnlyDictionary<string, object?>>();
            int nullsSkipped = 0;

            foreach (IReadOnlyDictionary<string, object?> row in rows)
            {
                foreach (UnpivotColumnGroup group in columnGroups)
                {
                    bool allNull = true;
                    var extracted = new object?[targetValueColumns.Count];

                    for (int i = 0; i < group.SourceColumns.Count; i++)
                    {
                        string srcCol = group.SourceColumns[i];
                        bool exists = row.TryGetValue(srcCol, out object? val);
                        if (!exists && strictMissingColumns)
                        {
                            throw new KeyNotFoundException($"Source column '{srcCol}' is missing from input row.");
                        }
                        extracted[i] = val;
                        if (val is not null)
                        {
                            allNull = false;
                        }
                    }

                    if (!includeNulls && allNull)
                    {
                        nullsSkipped++;
                        continue;
                    }

                    var outRow = new Dictionary<string, object?>(_comparer);
                    foreach (string kCol in keyColumns)
                    {
                        outRow[kCol] = row.TryGetValue(kCol, out object? kv) ? kv : null;
                    }
                    outRow[nameColumn] = group.CategoryLabel;
                    for (int i = 0; i < targetValueColumns.Count; i++)
                    {
                        outRow[targetValueColumns[i]] = extracted[i];
                    }
                    outputRows.Add(outRow);
                }
            }

            var stats = new UnpivotStatistics(rows.Count, outputRows.Count, nullsSkipped, columnGroups.Count);
            return new UnpivotResult(outputColumns.ToArray(), outputRows, stats);
        }

        private List<string> ResolveSourceColumns(
            IReadOnlyList<IReadOnlyDictionary<string, object?>> rows,
            UnpivotOptions options)
        {
            if (options.SourceColumns is not null && options.SourceColumns.Count > 0)
            {
                var seen = new HashSet<string>(_comparer);
                var explicitCols = new List<string>(options.SourceColumns.Count);
                foreach (string col in options.SourceColumns)
                {
                    if (string.IsNullOrWhiteSpace(col))
                    {
                        throw new ArgumentException("Source column name cannot be null or whitespace.", nameof(options));
                    }
                    if (!seen.Add(col))
                    {
                        throw new ArgumentException($"Duplicate source column '{col}' in unpivot options.", nameof(options));
                    }
                    explicitCols.Add(col);
                }
                return explicitCols;
            }

            var keySet = new HashSet<string>(options.KeyColumns, _comparer);
            var discovered = new List<string>();
            var added = new HashSet<string>(_comparer);
            foreach (IReadOnlyDictionary<string, object?> row in rows)
            {
                foreach (string key in row.Keys)
                {
                    if (!keySet.Contains(key) && added.Add(key))
                    {
                        discovered.Add(key);
                    }
                }
            }
            return discovered;
        }

        private void ValidateSingleMeasureOptions(UnpivotOptions options)
        {
            if (options.ValueColumns is null || options.ValueColumns.Count != 1)
            {
                throw new ArgumentException(
                    "Single-measure Normalize requires exactly one target value column. Use NormalizeGroups for multiple measures.",
                    nameof(options));
            }
            ValidateHeaderAndTargets(options.KeyColumns, options.NameColumn, options.ValueColumns);
        }

        private void ValidateHeaderAndTargets(
            IReadOnlyList<string> keyColumns,
            string nameColumn,
            IReadOnlyList<string> targetValueColumns)
        {
            if (keyColumns is null)
            {
                throw new ArgumentNullException(nameof(keyColumns));
            }
            if (targetValueColumns.Count == 0)
            {
                throw new ArgumentException("At least one target value column is required.", nameof(targetValueColumns));
            }

            var used = new HashSet<string>(_comparer);
            foreach (string key in keyColumns)
            {
                if (string.IsNullOrWhiteSpace(key))
                {
                    throw new ArgumentException("Key column name cannot be null or whitespace.", nameof(keyColumns));
                }
                if (!used.Add(key))
                {
                    throw new ArgumentException($"Duplicate key column '{key}'.", nameof(keyColumns));
                }
            }
            if (!used.Add(nameColumn))
            {
                throw new InvalidOperationException($"Output name column '{nameColumn}' collides with an existing key column.");
            }
            foreach (string valCol in targetValueColumns)
            {
                if (string.IsNullOrWhiteSpace(valCol))
                {
                    throw new ArgumentException("Target value column name cannot be null or whitespace.", nameof(targetValueColumns));
                }
                if (!used.Add(valCol))
                {
                    throw new InvalidOperationException($"Output value column '{valCol}' collides with another output column.");
                }
            }
        }
    }
}
