using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace Strata.Core.TimeSeries.Rollups;

public sealed record TimeSeriesPoint(
    DateTimeOffset Timestamp,
    string SeriesKey,
    double Value);

public sealed record RollupBucketRow(
    DateTimeOffset BucketStart,
    DateTimeOffset BucketEnd,
    string SeriesKey,
    long SampleCount,
    IReadOnlyDictionary<string, double> Values);

public enum MaterializationStatus
{
    Succeeded,
    SkippedDisabled,
    NoOpUpToDate
}

public sealed record MaterializationResult(
    MaterializationStatus Status,
    int RowsScanned,
    int BucketsMaterialized,
    int DirtyRangesResolved,
    int LateRowsDetected,
    TimeSpan Elapsed,
    IReadOnlyList<RollupBucketRow> ProducedRows);

public sealed class RollupMaterializerJob
{
    private sealed class WelfordAccumulator
    {
        private long _count;
        private double _sum;
        private double _min = double.PositiveInfinity;
        private double _max = double.NegativeInfinity;
        private double _mean;
        private double _m2;
        private DateTimeOffset _firstTs = DateTimeOffset.MaxValue;
        private double _firstVal;
        private DateTimeOffset _lastTs = DateTimeOffset.MinValue;
        private double _lastVal;

        public long Count => _count;

        public void Add(DateTimeOffset timestamp, double value)
        {
            _count++;
            _sum += value;
            if (value < _min)
            {
                _min = value;
            }
            if (value > _max)
            {
                _max = value;
            }

            double delta = value - _mean;
            _mean += delta / _count;
            double delta2 = value - _mean;
            _m2 += delta * delta2;

            if (timestamp < _firstTs)
            {
                _firstTs = timestamp;
                _firstVal = value;
            }

            if (timestamp >= _lastTs)
            {
                _lastTs = timestamp;
                _lastVal = value;
            }
        }

        public double Compute(RollupAggFunction function)
        {
            return function switch
            {
                RollupAggFunction.Count => _count,
                RollupAggFunction.Sum => _sum,
                RollupAggFunction.Min => _count == 0 ? 0.0 : _min,
                RollupAggFunction.Max => _count == 0 ? 0.0 : _max,
                RollupAggFunction.Avg => _count == 0 ? 0.0 : _mean,
                RollupAggFunction.First => _count == 0 ? 0.0 : _firstVal,
                RollupAggFunction.Last => _count == 0 ? 0.0 : _lastVal,
                RollupAggFunction.StdDev => _count < 2 ? 0.0 : Math.Sqrt(_m2 / (_count - 1)),
                _ => throw new NotSupportedException($"Unsupported aggregate function: {function}.")
            };
        }
    }

    private readonly ContinuousAggDefinition _definition;
    private readonly IncrementalWatermarkTracker _tracker;
    private readonly Dictionary<(DateTimeOffset BucketStart, string SeriesKey), RollupBucketRow> _store =
        new Dictionary<(DateTimeOffset, string), RollupBucketRow>();

    public ContinuousAggDefinition Definition => _definition;
    public IncrementalWatermarkTracker Tracker => _tracker;
    public int StoredBucketCount => _store.Count;

    public RollupMaterializerJob(ContinuousAggDefinition definition, IncrementalWatermarkTracker tracker)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(tracker);

        if (!string.Equals(definition.Name, tracker.RollupName, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Tracker rollup name must match aggregate definition name.", nameof(tracker));
        }

        if (definition.BucketInterval != tracker.BucketInterval)
        {
            throw new ArgumentException("Tracker bucket interval must match aggregate definition interval.", nameof(tracker));
        }

        _definition = definition;
        _tracker = tracker;
    }

    public MaterializationResult RunOnce(
        IEnumerable<TimeSeriesPoint> points,
        DateTimeOffset now,
        int maxBucketsPerRun = 1000)
    {
        ArgumentNullException.ThrowIfNull(points);
        if (maxBucketsPerRun <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxBucketsPerRun), "Max buckets per run must be positive.");
        }

        Stopwatch sw = Stopwatch.StartNew();
        if (!_definition.IsEnabled)
        {
            sw.Stop();
            return new MaterializationResult(
                MaterializationStatus.SkippedDisabled, 0, 0, 0, 0, sw.Elapsed, Array.Empty<RollupBucketRow>());
        }

        List<TimeSeriesPoint> pointList = points.ToList();
        int lateRows = 0;
        for (int i = 0; i < pointList.Count; i++)
        {
            TimeSeriesPoint p = pointList[i];
            if (double.IsNaN(p.Value) || double.IsInfinity(p.Value))
            {
                throw new ArgumentException($"Invalid non-finite value for series '{p.SeriesKey}'.", nameof(points));
            }
            if (_tracker.RecordLateData(p.Timestamp))
            {
                lateRows++;
            }
        }

        List<RollupBucketRow> produced = new List<RollupBucketRow>();
        int dirtyResolved = 0;
        DirtyTimeRange? dirty = _tracker.PeekNextDirtyRange();
        while (dirty.HasValue)
        {
            DirtyTimeRange range = dirty.Value;
            List<RollupBucketRow> rebuilt = MaterializeRange(pointList, range.Start, range.End);
            produced.AddRange(rebuilt);
            _tracker.MarkDirtyRangeResolved(range);
            dirtyResolved++;
            dirty = _tracker.PeekNextDirtyRange();
        }

        DateTimeOffset safeCutoff = _definition.ComputeSafeCutoff(now);
        DirtyTimeRange? incremental = _tracker.ComputeIncrementalWindow(safeCutoff, maxBucketsPerRun);
        if (incremental.HasValue)
        {
            DirtyTimeRange window = incremental.Value;
            List<RollupBucketRow> rows = MaterializeRange(pointList, window.Start, window.End);
            produced.AddRange(rows);
            _tracker.AdvanceWatermark(window.End, now, rows.Count);
        }

        PruneExpiredBuckets(now);
        sw.Stop();

        if (produced.Count == 0 && dirtyResolved == 0 && !incremental.HasValue)
        {
            return new MaterializationResult(
                MaterializationStatus.NoOpUpToDate, pointList.Count, 0, 0, lateRows, sw.Elapsed, produced);
        }

        return new MaterializationResult(
            MaterializationStatus.Succeeded,
            pointList.Count,
            produced.Count,
            dirtyResolved,
            lateRows,
            sw.Elapsed,
            produced);
    }

    public IReadOnlyList<RollupBucketRow> QueryRange(DateTimeOffset start, DateTimeOffset end, string? seriesKey = null)
    {
        return _store.Values
            .Where(r => r.BucketStart >= start && r.BucketStart < end &&
                        (seriesKey is null || string.Equals(r.SeriesKey, seriesKey, StringComparison.Ordinal)))
            .OrderBy(r => r.BucketStart)
            .ThenBy(r => r.SeriesKey, StringComparer.Ordinal)
            .ToArray();
    }

    private List<RollupBucketRow> MaterializeRange(
        List<TimeSeriesPoint> points,
        DateTimeOffset rangeStart,
        DateTimeOffset rangeEnd)
    {
        List<(DateTimeOffset, string)> keysToClear = _store.Keys
            .Where(k => k.BucketStart >= rangeStart && k.BucketStart < rangeEnd)
            .ToList();
        for (int i = 0; i < keysToClear.Count; i++)
        {
            _store.Remove(keysToClear[i]);
        }

        Dictionary<(DateTimeOffset BucketStart, string SeriesKey), WelfordAccumulator> groups =
            new Dictionary<(DateTimeOffset, string), WelfordAccumulator>();

        for (int i = 0; i < points.Count; i++)
        {
            TimeSeriesPoint pt = points[i];
            DateTimeOffset bucketStart = _definition.AlignBucketStart(pt.Timestamp);
            if (bucketStart < rangeStart || bucketStart >= rangeEnd)
            {
                continue;
            }

            (DateTimeOffset, string) key = (bucketStart, pt.SeriesKey);
            if (!groups.TryGetValue(key, out WelfordAccumulator? acc))
            {
                acc = new WelfordAccumulator();
                groups[key] = acc;
            }
            acc.Add(pt.Timestamp, pt.Value);
        }

        List<RollupBucketRow> output = new List<RollupBucketRow>(groups.Count);
        foreach (KeyValuePair<(DateTimeOffset BucketStart, string SeriesKey), WelfordAccumulator> kvp in groups)
        {
            Dictionary<string, double> values = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < _definition.Aggregates.Count; i++)
            {
                RollupAggregateSpec spec = _definition.Aggregates[i];
                values[spec.Alias] = kvp.Value.Compute(spec.Function);
            }

            RollupBucketRow row = new RollupBucketRow(
                kvp.Key.BucketStart,
                kvp.Key.BucketStart.Add(_definition.BucketInterval),
                kvp.Key.SeriesKey,
                kvp.Value.Count,
                values);
            _store[kvp.Key] = row;
            output.Add(row);
        }

        return output;
    }

    private void PruneExpiredBuckets(DateTimeOffset now)
    {
        if (!_definition.RetentionWindow.HasValue)
        {
            return;
        }

        List<(DateTimeOffset, string)> expired = _store.Keys
            .Where(k => _definition.IsExpired(k.BucketStart, now))
            .ToList();
        for (int i = 0; i < expired.Count; i++)
        {
            _store.Remove(expired[i]);
        }
    }
}
