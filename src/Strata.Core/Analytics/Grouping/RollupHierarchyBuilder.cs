using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Strata.Core.Analytics.Grouping
{
    public enum RollupAggregateType
    {
        Sum,
        Count,
        Min,
        Max,
        Average
    }

    public sealed record RollupMeasure(string Name, string SourceColumn, RollupAggregateType AggregateType);

    public sealed record RollupLevel(
        int LevelIndex,
        int Depth,
        IReadOnlyList<string> ActiveColumns,
        IReadOnlyList<string> RolledUpColumns,
        long GroupingMask,
        string Label);

    public sealed record RollupRow(
        RollupLevel Level,
        IReadOnlyDictionary<string, object?> DimensionValues,
        IReadOnlyDictionary<string, double?> Measures,
        int SourceRowCount);

    public sealed class RollupHierarchyBuilder
    {
        private readonly IReadOnlyList<IReadOnlyList<string>> _elements;
        private readonly IReadOnlyList<string> _allColumns;
        private readonly StringComparer _comparer;

        public IReadOnlyList<string> AllColumns => _allColumns;

        public RollupHierarchyBuilder(params string[] columns)
            : this(ToSingleColumnElements(columns), null)
        {
        }

        public RollupHierarchyBuilder(
            IReadOnlyList<IReadOnlyList<string>> compositeElements,
            StringComparer? comparer = null)
        {
            ArgumentNullException.ThrowIfNull(compositeElements);
            if (compositeElements.Count == 0)
            {
                throw new ArgumentException("Rollup hierarchy requires at least one level element.", nameof(compositeElements));
            }

            _comparer = comparer ?? StringComparer.OrdinalIgnoreCase;
            var normalized = new List<IReadOnlyList<string>>(compositeElements.Count);
            var flat = new List<string>();
            var seen = new HashSet<string>(_comparer);

            foreach (IReadOnlyList<string> element in compositeElements)
            {
                if (element is null || element.Count == 0)
                {
                    throw new ArgumentException("Composite rollup element must contain at least one column.", nameof(compositeElements));
                }
                var group = new List<string>(element.Count);
                foreach (string col in element)
                {
                    if (string.IsNullOrWhiteSpace(col))
                    {
                        throw new ArgumentException("Rollup column name cannot be null or whitespace.", nameof(compositeElements));
                    }
                    string trimmed = col.Trim();
                    if (!seen.Add(trimmed))
                    {
                        throw new ArgumentException($"Duplicate column '{trimmed}' in rollup hierarchy.", nameof(compositeElements));
                    }
                    group.Add(trimmed);
                    flat.Add(trimmed);
                }
                normalized.Add(group.ToArray());
            }

            _elements = normalized.ToArray();
            _allColumns = flat.ToArray();
        }

        public IReadOnlyList<RollupLevel> BuildLevels(bool includeGrandTotal = true)
        {
            int minPrefix = includeGrandTotal ? 0 : 1;
            var levels = new List<RollupLevel>(_elements.Count - minPrefix + 1);
            int index = 0;

            for (int prefix = _elements.Count; prefix >= minPrefix; prefix--)
            {
                var active = new List<string>();
                for (int i = 0; i < prefix; i++)
                {
                    active.AddRange(_elements[i]);
                }

                var activeSet = new HashSet<string>(active, _comparer);
                var rolledUp = _allColumns.Where(c => !activeSet.Contains(c)).ToArray();
                long mask = ComputeMask(activeSet);
                string label = active.Count == 0 ? "GRAND_TOTAL" : string.Join(" > ", active);

                levels.Add(new RollupLevel(index, prefix, active.ToArray(), rolledUp, mask, label));
                index++;
            }

            return levels;
        }

        public RollupLevel? FindParentLevel(IReadOnlyList<RollupLevel> levels, int levelIndex)
        {
            ArgumentNullException.ThrowIfNull(levels);
            if (levelIndex < 0 || levelIndex >= levels.Count)
            {
                throw new ArgumentOutOfRangeException(nameof(levelIndex), "Level index is out of range.");
            }
            int currentDepth = levels[levelIndex].Depth;
            return levels
                .Where(l => l.Depth < currentDepth)
                .OrderByDescending(l => l.Depth)
                .FirstOrDefault();
        }

        public IReadOnlyList<string> ComputeRollupPath(IReadOnlyDictionary<string, object?> row)
        {
            ArgumentNullException.ThrowIfNull(row);
            var path = new List<string>(_allColumns.Count);
            foreach (string col in _allColumns)
            {
                object? value = row.TryGetValue(col, out object? v) ? v : null;
                path.Add(value is null ? "(null)" : Convert.ToString(value, CultureInfo.InvariantCulture) ?? "(null)");
            }
            return path;
        }

        public IReadOnlyList<RollupRow> Aggregate(
            IReadOnlyList<IReadOnlyDictionary<string, object?>> rows,
            IReadOnlyList<RollupMeasure> measures,
            bool includeGrandTotal = true)
        {
            ArgumentNullException.ThrowIfNull(rows);
            ArgumentNullException.ThrowIfNull(measures);
            if (measures.Count == 0)
            {
                throw new ArgumentException("At least one measure is required for rollup aggregation.", nameof(measures));
            }
            ValidateMeasures(measures);

            IReadOnlyList<RollupLevel> levels = BuildLevels(includeGrandTotal);
            var output = new List<RollupRow>();

            foreach (RollupLevel level in levels)
            {
                if (level.ActiveColumns.Count == 0)
                {
                    if (rows.Count > 0 || includeGrandTotal)
                    {
                        var dims = _allColumns.ToDictionary(c => c, _ => (object?)null, _comparer);
                        var agg = ComputeMeasures(rows, measures);
                        output.Add(new RollupRow(level, dims, agg, rows.Count));
                    }
                    continue;
                }

                var groups = new Dictionary<string, (Dictionary<string, object?> Keys, List<IReadOnlyDictionary<string, object?>> Items)>(StringComparer.Ordinal);
                foreach (IReadOnlyDictionary<string, object?> row in rows)
                {
                    string key = BuildGroupKey(row, level.ActiveColumns);
                    if (!groups.TryGetValue(key, out var bucket))
                    {
                        var dims = new Dictionary<string, object?>(_comparer);
                        foreach (string col in _allColumns)
                        {
                            dims[col] = level.ActiveColumns.Contains(col, _comparer) && row.TryGetValue(col, out object? v) ? v : null;
                        }
                        bucket = (dims, new List<IReadOnlyDictionary<string, object?>>());
                        groups[key] = bucket;
                    }
                    bucket.Items.Add(row);
                }

                foreach (string key in groups.Keys.OrderBy(k => k, StringComparer.Ordinal))
                {
                    var bucket = groups[key];
                    var agg = ComputeMeasures(bucket.Items, measures);
                    output.Add(new RollupRow(level, bucket.Keys, agg, bucket.Items.Count));
                }
            }

            return output;
        }

        private long ComputeMask(HashSet<string> activeSet)
        {
            long mask = 0L;
            foreach (string col in _allColumns)
            {
                mask <<= 1;
                if (!activeSet.Contains(col))
                {
                    mask |= 1L;
                }
            }
            return mask;
        }

        private static string BuildGroupKey(IReadOnlyDictionary<string, object?> row, IReadOnlyList<string> columns)
        {
            var parts = new string[columns.Count];
            for (int i = 0; i < columns.Count; i++)
            {
                object? val = row.TryGetValue(columns[i], out object? v) ? v : null;
                parts[i] = val is null ? "\0NULL" : "V:" + (Convert.ToString(val, CultureInfo.InvariantCulture) ?? string.Empty);
            }
            return string.Join("\u001f", parts);
        }

        private static void ValidateMeasures(IReadOnlyList<RollupMeasure> measures)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (RollupMeasure measure in measures)
            {
                ArgumentNullException.ThrowIfNull(measure);
                if (string.IsNullOrWhiteSpace(measure.Name))
                {
                    throw new ArgumentException("Measure name cannot be null or whitespace.", nameof(measures));
                }
                if (string.IsNullOrWhiteSpace(measure.SourceColumn))
                {
                    throw new ArgumentException("Measure source column cannot be null or whitespace.", nameof(measures));
                }
                if (!names.Add(measure.Name.Trim()))
                {
                    throw new ArgumentException($"Duplicate measure name '{measure.Name}'.", nameof(measures));
                }
            }
        }

        private static Dictionary<string, double?> ComputeMeasures(
            IReadOnlyList<IReadOnlyDictionary<string, object?>> groupRows,
            IReadOnlyList<RollupMeasure> measures)
        {
            var result = new Dictionary<string, double?>(measures.Count, StringComparer.OrdinalIgnoreCase);
            foreach (RollupMeasure measure in measures)
            {
                var values = new List<double>(groupRows.Count);
                foreach (IReadOnlyDictionary<string, object?> row in groupRows)
                {
                    if (row.TryGetValue(measure.SourceColumn, out object? raw) && raw is not null)
                    {
                        values.Add(Convert.ToDouble(raw, CultureInfo.InvariantCulture));
                    }
                }

                result[measure.Name] = measure.AggregateType switch
                {
                    RollupAggregateType.Count => values.Count,
                    RollupAggregateType.Sum => values.Count == 0 ? null : values.Sum(),
                    RollupAggregateType.Min => values.Count == 0 ? null : values.Min(),
                    RollupAggregateType.Max => values.Count == 0 ? null : values.Max(),
                    RollupAggregateType.Average => values.Count == 0 ? null : values.Average(),
                    _ => throw new InvalidOperationException($"Unsupported aggregate type: {measure.AggregateType}.")
                };
            }
            return result;
        }

        private static IReadOnlyList<IReadOnlyList<string>> ToSingleColumnElements(string[] columns)
        {
            ArgumentNullException.ThrowIfNull(columns);
            var list = new IReadOnlyList<string>[columns.Length];
            for (int i = 0; i < columns.Length; i++)
            {
                list[i] = new[] { columns[i] };
            }
            return list;
        }
    }
}
