using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Strata.Core.Observability.SlowLog;

public enum TopNMetric
{
    TotalDuration = 0,
    AverageDuration = 1,
    MaxDuration = 2,
    P95Duration = 3,
    ExecutionCount = 4,
    TotalBytesScanned = 5,
    TotalRowsReturned = 6
}

public sealed record QueryAggregateSummary(
    string Fingerprint,
    string SampleSql,
    string DominantPlanHash,
    long ExecutionCount,
    double TotalDurationMs,
    double MinDurationMs,
    double MaxDurationMs,
    double AverageDurationMs,
    double P50DurationMs,
    double P95DurationMs,
    double P99DurationMs,
    long TotalRowsReturned,
    long TotalBytesScanned,
    DateTimeOffset FirstSeen,
    DateTimeOffset LastSeen);

public sealed class TopNQueryAggregator
{
    private readonly int _maxSamplesPerFingerprint;
    private readonly Dictionary<string, AggregateBucket> _buckets = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();
    private double _totalTimeMs;

    public TopNQueryAggregator(int maxSamplesPerFingerprint = 256)
    {
        if (maxSamplesPerFingerprint <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxSamplesPerFingerprint), "Sample capacity must be greater than zero.");
        }

        _maxSamplesPerFingerprint = maxSamplesPerFingerprint;
    }

    public int FingerprintCount
    {
        get
        {
            lock (_gate)
            {
                return _buckets.Count;
            }
        }
    }

    public double TotalTimeAcrossAllQueriesMs
    {
        get
        {
            lock (_gate)
            {
                return _totalTimeMs;
            }
        }
    }

    public void Record(SlowQueryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        Record(
            entry.Fingerprint,
            entry.NormalizedSql,
            entry.PlanHash,
            entry.DurationMs,
            entry.RowsReturned,
            entry.BytesScanned,
            entry.Timestamp);
    }

    public void RecordBatch(IEnumerable<SlowQueryEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        foreach (SlowQueryEntry entry in entries)
        {
            Record(entry);
        }
    }

    public void Record(
        string fingerprint,
        string normalizedSql,
        string planHash,
        double durationMs,
        long rowsReturned,
        long bytesScanned,
        DateTimeOffset timestamp)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fingerprint);
        ArgumentException.ThrowIfNullOrWhiteSpace(normalizedSql);
        ArgumentException.ThrowIfNullOrWhiteSpace(planHash);

        if (durationMs < 0.0 || !double.IsFinite(durationMs))
        {
            throw new ArgumentOutOfRangeException(nameof(durationMs), "Duration must be a finite non-negative number.");
        }

        if (rowsReturned < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(rowsReturned), "Rows returned cannot be negative.");
        }

        if (bytesScanned < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(bytesScanned), "Bytes scanned cannot be negative.");
        }

        lock (_gate)
        {
            if (!_buckets.TryGetValue(fingerprint, out AggregateBucket? bucket))
            {
                bucket = new AggregateBucket(fingerprint, normalizedSql, durationMs, timestamp, _maxSamplesPerFingerprint);
                _buckets[fingerprint] = bucket;
            }

            bucket.Add(planHash, durationMs, rowsReturned, bytesScanned, timestamp);
            _totalTimeMs += durationMs;
        }
    }

    public QueryAggregateSummary? GetSummary(string fingerprint)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fingerprint);

        lock (_gate)
        {
            return _buckets.TryGetValue(fingerprint, out AggregateBucket? bucket)
                ? bucket.ToSummary()
                : null;
        }
    }

    public IReadOnlyList<QueryAggregateSummary> GetTopN(int n, TopNMetric metric = TopNMetric.TotalDuration)
    {
        if (n < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(n), "Requested count cannot be negative.");
        }

        if (n == 0)
        {
            return Array.Empty<QueryAggregateSummary>();
        }

        lock (_gate)
        {
            IEnumerable<QueryAggregateSummary> summaries = _buckets.Values.Select(b => b.ToSummary());
            IOrderedEnumerable<QueryAggregateSummary> ordered = metric switch
            {
                TopNMetric.TotalDuration => summaries.OrderByDescending(s => s.TotalDurationMs),
                TopNMetric.AverageDuration => summaries.OrderByDescending(s => s.AverageDurationMs),
                TopNMetric.MaxDuration => summaries.OrderByDescending(s => s.MaxDurationMs),
                TopNMetric.P95Duration => summaries.OrderByDescending(s => s.P95DurationMs),
                TopNMetric.ExecutionCount => summaries.OrderByDescending(s => s.ExecutionCount),
                TopNMetric.TotalBytesScanned => summaries.OrderByDescending(s => s.TotalBytesScanned),
                TopNMetric.TotalRowsReturned => summaries.OrderByDescending(s => s.TotalRowsReturned),
                _ => throw new ArgumentOutOfRangeException(nameof(metric), $"Unsupported metric: {metric}.")
            };

            return ordered.ThenBy(s => s.Fingerprint, StringComparer.Ordinal).Take(n).ToList();
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _buckets.Clear();
            _totalTimeMs = 0.0;
        }
    }

    private sealed class AggregateBucket
    {
        private readonly double[] _samples;
        private readonly Dictionary<string, long> _planCounts = new(StringComparer.Ordinal);
        private int _sampleWriteIndex;
        private int _sampleCount;

        public AggregateBucket(
            string fingerprint,
            string sampleSql,
            double initialDuration,
            DateTimeOffset timestamp,
            int maxSamples)
        {
            Fingerprint = fingerprint;
            SampleSql = sampleSql;
            MinDurationMs = initialDuration;
            MaxDurationMs = initialDuration;
            FirstSeen = timestamp;
            LastSeen = timestamp;
            _samples = new double[maxSamples];
        }

        public string Fingerprint { get; }

        public string SampleSql { get; }

        public long ExecutionCount { get; private set; }

        public double TotalDurationMs { get; private set; }

        public double MinDurationMs { get; private set; }

        public double MaxDurationMs { get; private set; }

        public long TotalRowsReturned { get; private set; }

        public long TotalBytesScanned { get; private set; }

        public DateTimeOffset FirstSeen { get; private set; }

        public DateTimeOffset LastSeen { get; private set; }

        public void Add(
            string planHash,
            double durationMs,
            long rowsReturned,
            long bytesScanned,
            DateTimeOffset timestamp)
        {
            ExecutionCount++;
            TotalDurationMs += durationMs;
            TotalRowsReturned += rowsReturned;
            TotalBytesScanned += bytesScanned;

            if (durationMs < MinDurationMs)
            {
                MinDurationMs = durationMs;
            }

            if (durationMs > MaxDurationMs)
            {
                MaxDurationMs = durationMs;
            }

            if (timestamp < FirstSeen)
            {
                FirstSeen = timestamp;
            }

            if (timestamp > LastSeen)
            {
                LastSeen = timestamp;
            }

            _planCounts.TryGetValue(planHash, out long existing);
            _planCounts[planHash] = existing + 1;

            _samples[_sampleWriteIndex] = durationMs;
            _sampleWriteIndex = (_sampleWriteIndex + 1) % _samples.Length;
            if (_sampleCount < _samples.Length)
            {
                _sampleCount++;
            }
        }

        public QueryAggregateSummary ToSummary()
        {
            string dominantPlan = _planCounts
                .OrderByDescending(kv => kv.Value)
                .ThenBy(kv => kv.Key, StringComparer.Ordinal)
                .First().Key;

            var copy = new double[_sampleCount];
            Array.Copy(_samples, copy, _sampleCount);
            Array.Sort(copy);

            double avg = ExecutionCount > 0 ? TotalDurationMs / ExecutionCount : 0.0;
            return new QueryAggregateSummary(
                Fingerprint,
                SampleSql,
                dominantPlan,
                ExecutionCount,
                TotalDurationMs,
                MinDurationMs,
                MaxDurationMs,
                avg,
                ComputePercentile(copy, 50.0),
                ComputePercentile(copy, 95.0),
                ComputePercentile(copy, 99.0),
                TotalRowsReturned,
                TotalBytesScanned,
                FirstSeen,
                LastSeen);
        }

        private static double ComputePercentile(double[] sorted, double percentile)
        {
            if (sorted.Length == 0)
            {
                return 0.0;
            }

            if (sorted.Length == 1)
            {
                return sorted[0];
            }

            double rank = (percentile / 100.0) * (sorted.Length - 1);
            int lower = (int)Math.Floor(rank);
            int upper = (int)Math.Ceiling(rank);
            double fraction = rank - lower;
            return sorted[lower] + (sorted[upper] - sorted[lower]) * fraction;
        }
    }
}
