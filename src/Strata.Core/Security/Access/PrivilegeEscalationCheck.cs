using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Security.Access;

public enum EscalationSeverity
{
    Low = 1,
    Medium = 2,
    High = 3,
    Critical = 4
}

public sealed record RoleEdge(
    string Member,
    string GrantedRole,
    bool IsAdminOption = false);

public sealed record ObjectPermissionGrant(
    string Grantee,
    string ObjectName,
    ObjectPrivilege Privilege,
    bool IsSecurityDefiner = false);

public sealed record EscalationFinding(
    EscalationSeverity Severity,
    string Code,
    string Principal,
    string Target,
    IReadOnlyList<string> Path,
    string Description);

public sealed record EscalationReport(
    IReadOnlyList<EscalationFinding> Findings,
    bool HasCritical,
    bool HasHigh,
    int TotalFindings,
    IReadOnlyDictionary<EscalationSeverity, int> CountsBySeverity);

public sealed class PrivilegeEscalationCheck
{
    private readonly HashSet<string> _privilegedRoles = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _knownPrincipals = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<RoleEdge> _roleEdges = new();
    private readonly List<ObjectPermissionGrant> _objectGrants = new();

    public void RegisterPrivilegedRole(string roleName)
    {
        string normalized = Normalize(roleName, nameof(roleName));
        _privilegedRoles.Add(normalized);
        _knownPrincipals.Add(normalized);
    }

    public void AddRoleMembership(string member, string grantedRole, bool isAdminOption = false)
    {
        string normMember = Normalize(member, nameof(member));
        string normRole = Normalize(grantedRole, nameof(grantedRole));
        _knownPrincipals.Add(normMember);
        _knownPrincipals.Add(normRole);
        _roleEdges.Add(new RoleEdge(normMember, normRole, isAdminOption));
    }

    public void AddObjectGrant(
        string grantee,
        string objectName,
        ObjectPrivilege privilege,
        bool isSecurityDefiner = false)
    {
        string normGrantee = Normalize(grantee, nameof(grantee));
        string normObject = Normalize(objectName, nameof(objectName));
        _knownPrincipals.Add(normGrantee);
        _objectGrants.Add(new ObjectPermissionGrant(normGrantee, normObject, privilege, isSecurityDefiner));
    }

    public bool CanReachRole(string startPrincipal, string targetRole)
    {
        return FindShortestEscalationPath(startPrincipal, targetRole).Count > 0;
    }

    public IReadOnlyList<string> FindShortestEscalationPath(string startPrincipal, string targetRole)
    {
        string start = Normalize(startPrincipal, nameof(startPrincipal));
        string target = Normalize(targetRole, nameof(targetRole));

        if (string.Equals(start, target, StringComparison.OrdinalIgnoreCase))
        {
            return new[] { start };
        }

        Queue<List<string>> queue = new();
        HashSet<string> visited = new(StringComparer.OrdinalIgnoreCase) { start };
        queue.Enqueue(new List<string> { start });

        while (queue.Count > 0)
        {
            List<string> currentPath = queue.Dequeue();
            string currentNode = currentPath[^1];

            foreach (RoleEdge edge in _roleEdges.Where(e => string.Equals(e.Member, currentNode, StringComparison.OrdinalIgnoreCase)))
            {
                if (string.Equals(edge.GrantedRole, target, StringComparison.OrdinalIgnoreCase))
                {
                    List<string> found = new(currentPath) { edge.GrantedRole };
                    return found;
                }

                if (visited.Add(edge.GrantedRole))
                {
                    List<string> next = new(currentPath) { edge.GrantedRole };
                    queue.Enqueue(next);
                }
            }
        }

        return Array.Empty<string>();
    }

    public EscalationReport Analyze(string? focusPrincipal = null)
    {
        string? normalizedFocus = string.IsNullOrWhiteSpace(focusPrincipal)
            ? null
            : Normalize(focusPrincipal, nameof(focusPrincipal));

        List<EscalationFinding> findings = new();
        DetectPrivilegedRoleReachability(normalizedFocus, findings);
        DetectAdminOptionExposure(normalizedFocus, findings);
        DetectRoleCycles(findings);
        DetectDangerousObjectGrants(normalizedFocus, findings);
        DetectSecurityDefinerAmplification(normalizedFocus, findings);

        Dictionary<EscalationSeverity, int> counts = Enum.GetValues<EscalationSeverity>()
            .ToDictionary(s => s, s => findings.Count(f => f.Severity == s));

        return new EscalationReport(
            findings,
            counts[EscalationSeverity.Critical] > 0,
            counts[EscalationSeverity.High] > 0,
            findings.Count,
            counts);
    }

    private void DetectPrivilegedRoleReachability(string? focusPrincipal, List<EscalationFinding> findings)
    {
        IEnumerable<string> candidates = focusPrincipal is not null
            ? new[] { focusPrincipal }
            : _knownPrincipals;

        foreach (string principal in candidates)
        {
            if (_privilegedRoles.Contains(principal))
            {
                continue;
            }

            foreach (string privRole in _privilegedRoles)
            {
                IReadOnlyList<string> path = FindShortestEscalationPath(principal, privRole);
                if (path.Count > 1)
                {
                    findings.Add(new EscalationFinding(
                        EscalationSeverity.Critical,
                        "ESC001",
                        principal,
                        privRole,
                        path,
                        $"Principal '{principal}' can transitively escalate to privileged role '{privRole}'."));
                }
            }
        }
    }

    private void DetectAdminOptionExposure(string? focusPrincipal, List<EscalationFinding> findings)
    {
        foreach (RoleEdge edge in _roleEdges)
        {
            if (!edge.IsAdminOption || !_privilegedRoles.Contains(edge.GrantedRole))
            {
                continue;
            }

            if (focusPrincipal is not null && !string.Equals(edge.Member, focusPrincipal, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!_privilegedRoles.Contains(edge.Member))
            {
                findings.Add(new EscalationFinding(
                    EscalationSeverity.High,
                    "ESC003",
                    edge.Member,
                    edge.GrantedRole,
                    new[] { edge.Member, edge.GrantedRole },
                    $"Non-privileged principal '{edge.Member}' holds ADMIN OPTION on '{edge.GrantedRole}'."));
            }
        }
    }

    private void DetectRoleCycles(List<EscalationFinding> findings)
    {
        HashSet<string> globalVisited = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> reportedCycles = new(StringComparer.OrdinalIgnoreCase);

        foreach (string node in _knownPrincipals)
        {
            if (!globalVisited.Contains(node))
            {
                Stack<string> stack = new();
                HashSet<string> onStack = new(StringComparer.OrdinalIgnoreCase);
                DfsFindCycles(node, globalVisited, onStack, stack, reportedCycles, findings);
            }
        }
    }

    private void DfsFindCycles(
        string node,
        HashSet<string> globalVisited,
        HashSet<string> onStack,
        Stack<string> stack,
        HashSet<string> reportedCycles,
        List<EscalationFinding> findings)
    {
        globalVisited.Add(node);
        onStack.Add(node);
        stack.Push(node);

        foreach (RoleEdge edge in _roleEdges.Where(e => string.Equals(e.Member, node, StringComparison.OrdinalIgnoreCase)))
        {
            string next = edge.GrantedRole;
            if (!globalVisited.Contains(next))
            {
                DfsFindCycles(next, globalVisited, onStack, stack, reportedCycles, findings);
            }
            else if (onStack.Contains(next))
            {
                List<string> cycle = stack.TakeWhile(s => !string.Equals(s, next, StringComparison.OrdinalIgnoreCase)).Reverse().ToList();
                cycle.Insert(0, next);
                cycle.Add(next);
                string key = string.Join("->", cycle.OrderBy(s => s, StringComparer.OrdinalIgnoreCase));
                if (reportedCycles.Add(key))
                {
                    findings.Add(new EscalationFinding(
                        EscalationSeverity.High,
                        "ESC002",
                        next,
                        next,
                        cycle,
                        $"Circular role membership detected: {string.Join(" -> ", cycle)}."));
                }
            }
        }

        stack.Pop();
        onStack.Remove(node);
    }

    private void DetectDangerousObjectGrants(string? focusPrincipal, List<EscalationFinding> findings)
    {
        ObjectPrivilege dangerousMask = ObjectPrivilege.Alter | ObjectPrivilege.Drop;
        foreach (ObjectPermissionGrant grant in _objectGrants)
        {
            if (focusPrincipal is not null && !string.Equals(grant.Grantee, focusPrincipal, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (_privilegedRoles.Contains(grant.Grantee))
            {
                continue;
            }

            bool isPublicOrLowTrust = string.Equals(grant.Grantee, "public", StringComparison.OrdinalIgnoreCase);
            bool hasDangerousPriv = (grant.Privilege & dangerousMask) != 0;
            if (isPublicOrLowTrust && hasDangerousPriv)
            {
                findings.Add(new EscalationFinding(
                    EscalationSeverity.Critical,
                    "ESC004",
                    grant.Grantee,
                    grant.ObjectName,
                    new[] { grant.Grantee, grant.ObjectName },
                    $"PUBLIC holds dangerous DDL privilege ({grant.Privilege}) on '{grant.ObjectName}'."));
            }
        }
    }

    private void DetectSecurityDefinerAmplification(string? focusPrincipal, List<EscalationFinding> findings)
    {
        foreach (ObjectPermissionGrant grant in _objectGrants.Where(g => g.IsSecurityDefiner))
        {
            if (focusPrincipal is not null && !string.Equals(grant.Grantee, focusPrincipal, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            bool canModifyDefiner = (grant.Privilege & (ObjectPrivilege.Alter | ObjectPrivilege.Update)) != 0;
            if (canModifyDefiner && !_privilegedRoles.Contains(grant.Grantee))
            {
                findings.Add(new EscalationFinding(
                    EscalationSeverity.Medium,
                    "ESC005",
                    grant.Grantee,
                    grant.ObjectName,
                    new[] { grant.Grantee, grant.ObjectName },
                    $"Principal '{grant.Grantee}' can alter/update SECURITY DEFINER object '{grant.ObjectName}'."));
            }
        }
    }

    private static string Normalize(string value, string paramName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("Identifier cannot be null or whitespace.", paramName);
        }

        return value.Trim().ToLowerInvariant();
    }
}
