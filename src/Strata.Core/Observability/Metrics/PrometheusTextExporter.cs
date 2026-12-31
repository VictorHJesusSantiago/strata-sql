using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace Strata.Core.Observability.Metrics;

public sealed class PrometheusTextExporter
{
    private readonly Dictionary<string, string> _globalLabels;

    public PrometheusTextExporter(
        IReadOnlyDictionary<string, string>? globalLabels = null,
        string? namePrefix = null,
        bool includeTimestamps = false)
    {
        NamePrefix = string.IsNullOrWhiteSpace(namePrefix) ? null : namePrefix.Trim();
        IncludeTimestamps = includeTimestamps;
        _globalLabels = new Dictionary<string, string>(StringComparer.Ordinal);

        if (globalLabels is not null)
        {
            foreach (KeyValuePair<string, string> pair in globalLabels)
            {
                CounterGaugeHistogramRegistry.ValidateLabelName(pair.Key);
                _globalLabels[pair.Key] = pair.Value ?? throw new ArgumentException(
                    $"Global label '{pair.Key}' value cannot be null.",
                    nameof(globalLabels));
            }
        }
    }

    public string? NamePrefix { get; }

    public bool IncludeTimestamps { get; }

    public string Export(CounterGaugeHistogramRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        return Export(registry.Snapshot());
    }

    public string Export(IReadOnlyList<MetricFamilySnapshot> families)
    {
        ArgumentNullException.ThrowIfNull(families);
        using StringWriter writer = new(new StringBuilder(512), CultureInfo.InvariantCulture);
        WriteTo(families, writer);
        return writer.ToString();
    }

    public void WriteTo(CounterGaugeHistogramRegistry registry, TextWriter writer)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(writer);
        WriteTo(registry.Snapshot(), writer);
    }

    public void WriteTo(IReadOnlyList<MetricFamilySnapshot> families, TextWriter writer)
    {
        ArgumentNullException.ThrowIfNull(families);
        ArgumentNullException.ThrowIfNull(writer);

        foreach (MetricFamilySnapshot family in families.OrderBy(f => f.Name, StringComparer.Ordinal))
        {
            if (NamePrefix is not null && !family.Name.StartsWith(NamePrefix, StringComparison.Ordinal))
            {
                continue;
            }

            if (family.Series.Count == 0)
            {
                continue;
            }

            if (!string.IsNullOrEmpty(family.Help))
            {
                writer.Write("# HELP ");
                writer.Write(family.Name);
                writer.Write(' ');
                writer.Write(EscapeHelpText(family.Help));
                writer.Write('\n');
            }

            writer.Write("# TYPE ");
            writer.Write(family.Name);
            writer.Write(' ');
            writer.Write(FormatMetricType(family.Kind));
            writer.Write('\n');

            foreach (MetricSeriesSnapshot series in family.Series)
            {
                if (family.Kind == MetricKind.Histogram)
                {
                    WriteHistogramSeries(family.Name, series, writer);
                }
                else
                {
                    WriteScalarSeries(family.Name, series, writer);
                }
            }
        }
    }

    public static string EscapeHelpText(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        StringBuilder builder = new(value.Length);
        foreach (char c in value)
        {
            switch (c)
            {
                case '\\':
                    builder.Append(@"\\");
                    break;
                case '\n':
                    builder.Append(@"\n");
                    break;
                case '\r':
                    break;
                default:
                    builder.Append(c);
                    break;
            }
        }

        return builder.ToString();
    }

    public static string EscapeLabelValue(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        StringBuilder builder = new(value.Length);
        foreach (char c in value)
        {
            switch (c)
            {
                case '\\':
                    builder.Append(@"\\");
                    break;
                case '\n':
                    builder.Append(@"\n");
                    break;
                case '"':
                    builder.Append("\\\"");
                    break;
                case '\r':
                    break;
                default:
                    builder.Append(c);
                    break;
            }
        }

        return builder.ToString();
    }

    public static string FormatDouble(double value)
    {
        if (double.IsNaN(value))
        {
            return "NaN";
        }

        if (double.IsPositiveInfinity(value))
        {
            return "+Inf";
        }

        if (double.IsNegativeInfinity(value))
        {
            return "-Inf";
        }

        if (value == 0.0)
        {
            return "0";
        }

        return value.ToString("G17", CultureInfo.InvariantCulture);
    }

    private void WriteScalarSeries(string metricName, MetricSeriesSnapshot series, TextWriter writer)
    {
        Dictionary<string, string> merged = MergeLabels(series.Labels, extraLabel: null);
        WriteSampleLine(metricName, merged, FormatDouble(series.Value), series.UpdatedUtc, writer);
    }

    private void WriteHistogramSeries(string metricName, MetricSeriesSnapshot series, TextWriter writer)
    {
        HistogramSnapshot histogram = series.Histogram
            ?? throw new InvalidOperationException($"Histogram series '{metricName}' is missing bucket snapshot data.");

        if (series.Labels.ContainsKey("le") || _globalLabels.ContainsKey("le"))
        {
            throw new InvalidOperationException(
                $"Histogram '{metricName}' cannot use reserved label name 'le'.");
        }

        string bucketMetricName = metricName + "_bucket";
        for (int i = 0; i < histogram.BucketBounds.Count; i++)
        {
            string leValue = FormatDouble(histogram.BucketBounds[i]);
            Dictionary<string, string> bucketLabels = MergeLabels(series.Labels, new KeyValuePair<string, string>("le", leValue));
            WriteSampleLine(
                bucketMetricName,
                bucketLabels,
                histogram.CumulativeCounts[i].ToString(CultureInfo.InvariantCulture),
                series.UpdatedUtc,
                writer);
        }

        Dictionary<string, string> infLabels = MergeLabels(series.Labels, new KeyValuePair<string, string>("le", "+Inf"));
        WriteSampleLine(
            bucketMetricName,
            infLabels,
            histogram.Count.ToString(CultureInfo.InvariantCulture),
            series.UpdatedUtc,
            writer);

        Dictionary<string, string> baseLabels = MergeLabels(series.Labels, extraLabel: null);
        WriteSampleLine(metricName + "_sum", baseLabels, FormatDouble(histogram.Sum), series.UpdatedUtc, writer);
        WriteSampleLine(metricName + "_count", baseLabels, histogram.Count.ToString(CultureInfo.InvariantCulture), series.UpdatedUtc, writer);
    }

    private void WriteSampleLine(
        string name,
        IReadOnlyDictionary<string, string> labels,
        string formattedValue,
        DateTimeOffset timestamp,
        TextWriter writer)
    {
        writer.Write(name);
        if (labels.Count > 0)
        {
            writer.Write('{');
            bool first = true;
            foreach (KeyValuePair<string, string> pair in labels.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                if (!first)
                {
                    writer.Write(',');
                }

                first = false;
                writer.Write(pair.Key);
                writer.Write("=\"");
                writer.Write(EscapeLabelValue(pair.Value));
                writer.Write('"');
            }

            writer.Write('}');
        }

        writer.Write(' ');
        writer.Write(formattedValue);

        if (IncludeTimestamps)
        {
            writer.Write(' ');
            writer.Write(timestamp.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture));
        }

        writer.Write('\n');
    }

    private Dictionary<string, string> MergeLabels(
        IReadOnlyDictionary<string, string> seriesLabels,
        KeyValuePair<string, string>? extraLabel)
    {
        Dictionary<string, string> merged = new(_globalLabels, StringComparer.Ordinal);
        foreach (KeyValuePair<string, string> pair in seriesLabels)
        {
            merged[pair.Key] = pair.Value;
        }

        if (extraLabel.HasValue)
        {
            merged[extraLabel.Value.Key] = extraLabel.Value.Value;
        }

        return merged;
    }

    private static string FormatMetricType(MetricKind kind) => kind switch
    {
        MetricKind.Counter => "counter",
        MetricKind.Gauge => "gauge",
        MetricKind.Histogram => "histogram",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unsupported metric kind.")
    };
}
