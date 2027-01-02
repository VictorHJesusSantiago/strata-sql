using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Strata.Core.Tenancy.Isolation;

public enum TenantMetricKind
{
    CpuMillis,
    BytesRead,
    BytesWritten,
    PeakMemoryBytes,
    QueryCount,
    ErrorCount,
    QueryLatencyMillis
}

public sealed record MetricSample(
    string TenantId,
    TenantMetricKind Kind,
    double Value,
    DateTimeOffset TimestampUtc,
    string? Tag = null);

public sealed record TenantMetricSummary(
    string TenantId,
    double Total,
    double Min,
    double Max,
    double Average,
    long Count,
    double P95);

public sealed record TenantChargebackReport(
    string TenantId,
    double CpuMillis,
    double BytesRead,
    double BytesWritten,
    double PeakMemoryBytes,
    long QueryCount,
    long ErrorCount,
    double EstimatedCostUnits);

public sealed class TenantMetricAttribution
{
    private const double BytesPerMegabyte = 1024.0 * 1024.0;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, List<MetricSample>> _samples =
        new(StringComparer.OrdinalIgnoreCase);

    public void Record(
        string tenantId,
        TenantMetricKind kind,
        double value,
        DateTimeOffset? timestampUtc = null,
        string? tag = null)
    {
        var key = NormalizeTenantId(tenantId);
        if (double.IsNaN(value) || double.IsInfinity(value) || value < 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(value), "Metric value must be a finite non-negative number.");
        }

        var sample = new MetricSample(key, kind, value, timestampUtc ?? DateTimeOffset.UtcNow, tag?.Trim());
        lock (_gate)
        {
            if (!_samples.TryGetValue(key, out var list))
            {
                list = new List<MetricSample>();
                _samples[key] = list;
            }

            list.Add(sample);
        }
    }

    public int RecordBatch(IEnumerable<MetricSample> samples)
    {
        ArgumentNullException.ThrowIfNull(samples);
        var count = 0;
        foreach (var sample in samples)
        {
            Record(sample.TenantId, sample.Kind, sample.Value, sample.TimestampUtc, sample.Tag);
            count++;
        }

        return count;
    }

    public TenantMetricSummary GetSummary(
        string tenantId,
        TenantMetricKind kind,
        DateTimeOffset? sinceUtc = null,
        string? tag = null)
    {
        var key = NormalizeTenantId(tenantId);
        lock (_gate)
        {
            var values = FilterValuesLocked(key, kind, sinceUtc, tag);
            if (values.Count == 0)
            {
                return new TenantMetricSummary(key, 0.0, 0.0, 0.0, 0.0, 0L, 0.0);
            }

            values.Sort();
            var total = values.Sum();
            var min = values[0];
            var max = values[^1];
            var avg = total / values.Count;
            var p95 = ComputePercentile(values, 0.95);
            return new TenantMetricSummary(key, total, min, max, avg, values.Count, p95);
        }
    }

    public IReadOnlyList<(string TenantId, double Value)> GetTopTenants(
        TenantMetricKind kind,
        int count,
        DateTimeOffset? sinceUtc = null)
    {
        if (count <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(count), "Top tenant count must be positive.");
        }

        lock (_gate)
        {
            var ranked = new List<(string TenantId, double Value)>();
            foreach (var (tenantId, list) in _samples)
            {
                var aggregate = kind == TenantMetricKind.PeakMemoryBytes
                    ? list.Where(s => s.Kind == kind && (sinceUtc is null || s.TimestampUtc >= sinceUtc.Value))
                          .Select(s => s.Value)
                          .DefaultIfEmpty(0.0)
                          .Max()
                    : list.Where(s => s.Kind == kind && (sinceUtc is null || s.TimestampUtc >= sinceUtc.Value))
                          .Sum(s => s.Value);

                if (aggregate > 0.0)
                {
                    ranked.Add((tenantId, aggregate));
                }
            }

            return ranked
                .OrderByDescending(r => r.Value)
                .ThenBy(r => r.TenantId, StringComparer.OrdinalIgnoreCase)
                .Take(count)
                .ToList();
        }
    }

    public TenantChargebackReport ComputeChargeback(
        string tenantId,
        double cpuRatePerSecond,
        double readRatePerMb,
        double writeRatePerMb,
        double queryBaseRate,
        DateTimeOffset? sinceUtc = null)
    {
        var key = NormalizeTenantId(tenantId);
        if (cpuRatePerSecond < 0 || readRatePerMb < 0 || writeRatePerMb < 0 || queryBaseRate < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(cpuRatePerSecond), "Billing rates must be non-negative.");
        }

        lock (_gate)
        {
            var cpuMillis = FilterValuesLocked(key, TenantMetricKind.CpuMillis, sinceUtc, null).Sum();
            var bytesRead = FilterValuesLocked(key, TenantMetricKind.BytesRead, sinceUtc, null).Sum();
            var bytesWritten = FilterValuesLocked(key, TenantMetricKind.BytesWritten, sinceUtc, null).Sum();
            var peakMem = FilterValuesLocked(key, TenantMetricKind.PeakMemoryBytes, sinceUtc, null)
                .DefaultIfEmpty(0.0)
                .Max();
            var queryCount = (long)Math.Round(FilterValuesLocked(key, TenantMetricKind.QueryCount, sinceUtc, null).Sum());
            var errorCount = (long)Math.Round(FilterValuesLocked(key, TenantMetricKind.ErrorCount, sinceUtc, null).Sum());

            var cost = (cpuMillis / 1000.0) * cpuRatePerSecond
                + (bytesRead / BytesPerMegabyte) * readRatePerMb
                + (bytesWritten / BytesPerMegabyte) * writeRatePerMb
                + queryCount * queryBaseRate;

            return new TenantChargebackReport(
                key, cpuMillis, bytesRead, bytesWritten, peakMem, queryCount, errorCount, Math.Round(cost, 6));
        }
    }

    public IReadOnlyList<string> GetTrackedTenants()
    {
        lock (_gate)
        {
            return _samples.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();
        }
    }

    public int GetSampleCount(string tenantId)
    {
        var key = NormalizeTenantId(tenantId);
        lock (_gate)
        {
            return _samples.TryGetValue(key, out var list) ? list.Count : 0;
        }
    }

    public int PurgeOlderThan(DateTimeOffset cutoffUtc)
    {
        lock (_gate)
        {
            var removed = 0;
            foreach (var list in _samples.Values)
            {
                removed += list.RemoveAll(s => s.TimestampUtc < cutoffUtc);
            }

            return removed;
        }
    }

    public bool ResetTenant(string tenantId)
    {
        var key = NormalizeTenantId(tenantId);
        lock (_gate)
        {
            return _samples.Remove(key);
        }
    }

    private List<double> FilterValuesLocked(
        string tenantKey,
        TenantMetricKind kind,
        DateTimeOffset? sinceUtc,
        string? tag)
    {
        if (!_samples.TryGetValue(tenantKey, out var list))
        {
            return new List<double>();
        }

        return list
            .Where(s => s.Kind == kind)
            .Where(s => sinceUtc is null || s.TimestampUtc >= sinceUtc.Value)
            .Where(s => tag is null || string.Equals(s.Tag, tag, StringComparison.OrdinalIgnoreCase))
            .Select(s => s.Value)
            .ToList();
    }

    private static double ComputePercentile(IReadOnlyList<double> sortedValues, double percentile)
    {
        if (sortedValues.Count == 1)
        {
            return sortedValues[0];
        }

        var rank = percentile * (sortedValues.Count - 1);
        var low = (int)Math.Floor(rank);
        var high = (int)Math.Ceiling(rank);
        if (low == high)
        {
            return sortedValues[low];
        }

        var weight = rank - low;
        return sortedValues[low] + (sortedValues[high] - sortedValues[low]) * weight;
    }

    private static string NormalizeTenantId(string tenantId)
    {
        if (string.IsNullOrWhiteSpace(tenantId))
        {
            throw new ArgumentException("TenantId cannot be null or whitespace.", nameof(tenantId));
        }

        return tenantId.Trim().ToLowerInvariant();
    }
}
