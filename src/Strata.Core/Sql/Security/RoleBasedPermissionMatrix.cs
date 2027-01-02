using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Sql.Security
{
    [Flags]
    public enum DatabasePrivilege
    {
        None = 0,
        Select = 1,
        Insert = 2,
        Update = 4,
        Delete = 8,
        References = 16,
        Trigger = 32,
        Create = 64,
        Drop = 128,
        All = Select | Insert | Update | Delete | References | Trigger | Create | Drop
    }

    public sealed record PermissionGrant(
        string Role,
        string Resource,
        DatabasePrivilege Privileges,
        bool WithGrantOption,
        bool IsDeny,
        string? GrantedBy);

    public sealed record AccessDecision(
        bool Allowed,
        DatabasePrivilege EffectivePrivileges,
        DatabasePrivilege MissingPrivileges,
        string Reason,
        IReadOnlyList<string> MatchedRoles);

    public sealed class RoleBasedPermissionMatrix
    {
        private readonly object _sync = new object();
        private readonly HashSet<string> _roles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, HashSet<string>> _roleParents =
            new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, HashSet<string>> _userRoles =
            new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        private readonly List<PermissionGrant> _grants = new List<PermissionGrant>();

        public void AddRole(string role)
        {
            string normalized = RequireName(role, nameof(role));
            lock (_sync)
            {
                _roles.Add(normalized);
            }
        }

        public void AddRoleInheritance(string childRole, string parentRole)
        {
            string child = RequireName(childRole, nameof(childRole));
            string parent = RequireName(parentRole, nameof(parentRole));

            if (string.Equals(child, parent, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"Role '{child}' cannot inherit from itself.");
            }

            lock (_sync)
            {
                _roles.Add(child);
                _roles.Add(parent);

                if (WouldCreateCycle(child, parent))
                {
                    throw new InvalidOperationException(
                        $"Adding inheritance '{child}' -> '{parent}' would create a cycle.");
                }

                if (!_roleParents.TryGetValue(child, out HashSet<string>? parents))
                {
                    parents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    _roleParents[child] = parents;
                }

                parents.Add(parent);
            }
        }

        public void AssignRoleToUser(string user, string role)
        {
            string normalizedUser = RequireName(user, nameof(user));
            string normalizedRole = RequireName(role, nameof(role));

            lock (_sync)
            {
                if (!_roles.Contains(normalizedRole))
                {
                    throw new KeyNotFoundException($"Role '{normalizedRole}' does not exist.");
                }

                if (!_userRoles.TryGetValue(normalizedUser, out HashSet<string>? roles))
                {
                    roles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    _userRoles[normalizedUser] = roles;
                }

                roles.Add(normalizedRole);
            }
        }

        public bool RevokeRoleFromUser(string user, string role)
        {
            string normalizedUser = RequireName(user, nameof(user));
            string normalizedRole = RequireName(role, nameof(role));

            lock (_sync)
            {
                return _userRoles.TryGetValue(normalizedUser, out HashSet<string>? roles) &&
                       roles.Remove(normalizedRole);
            }
        }

        public IReadOnlyList<string> GetEffectiveRoles(string user)
        {
            string normalizedUser = RequireName(user, nameof(user));
            lock (_sync)
            {
                return CollectEffectiveRolesLocked(normalizedUser)
                    .OrderBy(r => r, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
        }

        public void Grant(
            string role,
            string resource,
            DatabasePrivilege privileges,
            bool withGrantOption = false,
            string? grantedBy = null)
        {
            AddRule(role, resource, privileges, withGrantOption, isDeny: false, grantedBy);
        }

        public void Deny(
            string role,
            string resource,
            DatabasePrivilege privileges,
            string? grantedBy = null)
        {
            AddRule(role, resource, privileges, withGrantOption: false, isDeny: true, grantedBy);
        }

        public void Revoke(string role, string resource, DatabasePrivilege privileges)
        {
            string normalizedRole = RequireName(role, nameof(role));
            string normalizedResource = RequireName(resource, nameof(resource));

            lock (_sync)
            {
                for (int i = _grants.Count - 1; i >= 0; i--)
                {
                    PermissionGrant g = _grants[i];
                    if (!string.Equals(g.Role, normalizedRole, StringComparison.OrdinalIgnoreCase) ||
                        !string.Equals(g.Resource, normalizedResource, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    DatabasePrivilege remaining = g.Privileges & ~privileges;
                    if (remaining == DatabasePrivilege.None)
                    {
                        _grants.RemoveAt(i);
                    }
                    else
                    {
                        _grants[i] = g with { Privileges = remaining };
                    }
                }
            }
        }

        public DatabasePrivilege GetEffectivePrivileges(string user, string resource)
        {
            string normalizedUser = RequireName(user, nameof(user));
            string normalizedResource = RequireName(resource, nameof(resource));

            lock (_sync)
            {
                HashSet<string> effectiveRoles = CollectEffectiveRolesLocked(normalizedUser);
                ComputeMasksLocked(effectiveRoles, normalizedResource, out DatabasePrivilege granted, out DatabasePrivilege denied, out _);
                return granted & ~denied;
            }
        }

        public bool CanGrant(string granterUser, string resource, DatabasePrivilege privileges)
        {
            if (privileges == DatabasePrivilege.None)
            {
                return false;
            }

            string normalizedUser = RequireName(granterUser, nameof(granterUser));
            string normalizedResource = RequireName(resource, nameof(resource));

            lock (_sync)
            {
                HashSet<string> effectiveRoles = CollectEffectiveRolesLocked(normalizedUser);
                ComputeMasksLocked(
                    effectiveRoles,
                    normalizedResource,
                    out _,
                    out DatabasePrivilege denied,
                    out DatabasePrivilege grantable);

                DatabasePrivilege effectiveGrantable = grantable & ~denied;
                return (effectiveGrantable & privileges) == privileges;
            }
        }

        public AccessDecision CheckAccess(string user, string resource, DatabasePrivilege required)
        {
            string normalizedUser = RequireName(user, nameof(user));
            string normalizedResource = RequireName(resource, nameof(resource));

            lock (_sync)
            {
                HashSet<string> effectiveRoles = CollectEffectiveRolesLocked(normalizedUser);
                List<string> roleList = effectiveRoles.OrderBy(r => r, StringComparer.OrdinalIgnoreCase).ToList();

                ComputeMasksLocked(effectiveRoles, normalizedResource, out DatabasePrivilege granted, out DatabasePrivilege denied, out _);
                DatabasePrivilege effective = granted & ~denied;
                DatabasePrivilege missing = required & ~effective;

                if (missing == DatabasePrivilege.None)
                {
                    return new AccessDecision(
                        Allowed: true,
                        EffectivePrivileges: effective,
                        MissingPrivileges: DatabasePrivilege.None,
                        Reason: $"Granted required privileges ({required}) on '{normalizedResource}'.",
                        MatchedRoles: roleList);
                }

                bool explicitlyDenied = (required & denied) != DatabasePrivilege.None;
                string reason = explicitlyDenied
                    ? $"Explicitly denied privileges ({required & denied}) on '{normalizedResource}'."
                    : $"Missing privileges ({missing}) on '{normalizedResource}'.";

                return new AccessDecision(
                    Allowed: false,
                    EffectivePrivileges: effective,
                    MissingPrivileges: missing,
                    Reason: reason,
                    MatchedRoles: roleList);
            }
        }

        public IReadOnlyList<PermissionGrant> GetAllGrantsForRole(string role)
        {
            string normalizedRole = RequireName(role, nameof(role));
            lock (_sync)
            {
                return _grants
                    .Where(g => string.Equals(g.Role, normalizedRole, StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }
        }

        private void AddRule(
            string role,
            string resource,
            DatabasePrivilege privileges,
            bool withGrantOption,
            bool isDeny,
            string? grantedBy)
        {
            string normalizedRole = RequireName(role, nameof(role));
            string normalizedResource = RequireName(resource, nameof(resource));

            if (privileges == DatabasePrivilege.None)
            {
                throw new ArgumentException("Privileges cannot be None.", nameof(privileges));
            }

            lock (_sync)
            {
                if (!_roles.Contains(normalizedRole))
                {
                    throw new KeyNotFoundException($"Role '{normalizedRole}' does not exist.");
                }

                _grants.Add(new PermissionGrant(
                    normalizedRole,
                    normalizedResource,
                    privileges,
                    withGrantOption,
                    isDeny,
                    grantedBy));
            }
        }

        private HashSet<string> CollectEffectiveRolesLocked(string user)
        {
            HashSet<string> visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!_userRoles.TryGetValue(user, out HashSet<string>? direct))
            {
                return visited;
            }

            Queue<string> queue = new Queue<string>(direct);
            while (queue.Count > 0)
            {
                string current = queue.Dequeue();
                if (!visited.Add(current))
                {
                    continue;
                }

                if (_roleParents.TryGetValue(current, out HashSet<string>? parents))
                {
                    foreach (string parent in parents)
                    {
                        if (!visited.Contains(parent))
                        {
                            queue.Enqueue(parent);
                        }
                    }
                }
            }

            return visited;
        }

        private void ComputeMasksLocked(
            HashSet<string> effectiveRoles,
            string targetResource,
            out DatabasePrivilege granted,
            out DatabasePrivilege denied,
            out DatabasePrivilege grantable)
        {
            granted = DatabasePrivilege.None;
            denied = DatabasePrivilege.None;
            grantable = DatabasePrivilege.None;

            foreach (PermissionGrant grant in _grants)
            {
                if (!effectiveRoles.Contains(grant.Role))
                {
                    continue;
                }

                if (!ResourceMatches(grant.Resource, targetResource))
                {
                    continue;
                }

                if (grant.IsDeny)
                {
                    denied |= grant.Privileges;
                }
                else
                {
                    granted |= grant.Privileges;
                    if (grant.WithGrantOption)
                    {
                        grantable |= grant.Privileges;
                    }
                }
            }
        }

        private bool WouldCreateCycle(string child, string parent)
        {
            HashSet<string> visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Queue<string> queue = new Queue<string>();
            queue.Enqueue(parent);

            while (queue.Count > 0)
            {
                string current = queue.Dequeue();
                if (string.Equals(current, child, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                if (!visited.Add(current))
                {
                    continue;
                }

                if (_roleParents.TryGetValue(current, out HashSet<string>? parents))
                {
                    foreach (string next in parents)
                    {
                        queue.Enqueue(next);
                    }
                }
            }

            return false;
        }

        private static bool ResourceMatches(string pattern, string target)
        {
            if (string.Equals(pattern, "*", StringComparison.Ordinal))
            {
                return true;
            }

            if (string.Equals(pattern, target, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (pattern.EndsWith(".*", StringComparison.Ordinal))
            {
                string prefix = pattern.Substring(0, pattern.Length - 1);
                return target.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
            }

            return false;
        }

        private static string RequireName(string value, string paramName)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                throw new ArgumentException($"{paramName} cannot be null or whitespace.", paramName);
            }

            return value.Trim();
        }
    }
}
