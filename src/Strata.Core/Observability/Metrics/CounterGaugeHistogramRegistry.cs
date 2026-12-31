using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Observability.Metrics;

public enum MetricKind
{
    Counter,
    Gauge,
    Histogram
}

public sealed record HistogramSnapshot(
    IReadOnlyList<double> BucketBounds,
    IReadOnlyList<long> CumulativeCounts,
    long Count,
    double Sum,
    double Min,
    double Max);

public sealed record MetricSeriesSnapshot(
    string MetricName,
    MetricKind Kind,
    IReadOnlyDictionary<string, string> Labels,
    double Value,
    HistogramSnapshot? Histogram,
    DateTimeOffset UpdatedUtc);

public sealed record MetricFamilySnapshot(
    string Name,
    MetricKind Kind,
    string Help,
    IReadOnlyList<MetricSeriesSnapshot> Series);

public sealed class CounterGaugeHistogramRegistry
{
    private static readonly double[] DefaultHistogramBuckets =
    {
        0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1.0, 2.5, 5.0, 10.0
    };

    private readonly object _sync = new();
    private readonly Dictionary<string, MetricFamilyState> _families = new(StringComparer.Ordinal);
    private readonly Func<DateTimeOffset> _clock;

    public CounterGaugeHistogramRegistry(Func<DateTimeOffset>? clock = null)
    {
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public void IncrementCounter(
        string name,
        double delta = 1.0,
        IReadOnlyDictionary<string, string>? labels = null,
        string? help = null)
    {
        ValidateMetricName(name);
        if (double.IsNaN(delta) || double.IsInfinity(delta) || delta < 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(delta), delta, "Counter delta must be finite and non-negative.");
        }

        Dictionary<string, string> normalizedLabels = ValidateAndCopyLabels(labels);
        string seriesKey = BuildSeriesKey(normalizedLabels);
        DateTimeOffset now = _clock();

        lock (_sync)
        {
            MetricFamilyState family = GetOrCreateFamily(name, MetricKind.Counter, help);
            if (!family.Series.TryGetValue(seriesKey, out MetricSeriesState? series))
            {
                series = new MetricSeriesState(normalizedLabels, now);
                family.Series[seriesKey] = series;
            }

            series.Value += delta;
            series.UpdatedUtc = now;
        }
    }

    public void SetGauge(
        string name,
        double value,
        IReadOnlyDictionary<string, string>? labels = null,
        string? help = null)
    {
        ValidateMetricName(name);
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            throw new ArgumentOutOfRangeException(nameof(value), value, "Gauge value must be finite.");
        }

        Dictionary<string, string> normalizedLabels = ValidateAndCopyLabels(labels);
        string seriesKey = BuildSeriesKey(normalizedLabels);
        DateTimeOffset now = _clock();

        lock (_sync)
        {
            MetricFamilyState family = GetOrCreateFamily(name, MetricKind.Gauge, help);
            if (!family.Series.TryGetValue(seriesKey, out MetricSeriesState? series))
            {
                series = new MetricSeriesState(normalizedLabels, now);
                family.Series[seriesKey] = series;
            }

            series.Value = value;
            series.UpdatedUtc = now;
        }
    }

    public void AddGauge(
        string name,
        double delta,
        IReadOnlyDictionary<string, string>? labels = null,
        string? help = null)
    {
        ValidateMetricName(name);
        if (double.IsNaN(delta) || double.IsInfinity(delta))
        {
            throw new ArgumentOutOfRangeException(nameof(delta), delta, "Gauge delta must be finite.");
        }

        Dictionary<string, string> normalizedLabels = ValidateAndCopyLabels(labels);
        string seriesKey = BuildSeriesKey(normalizedLabels);
        DateTimeOffset now = _clock();

        lock (_sync)
        {
            MetricFamilyState family = GetOrCreateFamily(name, MetricKind.Gauge, help);
            if (!family.Series.TryGetValue(seriesKey, out MetricSeriesState? series))
            {
                series = new MetricSeriesState(normalizedLabels, now);
                family.Series[seriesKey] = series;
            }

            series.Value += delta;
            series.UpdatedUtc = now;
        }
    }

    public void ObserveHistogram(
        string name,
        double value,
        double[]? buckets = null,
        IReadOnlyDictionary<string, string>? labels = null,
        string? help = null)
    {
        ValidateMetricName(name);
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            throw new ArgumentOutOfRangeException(nameof(value), value, "Histogram observation must be finite.");
        }

        double[] resolvedBounds = ValidateBuckets(buckets ?? DefaultHistogramBuckets);
        Dictionary<string, string> normalizedLabels = ValidateAndCopyLabels(labels);
        string seriesKey = BuildSeriesKey(normalizedLabels);
        DateTimeOffset now = _clock();

        lock (_sync)
        {
            MetricFamilyState family = GetOrCreateFamily(name, MetricKind.Histogram, help);
            if (!family.Series.TryGetValue(seriesKey, out MetricSeriesState? series))
            {
                series = new MetricSeriesState(normalizedLabels, now)
                {
                    Histogram = new HistogramState(resolvedBounds)
                };
                family.Series[seriesKey] = series;
            }
            else if (series.Histogram is null)
            {
                series.Histogram = new HistogramState(resolvedBounds);
            }
            else if (!BoundsEqual(series.Histogram.Bounds, resolvedBounds))
            {
                throw new InvalidOperationException(
                    $"Histogram '{name}' already exists with different bucket bounds.");
            }

            series.Histogram.Observe(value);
            series.Value = series.Histogram.Sum;
            series.UpdatedUtc = now;
        }
    }

    public bool TryGetSeries(
        string name,
        IReadOnlyDictionary<string, string>? labels,
        out MetricSeriesSnapshot? snapshot)
    {
        ValidateMetricName(name);
        Dictionary<string, string> normalizedLabels = ValidateAndCopyLabels(labels);
        string seriesKey = BuildSeriesKey(normalizedLabels);

        lock (_sync)
        {
            if (_families.TryGetValue(name, out MetricFamilyState? family) &&
                family.Series.TryGetValue(seriesKey, out MetricSeriesState? series))
            {
                snapshot = ToSeriesSnapshot(name, family.Kind, series);
                return true;
            }
        }

        snapshot = null;
        return false;
    }

    public IReadOnlyList<MetricFamilySnapshot> Snapshot()
    {
        lock (_sync)
        {
            List<MetricFamilySnapshot> families = new(_families.Count);
            foreach (KeyValuePair<string, MetricFamilyState> entry in _families.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                MetricFamilyState state = entry.Value;
                List<MetricSeriesSnapshot> series = state.Series
                    .OrderBy(s => s.Key, StringComparer.Ordinal)
                    .Select(s => ToSeriesSnapshot(state.Name, state.Kind, s.Value))
                    .ToList();
                families.Add(new MetricFamilySnapshot(state.Name, state.Kind, state.Help, series));
            }

            return families;
        }
    }

    public void Reset()
    {
        lock (_sync)
        {
            _families.Clear();
        }
    }

    public static void ValidateMetricName(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            throw new ArgumentException("Metric name cannot be null or empty.", nameof(name));
        }

        if (!IsMetricStartChar(name[0]))
        {
            throw new ArgumentException($"Invalid metric name '{name}': must start with a letter, '_', or ':'.", nameof(name));
        }

        for (int i = 1; i < name.Length; i++)
        {
            char c = name[i];
            if (!IsMetricStartChar(c) && !(c >= '0' && c <= '9'))
            {
                throw new ArgumentException($"Invalid character '{c}' in metric name '{name}'.", nameof(name));
            }
        }
    }

    public static void ValidateLabelName(string labelName)
    {
        if (string.IsNullOrEmpty(labelName))
        {
            throw new ArgumentException("Label name cannot be null or empty.", nameof(labelName));
        }

        if (labelName.StartsWith("__", StringComparison.Ordinal))
        {
            throw new ArgumentException($"Label name '{labelName}' is reserved (prefix '__').", nameof(labelName));
        }

        if (!IsLabelStartChar(labelName[0]))
        {
            throw new ArgumentException($"Invalid label name '{labelName}'.", nameof(labelName));
        }

        for (int i = 1; i < labelName.Length; i++)
        {
            char c = labelName[i];
            if (!IsLabelStartChar(c) && !(c >= '0' && c <= '9'))
            {
                throw new ArgumentException($"Invalid character '{c}' in label name '{labelName}'.", nameof(labelName));
            }
        }
    }

    public static string BuildSeriesKey(IReadOnlyDictionary<string, string> labels)
    {
        if (labels.Count == 0)
        {
            return string.Empty;
        }

        return string.Join(
            "\0",
            labels.OrderBy(p => p.Key, StringComparer.Ordinal)
                  .Select(p => $"{p.Key}={p.Value}"));
    }

    private MetricFamilyState GetOrCreateFamily(string name, MetricKind kind, string? help)
    {
        if (_families.TryGetValue(name, out MetricFamilyState? existing))
        {
            if (existing.Kind != kind)
            {
                throw new InvalidOperationException(
                    $"Metric '{name}' is already registered as {existing.Kind}, cannot use as {kind}.");
            }

            if (string.IsNullOrEmpty(existing.Help) && !string.IsNullOrWhiteSpace(help))
            {
                existing.Help = help.Trim();
            }

            return existing;
        }

        MetricFamilyState created = new(name, kind, help?.Trim() ?? string.Empty);
        _families[name] = created;
        return created;
    }

    private static Dictionary<string, string> ValidateAndCopyLabels(IReadOnlyDictionary<string, string>? labels)
    {
        Dictionary<string, string> copy = new(StringComparer.Ordinal);
        if (labels is null || labels.Count == 0)
        {
            return copy;
        }

        foreach (KeyValuePair<string, string> pair in labels)
        {
            ValidateLabelName(pair.Key);
            copy[pair.Key] = pair.Value ?? throw new ArgumentException($"Label '{pair.Key}' value cannot be null.", nameof(labels));
        }

        return copy;
    }

    private static double[] ValidateBuckets(double[] buckets)
    {
        if (buckets.Length == 0)
        {
            throw new ArgumentException("Histogram buckets cannot be empty.", nameof(buckets));
        }

        double[] copy = new double[buckets.Length];
        for (int i = 0; i < buckets.Length; i++)
        {
            double bound = buckets[i];
            if (double.IsNaN(bound) || double.IsInfinity(bound))
            {
                throw new ArgumentException("Histogram bucket bounds must be finite.", nameof(buckets));
            }

            if (i > 0 && bound <= buckets[i - 1])
            {
                throw new ArgumentException("Histogram bucket bounds must be strictly increasing.", nameof(buckets));
            }

            copy[i] = bound;
        }

        return copy;
    }

    private static bool BoundsEqual(double[] left, double[] right)
    {
        if (left.Length != right.Length)
        {
            return false;
        }

        for (int i = 0; i < left.Length; i++)
        {
            if (Math.Abs(left[i] - right[i]) > 1e-12)
            {
                return false;
            }
        }

        return true;
    }

    private static MetricSeriesSnapshot ToSeriesSnapshot(string name, MetricKind kind, MetricSeriesState state)
    {
        Dictionary<string, string> labelsCopy = new(state.Labels, StringComparer.Ordinal);
        HistogramSnapshot? histogramSnapshot = state.Histogram?.ToSnapshot();
        return new MetricSeriesSnapshot(name, kind, labelsCopy, state.Value, histogramSnapshot, state.UpdatedUtc);
    }

    private static bool IsMetricStartChar(char c) => IsLabelStartChar(c) || c == ':';

    private static bool IsLabelStartChar(char c) => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || c == '_';

    private sealed class MetricFamilyState
    {
        public MetricFamilyState(string name, MetricKind kind, string help)
        {
            Name = name;
            Kind = kind;
            Help = help;
        }

        public string Name { get; }

        public MetricKind Kind { get; }

        public string Help { get; set; }

        public Dictionary<string, MetricSeriesState> Series { get; } = new(StringComparer.Ordinal);
    }

    private sealed class MetricSeriesState
    {
        public MetricSeriesState(Dictionary<string, string> labels, DateTimeOffset updatedUtc)
        {
            Labels = labels;
            UpdatedUtc = updatedUtc;
        }

        public Dictionary<string, string> Labels { get; }

        public double Value { get; set; }

        public HistogramState? Histogram { get; set; }

        public DateTimeOffset UpdatedUtc { get; set; }
    }

    private sealed class HistogramState
    {
        private readonly long[] _bucketCounts;

        public HistogramState(double[] bounds)
        {
            Bounds = bounds;
            _bucketCounts = new long[bounds.Length];
            Min = double.PositiveInfinity;
            Max = double.NegativeInfinity;
        }

        public double[] Bounds { get; }

        public long Count { get; private set; }

        public double Sum { get; private set; }

        public double Min { get; private set; }

        public double Max { get; private set; }

        public void Observe(double value)
        {
            Count++;
            Sum += value;
            if (value < Min)
            {
                Min = value;
            }

            if (value > Max)
            {
                Max = value;
            }

            for (int i = 0; i < Bounds.Length; i++)
            {
                if (value <= Bounds[i])
                {
                    _bucketCounts[i]++;
                }
            }
        }

        public HistogramSnapshot ToSnapshot()
        {
            double[] boundsCopy = (double[])Bounds.Clone();
            long[] countsCopy = (long[])_bucketCounts.Clone();
            double min = Count == 0 ? 0.0 : Min;
            double max = Count == 0 ? 0.0 : Max;
            return new HistogramSnapshot(boundsCopy, countsCopy, Count, Sum, min, max);
        }
    }
}
