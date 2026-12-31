using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Security.Access;

[Flags]
public enum ObjectPrivilege
{
    None = 0,
    Select = 1 << 0,
    Insert = 1 << 1,
    Update = 1 << 2,
    Delete = 1 << 3,
    Alter = 1 << 4,
    Drop = 1 << 5,
    Execute = 1 << 6,
    References = 1 << 7,
    All = Select | Insert | Update | Delete | Alter | Drop | Execute | References
}

public sealed record ObjectGrantRecord(
    string Grantor,
    string Grantee,
    string ObjectName,
    ObjectPrivilege Privilege,
    bool WithGrantOption,
    DateTimeOffset GrantedAtUtc);

public sealed class ObjectGrantRevokeStore
{
    private readonly Dictionary<(string Grantee, string ObjectName), List<ObjectGrantRecord>> _grants = new();
    private readonly Dictionary<string, HashSet<string>> _roleMemberships = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _objectOwners = new(StringComparer.OrdinalIgnoreCase);

    public void RegisterObjectOwner(string objectName, string owner)
    {
        string normalizedObject = NormalizeIdentifier(objectName, nameof(objectName));
        string normalizedOwner = NormalizeIdentifier(owner, nameof(owner));
        _objectOwners[normalizedObject] = normalizedOwner;
    }

    public void AssignRole(string principal, string role)
    {
        string normalizedPrincipal = NormalizeIdentifier(principal, nameof(principal));
        string normalizedRole = NormalizeIdentifier(role, nameof(role));

        if (string.Equals(normalizedPrincipal, normalizedRole, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Principal '{normalizedPrincipal}' cannot be assigned to itself.");
        }

        if (!_roleMemberships.TryGetValue(normalizedPrincipal, out HashSet<string>? roles))
        {
            roles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            _roleMemberships[normalizedPrincipal] = roles;
        }

        roles.Add(normalizedRole);
    }

    public bool RevokeRole(string principal, string role)
    {
        string normalizedPrincipal = NormalizeIdentifier(principal, nameof(principal));
        string normalizedRole = NormalizeIdentifier(role, nameof(role));

        if (_roleMemberships.TryGetValue(normalizedPrincipal, out HashSet<string>? roles))
        {
            return roles.Remove(normalizedRole);
        }

        return false;
    }

    public IReadOnlySet<string> GetEffectiveRoles(string principal)
    {
        string normalizedPrincipal = NormalizeIdentifier(principal, nameof(principal));
        HashSet<string> visited = new(StringComparer.OrdinalIgnoreCase) { normalizedPrincipal };
        Queue<string> queue = new();
        queue.Enqueue(normalizedPrincipal);

        while (queue.Count > 0)
        {
            string current = queue.Dequeue();
            if (!_roleMemberships.TryGetValue(current, out HashSet<string>? parents))
            {
                continue;
            }

            foreach (string parent in parents)
            {
                if (visited.Add(parent))
                {
                    queue.Enqueue(parent);
                }
            }
        }

        return visited;
    }

    public ObjectGrantRecord Grant(
        string grantor,
        string grantee,
        string objectName,
        ObjectPrivilege privilege,
        bool withGrantOption = false,
        bool isSuperuser = false)
    {
        string normalizedGrantor = NormalizeIdentifier(grantor, nameof(grantor));
        string normalizedGrantee = NormalizeIdentifier(grantee, nameof(grantee));
        string normalizedObject = NormalizeIdentifier(objectName, nameof(objectName));

        if (privilege == ObjectPrivilege.None)
        {
            throw new ArgumentException("At least one privilege flag must be specified.", nameof(privilege));
        }

        if (!isSuperuser && !CanGrant(normalizedGrantor, normalizedObject, privilege))
        {
            throw new UnauthorizedAccessException(
                $"Principal '{normalizedGrantor}' lacks grant option for {privilege} on '{normalizedObject}'.");
        }

        (string Grantee, string ObjectName) key = (normalizedGrantee, normalizedObject);
        if (!_grants.TryGetValue(key, out List<ObjectGrantRecord>? records))
        {
            records = new List<ObjectGrantRecord>();
            _grants[key] = records;
        }

        ObjectGrantRecord? existing = records.FirstOrDefault(r =>
            string.Equals(r.Grantor, normalizedGrantor, StringComparison.OrdinalIgnoreCase) &&
            r.Privilege == privilege);

        if (existing is not null)
        {
            ObjectGrantRecord updated = existing with
            {
                WithGrantOption = existing.WithGrantOption || withGrantOption,
                GrantedAtUtc = DateTimeOffset.UtcNow
            };
            records.Remove(existing);
            records.Add(updated);
            return updated;
        }

        ObjectGrantRecord created = new(
            normalizedGrantor,
            normalizedGrantee,
            normalizedObject,
            privilege,
            withGrantOption,
            DateTimeOffset.UtcNow);
        records.Add(created);
        return created;
    }

    public int Revoke(
        string revoker,
        string grantee,
        string objectName,
        ObjectPrivilege privilege,
        bool cascade = false,
        bool grantOptionOnly = false,
        bool isSuperuser = false)
    {
        string normalizedRevoker = NormalizeIdentifier(revoker, nameof(revoker));
        string normalizedGrantee = NormalizeIdentifier(grantee, nameof(grantee));
        string normalizedObject = NormalizeIdentifier(objectName, nameof(objectName));

        if (privilege == ObjectPrivilege.None)
        {
            throw new ArgumentException("At least one privilege flag must be specified.", nameof(privilege));
        }

        if (!isSuperuser && !IsOwner(normalizedRevoker, normalizedObject) && !CanGrant(normalizedRevoker, normalizedObject, privilege))
        {
            throw new UnauthorizedAccessException(
                $"Principal '{normalizedRevoker}' is not authorized to revoke {privilege} on '{normalizedObject}'.");
        }

        (string Grantee, string ObjectName) key = (normalizedGrantee, normalizedObject);
        if (!_grants.TryGetValue(key, out List<ObjectGrantRecord>? records))
        {
            return 0;
        }

        List<ObjectGrantRecord> targets = records
            .Where(r => (r.Privilege & privilege) != 0)
            .ToList();

        if (targets.Count == 0)
        {
            return 0;
        }

        List<ObjectGrantRecord> dependents = FindDependentGrants(normalizedGrantee, normalizedObject, privilege);
        if (dependents.Count > 0 && !cascade)
        {
            throw new InvalidOperationException(
                $"Cannot revoke {privilege} on '{normalizedObject}' from '{normalizedGrantee}' because {dependents.Count} dependent grant(s) exist. Use cascade.");
        }

        int affected = 0;
        foreach (ObjectGrantRecord target in targets)
        {
            if (grantOptionOnly)
            {
                if (target.WithGrantOption)
                {
                    records.Remove(target);
                    records.Add(target with { WithGrantOption = false });
                    affected++;
                }
            }
            else
            {
                records.Remove(target);
                ObjectPrivilege remaining = target.Privilege & ~privilege;
                if (remaining != ObjectPrivilege.None)
                {
                    records.Add(target with { Privilege = remaining });
                }
                affected++;
            }
        }

        if (cascade && dependents.Count > 0)
        {
            affected += RemoveDependentGrants(dependents);
        }

        return affected;
    }

    public bool HasPrivilege(string principal, string objectName, ObjectPrivilege privilege)
    {
        if (privilege == ObjectPrivilege.None)
        {
            return true;
        }

        string normalizedPrincipal = NormalizeIdentifier(principal, nameof(principal));
        string normalizedObject = NormalizeIdentifier(objectName, nameof(objectName));

        if (IsOwner(normalizedPrincipal, normalizedObject))
        {
            return true;
        }

        ObjectPrivilege effective = GetEffectivePrivileges(normalizedPrincipal, normalizedObject);
        return (effective & privilege) == privilege;
    }

    public ObjectPrivilege GetEffectivePrivileges(string principal, string objectName)
    {
        string normalizedPrincipal = NormalizeIdentifier(principal, nameof(principal));
        string normalizedObject = NormalizeIdentifier(objectName, nameof(objectName));

        if (IsOwner(normalizedPrincipal, normalizedObject))
        {
            return ObjectPrivilege.All;
        }

        ObjectPrivilege effective = ObjectPrivilege.None;
        foreach (string role in GetEffectiveRoles(normalizedPrincipal))
        {
            if (_grants.TryGetValue((role, normalizedObject), out List<ObjectGrantRecord>? records))
            {
                foreach (ObjectGrantRecord record in records)
                {
                    effective |= record.Privilege;
                }
            }
        }

        return effective;
    }

    public IReadOnlyList<ObjectGrantRecord> ListGrantsForObject(string objectName)
    {
        string normalizedObject = NormalizeIdentifier(objectName, nameof(objectName));
        List<ObjectGrantRecord> results = new();

        foreach (KeyValuePair<(string Grantee, string ObjectName), List<ObjectGrantRecord>> entry in _grants)
        {
            if (string.Equals(entry.Key.ObjectName, normalizedObject, StringComparison.OrdinalIgnoreCase))
            {
                results.AddRange(entry.Value);
            }
        }

        return results;
    }

    private bool CanGrant(string principal, string objectName, ObjectPrivilege privilege)
    {
        if (IsOwner(principal, objectName))
        {
            return true;
        }

        ObjectPrivilege grantable = ObjectPrivilege.None;
        foreach (string role in GetEffectiveRoles(principal))
        {
            if (_grants.TryGetValue((role, objectName), out List<ObjectGrantRecord>? records))
            {
                foreach (ObjectGrantRecord record in records)
                {
                    if (record.WithGrantOption)
                    {
                        grantable |= record.Privilege;
                    }
                }
            }
        }

        return (grantable & privilege) == privilege;
    }

    private bool IsOwner(string principal, string objectName)
    {
        if (!_objectOwners.TryGetValue(objectName, out string? owner))
        {
            return false;
        }

        return GetEffectiveRoles(principal).Contains(owner);
    }

    private List<ObjectGrantRecord> FindDependentGrants(string grantor, string objectName, ObjectPrivilege privilege)
    {
        List<ObjectGrantRecord> dependents = new();
        HashSet<string> visitedGrantors = new(StringComparer.OrdinalIgnoreCase) { grantor };
        Queue<string> queue = new();
        queue.Enqueue(grantor);

        while (queue.Count > 0)
        {
            string currentGrantor = queue.Dequeue();
            foreach (KeyValuePair<(string Grantee, string ObjectName), List<ObjectGrantRecord>> entry in _grants)
            {
                if (!string.Equals(entry.Key.ObjectName, objectName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                foreach (ObjectGrantRecord record in entry.Value)
                {
                    if (string.Equals(record.Grantor, currentGrantor, StringComparison.OrdinalIgnoreCase) &&
                        (record.Privilege & privilege) != 0 &&
                        !dependents.Contains(record))
                    {
                        dependents.Add(record);
                        if (visitedGrantors.Add(record.Grantee))
                        {
                            queue.Enqueue(record.Grantee);
                        }
                    }
                }
            }
        }

        return dependents;
    }

    private int RemoveDependentGrants(List<ObjectGrantRecord> dependents)
    {
        int removed = 0;
        foreach (ObjectGrantRecord dep in dependents)
        {
            (string Grantee, string ObjectName) key = (dep.Grantee, dep.ObjectName);
            if (_grants.TryGetValue(key, out List<ObjectGrantRecord>? records) && records.Remove(dep))
            {
                removed++;
            }
        }

        return removed;
    }

    private static string NormalizeIdentifier(string value, string paramName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("Identifier cannot be null or whitespace.", paramName);
        }

        return value.Trim().ToLowerInvariant();
    }
}
