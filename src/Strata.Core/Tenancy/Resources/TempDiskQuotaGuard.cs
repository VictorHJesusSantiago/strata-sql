using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Strata.Core.Tenancy.Resources;

public sealed record TempDiskQuota(
    string TenantId,
    long SoftLimitBytes,
    long HardLimitBytes,
    int MaxActiveFiles);

public sealed record TempFileLease(
    string LeaseId,
    string TenantId,
    long ReservedBytes,
    string Purpose,
    bool IsSoftLimitExceeded);

public sealed record TempDiskUsageSnapshot(
    string TenantId,
    long ReservedBytes,
    int ActiveFiles,
    long SoftLimitBytes,
    long HardLimitBytes,
    long PeakReservedBytes);

public sealed class TempDiskQuotaExceededException : InvalidOperationException
{
    public TempDiskQuotaExceededException(string tenantId, long requestedBytes, long availableBytes, string message)
        : base(message)
    {
        TenantId = tenantId;
        RequestedBytes = requestedBytes;
        AvailableBytes = availableBytes;
    }

    public string TenantId { get; }
    public long RequestedBytes { get; }
    public long AvailableBytes { get; }
}

public sealed class TempDiskQuotaGuard
{
    private sealed class TenantUsage
    {
        public required TempDiskQuota Quota { get; set; }
        public long ReservedBytes { get; set; }
        public int ActiveFiles { get; set; }
        public long PeakReservedBytes { get; set; }
    }

    private sealed class LeaseEntry
    {
        public required string LeaseId { get; init; }
        public required string TenantId { get; init; }
        public required string Purpose { get; init; }
        public long ReservedBytes { get; set; }
    }

    private readonly Lock _gate = new();
    private readonly long _globalLimitBytes;
    private readonly Dictionary<string, TenantUsage> _tenants = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LeaseEntry> _leases = new(StringComparer.Ordinal);
    private long _globalReservedBytes;
    private long _nextLeaseSequence;

    public TempDiskQuotaGuard(long globalLimitBytes)
    {
        if (globalLimitBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(globalLimitBytes), "Global temp disk limit must be positive.");
        }

        _globalLimitBytes = globalLimitBytes;
    }

    public long GlobalReservedBytes
    {
        get
        {
            lock (_gate)
            {
                return _globalReservedBytes;
            }
        }
    }

    public long GlobalAvailableBytes
    {
        get
        {
            lock (_gate)
            {
                return _globalLimitBytes - _globalReservedBytes;
            }
        }
    }

    public void SetQuota(TempDiskQuota quota)
    {
        ArgumentNullException.ThrowIfNull(quota);
        ArgumentException.ThrowIfNullOrWhiteSpace(quota.TenantId);
        if (quota.SoftLimitBytes < 0 || quota.HardLimitBytes <= 0 || quota.SoftLimitBytes > quota.HardLimitBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(quota), "Quota limits must satisfy 0 <= soft <= hard and hard > 0.");
        }

        if (quota.HardLimitBytes > _globalLimitBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(quota), "Tenant hard limit cannot exceed global limit.");
        }

        if (quota.MaxActiveFiles <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(quota), "MaxActiveFiles must be positive.");
        }

        lock (_gate)
        {
            if (_tenants.TryGetValue(quota.TenantId, out TenantUsage? existing))
            {
                existing.Quota = quota;
                return;
            }

            _tenants[quota.TenantId] = new TenantUsage { Quota = quota };
        }
    }

    public bool RemoveQuota(string tenantId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        lock (_gate)
        {
            if (!_tenants.TryGetValue(tenantId, out TenantUsage? usage))
            {
                return false;
            }

            if (usage.ActiveFiles > 0)
            {
                throw new InvalidOperationException($"Cannot remove quota for tenant '{tenantId}' with {usage.ActiveFiles} active leases.");
            }

            return _tenants.Remove(tenantId);
        }
    }

    public TempFileLease Reserve(string tenantId, long bytes, string purpose = "spill")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(purpose);
        if (bytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(bytes), "Reservation size cannot be negative.");
        }

        lock (_gate)
        {
            return ReserveInternal(tenantId, bytes, purpose);
        }
    }

    public bool TryReserve(string tenantId, long bytes, out TempFileLease? lease, string purpose = "spill")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(purpose);
        if (bytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(bytes), "Reservation size cannot be negative.");
        }

        lock (_gate)
        {
            if (!_tenants.TryGetValue(tenantId, out TenantUsage? usage))
            {
                throw new KeyNotFoundException($"Tenant '{tenantId}' does not have a temp disk quota.");
            }

            long tenantAvailable = usage.Quota.HardLimitBytes - usage.ReservedBytes;
            long globalAvailable = _globalLimitBytes - _globalReservedBytes;
            if (usage.ActiveFiles >= usage.Quota.MaxActiveFiles || bytes > tenantAvailable || bytes > globalAvailable)
            {
                lease = null;
                return false;
            }

            lease = ReserveInternal(tenantId, bytes, purpose);
            return true;
        }
    }

    public TempFileLease Expand(string leaseId, long additionalBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(leaseId);
        if (additionalBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(additionalBytes), "Additional bytes must be positive.");
        }

        lock (_gate)
        {
            if (!_leases.TryGetValue(leaseId, out LeaseEntry? entry))
            {
                throw new KeyNotFoundException($"Temp disk lease '{leaseId}' was not found.");
            }

            TenantUsage usage = _tenants[entry.TenantId];
            ValidateCapacity(usage, additionalBytes);

            entry.ReservedBytes += additionalBytes;
            usage.ReservedBytes += additionalBytes;
            _globalReservedBytes += additionalBytes;
            if (usage.ReservedBytes > usage.PeakReservedBytes)
            {
                usage.PeakReservedBytes = usage.ReservedBytes;
            }

            return new TempFileLease(
                entry.LeaseId,
                entry.TenantId,
                entry.ReservedBytes,
                entry.Purpose,
                usage.ReservedBytes > usage.Quota.SoftLimitBytes);
        }
    }

    public TempFileLease Shrink(string leaseId, long releaseBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(leaseId);
        if (releaseBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(releaseBytes), "Release bytes must be positive.");
        }

        lock (_gate)
        {
            if (!_leases.TryGetValue(leaseId, out LeaseEntry? entry))
            {
                throw new KeyNotFoundException($"Temp disk lease '{leaseId}' was not found.");
            }

            if (releaseBytes > entry.ReservedBytes)
            {
                throw new InvalidOperationException($"Cannot release {releaseBytes} bytes from lease '{leaseId}' holding {entry.ReservedBytes} bytes.");
            }

            TenantUsage usage = _tenants[entry.TenantId];
            entry.ReservedBytes -= releaseBytes;
            usage.ReservedBytes -= releaseBytes;
            _globalReservedBytes -= releaseBytes;

            return new TempFileLease(
                entry.LeaseId,
                entry.TenantId,
                entry.ReservedBytes,
                entry.Purpose,
                usage.ReservedBytes > usage.Quota.SoftLimitBytes);
        }
    }

    public bool Release(string leaseId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(leaseId);
        lock (_gate)
        {
            if (!_leases.Remove(leaseId, out LeaseEntry? entry))
            {
                return false;
            }

            TenantUsage usage = _tenants[entry.TenantId];
            usage.ReservedBytes -= entry.ReservedBytes;
            usage.ActiveFiles--;
            _globalReservedBytes -= entry.ReservedBytes;
            return true;
        }
    }

    public TempDiskUsageSnapshot GetSnapshot(string tenantId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        lock (_gate)
        {
            if (!_tenants.TryGetValue(tenantId, out TenantUsage? usage))
            {
                throw new KeyNotFoundException($"Tenant '{tenantId}' does not have a temp disk quota.");
            }

            return new TempDiskUsageSnapshot(
                tenantId,
                usage.ReservedBytes,
                usage.ActiveFiles,
                usage.Quota.SoftLimitBytes,
                usage.Quota.HardLimitBytes,
                usage.PeakReservedBytes);
        }
    }

    public IReadOnlyList<TempFileLease> GetActiveLeases(string tenantId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        lock (_gate)
        {
            if (!_tenants.TryGetValue(tenantId, out TenantUsage? usage))
            {
                throw new KeyNotFoundException($"Tenant '{tenantId}' does not have a temp disk quota.");
            }

            bool softExceeded = usage.ReservedBytes > usage.Quota.SoftLimitBytes;
            return _leases.Values
                .Where(l => string.Equals(l.TenantId, tenantId, StringComparison.Ordinal))
                .Select(l => new TempFileLease(l.LeaseId, l.TenantId, l.ReservedBytes, l.Purpose, softExceeded))
                .ToList();
        }
    }

    private TempFileLease ReserveInternal(string tenantId, long bytes, string purpose)
    {
        if (!_tenants.TryGetValue(tenantId, out TenantUsage? usage))
        {
            throw new KeyNotFoundException($"Tenant '{tenantId}' does not have a temp disk quota.");
        }

        if (usage.ActiveFiles >= usage.Quota.MaxActiveFiles)
        {
            throw new TempDiskQuotaExceededException(
                tenantId,
                bytes,
                0,
                $"Tenant '{tenantId}' reached max active temp files ({usage.Quota.MaxActiveFiles}).");
        }

        ValidateCapacity(usage, bytes);

        string leaseId = $"tmp-{++_nextLeaseSequence}";
        var entry = new LeaseEntry
        {
            LeaseId = leaseId,
            TenantId = tenantId,
            Purpose = purpose,
            ReservedBytes = bytes
        };

        _leases[leaseId] = entry;
        usage.ReservedBytes += bytes;
        usage.ActiveFiles++;
        _globalReservedBytes += bytes;
        if (usage.ReservedBytes > usage.PeakReservedBytes)
        {
            usage.PeakReservedBytes = usage.ReservedBytes;
        }

        return new TempFileLease(
            leaseId,
            tenantId,
            bytes,
            purpose,
            usage.ReservedBytes > usage.Quota.SoftLimitBytes);
    }

    private void ValidateCapacity(TenantUsage usage, long additionalBytes)
    {
        long tenantAvailable = usage.Quota.HardLimitBytes - usage.ReservedBytes;
        if (additionalBytes > tenantAvailable)
        {
            throw new TempDiskQuotaExceededException(
                usage.Quota.TenantId,
                additionalBytes,
                tenantAvailable,
                $"Tenant '{usage.Quota.TenantId}' temp disk quota exceeded.");
        }

        long globalAvailable = _globalLimitBytes - _globalReservedBytes;
        if (additionalBytes > globalAvailable)
        {
            throw new TempDiskQuotaExceededException(
                usage.Quota.TenantId,
                additionalBytes,
                globalAvailable,
                "Global temp disk pool capacity exceeded.");
        }
    }
}
