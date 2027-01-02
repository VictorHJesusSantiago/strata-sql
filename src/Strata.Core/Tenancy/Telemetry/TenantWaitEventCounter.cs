using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Tenancy.Telemetry;

public enum WaitEventCategory
{
    Lock = 0,
    Io = 1,
    Cpu = 2,
    Network = 3,
    Memory = 4,
    Latch = 5,
    Queue = 6
}

public sealed record WaitEventSnapshot(
    string TenantId,
    WaitEventCategory Category,
    long EventCount,
    long TotalDurationMicroseconds,
    long MaxDurationMicroseconds,
    long MinDurationMicroseconds,
    double AverageDurationMicroseconds);

public sealed class TenantWaitEventCounter
{
    private sealed class BucketAccumulator
    {
        public long Count;
        public long TotalMicroseconds;
        public long MaxMicroseconds;
        public long MinMicroseconds = long.MaxValue;

        public void Add(long durationMicroseconds)
        {
            Count++;
            TotalMicroseconds = checked(TotalMicroseconds + durationMicroseconds);
            if (durationMicroseconds > MaxMicroseconds)
            {
                MaxMicroseconds = durationMicroseconds;
            }

            if (durationMicroseconds < MinMicroseconds)
            {
                MinMicroseconds = durationMicroseconds;
            }
        }

        public WaitEventSnapshot ToSnapshot(string tenantId, WaitEventCategory category)
        {
            if (Count == 0)
            {
                return new WaitEventSnapshot(tenantId, category, 0, 0, 0, 0, 0.0);
            }

            double average = (double)TotalMicroseconds / Count;
            return new WaitEventSnapshot(
                tenantId,
                category,
                Count,
                TotalMicroseconds,
                MaxMicroseconds,
                MinMicroseconds,
                average);
        }
    }

    private readonly object _sync = new();
    private readonly Dictionary<string, Dictionary<WaitEventCategory, BucketAccumulator>> _tenants =
        new(StringComparer.Ordinal);

    public void RecordWait(string tenantId, WaitEventCategory category, long durationMicroseconds)
    {
        ValidateTenantId(tenantId);
        if (durationMicroseconds < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(durationMicroseconds),
                durationMicroseconds,
                "Wait duration must be non-negative.");
        }

        lock (_sync)
        {
            BucketAccumulator accumulator = GetOrCreateAccumulator(tenantId, category);
            accumulator.Add(durationMicroseconds);
        }
    }

    public int RecordBatch(
        string tenantId,
        IEnumerable<(WaitEventCategory Category, long DurationMicroseconds)> events)
    {
        ValidateTenantId(tenantId);
        ArgumentNullException.ThrowIfNull(events);

        List<(WaitEventCategory Category, long DurationMicroseconds)> buffer = new();
        foreach ((WaitEventCategory category, long durationMicroseconds) in events)
        {
            if (durationMicroseconds < 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(events),
                    durationMicroseconds,
                    "Wait duration in batch must be non-negative.");
            }

            buffer.Add((category, durationMicroseconds));
        }

        lock (_sync)
        {
            foreach ((WaitEventCategory category, long durationMicroseconds) in buffer)
            {
                BucketAccumulator accumulator = GetOrCreateAccumulator(tenantId, category);
                accumulator.Add(durationMicroseconds);
            }
        }

        return buffer.Count;
    }

    public WaitEventSnapshot GetSnapshot(string tenantId, WaitEventCategory category)
    {
        ValidateTenantId(tenantId);
        lock (_sync)
        {
            if (_tenants.TryGetValue(tenantId, out Dictionary<WaitEventCategory, BucketAccumulator>? categories) &&
                categories.TryGetValue(category, out BucketAccumulator? accumulator))
            {
                return accumulator.ToSnapshot(tenantId, category);
            }
        }

        return new WaitEventSnapshot(tenantId, category, 0, 0, 0, 0, 0.0);
    }

    public IReadOnlyList<WaitEventSnapshot> GetTenantSummary(string tenantId)
    {
        ValidateTenantId(tenantId);
        lock (_sync)
        {
            if (!_tenants.TryGetValue(tenantId, out Dictionary<WaitEventCategory, BucketAccumulator>? categories))
            {
                return Array.Empty<WaitEventSnapshot>();
            }

            return categories
                .OrderByDescending(pair => pair.Value.TotalMicroseconds)
                .ThenBy(pair => pair.Key)
                .Select(pair => pair.Value.ToSnapshot(tenantId, pair.Key))
                .ToList();
        }
    }

    public WaitEventCategory? GetDominantWaitCategory(string tenantId)
    {
        ValidateTenantId(tenantId);
        lock (_sync)
        {
            if (!_tenants.TryGetValue(tenantId, out Dictionary<WaitEventCategory, BucketAccumulator>? categories) ||
                categories.Count == 0)
            {
                return null;
            }

            return categories
                .OrderByDescending(pair => pair.Value.TotalMicroseconds)
                .ThenBy(pair => pair.Key)
                .First()
                .Key;
        }
    }

    public IReadOnlyDictionary<WaitEventCategory, double> ComputeWaitShare(string tenantId)
    {
        ValidateTenantId(tenantId);
        lock (_sync)
        {
            Dictionary<WaitEventCategory, double> shares = new();
            if (!_tenants.TryGetValue(tenantId, out Dictionary<WaitEventCategory, BucketAccumulator>? categories))
            {
                return shares;
            }

            long total = categories.Values.Sum(acc => acc.TotalMicroseconds);
            if (total == 0)
            {
                foreach (WaitEventCategory category in categories.Keys)
                {
                    shares[category] = 0.0;
                }

                return shares;
            }

            foreach ((WaitEventCategory category, BucketAccumulator accumulator) in categories)
            {
                shares[category] = (double)accumulator.TotalMicroseconds / total;
            }

            return shares;
        }
    }

    public WaitEventSnapshot ComputeDelta(
        string tenantId,
        WaitEventCategory category,
        WaitEventSnapshot baseline)
    {
        ValidateTenantId(tenantId);
        ArgumentNullException.ThrowIfNull(baseline);
        if (!string.Equals(baseline.TenantId, tenantId, StringComparison.Ordinal) ||
            baseline.Category != category)
        {
            throw new ArgumentException("Baseline snapshot does not match the requested tenant or category.");
        }

        WaitEventSnapshot current = GetSnapshot(tenantId, category);
        long deltaCount = Math.Max(0, current.EventCount - baseline.EventCount);
        long deltaDuration = Math.Max(0, current.TotalDurationMicroseconds - baseline.TotalDurationMicroseconds);
        double average = deltaCount == 0 ? 0.0 : (double)deltaDuration / deltaCount;
        long min = deltaCount == 0 ? 0 : current.MinDurationMicroseconds;
        long max = deltaCount == 0 ? 0 : current.MaxDurationMicroseconds;

        return new WaitEventSnapshot(tenantId, category, deltaCount, deltaDuration, max, min, average);
    }

    public bool ResetTenant(string tenantId)
    {
        ValidateTenantId(tenantId);
        lock (_sync)
        {
            return _tenants.Remove(tenantId);
        }
    }

    public void ResetAll()
    {
        lock (_sync)
        {
            _tenants.Clear();
        }
    }

    public IReadOnlyList<string> GetTrackedTenants()
    {
        lock (_sync)
        {
            return _tenants.Keys.OrderBy(key => key, StringComparer.Ordinal).ToList();
        }
    }

    public long GetGlobalTotalDuration(WaitEventCategory category)
    {
        lock (_sync)
        {
            long total = 0;
            foreach (Dictionary<WaitEventCategory, BucketAccumulator> categories in _tenants.Values)
            {
                if (categories.TryGetValue(category, out BucketAccumulator? accumulator))
                {
                    total = checked(total + accumulator.TotalMicroseconds);
                }
            }

            return total;
        }
    }

    public IReadOnlyList<WaitEventSnapshot> GetTopWaitingTenants(WaitEventCategory category, int limit)
    {
        if (limit <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), limit, "Limit must be positive.");
        }

        lock (_sync)
        {
            List<WaitEventSnapshot> snapshots = new();
            foreach ((string tenantId, Dictionary<WaitEventCategory, BucketAccumulator> categories) in _tenants)
            {
                if (categories.TryGetValue(category, out BucketAccumulator? accumulator) &&
                    accumulator.Count > 0)
                {
                    snapshots.Add(accumulator.ToSnapshot(tenantId, category));
                }
            }

            return snapshots
                .OrderByDescending(s => s.TotalDurationMicroseconds)
                .ThenBy(s => s.TenantId, StringComparer.Ordinal)
                .Take(limit)
                .ToList();
        }
    }

    private BucketAccumulator GetOrCreateAccumulator(string tenantId, WaitEventCategory category)
    {
        if (!_tenants.TryGetValue(tenantId, out Dictionary<WaitEventCategory, BucketAccumulator>? categories))
        {
            categories = new Dictionary<WaitEventCategory, BucketAccumulator>();
            _tenants[tenantId] = categories;
        }

        if (!categories.TryGetValue(category, out BucketAccumulator? accumulator))
        {
            accumulator = new BucketAccumulator();
            categories[category] = accumulator;
        }

        return accumulator;
    }

    private static void ValidateTenantId(string tenantId)
    {
        if (string.IsNullOrWhiteSpace(tenantId))
        {
            throw new ArgumentException("Tenant ID must not be null or whitespace.", nameof(tenantId));
        }
    }
}
