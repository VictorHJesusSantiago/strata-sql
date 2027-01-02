using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Security.Auth;

public sealed record RoleDefinition(
    string Name,
    IReadOnlyCollection<string> DirectParents,
    IReadOnlyCollection<string> DirectPermissions);

public sealed record RoleResolutionResult(
    IReadOnlyCollection<string> EffectiveRoles,
    IReadOnlyCollection<string> EffectivePermissions,
    IReadOnlyList<string> InheritanceOrder);

public sealed class RoleHierarchyResolver
{
    private readonly Dictionary<string, RoleEntry> _roles = new(StringComparer.OrdinalIgnoreCase);

    public void RegisterRole(
        string roleName,
        IEnumerable<string>? permissions = null,
        IEnumerable<string>? parentRoles = null)
    {
        string normalized = NormalizeName(roleName, nameof(roleName));
        if (!_roles.TryGetValue(normalized, out RoleEntry? entry))
        {
            entry = new RoleEntry(normalized);
            _roles[normalized] = entry;
        }

        if (permissions is not null)
        {
            foreach (string permission in permissions)
            {
                entry.Permissions.Add(NormalizeName(permission, nameof(permissions)));
            }
        }

        if (parentRoles is not null)
        {
            foreach (string parent in parentRoles)
            {
                AddInheritance(normalized, parent);
            }
        }
    }

    public void AddPermission(string roleName, string permission)
    {
        RoleEntry entry = GetRequiredRole(roleName);
        entry.Permissions.Add(NormalizeName(permission, nameof(permission)));
    }

    public void AddInheritance(string childRole, string parentRole)
    {
        RoleEntry child = GetRequiredRole(childRole);
        RoleEntry parent = GetRequiredRole(parentRole);

        if (string.Equals(child.Name, parent.Name, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Role '{child.Name}' cannot inherit from itself.");
        }

        if (WouldIntroduceCycle(child.Name, parent.Name))
        {
            throw new InvalidOperationException(
                $"Adding inheritance from '{child.Name}' to '{parent.Name}' would introduce a cycle.");
        }

        child.Parents.Add(parent.Name);
    }

    public RoleDefinition GetRoleDefinition(string roleName)
    {
        RoleEntry entry = GetRequiredRole(roleName);
        return new RoleDefinition(
            entry.Name,
            entry.Parents.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToArray(),
            entry.Permissions.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToArray());
    }

    public RoleResolutionResult Resolve(string roleName)
    {
        RoleEntry root = GetRequiredRole(roleName);
        return ResolveInternal([root.Name]);
    }

    public RoleResolutionResult ResolveMultiple(IEnumerable<string> roleNames)
    {
        ArgumentNullException.ThrowIfNull(roleNames);

        List<string> roots = [];
        foreach (string roleName in roleNames)
        {
            RoleEntry entry = GetRequiredRole(roleName);
            roots.Add(entry.Name);
        }

        return ResolveInternal(roots);
    }

    public bool HasPermission(string roleName, string permission)
    {
        string normalizedPermission = NormalizeName(permission, nameof(permission));
        RoleResolutionResult result = Resolve(roleName);
        return result.EffectivePermissions.Contains(normalizedPermission, StringComparer.OrdinalIgnoreCase);
    }

    public bool HasAnyPermission(IEnumerable<string> roleNames, string permission)
    {
        string normalizedPermission = NormalizeName(permission, nameof(permission));
        RoleResolutionResult result = ResolveMultiple(roleNames);
        return result.EffectivePermissions.Contains(normalizedPermission, StringComparer.OrdinalIgnoreCase);
    }

    public bool InheritsFrom(string childRole, string ancestorRole)
    {
        RoleEntry child = GetRequiredRole(childRole);
        RoleEntry ancestor = GetRequiredRole(ancestorRole);

        if (string.Equals(child.Name, ancestor.Name, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return IsReachable(child.Name, ancestor.Name);
    }

    public IReadOnlyList<string> GetTopologicalOrder()
    {
        List<string> order = [];
        HashSet<string> visited = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> visiting = new(StringComparer.OrdinalIgnoreCase);

        foreach (string roleName in _roles.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
        {
            VisitTopological(roleName, visited, visiting, order);
        }

        return order;
    }

    public bool TryRemoveRole(string roleName)
    {
        string normalized = NormalizeName(roleName, nameof(roleName));
        if (!_roles.Remove(normalized))
        {
            return false;
        }

        foreach (RoleEntry entry in _roles.Values)
        {
            entry.Parents.Remove(normalized);
        }

        return true;
    }

    public IReadOnlyCollection<string> GetAllRoleNames()
    {
        return _roles.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private RoleResolutionResult ResolveInternal(IEnumerable<string> rootRoles)
    {
        HashSet<string> visited = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> permissions = new(StringComparer.OrdinalIgnoreCase);
        List<string> order = [];
        Queue<string> queue = new();

        foreach (string root in rootRoles)
        {
            if (visited.Add(root))
            {
                queue.Enqueue(root);
            }
        }

        while (queue.Count > 0)
        {
            string currentName = queue.Dequeue();
            RoleEntry current = _roles[currentName];
            order.Add(current.Name);

            foreach (string permission in current.Permissions)
            {
                permissions.Add(permission);
            }

            foreach (string parent in current.Parents.OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                if (visited.Add(parent))
                {
                    queue.Enqueue(parent);
                }
            }
        }

        return new RoleResolutionResult(
            visited.OrderBy(r => r, StringComparer.OrdinalIgnoreCase).ToArray(),
            permissions.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToArray(),
            order);
    }

    private bool WouldIntroduceCycle(string childName, string candidateParentName)
    {
        return IsReachable(candidateParentName, childName);
    }

    private bool IsReachable(string startName, string targetName)
    {
        HashSet<string> visited = new(StringComparer.OrdinalIgnoreCase);
        Stack<string> stack = new();
        stack.Push(startName);

        while (stack.Count > 0)
        {
            string currentName = stack.Pop();
            if (!visited.Add(currentName))
            {
                continue;
            }

            if (string.Equals(currentName, targetName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            RoleEntry entry = _roles[currentName];
            foreach (string parent in entry.Parents)
            {
                if (!visited.Contains(parent))
                {
                    stack.Push(parent);
                }
            }
        }

        return false;
    }

    private void VisitTopological(
        string roleName,
        HashSet<string> visited,
        HashSet<string> visiting,
        List<string> order)
    {
        if (visited.Contains(roleName))
        {
            return;
        }

        if (!visiting.Add(roleName))
        {
            throw new InvalidOperationException($"Cycle detected involving role '{roleName}'.");
        }

        RoleEntry entry = _roles[roleName];
        foreach (string parent in entry.Parents.OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            VisitTopological(parent, visited, visiting, order);
        }

        visiting.Remove(roleName);
        visited.Add(roleName);
        order.Add(entry.Name);
    }

    private RoleEntry GetRequiredRole(string roleName)
    {
        string normalized = NormalizeName(roleName, nameof(roleName));
        if (!_roles.TryGetValue(normalized, out RoleEntry? entry))
        {
            throw new KeyNotFoundException($"Role '{normalized}' is not registered.");
        }

        return entry;
    }

    private static string NormalizeName(string value, string paramName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("Name must not be null or whitespace.", paramName);
        }

        return value.Trim();
    }

    private sealed class RoleEntry(string name)
    {
        public string Name { get; } = name;
        public HashSet<string> Parents { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Permissions { get; } = new(StringComparer.OrdinalIgnoreCase);
    }
}
