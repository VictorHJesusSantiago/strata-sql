using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Tenancy.Telemetry;

public enum ConsumptionMetric
{
    CpuTime = 0,
    MemoryBytes = 1,
    DiskReadBytes = 2,
    DiskWriteBytes = 3,
    QueryCount = 4,
    ActiveConnections = 5
}

public sealed record TenantConsumptionSample(
    string TenantId,
    double Value,
    DateTimeOffset SampledAtUtc,
    string? PoolName = null);

public sealed record RankedConsumer(
    int Rank,
    string TenantId,
    double TotalValue,
    double ShareOfTotal,
    double PeakValue,
    int SampleCount,
    double AverageValue,
    string? DominantPool);

public sealed class TopConsumerRanker
{
    private readonly object _sync = new();
    private readonly Dictionary<ConsumptionMetric, List<TenantConsumptionSample>> _samplesByMetric = new();

    public void RecordSample(ConsumptionMetric metric, TenantConsumptionSample sample)
    {
        ArgumentNullException.ThrowIfNull(sample);
        if (string.IsNullOrWhiteSpace(sample.TenantId))
        {
            throw new ArgumentException("Tenant ID must not be empty.", nameof(sample));
        }

        if (double.IsNaN(sample.Value) || double.IsInfinity(sample.Value) || sample.Value < 0.0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(sample),
                sample.Value,
                "Consumption value must be finite and non-negative.");
        }

        TenantConsumptionSample normalized = sample with
        {
            SampledAtUtc = sample.SampledAtUtc.ToUniversalTime(),
            PoolName = string.IsNullOrWhiteSpace(sample.PoolName) ? null : sample.PoolName.Trim()
        };

        lock (_sync)
        {
            if (!_samplesByMetric.TryGetValue(metric, out List<TenantConsumptionSample>? list))
            {
                list = new List<TenantConsumptionSample>();
                _samplesByMetric[metric] = list;
            }

            list.Add(normalized);
        }
    }

    public IReadOnlyList<RankedConsumer> RankTop(
        ConsumptionMetric metric,
        int topN,
        DateTimeOffset? windowStartUtc = null,
        DateTimeOffset? windowEndUtc = null)
    {
        if (topN <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(topN), topN, "topN must be positive.");
        }

        ValidateWindow(windowStartUtc, windowEndUtc);
        List<RankedConsumer> ranked = ComputeRankings(metric, windowStartUtc, windowEndUtc);
        return ranked.Take(topN).ToList();
    }

    public RankedConsumer? GetRankForTenant(
        ConsumptionMetric metric,
        string tenantId,
        DateTimeOffset? windowStartUtc = null,
        DateTimeOffset? windowEndUtc = null)
    {
        if (string.IsNullOrWhiteSpace(tenantId))
        {
            throw new ArgumentException("Tenant ID must not be empty.", nameof(tenantId));
        }

        ValidateWindow(windowStartUtc, windowEndUtc);
        List<RankedConsumer> ranked = ComputeRankings(metric, windowStartUtc, windowEndUtc);
        return ranked.FirstOrDefault(r => string.Equals(r.TenantId, tenantId, StringComparison.Ordinal));
    }

    public IReadOnlyList<RankedConsumer> GetHeavyHitters(
        ConsumptionMetric metric,
        double minShareRatio,
        DateTimeOffset? windowStartUtc = null,
        DateTimeOffset? windowEndUtc = null)
    {
        if (double.IsNaN(minShareRatio) || minShareRatio < 0.0 || minShareRatio > 1.0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(minShareRatio),
                minShareRatio,
                "Minimum share ratio must be between 0.0 and 1.0.");
        }

        ValidateWindow(windowStartUtc, windowEndUtc);
        List<RankedConsumer> ranked = ComputeRankings(metric, windowStartUtc, windowEndUtc);
        return ranked.Where(r => r.ShareOfTotal >= minShareRatio).ToList();
    }

    public int PruneBefore(DateTimeOffset cutoffUtc)
    {
        DateTimeOffset utc = cutoffUtc.ToUniversalTime();
        int removed = 0;

        lock (_sync)
        {
            foreach (List<TenantConsumptionSample> list in _samplesByMetric.Values)
            {
                removed += list.RemoveAll(s => s.SampledAtUtc < utc);
            }
        }

        return removed;
    }

    public int ClearMetric(ConsumptionMetric metric)
    {
        lock (_sync)
        {
            if (!_samplesByMetric.TryGetValue(metric, out List<TenantConsumptionSample>? list))
            {
                return 0;
            }

            int count = list.Count;
            list.Clear();
            return count;
        }
    }

    private List<RankedConsumer> ComputeRankings(
        ConsumptionMetric metric,
        DateTimeOffset? windowStartUtc,
        DateTimeOffset? windowEndUtc)
    {
        List<TenantConsumptionSample> filtered;
        lock (_sync)
        {
            if (!_samplesByMetric.TryGetValue(metric, out List<TenantConsumptionSample>? list) ||
                list.Count == 0)
            {
                return new List<RankedConsumer>();
            }

            IEnumerable<TenantConsumptionSample> query = list;
            if (windowStartUtc.HasValue)
            {
                DateTimeOffset start = windowStartUtc.Value.ToUniversalTime();
                query = query.Where(s => s.SampledAtUtc >= start);
            }

            if (windowEndUtc.HasValue)
            {
                DateTimeOffset end = windowEndUtc.Value.ToUniversalTime();
                query = query.Where(s => s.SampledAtUtc <= end);
            }

            filtered = query.ToList();
        }

        if (filtered.Count == 0)
        {
            return new List<RankedConsumer>();
        }

        double grandTotal = filtered.Sum(s => s.Value);

        var grouped = filtered
            .GroupBy(s => s.TenantId, StringComparer.Ordinal)
            .Select(group =>
            {
                double total = group.Sum(s => s.Value);
                double peak = group.Max(s => s.Value);
                int count = group.Count();
                double average = total / count;
                string? dominantPool = group
                    .Where(s => s.PoolName is not null)
                    .GroupBy(s => s.PoolName!, StringComparer.Ordinal)
                    .OrderByDescending(pg => pg.Sum(s => s.Value))
                    .ThenBy(pg => pg.Key, StringComparer.Ordinal)
                    .Select(pg => pg.Key)
                    .FirstOrDefault();

                return new
                {
                    TenantId = group.Key,
                    Total = total,
                    Peak = peak,
                    Count = count,
                    Average = average,
                    DominantPool = dominantPool
                };
            })
            .OrderByDescending(item => item.Total)
            .ThenBy(item => item.TenantId, StringComparer.Ordinal)
            .ToList();

        List<RankedConsumer> result = new(grouped.Count);
        for (int i = 0; i < grouped.Count; i++)
        {
            var item = grouped[i];
            double share = grandTotal == 0.0 ? 0.0 : item.Total / grandTotal;
            result.Add(new RankedConsumer(
                Rank: i + 1,
                TenantId: item.TenantId,
                TotalValue: item.Total,
                ShareOfTotal: share,
                PeakValue: item.Peak,
                SampleCount: item.Count,
                AverageValue: item.Average,
                DominantPool: item.DominantPool));
        }

        return result;
    }

    private static void ValidateWindow(DateTimeOffset? windowStartUtc, DateTimeOffset? windowEndUtc)
    {
        if (windowStartUtc.HasValue && windowEndUtc.HasValue && windowEndUtc.Value < windowStartUtc.Value)
        {
            throw new ArgumentException("Window end time must not precede window start time.");
        }
    }
}
