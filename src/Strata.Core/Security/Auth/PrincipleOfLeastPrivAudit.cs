using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Security.Auth;

public enum AuditSeverity
{
    Info = 0,
    Warning = 1,
    Critical = 2
}

public sealed record PrincipalPrivilegeAssignment(
    string PrincipalId,
    IReadOnlyCollection<string> GrantedPermissions,
    IReadOnlyCollection<string> ObservedPermissions,
    DateTimeOffset? LastUsedUtc,
    bool IsServiceAccount = false);

public sealed record PrivilegeAuditFinding(
    string PrincipalId,
    string RuleCode,
    AuditSeverity Severity,
    string Description,
    IReadOnlyCollection<string> AffectedPermissions);

public sealed record PrivilegeAuditReport(
    DateTimeOffset GeneratedAt,
    int PrincipalsEvaluated,
    IReadOnlyList<PrivilegeAuditFinding> Findings,
    int TotalUnusedPermissions,
    int HighPrivilegePrincipalCount);

public sealed class PrincipleOfLeastPrivAudit
{
    public const string RuleWildcardPermission = "POLP001";
    public const string RuleExcessiveUnusedPermissions = "POLP002";
    public const string RuleOverPrivilegedRole = "POLP003";
    public const string RuleStalePrincipal = "POLP004";
    public const string RuleAdminWithoutObservation = "POLP005";

    private static readonly string[] DefaultSensitivePermissions =
    [
        "admin",
        "root",
        "grant",
        "drop",
        "delete_all",
        "manage_roles"
    ];

    private readonly int _maxDirectPermissions;
    private readonly TimeSpan _staleThreshold;
    private readonly HashSet<string> _sensitivePermissions;

    public PrincipleOfLeastPrivAudit(
        int maxDirectPermissions = 15,
        TimeSpan? staleThreshold = null,
        IEnumerable<string>? sensitivePermissions = null)
    {
        if (maxDirectPermissions <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxDirectPermissions),
                maxDirectPermissions,
                "maxDirectPermissions must be positive.");
        }

        TimeSpan effectiveThreshold = staleThreshold ?? TimeSpan.FromDays(90);
        if (effectiveThreshold <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(staleThreshold),
                effectiveThreshold,
                "staleThreshold must be positive.");
        }

        _maxDirectPermissions = maxDirectPermissions;
        _staleThreshold = effectiveThreshold;
        _sensitivePermissions = new HashSet<string>(
            sensitivePermissions ?? DefaultSensitivePermissions,
            StringComparer.OrdinalIgnoreCase);
    }

    public PrivilegeAuditReport Audit(
        IEnumerable<PrincipalPrivilegeAssignment> assignments,
        DateTimeOffset? now = null)
    {
        ArgumentNullException.ThrowIfNull(assignments);

        DateTimeOffset currentTime = now ?? DateTimeOffset.UtcNow;
        List<PrivilegeAuditFinding> findings = [];
        int evaluated = 0;
        int totalUnused = 0;
        int highPrivilegeCount = 0;

        foreach (PrincipalPrivilegeAssignment assignment in assignments)
        {
            ArgumentNullException.ThrowIfNull(assignment);
            evaluated++;

            HashSet<string> granted = NormalizePermissions(assignment.GrantedPermissions);
            HashSet<string> observed = NormalizePermissions(assignment.ObservedPermissions);

            if (granted.Count > _maxDirectPermissions || granted.Any(IsWildcardPermission))
            {
                highPrivilegeCount++;
            }

            string[] unused = granted
                .Except(observed, StringComparer.OrdinalIgnoreCase)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            totalUnused += unused.Length;
            findings.AddRange(EvaluateAssignment(assignment, granted, observed, unused, currentTime));
        }

        PrivilegeAuditFinding[] sorted = findings
            .OrderByDescending(f => f.Severity)
            .ThenBy(f => f.PrincipalId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(f => f.RuleCode, StringComparer.Ordinal)
            .ToArray();

        return new PrivilegeAuditReport(
            currentTime,
            evaluated,
            sorted,
            totalUnused,
            highPrivilegeCount);
    }

    public IReadOnlyList<PrivilegeAuditFinding> AuditSingle(
        PrincipalPrivilegeAssignment assignment,
        DateTimeOffset? now = null)
    {
        ArgumentNullException.ThrowIfNull(assignment);

        DateTimeOffset currentTime = now ?? DateTimeOffset.UtcNow;
        HashSet<string> granted = NormalizePermissions(assignment.GrantedPermissions);
        HashSet<string> observed = NormalizePermissions(assignment.ObservedPermissions);
        string[] unused = granted
            .Except(observed, StringComparer.OrdinalIgnoreCase)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return EvaluateAssignment(assignment, granted, observed, unused, currentTime);
    }

    public static IReadOnlyDictionary<AuditSeverity, int> SummarizeBySeverity(PrivilegeAuditReport report)
    {
        ArgumentNullException.ThrowIfNull(report);

        Dictionary<AuditSeverity, int> summary = new()
        {
            [AuditSeverity.Info] = 0,
            [AuditSeverity.Warning] = 0,
            [AuditSeverity.Critical] = 0
        };

        foreach (PrivilegeAuditFinding finding in report.Findings)
        {
            summary[finding.Severity] = summary.GetValueOrDefault(finding.Severity) + 1;
        }

        return summary;
    }

    public static IReadOnlyCollection<string> GetRemediationPermissions(PrincipalPrivilegeAssignment assignment)
    {
        ArgumentNullException.ThrowIfNull(assignment);

        HashSet<string> granted = NormalizePermissions(assignment.GrantedPermissions);
        HashSet<string> observed = NormalizePermissions(assignment.ObservedPermissions);

        return granted
            .Intersect(observed, StringComparer.OrdinalIgnoreCase)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static double CalculateExcessRatio(PrincipalPrivilegeAssignment assignment)
    {
        ArgumentNullException.ThrowIfNull(assignment);

        HashSet<string> granted = NormalizePermissions(assignment.GrantedPermissions);
        if (granted.Count == 0)
        {
            return 0.0;
        }

        HashSet<string> observed = NormalizePermissions(assignment.ObservedPermissions);
        int unusedCount = granted.Count(p => !observed.Contains(p));
        return (double)unusedCount / granted.Count;
    }

    private List<PrivilegeAuditFinding> EvaluateAssignment(
        PrincipalPrivilegeAssignment assignment,
        HashSet<string> granted,
        HashSet<string> observed,
        string[] unused,
        DateTimeOffset currentTime)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(assignment.PrincipalId);

        List<PrivilegeAuditFinding> findings = [];
        string principalId = assignment.PrincipalId.Trim();

        string[] wildcards = granted
            .Where(IsWildcardPermission)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (wildcards.Length > 0)
        {
            findings.Add(new PrivilegeAuditFinding(
                principalId,
                RuleWildcardPermission,
                AuditSeverity.Critical,
                $"Principal holds {wildcards.Length} wildcard permission grant(s).",
                wildcards));
        }

        if (unused.Length > 0)
        {
            double ratio = (double)unused.Length / granted.Count;
            AuditSeverity severity = ratio >= 0.75 && unused.Length >= 3
                ? AuditSeverity.Critical
                : AuditSeverity.Warning;

            findings.Add(new PrivilegeAuditFinding(
                principalId,
                RuleExcessiveUnusedPermissions,
                severity,
                $"Principal has {unused.Length} unused permission(s) ({ratio:P0} of granted).",
                unused));
        }

        if (granted.Count > _maxDirectPermissions)
        {
            findings.Add(new PrivilegeAuditFinding(
                principalId,
                RuleOverPrivilegedRole,
                AuditSeverity.Warning,
                $"Principal holds {granted.Count} permissions, exceeding threshold of {_maxDirectPermissions}.",
                granted.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToArray()));
        }

        if (granted.Count > 0 && assignment.LastUsedUtc is DateTimeOffset lastUsed)
        {
            TimeSpan idle = currentTime - lastUsed;
            if (idle >= _staleThreshold)
            {
                AuditSeverity severity = assignment.IsServiceAccount || idle >= _staleThreshold * 2
                    ? AuditSeverity.Critical
                    : AuditSeverity.Warning;

                findings.Add(new PrivilegeAuditFinding(
                    principalId,
                    RuleStalePrincipal,
                    severity,
                    $"Principal has been idle for {(int)idle.TotalDays} day(s) with active permissions.",
                    granted.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToArray()));
            }
        }

        string[] unobservedAdmin = granted
            .Where(p => _sensitivePermissions.Contains(p) && !observed.Contains(p))
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (unobservedAdmin.Length > 0)
        {
            findings.Add(new PrivilegeAuditFinding(
                principalId,
                RuleAdminWithoutObservation,
                AuditSeverity.Critical,
                $"Principal holds {unobservedAdmin.Length} sensitive permission(s) with no observed usage.",
                unobservedAdmin));
        }

        return findings;
    }

    private static bool IsWildcardPermission(string permission)
    {
        return string.Equals(permission, "*", StringComparison.Ordinal) ||
               permission.EndsWith(".*", StringComparison.Ordinal);
    }

    private static HashSet<string> NormalizePermissions(IReadOnlyCollection<string>? permissions)
    {
        HashSet<string> result = new(StringComparer.OrdinalIgnoreCase);
        if (permissions is null)
        {
            return result;
        }

        foreach (string permission in permissions)
        {
            if (!string.IsNullOrWhiteSpace(permission))
            {
                result.Add(permission.Trim());
            }
        }

        return result;
    }
}
