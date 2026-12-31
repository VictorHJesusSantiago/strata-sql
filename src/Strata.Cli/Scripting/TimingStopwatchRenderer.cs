using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Strata.Cli.Scripting;

public sealed record TimingSample(string Label, TimeSpan Elapsed, int RowCount = 0);

public sealed record TimingSummary(
    int SampleCount,
    TimeSpan Total,
    TimeSpan Min,
    TimeSpan Max,
    TimeSpan Mean,
    TimeSpan Median,
    TimeSpan P95,
    long TotalRows);

public sealed class TimingStopwatchRenderer
{
    private readonly int _barWidth;

    public TimingStopwatchRenderer(int barWidth = 20)
    {
        if (barWidth < 4 || barWidth > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(barWidth), "Bar width must be between 4 and 100.");
        }

        _barWidth = barWidth;
    }

    public string FormatDuration(TimeSpan elapsed)
    {
        if (elapsed < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(elapsed), "Elapsed duration cannot be negative.");
        }

        double totalMs = elapsed.TotalMilliseconds;
        if (totalMs < 1.0)
        {
            double microseconds = elapsed.TotalMicroseconds;
            return string.Create(CultureInfo.InvariantCulture, $"{microseconds:F1} us");
        }

        if (totalMs < 1000.0)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{totalMs:F2} ms");
        }

        if (elapsed.TotalSeconds < 60.0)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{elapsed.TotalSeconds:F2} s");
        }

        if (elapsed.TotalMinutes < 60.0)
        {
            int minutes = (int)elapsed.TotalMinutes;
            double seconds = elapsed.TotalSeconds - (minutes * 60);
            return string.Create(CultureInfo.InvariantCulture, $"{minutes}m {seconds:F1}s");
        }

        int hours = (int)elapsed.TotalHours;
        int remMinutes = elapsed.Minutes;
        return string.Create(CultureInfo.InvariantCulture, $"{hours}h {remMinutes}m");
    }

    public string RenderStatusLine(int rowCount, TimeSpan elapsed, bool succeeded = true)
    {
        if (rowCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(rowCount), "Row count cannot be negative.");
        }

        string status = succeeded ? "OK" : "ERROR";
        string rowLabel = rowCount == 1 ? "row" : "rows";
        string duration = FormatDuration(elapsed);

        if (elapsed.TotalSeconds > 0 && rowCount > 0)
        {
            double rate = rowCount / elapsed.TotalSeconds;
            return string.Create(
                CultureInfo.InvariantCulture,
                $"Query {status}, {rowCount:N0} {rowLabel} in {duration} ({rate:N0} rows/s)");
        }

        return string.Create(
            CultureInfo.InvariantCulture,
            $"Query {status}, {rowCount:N0} {rowLabel} in {duration}");
    }

    public string RenderProportionBar(TimeSpan value, TimeSpan total)
    {
        if (value < TimeSpan.Zero || total < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(value), "Durations cannot be negative.");
        }

        double ratio = total.Ticks <= 0 ? 0.0 : Math.Clamp((double)value.Ticks / total.Ticks, 0.0, 1.0);
        int filled = (int)Math.Round(ratio * _barWidth);
        string bar = new string('#', filled) + new string('-', _barWidth - filled);
        double pct = ratio * 100.0;
        return string.Create(CultureInfo.InvariantCulture, $"[{bar}] {pct,5:F1}%");
    }

    public TimingSummary ComputeSummary(IReadOnlyCollection<TimingSample> samples)
    {
        ArgumentNullException.ThrowIfNull(samples);
        if (samples.Count == 0)
        {
            throw new ArgumentException("At least one timing sample is required.", nameof(samples));
        }

        long[] ticks = samples.Select(s => s.Elapsed.Ticks).OrderBy(t => t).ToArray();
        if (ticks[0] < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(samples), "Sample elapsed time cannot be negative.");
        }

        long sum = 0;
        long totalRows = 0;
        foreach (TimingSample sample in samples)
        {
            sum += sample.Elapsed.Ticks;
            totalRows += sample.RowCount;
        }

        TimeSpan min = TimeSpan.FromTicks(ticks[0]);
        TimeSpan max = TimeSpan.FromTicks(ticks[^1]);
        TimeSpan mean = TimeSpan.FromTicks(sum / ticks.Length);
        TimeSpan median = ComputePercentile(ticks, 0.50);
        TimeSpan p95 = ComputePercentile(ticks, 0.95);
        return new TimingSummary(ticks.Length, TimeSpan.FromTicks(sum), min, max, mean, median, p95, totalRows);
    }

    public string RenderReportTable(IReadOnlyList<TimingSample> samples)
    {
        ArgumentNullException.ThrowIfNull(samples);
        if (samples.Count == 0)
        {
            return "No timing samples recorded.";
        }

        TimingSummary summary = ComputeSummary(samples);
        int labelWidth = Math.Max(5, samples.Max(s => s.Label.Length));
        StringBuilder sb = new StringBuilder();

        foreach (TimingSample sample in samples)
        {
            string label = sample.Label.PadRight(labelWidth);
            string duration = FormatDuration(sample.Elapsed).PadLeft(10);
            string bar = RenderProportionBar(sample.Elapsed, summary.Total);
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"{label}  {duration}  {bar}"));
        }

        sb.AppendLine(new string('-', labelWidth + 14 + _barWidth + 9));
        sb.AppendLine(string.Create(
            CultureInfo.InvariantCulture,
            $"Total: {FormatDuration(summary.Total)} | Avg: {FormatDuration(summary.Mean)} | Min: {FormatDuration(summary.Min)} | Max: {FormatDuration(summary.Max)} | P95: {FormatDuration(summary.P95)}"));
        return sb.ToString().TrimEnd();
    }

    private static TimeSpan ComputePercentile(long[] sortedTicks, double percentile)
    {
        if (sortedTicks.Length == 1)
        {
            return TimeSpan.FromTicks(sortedTicks[0]);
        }

        double index = percentile * (sortedTicks.Length - 1);
        int lower = (int)Math.Floor(index);
        int upper = (int)Math.Ceiling(index);
        if (lower == upper)
        {
            return TimeSpan.FromTicks(sortedTicks[lower]);
        }

        double fraction = index - lower;
        long interpolated = (long)Math.Round(sortedTicks[lower] + (fraction * (sortedTicks[upper] - sortedTicks[lower])));
        return TimeSpan.FromTicks(interpolated);
    }
}
