using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Strata.Core.TimeSeries.Rollups;

public enum RollupAggFunction
{
    Count,
    Sum,
    Min,
    Max,
    Avg,
    First,
    Last,
    StdDev
}

public sealed record RollupAggregateSpec(
    string Alias,
    RollupAggFunction Function,
    string SourceColumn);

public sealed class ContinuousAggDefinition
{
    private readonly string[] _groupByColumns;
    private readonly RollupAggregateSpec[] _aggregates;

    public string Name { get; }
    public string SourceTable { get; }
    public string TargetTable { get; }
    public string TimestampColumn { get; }
    public TimeSpan BucketInterval { get; }
    public TimeSpan RefreshLag { get; }
    public TimeSpan? RetentionWindow { get; }
    public bool IsEnabled { get; private set; }
    public IReadOnlyList<string> GroupByColumns => _groupByColumns;
    public IReadOnlyList<RollupAggregateSpec> Aggregates => _aggregates;

    public ContinuousAggDefinition(
        string name,
        string sourceTable,
        string targetTable,
        string timestampColumn,
        TimeSpan bucketInterval,
        IEnumerable<string>? groupByColumns,
        IEnumerable<RollupAggregateSpec> aggregates,
        TimeSpan refreshLag = default,
        TimeSpan? retentionWindow = null,
        bool isEnabled = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceTable);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetTable);
        ArgumentException.ThrowIfNullOrWhiteSpace(timestampColumn);
        ArgumentNullException.ThrowIfNull(aggregates);

        if (bucketInterval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(bucketInterval), "Bucket interval must be positive.");
        }

        if (refreshLag < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(refreshLag), "Refresh lag cannot be negative.");
        }

        if (retentionWindow.HasValue && retentionWindow.Value < bucketInterval)
        {
            throw new ArgumentOutOfRangeException(nameof(retentionWindow), "Retention window must be at least one bucket interval.");
        }

        string trimmedName = name.Trim();
        string trimmedSource = sourceTable.Trim();
        string trimmedTarget = targetTable.Trim();
        if (string.Equals(trimmedSource, trimmedTarget, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Target table must differ from source table.", nameof(targetTable));
        }

        _groupByColumns = NormalizeGroupByColumns(groupByColumns);
        _aggregates = ValidateAggregates(aggregates);

        Name = trimmedName;
        SourceTable = trimmedSource;
        TargetTable = trimmedTarget;
        TimestampColumn = timestampColumn.Trim();
        BucketInterval = bucketInterval;
        RefreshLag = refreshLag;
        RetentionWindow = retentionWindow;
        IsEnabled = isEnabled;
    }

    public void Enable() => IsEnabled = true;

    public void Disable() => IsEnabled = false;

    public DateTimeOffset AlignBucketStart(DateTimeOffset timestamp)
    {
        long intervalTicks = BucketInterval.Ticks;
        long utcTicks = timestamp.UtcTicks;
        long aligned = utcTicks - (utcTicks % intervalTicks);
        if (aligned < 0)
        {
            aligned = 0;
        }
        return new DateTimeOffset(aligned, TimeSpan.Zero);
    }

    public DateTimeOffset AlignBucketEnd(DateTimeOffset timestamp)
    {
        return AlignBucketStart(timestamp).Add(BucketInterval);
    }

    public DateTimeOffset ComputeSafeCutoff(DateTimeOffset now)
    {
        return AlignBucketStart(now.Subtract(RefreshLag));
    }

    public bool IsExpired(DateTimeOffset bucketStart, DateTimeOffset now)
    {
        if (!RetentionWindow.HasValue)
        {
            return false;
        }

        DateTimeOffset threshold = AlignBucketStart(now.Subtract(RetentionWindow.Value));
        return AlignBucketStart(bucketStart) < threshold;
    }

    public int EstimateBucketCount(DateTimeOffset rangeStart, DateTimeOffset rangeEnd)
    {
        if (rangeEnd <= rangeStart)
        {
            return 0;
        }

        DateTimeOffset start = AlignBucketStart(rangeStart);
        DateTimeOffset end = AlignBucketStart(rangeEnd);
        if (rangeEnd > end)
        {
            end = end.Add(BucketInterval);
        }

        long spanTicks = end.UtcTicks - start.UtcTicks;
        return (int)(spanTicks / BucketInterval.Ticks);
    }

    public string ToCreateStatement()
    {
        StringBuilder sb = new StringBuilder();
        sb.Append("CREATE CONTINUOUS AGGREGATE ").Append(Name)
            .Append(" INTO ").Append(TargetTable)
            .Append(" AS SELECT time_bucket('").Append(BucketInterval.ToString("c"))
            .Append("', ").Append(TimestampColumn).Append(") AS bucket_start");

        for (int i = 0; i < _groupByColumns.Length; i++)
        {
            sb.Append(", ").Append(_groupByColumns[i]);
        }

        for (int i = 0; i < _aggregates.Length; i++)
        {
            RollupAggregateSpec agg = _aggregates[i];
            sb.Append(", ").Append(agg.Function.ToString().ToUpperInvariant())
                .Append('(').Append(agg.SourceColumn).Append(") AS ").Append(agg.Alias);
        }

        sb.Append(" FROM ").Append(SourceTable).Append(" GROUP BY bucket_start");
        for (int i = 0; i < _groupByColumns.Length; i++)
        {
            sb.Append(", ").Append(_groupByColumns[i]);
        }
        sb.Append(';');
        return sb.ToString();
    }

    private static string[] NormalizeGroupByColumns(IEnumerable<string>? columns)
    {
        if (columns is null)
        {
            return Array.Empty<string>();
        }

        HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        List<string> result = new List<string>();
        foreach (string col in columns)
        {
            if (string.IsNullOrWhiteSpace(col))
            {
                throw new ArgumentException("Group-by column names cannot be empty.", nameof(columns));
            }

            string trimmed = col.Trim();
            if (seen.Add(trimmed))
            {
                result.Add(trimmed);
            }
        }
        return result.ToArray();
    }

    private static RollupAggregateSpec[] ValidateAggregates(IEnumerable<RollupAggregateSpec> aggregates)
    {
        HashSet<string> aliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        List<RollupAggregateSpec> result = new List<RollupAggregateSpec>();
        foreach (RollupAggregateSpec? spec in aggregates)
        {
            if (spec is null)
            {
                throw new ArgumentException("Aggregate specification cannot be null.", nameof(aggregates));
            }

            if (string.IsNullOrWhiteSpace(spec.Alias))
            {
                throw new ArgumentException("Aggregate alias cannot be empty.", nameof(aggregates));
            }

            if (string.IsNullOrWhiteSpace(spec.SourceColumn))
            {
                throw new ArgumentException("Aggregate source column cannot be empty.", nameof(aggregates));
            }

            string alias = spec.Alias.Trim();
            if (!aliases.Add(alias))
            {
                throw new ArgumentException($"Duplicate aggregate alias '{alias}'.", nameof(aggregates));
            }

            result.Add(new RollupAggregateSpec(alias, spec.Function, spec.SourceColumn.Trim()));
        }

        if (result.Count == 0)
        {
            throw new ArgumentException("At least one aggregate specification is required.", nameof(aggregates));
        }

        return result.ToArray();
    }
}
