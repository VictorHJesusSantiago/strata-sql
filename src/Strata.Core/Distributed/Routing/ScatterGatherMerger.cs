using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Distributed.Routing;

public sealed record SortSpecification(
    string ColumnName,
    bool Descending = false,
    bool NullsLast = true);

public sealed class ShardRow
{
    private readonly Dictionary<string, IComparable?> _values;

    public ShardRow(IReadOnlyDictionary<string, IComparable?> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        _values = new Dictionary<string, IComparable?>(values, StringComparer.Ordinal);
    }

    public IReadOnlyDictionary<string, IComparable?> Values => _values;

    public IComparable? GetValue(string columnName)
    {
        return _values.TryGetValue(columnName, out IComparable? value) ? value : null;
    }
}

public sealed record ShardResultBatch(
    string ShardId,
    IReadOnlyList<ShardRow> Rows,
    bool IsPartial = false,
    long RowsScanned = 0);

public sealed record MergeOptions(
    IReadOnlyList<SortSpecification> OrderBy,
    int Offset = 0,
    int? Limit = null,
    bool Distinct = false,
    bool AssumePreSorted = true,
    IReadOnlyList<string>? DistinctColumns = null);

public sealed record MergedQueryResult(
    IReadOnlyList<ShardRow> Rows,
    int ContributingShardCount,
    int TotalRowsSeen,
    int DuplicatesRemoved,
    bool HasPartialResults);

public sealed record PartialAggregate(
    string GroupKey,
    long Count,
    double Sum,
    double? Min,
    double? Max);

public sealed record FinalAggregate(
    string GroupKey,
    long Count,
    double Sum,
    double Average,
    double? Min,
    double? Max);

public sealed class ScatterGatherMerger
{
    private sealed class MergeCursor
    {
        public required IReadOnlyList<ShardRow> Rows { get; init; }
        public required int Index { get; set; }
        public required int BatchOrdinal { get; init; }
        public ShardRow Current => Rows[Index];
    }

    private sealed class CursorComparer : IComparer<MergeCursor>
    {
        private readonly IReadOnlyList<SortSpecification> _specs;

        public CursorComparer(IReadOnlyList<SortSpecification> specs)
        {
            _specs = specs;
        }

        public int Compare(MergeCursor? x, MergeCursor? y)
        {
            if (ReferenceEquals(x, y))
            {
                return 0;
            }
            if (x is null)
            {
                return -1;
            }
            if (y is null)
            {
                return 1;
            }

            int cmp = CompareRows(x.Current, y.Current, _specs);
            return cmp != 0 ? cmp : x.BatchOrdinal.CompareTo(y.BatchOrdinal);
        }
    }

    private sealed class RowEqualityComparer : IEqualityComparer<ShardRow>
    {
        private readonly string[] _columns;

        public RowEqualityComparer(string[] columns)
        {
            _columns = columns;
        }

        public bool Equals(ShardRow? x, ShardRow? y)
        {
            if (ReferenceEquals(x, y))
            {
                return true;
            }
            if (x is null || y is null)
            {
                return false;
            }

            foreach (string col in _columns)
            {
                IComparable? vx = x.GetValue(col);
                IComparable? vy = y.GetValue(col);
                if (!Equals(vx, vy))
                {
                    return false;
                }
            }
            return true;
        }

        public int GetHashCode(ShardRow obj)
        {
            HashCode hash = new();
            foreach (string col in _columns)
            {
                hash.Add(obj.GetValue(col));
            }
            return hash.ToHashCode();
        }
    }

    public MergedQueryResult Merge(IReadOnlyList<ShardResultBatch> batches, MergeOptions options)
    {
        ArgumentNullException.ThrowIfNull(batches);
        ArgumentNullException.ThrowIfNull(options);
        if (options.Offset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Offset cannot be negative.");
        }
        if (options.Limit is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Limit cannot be negative.");
        }

        HashSet<string> seenShards = new(StringComparer.Ordinal);
        bool hasPartial = false;
        foreach (ShardResultBatch batch in batches)
        {
            ArgumentNullException.ThrowIfNull(batch);
            if (!seenShards.Add(batch.ShardId))
            {
                throw new ArgumentException($"Duplicate shard batch received for '{batch.ShardId}'.", nameof(batches));
            }
            if (batch.IsPartial)
            {
                hasPartial = true;
            }
        }

        if (batches.Count == 0 || options.Limit == 0)
        {
            return new MergedQueryResult([], batches.Count, 0, 0, hasPartial);
        }

        IReadOnlyList<SortSpecification> specs = options.OrderBy ?? [];
        PriorityQueue<MergeCursor, MergeCursor> heap = new(new CursorComparer(specs));
        int ordinal = 0;

        foreach (ShardResultBatch batch in batches)
        {
            if (batch.Rows.Count == 0)
            {
                continue;
            }

            IReadOnlyList<ShardRow> ordered = batch.Rows;
            if (!options.AssumePreSorted && specs.Count > 0)
            {
                List<ShardRow> sorted = new(batch.Rows);
                sorted.Sort((a, b) => CompareRows(a, b, specs));
                ordered = sorted;
            }

            MergeCursor cursor = new()
            {
                Rows = ordered,
                Index = 0,
                BatchOrdinal = ordinal++
            };
            heap.Enqueue(cursor, cursor);
        }

        HashSet<ShardRow>? dedup = null;
        if (options.Distinct)
        {
            string[] distinctCols = options.DistinctColumns is { Count: > 0 }
                ? options.DistinctColumns.ToArray()
                : CollectColumns(batches);
            dedup = new HashSet<ShardRow>(new RowEqualityComparer(distinctCols));
        }

        List<ShardRow> result = new();
        int skipped = 0;
        int totalSeen = 0;
        int duplicates = 0;

        while (heap.Count > 0)
        {
            MergeCursor cursor = heap.Dequeue();
            ShardRow row = cursor.Current;
            totalSeen++;

            cursor.Index++;
            if (cursor.Index < cursor.Rows.Count)
            {
                heap.Enqueue(cursor, cursor);
            }

            if (dedup is not null && !dedup.Add(row))
            {
                duplicates++;
                continue;
            }

            if (skipped < options.Offset)
            {
                skipped++;
                continue;
            }

            result.Add(row);
            if (options.Limit.HasValue && result.Count >= options.Limit.Value)
            {
                break;
            }
        }

        return new MergedQueryResult(result, batches.Count, totalSeen, duplicates, hasPartial);
    }

    public IReadOnlyList<FinalAggregate> MergeAggregates(IEnumerable<PartialAggregate> partials)
    {
        ArgumentNullException.ThrowIfNull(partials);
        Dictionary<string, (long Count, double Sum, double? Min, double? Max)> acc = new(StringComparer.Ordinal);

        foreach (PartialAggregate partial in partials)
        {
            ArgumentNullException.ThrowIfNull(partial);
            if (partial.Count < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(partials), $"Negative count for group '{partial.GroupKey}'.");
            }
            if (partial.Count == 0)
            {
                continue;
            }

            if (!acc.TryGetValue(partial.GroupKey, out var state))
            {
                acc[partial.GroupKey] = (partial.Count, partial.Sum, partial.Min, partial.Max);
                continue;
            }

            double? min = state.Min.HasValue && partial.Min.HasValue
                ? Math.Min(state.Min.Value, partial.Min.Value)
                : state.Min ?? partial.Min;
            double? max = state.Max.HasValue && partial.Max.HasValue
                ? Math.Max(state.Max.Value, partial.Max.Value)
                : state.Max ?? partial.Max;

            acc[partial.GroupKey] = (state.Count + partial.Count, state.Sum + partial.Sum, min, max);
        }

        return acc
            .OrderBy(kvp => kvp.Key, StringComparer.Ordinal)
            .Select(kvp => new FinalAggregate(
                kvp.Key,
                kvp.Value.Count,
                kvp.Value.Sum,
                kvp.Value.Sum / kvp.Value.Count,
                kvp.Value.Min,
                kvp.Value.Max))
            .ToList();
    }

    public static int CompareRows(ShardRow left, ShardRow right, IReadOnlyList<SortSpecification> specs)
    {
        foreach (SortSpecification spec in specs)
        {
            IComparable? lv = left.GetValue(spec.ColumnName);
            IComparable? rv = right.GetValue(spec.ColumnName);

            int cmp;
            if (lv is null && rv is null)
            {
                cmp = 0;
            }
            else if (lv is null)
            {
                return spec.NullsLast ? 1 : -1;
            }
            else if (rv is null)
            {
                return spec.NullsLast ? -1 : 1;
            }
            else
            {
                cmp = lv.CompareTo(rv);
                if (spec.Descending)
                {
                    cmp = -cmp;
                }
            }

            if (cmp != 0)
            {
                return cmp;
            }
        }
        return 0;
    }

    private static string[] CollectColumns(IReadOnlyList<ShardResultBatch> batches)
    {
        HashSet<string> cols = new(StringComparer.Ordinal);
        foreach (ShardResultBatch batch in batches)
        {
            foreach (ShardRow row in batch.Rows)
            {
                foreach (string key in row.Values.Keys)
                {
                    cols.Add(key);
                }
            }
        }
        return cols.OrderBy(c => c, StringComparer.Ordinal).ToArray();
    }
}
