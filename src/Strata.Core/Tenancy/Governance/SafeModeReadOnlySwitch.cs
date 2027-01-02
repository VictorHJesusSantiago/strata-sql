using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Strata.Core.Tenancy.Governance;

public enum SqlCommandKind
{
    Select,
    Explain,
    Show,
    Insert,
    Update,
    Delete,
    Merge,
    Create,
    Alter,
    Drop,
    Truncate,
    Grant,
    Revoke,
    Set,
    Begin,
    Commit,
    Rollback
}

public enum SafeModeScope
{
    Global,
    Tenant
}

public sealed record SafeModeEvent(
    DateTimeOffset TimestampUtc,
    SafeModeScope Scope,
    string? TenantId,
    bool Enabled,
    string Actor,
    string Reason);

public sealed record SafeModeDecision(
    bool IsAllowed,
    SafeModeScope? BlockingScope,
    string Reason,
    bool BypassedByRole);

public sealed record SafeModeStatus(
    bool GlobalReadOnly,
    bool TenantReadOnly,
    bool EffectiveReadOnly,
    string? ActiveReason,
    DateTimeOffset? LastChangedUtc);

public sealed class SafeModeReadOnlySwitch
{
    private readonly Func<DateTimeOffset> _clock;
    private readonly Lock _gate = new();
    private readonly HashSet<string> _bypassRoles;
    private readonly Dictionary<string, (string Reason, DateTimeOffset ChangedUtc)> _tenantOverrides =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly List<SafeModeEvent> _auditLog = [];

    private bool _globalReadOnly;
    private string? _globalReason;
    private DateTimeOffset? _globalChangedUtc;

    public SafeModeReadOnlySwitch(
        IEnumerable<string>? bypassRoles = null,
        Func<DateTimeOffset>? clock = null)
    {
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _bypassRoles = new HashSet<string>(
            (bypassRoles ?? Array.Empty<string>()).Where(static r => !string.IsNullOrWhiteSpace(r)),
            StringComparer.OrdinalIgnoreCase);
    }

    public void AddBypassRole(string role)
    {
        ValidateRequiredText(role, nameof(role));
        lock (_gate)
        {
            _bypassRoles.Add(role.Trim());
        }
    }

    public bool RemoveBypassRole(string role)
    {
        ValidateRequiredText(role, nameof(role));
        lock (_gate)
        {
            return _bypassRoles.Remove(role.Trim());
        }
    }

    public void EnableGlobalSafeMode(string actor, string reason)
    {
        ValidateRequiredText(actor, nameof(actor));
        ValidateRequiredText(reason, nameof(reason));
        lock (_gate)
        {
            DateTimeOffset now = _clock();
            _globalReadOnly = true;
            _globalReason = reason;
            _globalChangedUtc = now;
            _auditLog.Add(new SafeModeEvent(now, SafeModeScope.Global, null, true, actor, reason));
        }
    }

    public void DisableGlobalSafeMode(string actor, string reason)
    {
        ValidateRequiredText(actor, nameof(actor));
        ValidateRequiredText(reason, nameof(reason));
        lock (_gate)
        {
            DateTimeOffset now = _clock();
            _globalReadOnly = false;
            _globalReason = null;
            _globalChangedUtc = now;
            _auditLog.Add(new SafeModeEvent(now, SafeModeScope.Global, null, false, actor, reason));
        }
    }

    public void EnableTenantSafeMode(string tenantId, string actor, string reason)
    {
        ValidateRequiredText(tenantId, nameof(tenantId));
        ValidateRequiredText(actor, nameof(actor));
        ValidateRequiredText(reason, nameof(reason));
        lock (_gate)
        {
            DateTimeOffset now = _clock();
            _tenantOverrides[tenantId] = (reason, now);
            _auditLog.Add(new SafeModeEvent(now, SafeModeScope.Tenant, tenantId, true, actor, reason));
        }
    }

    public void DisableTenantSafeMode(string tenantId, string actor, string reason)
    {
        ValidateRequiredText(tenantId, nameof(tenantId));
        ValidateRequiredText(actor, nameof(actor));
        ValidateRequiredText(reason, nameof(reason));
        lock (_gate)
        {
            DateTimeOffset now = _clock();
            _tenantOverrides.Remove(tenantId);
            _auditLog.Add(new SafeModeEvent(now, SafeModeScope.Tenant, tenantId, false, actor, reason));
        }
    }

    public static bool IsDdlCommand(SqlCommandKind kind) =>
        kind is SqlCommandKind.Create
            or SqlCommandKind.Alter
            or SqlCommandKind.Drop
            or SqlCommandKind.Truncate
            or SqlCommandKind.Grant
            or SqlCommandKind.Revoke;

    public static bool IsWriteCommand(SqlCommandKind kind) =>
        IsDdlCommand(kind) ||
        kind is SqlCommandKind.Insert
            or SqlCommandKind.Update
            or SqlCommandKind.Delete
            or SqlCommandKind.Merge;

    public SafeModeDecision Evaluate(
        string tenantId,
        SqlCommandKind commandKind,
        IReadOnlyCollection<string>? callerRoles = null)
    {
        ValidateRequiredText(tenantId, nameof(tenantId));
        if (!IsWriteCommand(commandKind))
        {
            return new SafeModeDecision(true, null, $"Read-only command '{commandKind}' is permitted.", false);
        }

        lock (_gate)
        {
            SafeModeScope? blockingScope = null;
            string? reason = null;

            if (_globalReadOnly)
            {
                blockingScope = SafeModeScope.Global;
                reason = _globalReason;
            }
            else if (_tenantOverrides.TryGetValue(tenantId, out (string Reason, DateTimeOffset ChangedUtc) entry))
            {
                blockingScope = SafeModeScope.Tenant;
                reason = entry.Reason;
            }

            if (blockingScope is null)
            {
                return new SafeModeDecision(true, null, "Safe mode is not active.", false);
            }

            if (callerRoles is not null && callerRoles.Any(role => _bypassRoles.Contains(role)))
            {
                return new SafeModeDecision(
                    true,
                    blockingScope,
                    $"Write command '{commandKind}' bypassed {blockingScope} safe mode via privileged role.",
                    true);
            }

            return new SafeModeDecision(
                false,
                blockingScope,
                $"Command '{commandKind}' blocked by {blockingScope} safe mode: {reason}",
                false);
        }
    }

    public SafeModeStatus GetStatus(string tenantId)
    {
        ValidateRequiredText(tenantId, nameof(tenantId));
        lock (_gate)
        {
            bool tenantActive = _tenantOverrides.TryGetValue(
                tenantId,
                out (string Reason, DateTimeOffset ChangedUtc) tenantEntry);

            if (_globalReadOnly)
            {
                return new SafeModeStatus(true, tenantActive, true, _globalReason, _globalChangedUtc);
            }

            if (tenantActive)
            {
                return new SafeModeStatus(false, true, true, tenantEntry.Reason, tenantEntry.ChangedUtc);
            }

            return new SafeModeStatus(false, false, false, null, _globalChangedUtc);
        }
    }

    public IReadOnlyList<SafeModeEvent> GetAuditLog(string? tenantId = null, int maxEntries = 100)
    {
        if (maxEntries <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxEntries), "maxEntries must be positive.");
        }

        lock (_gate)
        {
            IEnumerable<SafeModeEvent> query = tenantId is null
                ? _auditLog
                : _auditLog.Where(e => e.Scope == SafeModeScope.Global ||
                                       string.Equals(e.TenantId, tenantId, StringComparison.OrdinalIgnoreCase));
            return query.TakeLast(maxEntries).ToList();
        }
    }

    private static void ValidateRequiredText(string value, string paramName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("Value must not be null or whitespace.", paramName);
        }
    }
}
