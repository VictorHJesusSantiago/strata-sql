using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Security.Access;

public enum ColumnAccessMode
{
    Read = 1,
    Write = 2
}

public sealed record ColumnAclRule(
    string Principal,
    string TableName,
    string ColumnName,
    ColumnAccessMode Mode,
    bool IsDeny,
    string? Reason = null);

public sealed record ColumnAclDecision(
    bool Allowed,
    IReadOnlyList<string> PermittedColumns,
    IReadOnlyList<string> DeniedColumns,
    string? Reason);

public sealed class ColumnLevelAclEvaluator
{
    private const string WildcardColumn = "*";
    private readonly List<ColumnAclRule> _rules = new();
    private readonly bool _defaultAllow;

    public ColumnLevelAclEvaluator(bool defaultAllow = false)
    {
        _defaultAllow = defaultAllow;
    }

    public int RuleCount => _rules.Count;

    public void AddRule(
        string principal,
        string tableName,
        string columnName,
        ColumnAccessMode mode,
        bool isDeny = false,
        string? reason = null)
    {
        string normalizedPrincipal = NormalizeValue(principal, nameof(principal));
        string normalizedTable = NormalizeValue(tableName, nameof(tableName));
        string normalizedColumn = NormalizeValue(columnName, nameof(columnName));

        if (!Enum.IsDefined(mode))
        {
            throw new ArgumentOutOfRangeException(nameof(mode), mode, "Invalid column access mode.");
        }

        _rules.RemoveAll(r =>
            string.Equals(r.Principal, normalizedPrincipal, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(r.TableName, normalizedTable, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(r.ColumnName, normalizedColumn, StringComparison.OrdinalIgnoreCase) &&
            r.Mode == mode &&
            r.IsDeny == isDeny);

        _rules.Add(new ColumnAclRule(normalizedPrincipal, normalizedTable, normalizedColumn, mode, isDeny, reason));
    }

    public int RemoveRules(string principal, string tableName)
    {
        string normalizedPrincipal = NormalizeValue(principal, nameof(principal));
        string normalizedTable = NormalizeValue(tableName, nameof(tableName));

        return _rules.RemoveAll(r =>
            string.Equals(r.Principal, normalizedPrincipal, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(r.TableName, normalizedTable, StringComparison.OrdinalIgnoreCase));
    }

    public IReadOnlyList<ColumnAclRule> GetRulesForTable(string tableName)
    {
        string normalizedTable = NormalizeValue(tableName, nameof(tableName));
        return _rules
            .Where(r => string.Equals(r.TableName, normalizedTable, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    public ColumnAclDecision Evaluate(
        string principal,
        IEnumerable<string>? roles,
        string tableName,
        IEnumerable<string> requestedColumns,
        ColumnAccessMode mode)
    {
        string normalizedPrincipal = NormalizeValue(principal, nameof(principal));
        string normalizedTable = NormalizeValue(tableName, nameof(tableName));
        ArgumentNullException.ThrowIfNull(requestedColumns);

        if (!Enum.IsDefined(mode))
        {
            throw new ArgumentOutOfRangeException(nameof(mode), mode, "Invalid column access mode.");
        }

        HashSet<string> principals = BuildPrincipalSet(normalizedPrincipal, roles);
        List<string> permitted = new();
        List<string> denied = new();
        List<string> seen = new();
        string? firstDenyReason = null;

        foreach (string rawColumn in requestedColumns)
        {
            string column = NormalizeValue(rawColumn, nameof(requestedColumns));
            if (seen.Contains(column, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            seen.Add(column);
            (bool allowed, string? reason) = EvaluateSingleColumn(principals, normalizedTable, column, mode);
            if (allowed)
            {
                permitted.Add(column);
            }
            else
            {
                denied.Add(column);
                firstDenyReason ??= reason;
            }
        }

        bool allAllowed = denied.Count == 0;
        string? summaryReason = allAllowed
            ? null
            : firstDenyReason ?? $"Access denied for column(s): {string.Join(", ", denied)}.";

        return new ColumnAclDecision(allAllowed, permitted, denied, summaryReason);
    }

    public IReadOnlyList<string> ProjectAllowedColumns(
        string principal,
        IEnumerable<string>? roles,
        string tableName,
        IEnumerable<string> availableColumns,
        ColumnAccessMode mode)
    {
        ColumnAclDecision decision = Evaluate(principal, roles, tableName, availableColumns, mode);
        return decision.PermittedColumns;
    }

    public void ValidateOrThrow(
        string principal,
        IEnumerable<string>? roles,
        string tableName,
        IEnumerable<string> requestedColumns,
        ColumnAccessMode mode)
    {
        ColumnAclDecision decision = Evaluate(principal, roles, tableName, requestedColumns, mode);
        if (!decision.Allowed)
        {
            throw new UnauthorizedAccessException(
                decision.Reason ?? $"Principal '{principal}' cannot {mode} column(s) [{string.Join(", ", decision.DeniedColumns)}] on '{tableName}'.");
        }
    }

    public IReadOnlyDictionary<string, bool> GetEffectiveColumnMap(
        string principal,
        IEnumerable<string>? roles,
        string tableName,
        IEnumerable<string> schemaColumns,
        ColumnAccessMode mode)
    {
        string normalizedPrincipal = NormalizeValue(principal, nameof(principal));
        string normalizedTable = NormalizeValue(tableName, nameof(tableName));
        ArgumentNullException.ThrowIfNull(schemaColumns);

        HashSet<string> principals = BuildPrincipalSet(normalizedPrincipal, roles);
        Dictionary<string, bool> map = new(StringComparer.OrdinalIgnoreCase);

        foreach (string rawColumn in schemaColumns)
        {
            string column = NormalizeValue(rawColumn, nameof(schemaColumns));
            (bool allowed, _) = EvaluateSingleColumn(principals, normalizedTable, column, mode);
            map[column] = allowed;
        }

        return map;
    }

    private (bool Allowed, string? Reason) EvaluateSingleColumn(
        HashSet<string> principals,
        string tableName,
        string columnName,
        ColumnAccessMode mode)
    {
        List<ColumnAclRule> matching = _rules
            .Where(r =>
                principals.Contains(r.Principal) &&
                string.Equals(r.TableName, tableName, StringComparison.OrdinalIgnoreCase) &&
                r.Mode == mode &&
                (string.Equals(r.ColumnName, columnName, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(r.ColumnName, WildcardColumn, StringComparison.Ordinal)))
            .ToList();

        ColumnAclRule? explicitDeny = matching.FirstOrDefault(r =>
            r.IsDeny && string.Equals(r.ColumnName, columnName, StringComparison.OrdinalIgnoreCase));
        if (explicitDeny is not null)
        {
            return (false, explicitDeny.Reason ?? $"Explicitly denied {mode} on '{tableName}.{columnName}'.");
        }

        ColumnAclRule? wildcardDeny = matching.FirstOrDefault(r =>
            r.IsDeny && string.Equals(r.ColumnName, WildcardColumn, StringComparison.Ordinal));
        if (wildcardDeny is not null)
        {
            return (false, wildcardDeny.Reason ?? $"Denied by wildcard rule for {mode} on '{tableName}.{columnName}'.");
        }

        bool hasAllow = matching.Any(r => !r.IsDeny);
        if (hasAllow)
        {
            return (true, null);
        }

        return _defaultAllow
            ? (true, null)
            : (false, $"Default deny: no {mode} grant for '{tableName}.{columnName}'.");
    }

    private static HashSet<string> BuildPrincipalSet(string principal, IEnumerable<string>? roles)
    {
        HashSet<string> set = new(StringComparer.OrdinalIgnoreCase) { principal, "public" };
        if (roles is not null)
        {
            foreach (string role in roles)
            {
                if (!string.IsNullOrWhiteSpace(role))
                {
                    set.Add(role.Trim().ToLowerInvariant());
                }
            }
        }

        return set;
    }

    private static string NormalizeValue(string value, string paramName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("Value cannot be null or whitespace.", paramName);
        }

        return value.Trim().ToLowerInvariant();
    }
}
