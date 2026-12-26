using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Storage;

namespace Strata.Core.Catalog.SecurityDiff;

[Flags]
public enum ColumnPrivilegeFlags
{
    None = 0,
    Select = 1,
    Insert = 2,
    Update = 4,
    References = 8,
    All = Select | Insert | Update | References
}

public sealed record PrivilegeGrantEntry(
    string Principal,
    string TableName,
    string ColumnName,
    ColumnPrivilegeFlags Privileges,
    bool WithGrantOption,
    string GrantedBy,
    bool IsDenied = false);

public sealed record EffectivePrivilegeResult(
    string Principal,
    string TableName,
    string ColumnName,
    ColumnPrivilegeFlags Allowed,
    ColumnPrivilegeFlags Denied,
    ColumnPrivilegeFlags Grantable,
    IReadOnlyList<string> ContributingRoles);

/// <summary>
/// Matriz de controle de acesso granular por coluna (GRANT, DENY, REVOKE CASCADE,
/// WITH GRANT OPTION e herança acíclica de papéis).
/// </summary>
public sealed class ColumnPrivilegeMatrix
{
    public const string PublicRole = "PUBLIC";
    public const string SystemPrincipal = "SYSTEM";

    private readonly record struct ColumnTargetKey(string TableName, string ColumnName);

    private sealed class ColumnTargetKeyComparer : IEqualityComparer<ColumnTargetKey>
    {
        public static readonly ColumnTargetKeyComparer Instance = new();

        public bool Equals(ColumnTargetKey x, ColumnTargetKey y)
        {
            return string.Equals(x.TableName, y.TableName, StringComparison.OrdinalIgnoreCase)
                && string.Equals(x.ColumnName, y.ColumnName, StringComparison.OrdinalIgnoreCase);
        }

        public int GetHashCode(ColumnTargetKey obj)
        {
            return HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.TableName),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.ColumnName));
        }
    }

    private sealed class PrincipalColumnState
    {
        public ColumnPrivilegeFlags Granted;
        public ColumnPrivilegeFlags Grantable;
        public ColumnPrivilegeFlags Denied;
        public readonly Dictionary<string, ColumnPrivilegeFlags> GrantsByGrantor =
            new(StringComparer.OrdinalIgnoreCase);
    }

    private readonly Dictionary<ColumnTargetKey, Dictionary<string, PrincipalColumnState>> _matrix =
        new(ColumnTargetKeyComparer.Instance);
    private readonly Dictionary<string, HashSet<string>> _roleMemberships =
        new(StringComparer.OrdinalIgnoreCase);

    public void GrantRoleMembership(string memberPrincipal, string targetRole)
    {
        string member = ValidateIdentifier(memberPrincipal, "principal");
        string role = ValidateIdentifier(targetRole, "papel");
        if (string.Equals(member, role, StringComparison.OrdinalIgnoreCase))
        {
            throw new StrataStorageException("ST2301", $"Principal '{member}' não pode herdar a si próprio.");
        }
        if (string.Equals(role, PublicRole, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        if (WouldCreateRoleCycle(member, role))
        {
            throw new StrataStorageException(
                "ST2302",
                $"Associação de papel '{member}' -> '{role}' criaria ciclo na hierarquia de permissões.");
        }

        if (!_roleMemberships.TryGetValue(member, out HashSet<string>? roles))
        {
            roles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            _roleMemberships[member] = roles;
        }
        roles.Add(role);
    }

    public bool RevokeRoleMembership(string memberPrincipal, string targetRole)
    {
        string member = ValidateIdentifier(memberPrincipal, "principal");
        string role = ValidateIdentifier(targetRole, "papel");
        return _roleMemberships.TryGetValue(member, out HashSet<string>? roles) && roles.Remove(role);
    }

    public void Grant(
        string principal,
        string tableName,
        string columnName,
        ColumnPrivilegeFlags privileges,
        bool withGrantOption = false,
        string grantedBy = SystemPrincipal)
    {
        if (privileges == ColumnPrivilegeFlags.None)
        {
            throw new StrataStorageException("ST2303", "Ao menos um privilégio deve ser especificado em GRANT.");
        }
        string targetPrincipal = ValidateIdentifier(principal, "principal");
        string table = ValidateIdentifier(tableName, "tabela");
        string column = ValidateIdentifier(columnName, "coluna");
        string grantor = ValidateIdentifier(grantedBy, "concedente");

        PrincipalColumnState state = GetOrCreateState(table, column, targetPrincipal);
        state.Granted |= privileges;
        if (withGrantOption)
        {
            state.Grantable |= privileges;
        }
        if (!state.GrantsByGrantor.TryGetValue(grantor, out ColumnPrivilegeFlags existing))
        {
            existing = ColumnPrivilegeFlags.None;
        }
        state.GrantsByGrantor[grantor] = existing | privileges;
    }

    public void GrantDelegated(
        string grantor,
        string principal,
        string tableName,
        string columnName,
        ColumnPrivilegeFlags privileges,
        bool withGrantOption = false)
    {
        string grantorNorm = ValidateIdentifier(grantor, "concedente");
        string table = ValidateIdentifier(tableName, "tabela");
        string column = ValidateIdentifier(columnName, "coluna");
        if (!string.Equals(grantorNorm, SystemPrincipal, StringComparison.OrdinalIgnoreCase))
        {
            EffectivePrivilegeResult effective = ResolveEffectivePrivileges(grantorNorm, table, column);
            ColumnPrivilegeFlags missing = privileges & ~effective.Grantable;
            if (missing != ColumnPrivilegeFlags.None)
            {
                throw new StrataStorageException(
                    "ST2304",
                    $"Principal '{grantorNorm}' não possui WITH GRANT OPTION para ({missing}) em {table}.{column}.");
            }
        }
        Grant(principal, table, column, privileges, withGrantOption, grantorNorm);
    }

    public void Deny(
        string principal,
        string tableName,
        string columnName,
        ColumnPrivilegeFlags privileges)
    {
        if (privileges == ColumnPrivilegeFlags.None)
        {
            throw new StrataStorageException("ST2303", "Ao menos um privilégio deve ser especificado em DENY.");
        }
        string targetPrincipal = ValidateIdentifier(principal, "principal");
        string table = ValidateIdentifier(tableName, "tabela");
        string column = ValidateIdentifier(columnName, "coluna");

        PrincipalColumnState state = GetOrCreateState(table, column, targetPrincipal);
        state.Denied |= privileges;
        state.Grantable &= ~privileges;
    }

    public void Revoke(
        string principal,
        string tableName,
        string columnName,
        ColumnPrivilegeFlags privileges,
        bool cascade = false)
    {
        if (privileges == ColumnPrivilegeFlags.None)
        {
            throw new StrataStorageException("ST2303", "Ao menos um privilégio deve ser especificado em REVOKE.");
        }
        string targetPrincipal = ValidateIdentifier(principal, "principal");
        string table = ValidateIdentifier(tableName, "tabela");
        string column = ValidateIdentifier(columnName, "coluna");
        ColumnTargetKey key = new(table, column);

        if (!_matrix.TryGetValue(key, out Dictionary<string, PrincipalColumnState>? principals))
        {
            return;
        }

        if (!cascade)
        {
            List<(string Dependent, ColumnPrivilegeFlags Overlap)> initialDeps =
                FindDependentGrants(principals, targetPrincipal, privileges);
            if (initialDeps.Count > 0)
            {
                string names = string.Join(", ", initialDeps.Select(d => d.Dependent).Distinct(StringComparer.OrdinalIgnoreCase));
                throw new StrataStorageException(
                    "ST2305",
                    $"REVOKE em '{targetPrincipal}' para {table}.{column} bloqueado por concessões dependentes ({names}); utilize CASCADE.");
            }
        }

        Queue<(string Principal, string? GrantorFilter, ColumnPrivilegeFlags Mask)> queue = new();
        queue.Enqueue((targetPrincipal, null, privileges));

        while (queue.Count > 0)
        {
            (string currentPrincipal, string? grantorFilter, ColumnPrivilegeFlags mask) = queue.Dequeue();
            ColumnPrivilegeFlags lostMask;

            if (!principals.TryGetValue(currentPrincipal, out PrincipalColumnState? state))
            {
                if (grantorFilter is not null)
                {
                    continue;
                }
                lostMask = mask;
            }
            else if (grantorFilter is null)
            {
                state.Granted &= ~mask;
                state.Grantable &= ~mask;
                state.Denied &= ~mask;
                foreach (string grantorKey in state.GrantsByGrantor.Keys.ToArray())
                {
                    state.GrantsByGrantor[grantorKey] &= ~mask;
                    if (state.GrantsByGrantor[grantorKey] == ColumnPrivilegeFlags.None)
                    {
                        state.GrantsByGrantor.Remove(grantorKey);
                    }
                }
                lostMask = mask;
            }
            else if (state.GrantsByGrantor.TryGetValue(grantorFilter, out ColumnPrivilegeFlags byGrantor))
            {
                ColumnPrivilegeFlags previousGranted = state.Granted;
                ColumnPrivilegeFlags remainingFromGrantor = byGrantor & ~mask;
                if (remainingFromGrantor == ColumnPrivilegeFlags.None)
                {
                    state.GrantsByGrantor.Remove(grantorFilter);
                }
                else
                {
                    state.GrantsByGrantor[grantorFilter] = remainingFromGrantor;
                }

                ColumnPrivilegeFlags recomputed = ColumnPrivilegeFlags.None;
                foreach (ColumnPrivilegeFlags flags in state.GrantsByGrantor.Values)
                {
                    recomputed |= flags;
                }
                state.Granted = recomputed;
                state.Grantable &= recomputed;
                lostMask = previousGranted & ~state.Granted;
            }
            else
            {
                continue;
            }

            if (lostMask == ColumnPrivilegeFlags.None)
            {
                continue;
            }

            if (cascade)
            {
                List<(string Dependent, ColumnPrivilegeFlags Overlap)> dependents =
                    FindDependentGrants(principals, currentPrincipal, lostMask);
                foreach ((string dep, ColumnPrivilegeFlags overlap) in dependents)
                {
                    queue.Enqueue((dep, currentPrincipal, overlap));
                }
            }
        }
    }

    public EffectivePrivilegeResult ResolveEffectivePrivileges(string principal, string tableName, string columnName)
    {
        string normPrincipal = ValidateIdentifier(principal, "principal");
        string table = ValidateIdentifier(tableName, "tabela");
        string column = ValidateIdentifier(columnName, "coluna");

        IReadOnlyList<string> chain = ExpandRoles(normPrincipal);
        ColumnPrivilegeFlags rawAllowed = ColumnPrivilegeFlags.None;
        ColumnPrivilegeFlags rawDenied = ColumnPrivilegeFlags.None;
        ColumnPrivilegeFlags rawGrantable = ColumnPrivilegeFlags.None;

        if (_matrix.TryGetValue(new ColumnTargetKey(table, column), out Dictionary<string, PrincipalColumnState>? states))
        {
            foreach (string role in chain)
            {
                if (states.TryGetValue(role, out PrincipalColumnState? state))
                {
                    rawAllowed |= state.Granted;
                    rawDenied |= state.Denied;
                    rawGrantable |= state.Grantable;
                }
            }
        }

        ColumnPrivilegeFlags effectiveAllowed = rawAllowed & ~rawDenied;
        ColumnPrivilegeFlags effectiveGrantable = rawGrantable & ~rawDenied;
        return new EffectivePrivilegeResult(
            normPrincipal,
            table,
            column,
            effectiveAllowed,
            rawDenied,
            effectiveGrantable,
            chain);
    }

    public bool HasPrivilege(
        string principal,
        string tableName,
        string columnName,
        ColumnPrivilegeFlags required)
    {
        if (required == ColumnPrivilegeFlags.None)
        {
            return true;
        }
        EffectivePrivilegeResult effective = ResolveEffectivePrivileges(principal, tableName, columnName);
        return (effective.Allowed & required) == required;
    }

    public IReadOnlyList<PrivilegeGrantEntry> ExportEntries()
    {
        List<PrivilegeGrantEntry> result = new();
        foreach (KeyValuePair<ColumnTargetKey, Dictionary<string, PrincipalColumnState>> cell in
            _matrix.OrderBy(kv => kv.Key.TableName, StringComparer.OrdinalIgnoreCase)
                   .ThenBy(kv => kv.Key.ColumnName, StringComparer.OrdinalIgnoreCase))
        {
            foreach (KeyValuePair<string, PrincipalColumnState> p in
                cell.Value.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
            {
                if (p.Value.Granted != ColumnPrivilegeFlags.None)
                {
                    string grantors = p.Value.GrantsByGrantor.Count == 0
                        ? SystemPrincipal
                        : string.Join(",", p.Value.GrantsByGrantor.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase));
                    result.Add(new PrivilegeGrantEntry(
                        p.Key,
                        cell.Key.TableName,
                        cell.Key.ColumnName,
                        p.Value.Granted,
                        p.Value.Grantable != ColumnPrivilegeFlags.None,
                        grantors,
                        IsDenied: false));
                }
                if (p.Value.Denied != ColumnPrivilegeFlags.None)
                {
                    result.Add(new PrivilegeGrantEntry(
                        p.Key,
                        cell.Key.TableName,
                        cell.Key.ColumnName,
                        p.Value.Denied,
                        WithGrantOption: false,
                        SystemPrincipal,
                        IsDenied: true));
                }
            }
        }
        return result;
    }

    private PrincipalColumnState GetOrCreateState(string table, string column, string principal)
    {
        ColumnTargetKey key = new(table, column);
        if (!_matrix.TryGetValue(key, out Dictionary<string, PrincipalColumnState>? principals))
        {
            principals = new Dictionary<string, PrincipalColumnState>(StringComparer.OrdinalIgnoreCase);
            _matrix[key] = principals;
        }
        if (!principals.TryGetValue(principal, out PrincipalColumnState? state))
        {
            state = new PrincipalColumnState();
            principals[principal] = state;
        }
        return state;
    }

    private IReadOnlyList<string> ExpandRoles(string principal)
    {
        List<string> ordered = new();
        HashSet<string> visited = new(StringComparer.OrdinalIgnoreCase);
        Queue<string> queue = new();
        queue.Enqueue(principal);

        while (queue.Count > 0)
        {
            string current = queue.Dequeue();
            if (!visited.Add(current))
            {
                continue;
            }
            ordered.Add(current);
            if (_roleMemberships.TryGetValue(current, out HashSet<string>? parents))
            {
                foreach (string parent in parents.OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
                {
                    queue.Enqueue(parent);
                }
            }
        }

        if (visited.Add(PublicRole))
        {
            ordered.Add(PublicRole);
        }
        return ordered;
    }

    private bool WouldCreateRoleCycle(string member, string targetRole)
    {
        HashSet<string> visited = new(StringComparer.OrdinalIgnoreCase);
        Queue<string> queue = new();
        queue.Enqueue(targetRole);
        while (queue.Count > 0)
        {
            string current = queue.Dequeue();
            if (string.Equals(current, member, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (!visited.Add(current))
            {
                continue;
            }
            if (_roleMemberships.TryGetValue(current, out HashSet<string>? parents))
            {
                foreach (string parent in parents)
                {
                    queue.Enqueue(parent);
                }
            }
        }
        return false;
    }

    private static List<(string Dependent, ColumnPrivilegeFlags Overlap)> FindDependentGrants(
        Dictionary<string, PrincipalColumnState> principals,
        string grantor,
        ColumnPrivilegeFlags mask)
    {
        List<(string, ColumnPrivilegeFlags)> dependents = new();
        foreach (KeyValuePair<string, PrincipalColumnState> entry in principals)
        {
            if (string.Equals(entry.Key, grantor, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (entry.Value.GrantsByGrantor.TryGetValue(grantor, out ColumnPrivilegeFlags grantedFlags))
            {
                ColumnPrivilegeFlags overlap = grantedFlags & mask;
                if (overlap != ColumnPrivilegeFlags.None)
                {
                    dependents.Add((entry.Key, overlap));
                }
            }
        }
        return dependents;
    }

    private static string ValidateIdentifier(string value, string label)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new StrataStorageException("ST2301", $"Identificador de {label} não pode ser vazio.");
        }
        return value.Trim();
    }
}
