using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Strata.Core.Tenancy.Isolation;

public enum QuotaResource
{
    StorageBytes,
    TableCount,
    ActiveConnections,
    ConcurrentQueries,
    DailyRowsWritten
}

public sealed record QuotaLimit(long HardLimit, double SoftWarningRatio = 0.8, double BurstRatio = 0.0);

public sealed record QuotaCheckResult(
    bool Allowed,
    QuotaResource Resource,
    long CurrentUsage,
    long RequestedDelta,
    long EffectiveLimit,
    bool SoftLimitExceeded,
    string? Reason);

public sealed record TenantQuotaUsageSnapshot(
    string TenantId,
    IReadOnlyDictionary<QuotaResource, long> Usage,
    IReadOnlyDictionary<QuotaResource, long> Limits,
    IReadOnlySet<QuotaResource> SoftWarnings);

public sealed class PerTenantQuotaEnforcer
{
    private readonly Lock _gate = new();
    private readonly Dictionary<QuotaResource, QuotaLimit> _defaults = new();
    private readonly Dictionary<string, Dictionary<QuotaResource, QuotaLimit>> _tenantLimits =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Dictionary<QuotaResource, long>> _usage =
        new(StringComparer.OrdinalIgnoreCase);

    public void SetDefaultQuota(QuotaResource resource, QuotaLimit limit)
    {
        ValidateLimit(limit);
        lock (_gate)
        {
            _defaults[resource] = limit;
        }
    }

    public void SetQuota(string tenantId, QuotaResource resource, QuotaLimit limit)
    {
        var key = NormalizeTenantId(tenantId);
        ValidateLimit(limit);
        lock (_gate)
        {
            if (!_tenantLimits.TryGetValue(key, out var map))
            {
                map = new Dictionary<QuotaResource, QuotaLimit>();
                _tenantLimits[key] = map;
            }

            map[resource] = limit;
        }
    }

    public bool RemoveTenantQuotas(string tenantId)
    {
        var key = NormalizeTenantId(tenantId);
        lock (_gate)
        {
            var removedLimits = _tenantLimits.Remove(key);
            var removedUsage = _usage.Remove(key);
            return removedLimits || removedUsage;
        }
    }

    public QuotaCheckResult CheckQuota(string tenantId, QuotaResource resource, long delta)
    {
        var key = NormalizeTenantId(tenantId);
        if (delta < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(delta), "Quota delta must be non-negative.");
        }

        lock (_gate)
        {
            return EvaluateLocked(key, resource, delta);
        }
    }

    public bool TryConsume(string tenantId, QuotaResource resource, long delta, out QuotaCheckResult result)
    {
        var key = NormalizeTenantId(tenantId);
        if (delta < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(delta), "Quota delta must be non-negative.");
        }

        lock (_gate)
        {
            result = EvaluateLocked(key, resource, delta);
            if (!result.Allowed)
            {
                return false;
            }

            var tenantUsage = GetOrCreateUsageMap(key);
            tenantUsage[resource] = checked(result.CurrentUsage + delta);
            return true;
        }
    }

    public QuotaCheckResult Consume(string tenantId, QuotaResource resource, long delta)
    {
        if (!TryConsume(tenantId, resource, delta, out var result))
        {
            throw new InvalidOperationException(result.Reason ?? $"Quota exceeded for resource '{resource}'.");
        }

        return result;
    }

    public long Release(string tenantId, QuotaResource resource, long amount)
    {
        var key = NormalizeTenantId(tenantId);
        if (amount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(amount), "Release amount must be non-negative.");
        }

        lock (_gate)
        {
            var tenantUsage = GetOrCreateUsageMap(key);
            var current = tenantUsage.GetValueOrDefault(resource, 0L);
            var updated = Math.Max(0L, current - amount);
            tenantUsage[resource] = updated;
            return updated;
        }
    }

    public void ResetUsage(string tenantId, QuotaResource? resource = null)
    {
        var key = NormalizeTenantId(tenantId);
        lock (_gate)
        {
            if (!_usage.TryGetValue(key, out var tenantUsage))
            {
                return;
            }

            if (resource is null)
            {
                tenantUsage.Clear();
            }
            else
            {
                tenantUsage.Remove(resource.Value);
            }
        }
    }

    public long GetCurrentUsage(string tenantId, QuotaResource resource)
    {
        var key = NormalizeTenantId(tenantId);
        lock (_gate)
        {
            return _usage.TryGetValue(key, out var map) ? map.GetValueOrDefault(resource, 0L) : 0L;
        }
    }

    public long? GetEffectiveLimit(string tenantId, QuotaResource resource)
    {
        var key = NormalizeTenantId(tenantId);
        lock (_gate)
        {
            return TryResolveLimitLocked(key, resource, out var limit)
                ? ComputeEffectiveLimit(limit)
                : null;
        }
    }

    public TenantQuotaUsageSnapshot GetSnapshot(string tenantId)
    {
        var key = NormalizeTenantId(tenantId);
        lock (_gate)
        {
            var usageCopy = new Dictionary<QuotaResource, long>();
            var limitCopy = new Dictionary<QuotaResource, long>();
            var warnings = new HashSet<QuotaResource>();

            var currentMap = _usage.GetValueOrDefault(key);
            foreach (var resource in Enum.GetValues<QuotaResource>())
            {
                var current = currentMap?.GetValueOrDefault(resource, 0L) ?? 0L;
                usageCopy[resource] = current;

                if (TryResolveLimitLocked(key, resource, out var limit))
                {
                    var effective = ComputeEffectiveLimit(limit);
                    limitCopy[resource] = effective;
                    var softThreshold = (long)Math.Ceiling(limit.HardLimit * limit.SoftWarningRatio);
                    if (current >= softThreshold)
                    {
                        warnings.Add(resource);
                    }
                }
            }

            return new TenantQuotaUsageSnapshot(key, usageCopy, limitCopy, warnings);
        }
    }

    private QuotaCheckResult EvaluateLocked(string tenantKey, QuotaResource resource, long delta)
    {
        var current = _usage.TryGetValue(tenantKey, out var map) ? map.GetValueOrDefault(resource, 0L) : 0L;
        if (!TryResolveLimitLocked(tenantKey, resource, out var limit))
        {
            return new QuotaCheckResult(true, resource, current, delta, long.MaxValue, false, null);
        }

        var effectiveLimit = ComputeEffectiveLimit(limit);
        long projected;
        try
        {
            projected = checked(current + delta);
        }
        catch (OverflowException)
        {
            return new QuotaCheckResult(
                false,
                resource,
                current,
                delta,
                effectiveLimit,
                true,
                $"Tenant '{tenantKey}' request for {resource} overflows limit accounting.");
        }

        var softThreshold = (long)Math.Ceiling(limit.HardLimit * limit.SoftWarningRatio);
        var softExceeded = projected >= softThreshold;

        if (projected > effectiveLimit)
        {
            return new QuotaCheckResult(
                false,
                resource,
                current,
                delta,
                effectiveLimit,
                true,
                $"Tenant '{tenantKey}' exceeded {resource} quota ({projected}/{effectiveLimit}).");
        }

        var reason = softExceeded
            ? $"Tenant '{tenantKey}' crossed soft warning threshold for {resource} ({projected}/{limit.HardLimit})."
            : null;
        return new QuotaCheckResult(true, resource, current, delta, effectiveLimit, softExceeded, reason);
    }

    private bool TryResolveLimitLocked(string tenantKey, QuotaResource resource, out QuotaLimit limit)
    {
        if (_tenantLimits.TryGetValue(tenantKey, out var map) && map.TryGetValue(resource, out var specific))
        {
            limit = specific;
            return true;
        }

        if (_defaults.TryGetValue(resource, out var fallback))
        {
            limit = fallback;
            return true;
        }

        limit = new QuotaLimit(long.MaxValue);
        return false;
    }

    private Dictionary<QuotaResource, long> GetOrCreateUsageMap(string tenantKey)
    {
        if (!_usage.TryGetValue(tenantKey, out var map))
        {
            map = new Dictionary<QuotaResource, long>();
            _usage[tenantKey] = map;
        }

        return map;
    }

    private static long ComputeEffectiveLimit(QuotaLimit limit)
    {
        var burst = (long)Math.Floor(limit.HardLimit * limit.BurstRatio);
        return limit.HardLimit > long.MaxValue - burst ? long.MaxValue : limit.HardLimit + burst;
    }

    private static void ValidateLimit(QuotaLimit limit)
    {
        ArgumentNullException.ThrowIfNull(limit);
        if (limit.HardLimit < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), "HardLimit must be non-negative.");
        }

        if (limit.SoftWarningRatio is < 0.0 or > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), "SoftWarningRatio must be between 0.0 and 1.0.");
        }

        if (limit.BurstRatio is < 0.0 or > 5.0)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), "BurstRatio must be between 0.0 and 5.0.");
        }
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
