using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Strata.Core.Tenancy.Isolation;

[Flags]
public enum AccessPermission
{
    None = 0,
    Read = 1,
    Write = 2,
    Admin = 4
}

public sealed record CrossTenantGrant(
    string GrantId,
    string SourceTenantId,
    string TargetTenantId,
    string ResourcePattern,
    AccessPermission Permissions,
    DateTimeOffset ExpiresAtUtc);

public sealed record AccessDecision(
    bool IsAllowed,
    string CallerTenantId,
    string TargetTenantId,
    string Resource,
    AccessPermission RequestedPermission,
    string Reason,
    DateTimeOffset EvaluatedAtUtc);

public sealed class CrossTenantAccessBarrier
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, CrossTenantGrant> _grants = new(StringComparer.Ordinal);
    private readonly HashSet<(string Caller, string Target)> _denyPairs = new();
    private readonly List<AccessDecision> _auditLog = new();
    private bool _strictMode = true;
    private int _maxAuditEntries = 1000;

    public bool IsStrictMode
    {
        get
        {
            lock (_gate)
            {
                return _strictMode;
            }
        }
    }

    public void SetStrictMode(bool enabled)
    {
        lock (_gate)
        {
            _strictMode = enabled;
        }
    }

    public void SetMaxAuditEntries(int maxEntries)
    {
        if (maxEntries <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxEntries), "Audit capacity must be positive.");
        }

        lock (_gate)
        {
            _maxAuditEntries = maxEntries;
            TrimAuditLocked();
        }
    }

    public CrossTenantGrant GrantAccess(
        string sourceTenantId,
        string targetTenantId,
        string resourcePattern,
        AccessPermission permissions,
        DateTimeOffset expiresAtUtc)
    {
        var source = NormalizeToken(sourceTenantId, nameof(sourceTenantId));
        var target = NormalizeToken(targetTenantId, nameof(targetTenantId));
        var pattern = NormalizePattern(resourcePattern);

        if (permissions == AccessPermission.None)
        {
            throw new ArgumentException("At least one permission flag must be granted.", nameof(permissions));
        }

        var grantId = Guid.NewGuid().ToString("N");
        var grant = new CrossTenantGrant(grantId, source, target, pattern, permissions, expiresAtUtc);
        lock (_gate)
        {
            _grants[grantId] = grant;
        }

        return grant;
    }

    public bool RevokeGrant(string grantId)
    {
        if (string.IsNullOrWhiteSpace(grantId))
        {
            return false;
        }

        lock (_gate)
        {
            return _grants.Remove(grantId);
        }
    }

    public int RevokeAllGrantsForTenant(string tenantId)
    {
        var normalized = NormalizeToken(tenantId, nameof(tenantId));
        lock (_gate)
        {
            var ids = _grants.Values
                .Where(g => g.SourceTenantId == normalized || g.TargetTenantId == normalized)
                .Select(g => g.GrantId)
                .ToList();

            foreach (var id in ids)
            {
                _grants.Remove(id);
            }

            return ids.Count;
        }
    }

    public void AddDenyRule(string callerTenantId, string targetTenantId)
    {
        var caller = NormalizeToken(callerTenantId, nameof(callerTenantId));
        var target = NormalizeToken(targetTenantId, nameof(targetTenantId));
        lock (_gate)
        {
            _denyPairs.Add((caller, target));
        }
    }

    public bool RemoveDenyRule(string callerTenantId, string targetTenantId)
    {
        var caller = NormalizeToken(callerTenantId, nameof(callerTenantId));
        var target = NormalizeToken(targetTenantId, nameof(targetTenantId));
        lock (_gate)
        {
            return _denyPairs.Remove((caller, target));
        }
    }

    public int PruneExpiredGrants(DateTimeOffset nowUtc)
    {
        lock (_gate)
        {
            var expired = _grants.Values
                .Where(g => g.ExpiresAtUtc <= nowUtc)
                .Select(g => g.GrantId)
                .ToList();

            foreach (var id in expired)
            {
                _grants.Remove(id);
            }

            return expired.Count;
        }
    }

    public AccessDecision EvaluateAccess(
        string callerTenantId,
        string targetTenantId,
        string resource,
        AccessPermission requestedPermission,
        DateTimeOffset? nowUtc = null)
    {
        var caller = NormalizeToken(callerTenantId, nameof(callerTenantId));
        var target = NormalizeToken(targetTenantId, nameof(targetTenantId));
        var normalizedResource = NormalizePattern(resource);
        var evaluatedAt = nowUtc ?? DateTimeOffset.UtcNow;

        AccessDecision decision;
        lock (_gate)
        {
            if (caller == target)
            {
                decision = new AccessDecision(
                    true, caller, target, normalizedResource, requestedPermission, "Same-tenant access.", evaluatedAt);
            }
            else if (_denyPairs.Contains((caller, target)))
            {
                decision = new AccessDecision(
                    false, caller, target, normalizedResource, requestedPermission, "Explicit cross-tenant deny rule.", evaluatedAt);
            }
            else if (!_strictMode)
            {
                decision = new AccessDecision(
                    true, caller, target, normalizedResource, requestedPermission, "Strict mode disabled.", evaluatedAt);
            }
            else
            {
                var matched = _grants.Values.Any(g =>
                    g.SourceTenantId == caller &&
                    g.TargetTenantId == target &&
                    g.ExpiresAtUtc > evaluatedAt &&
                    (g.Permissions & requestedPermission) == requestedPermission &&
                    MatchesPattern(normalizedResource, g.ResourcePattern));

                decision = matched
                    ? new AccessDecision(
                        true, caller, target, normalizedResource, requestedPermission, "Authorized by active cross-tenant grant.", evaluatedAt)
                    : new AccessDecision(
                        false, caller, target, normalizedResource, requestedPermission, "Cross-tenant access denied by isolation barrier.", evaluatedAt);
            }

            _auditLog.Add(decision);
            TrimAuditLocked();
        }

        return decision;
    }

    public AccessDecision EnforceAccess(
        string callerTenantId,
        string targetTenantId,
        string resource,
        AccessPermission requestedPermission,
        DateTimeOffset? nowUtc = null)
    {
        var decision = EvaluateAccess(callerTenantId, targetTenantId, resource, requestedPermission, nowUtc);
        if (!decision.IsAllowed)
        {
            throw new UnauthorizedAccessException(decision.Reason);
        }

        return decision;
    }

    public IReadOnlyList<AccessDecision> GetAuditLog(string? tenantId = null, bool deniedOnly = false, int maxEntries = 100)
    {
        var filterTenant = tenantId is null ? null : NormalizeToken(tenantId, nameof(tenantId));
        lock (_gate)
        {
            return _auditLog
                .Where(d => !deniedOnly || !d.IsAllowed)
                .Where(d => filterTenant is null || d.CallerTenantId == filterTenant || d.TargetTenantId == filterTenant)
                .TakeLast(Math.Max(0, maxEntries))
                .ToList();
        }
    }

    public void ClearAuditLog()
    {
        lock (_gate)
        {
            _auditLog.Clear();
        }
    }

    public static bool MatchesPattern(string resource, string pattern)
    {
        if (string.Equals(pattern, "*", StringComparison.Ordinal))
        {
            return true;
        }

        if (pattern.EndsWith(".*", StringComparison.Ordinal))
        {
            var prefix = pattern[..^1];
            return resource.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }

        if (pattern.EndsWith('*'))
        {
            var prefix = pattern[..^1];
            return resource.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }

        return string.Equals(resource, pattern, StringComparison.OrdinalIgnoreCase);
    }

    private void TrimAuditLocked()
    {
        if (_auditLog.Count > _maxAuditEntries)
        {
            _auditLog.RemoveRange(0, _auditLog.Count - _maxAuditEntries);
        }
    }

    private static string NormalizeToken(string value, string paramName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("Value cannot be null or whitespace.", paramName);
        }

        return value.Trim().ToLowerInvariant();
    }

    private static string NormalizePattern(string pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            throw new ArgumentException("Resource or pattern cannot be null or whitespace.", nameof(pattern));
        }

        return pattern.Trim().ToLowerInvariant();
    }
}
