using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Strata.Core.Tenancy.Resources;

public sealed record IoBucketConfig(
    string TenantId,
    long BytesPerSecond,
    long BurstBytes,
    long IopsPerSecond,
    long BurstIops);

public sealed record IoPermitResult(
    bool Granted,
    long GrantedBytes,
    long RetryAfterMs,
    string Reason);

public sealed record IoTenantStats(
    string TenantId,
    double AvailableBytes,
    double AvailableIops,
    long TotalGrantedBytes,
    long TotalRejectedRequests,
    long TotalOperations);

public sealed class IoBandwidthShaper
{
    private sealed class TenantBucket
    {
        public required IoBucketConfig Config { get; set; }
        public double ByteTokens { get; set; }
        public double IopTokens { get; set; }
        public long LastRefillMs { get; set; }
        public long TotalGrantedBytes { get; set; }
        public long TotalRejectedRequests { get; set; }
        public long TotalOperations { get; set; }
    }

    private readonly Lock _gate = new();
    private readonly Func<long> _clockMs;
    private readonly Dictionary<string, TenantBucket> _tenants = new(StringComparer.Ordinal);
    private long _globalBytesPerSecond;
    private long _globalBurstBytes;
    private double _globalByteTokens;
    private long _globalLastRefillMs;

    public IoBandwidthShaper(long globalBytesPerSecond, long globalBurstBytes, Func<long>? clockMs = null)
    {
        if (globalBytesPerSecond <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(globalBytesPerSecond), "Global bytes/sec must be positive.");
        }

        if (globalBurstBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(globalBurstBytes), "Global burst bytes must be positive.");
        }

        _globalBytesPerSecond = globalBytesPerSecond;
        _globalBurstBytes = globalBurstBytes;
        _clockMs = clockMs ?? (static () => Environment.TickCount64);
        _globalByteTokens = globalBurstBytes;
        _globalLastRefillMs = _clockMs();
    }

    public double GlobalAvailableBytes
    {
        get
        {
            lock (_gate)
            {
                RefillGlobal(_clockMs());
                return _globalByteTokens;
            }
        }
    }

    public void UpdateGlobalLimit(long globalBytesPerSecond, long globalBurstBytes)
    {
        if (globalBytesPerSecond <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(globalBytesPerSecond), "Global bytes/sec must be positive.");
        }

        if (globalBurstBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(globalBurstBytes), "Global burst bytes must be positive.");
        }

        lock (_gate)
        {
            RefillGlobal(_clockMs());
            _globalBytesPerSecond = globalBytesPerSecond;
            _globalBurstBytes = globalBurstBytes;
            _globalByteTokens = Math.Min(_globalByteTokens, globalBurstBytes);
        }
    }

    public void ConfigureTenant(IoBucketConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentException.ThrowIfNullOrWhiteSpace(config.TenantId);
        if (config.BytesPerSecond <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(config), "Tenant BytesPerSecond must be positive.");
        }

        if (config.BurstBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(config), "Tenant BurstBytes must be positive.");
        }

        if (config.IopsPerSecond <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(config), "Tenant IopsPerSecond must be positive.");
        }

        if (config.BurstIops <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(config), "Tenant BurstIops must be positive.");
        }

        lock (_gate)
        {
            long now = _clockMs();
            if (_tenants.TryGetValue(config.TenantId, out TenantBucket? existing))
            {
                RefillTenant(existing, now);
                existing.Config = config;
                existing.ByteTokens = Math.Min(existing.ByteTokens, config.BurstBytes);
                existing.IopTokens = Math.Min(existing.IopTokens, config.BurstIops);
                return;
            }

            _tenants[config.TenantId] = new TenantBucket
            {
                Config = config,
                ByteTokens = config.BurstBytes,
                IopTokens = config.BurstIops,
                LastRefillMs = now
            };
        }
    }

    public bool RemoveTenant(string tenantId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        lock (_gate)
        {
            return _tenants.Remove(tenantId);
        }
    }

    public IoPermitResult TryAcquire(string tenantId, long bytes, int operations = 1)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        if (bytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(bytes), "Bytes cannot be negative.");
        }

        if (operations <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(operations), "Operations must be positive.");
        }

        lock (_gate)
        {
            if (!_tenants.TryGetValue(tenantId, out TenantBucket? bucket))
            {
                throw new KeyNotFoundException($"Tenant '{tenantId}' is not configured.");
            }

            long now = _clockMs();
            RefillGlobal(now);
            RefillTenant(bucket, now);

            long tenantByteWait = bytes > bucket.ByteTokens
                ? ComputeWaitMs(bytes - bucket.ByteTokens, bucket.Config.BytesPerSecond)
                : 0;
            long tenantIopWait = operations > bucket.IopTokens
                ? ComputeWaitMs(operations - bucket.IopTokens, bucket.Config.IopsPerSecond)
                : 0;
            long globalByteWait = bytes > _globalByteTokens
                ? ComputeWaitMs(bytes - _globalByteTokens, _globalBytesPerSecond)
                : 0;

            if (tenantByteWait > 0 || tenantIopWait > 0 || globalByteWait > 0)
            {
                bucket.TotalRejectedRequests++;
                long maxWait = Math.Max(tenantByteWait, Math.Max(tenantIopWait, globalByteWait));
                string reason = globalByteWait >= tenantByteWait && globalByteWait >= tenantIopWait
                    ? "global_bandwidth_exhausted"
                    : tenantByteWait >= tenantIopWait
                        ? "tenant_bandwidth_exhausted"
                        : "tenant_iops_exhausted";
                return new IoPermitResult(false, 0, maxWait, reason);
            }

            bucket.ByteTokens -= bytes;
            bucket.IopTokens -= operations;
            _globalByteTokens -= bytes;
            bucket.TotalGrantedBytes += bytes;
            bucket.TotalOperations += operations;

            return new IoPermitResult(true, bytes, 0, "granted");
        }
    }

    public IoTenantStats GetStats(string tenantId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        lock (_gate)
        {
            if (!_tenants.TryGetValue(tenantId, out TenantBucket? bucket))
            {
                throw new KeyNotFoundException($"Tenant '{tenantId}' is not configured.");
            }

            RefillTenant(bucket, _clockMs());
            return ToStats(bucket);
        }
    }

    public IReadOnlyList<IoTenantStats> GetAllStats()
    {
        lock (_gate)
        {
            long now = _clockMs();
            var list = new List<IoTenantStats>(_tenants.Count);
            foreach (TenantBucket bucket in _tenants.Values.OrderBy(static b => b.Config.TenantId, StringComparer.Ordinal))
            {
                RefillTenant(bucket, now);
                list.Add(ToStats(bucket));
            }

            return list;
        }
    }

    private void RefillGlobal(long nowMs)
    {
        long elapsed = Math.Max(0, nowMs - _globalLastRefillMs);
        if (elapsed == 0)
        {
            return;
        }

        _globalByteTokens = RefillTokens(_globalByteTokens, _globalBytesPerSecond, _globalBurstBytes, elapsed);
        _globalLastRefillMs = nowMs;
    }

    private static void RefillTenant(TenantBucket bucket, long nowMs)
    {
        long elapsed = Math.Max(0, nowMs - bucket.LastRefillMs);
        if (elapsed == 0)
        {
            return;
        }

        bucket.ByteTokens = RefillTokens(bucket.ByteTokens, bucket.Config.BytesPerSecond, bucket.Config.BurstBytes, elapsed);
        bucket.IopTokens = RefillTokens(bucket.IopTokens, bucket.Config.IopsPerSecond, bucket.Config.BurstIops, elapsed);
        bucket.LastRefillMs = nowMs;
    }

    private static double RefillTokens(double current, long ratePerSecond, long burst, long elapsedMs)
    {
        double added = ratePerSecond * (elapsedMs / 1000.0);
        return Math.Min(burst, current + added);
    }

    private static long ComputeWaitMs(double missingTokens, long ratePerSecond)
    {
        double waitMs = (missingTokens / ratePerSecond) * 1000.0;
        return Math.Max(1, (long)Math.Ceiling(waitMs));
    }

    private static IoTenantStats ToStats(TenantBucket bucket) =>
        new(
            bucket.Config.TenantId,
            bucket.ByteTokens,
            bucket.IopTokens,
            bucket.TotalGrantedBytes,
            bucket.TotalRejectedRequests,
            bucket.TotalOperations);
}
