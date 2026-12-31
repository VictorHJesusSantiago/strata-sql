using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Strata.Core.Security.Access;

public enum RowPolicyCommand
{
    All = 0,
    Select = 1,
    Insert = 2,
    Update = 3,
    Delete = 4
}

public enum RowPolicyCombination
{
    Permissive = 1,
    Restrictive = 2
}

public sealed record RowPolicyDefinition(
    string PolicyName,
    string TableName,
    RowPolicyCommand Command,
    RowPolicyCombination Combination,
    IReadOnlyList<string> Roles,
    string UsingExpression,
    string? WithCheckExpression = null);

public sealed record RowPolicyEvaluationResult(
    bool Bypassed,
    bool DefaultDeny,
    string? CombinedPredicate,
    IReadOnlyList<string> AppliedPolicyNames);

public sealed class RowFilterSecurityPolicy
{
    private static readonly Regex SessionVarRegex = new(
        @"@(?<name>[a-zA-Z_][a-zA-Z0-9_.]*)",
        RegexOptions.Compiled);

    private readonly Dictionary<string, (bool Enabled, bool ForceForOwner)> _tableFlags = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<RowPolicyDefinition>> _policies = new(StringComparer.OrdinalIgnoreCase);

    public void EnableRls(string tableName, bool forceForOwner = false)
    {
        string normalizedTable = NormalizeIdentifier(tableName, nameof(tableName));
        _tableFlags[normalizedTable] = (true, forceForOwner);
    }

    public void DisableRls(string tableName)
    {
        string normalizedTable = NormalizeIdentifier(tableName, nameof(tableName));
        _tableFlags[normalizedTable] = (false, false);
    }

    public bool IsRlsEnabled(string tableName)
    {
        string normalizedTable = NormalizeIdentifier(tableName, nameof(tableName));
        return _tableFlags.TryGetValue(normalizedTable, out (bool Enabled, bool ForceForOwner) flag) && flag.Enabled;
    }

    public void AddPolicy(RowPolicyDefinition policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        string normalizedName = NormalizeIdentifier(policy.PolicyName, nameof(policy.PolicyName));
        string normalizedTable = NormalizeIdentifier(policy.TableName, nameof(policy.TableName));

        if (string.IsNullOrWhiteSpace(policy.UsingExpression))
        {
            throw new ArgumentException("Policy expression cannot be empty.", nameof(policy.UsingExpression));
        }

        if (!_policies.TryGetValue(normalizedTable, out List<RowPolicyDefinition>? list))
        {
            list = new List<RowPolicyDefinition>();
            _policies[normalizedTable] = list;
        }

        if (list.Any(p => string.Equals(p.PolicyName, normalizedName, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException(
                $"Policy '{normalizedName}' already exists on table '{normalizedTable}'.");
        }

        List<string> normalizedRoles = policy.Roles
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Select(r => r.Trim().ToLowerInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (normalizedRoles.Count == 0)
        {
            normalizedRoles.Add("public");
        }

        list.Add(policy with
        {
            PolicyName = normalizedName,
            TableName = normalizedTable,
            Roles = normalizedRoles,
            UsingExpression = policy.UsingExpression.Trim(),
            WithCheckExpression = string.IsNullOrWhiteSpace(policy.WithCheckExpression)
                ? null
                : policy.WithCheckExpression.Trim()
        });
    }

    public bool DropPolicy(string tableName, string policyName)
    {
        string normalizedTable = NormalizeIdentifier(tableName, nameof(tableName));
        string normalizedName = NormalizeIdentifier(policyName, nameof(policyName));

        if (!_policies.TryGetValue(normalizedTable, out List<RowPolicyDefinition>? list))
        {
            return false;
        }

        return list.RemoveAll(p => string.Equals(p.PolicyName, normalizedName, StringComparison.OrdinalIgnoreCase)) > 0;
    }

    public IReadOnlyList<RowPolicyDefinition> ListPolicies(string tableName)
    {
        string normalizedTable = NormalizeIdentifier(tableName, nameof(tableName));
        if (!_policies.TryGetValue(normalizedTable, out List<RowPolicyDefinition>? list))
        {
            return Array.Empty<RowPolicyDefinition>();
        }

        return list.ToList();
    }

    public RowPolicyEvaluationResult EvaluatePredicate(
        string tableName,
        string principal,
        IEnumerable<string>? roles,
        RowPolicyCommand command,
        bool isOwner = false,
        bool isBypassRls = false,
        bool forWriteCheck = false)
    {
        string normalizedTable = NormalizeIdentifier(tableName, nameof(tableName));
        string normalizedPrincipal = NormalizeIdentifier(principal, nameof(principal));

        if (!_tableFlags.TryGetValue(normalizedTable, out (bool Enabled, bool ForceForOwner) flag) || !flag.Enabled)
        {
            return new RowPolicyEvaluationResult(true, false, null, Array.Empty<string>());
        }

        if (isBypassRls || (isOwner && !flag.ForceForOwner))
        {
            return new RowPolicyEvaluationResult(true, false, null, Array.Empty<string>());
        }

        if (!_policies.TryGetValue(normalizedTable, out List<RowPolicyDefinition>? list) || list.Count == 0)
        {
            return new RowPolicyEvaluationResult(false, true, "1 = 0", Array.Empty<string>());
        }

        HashSet<string> principalSet = new(StringComparer.OrdinalIgnoreCase) { normalizedPrincipal, "public" };
        if (roles is not null)
        {
            foreach (string role in roles)
            {
                if (!string.IsNullOrWhiteSpace(role))
                {
                    principalSet.Add(role.Trim().ToLowerInvariant());
                }
            }
        }

        List<RowPolicyDefinition> applicable = list
            .Where(p =>
                (p.Command == RowPolicyCommand.All || p.Command == command) &&
                p.Roles.Any(r => principalSet.Contains(r)))
            .ToList();

        List<RowPolicyDefinition> permissive = applicable
            .Where(p => p.Combination == RowPolicyCombination.Permissive)
            .ToList();

        if (permissive.Count == 0)
        {
            return new RowPolicyEvaluationResult(false, true, "1 = 0", Array.Empty<string>());
        }

        List<RowPolicyDefinition> restrictive = applicable
            .Where(p => p.Combination == RowPolicyCombination.Restrictive)
            .ToList();

        string permissiveClause = string.Join(" OR ", permissive.Select(p => $"({SelectExpression(p, forWriteCheck)})"));
        if (permissive.Count > 1)
        {
            permissiveClause = $"({permissiveClause})";
        }

        List<string> clauses = new() { permissiveClause };
        foreach (RowPolicyDefinition rest in restrictive)
        {
            clauses.Add($"({SelectExpression(rest, forWriteCheck)})");
        }

        List<string> appliedNames = permissive
            .Concat(restrictive)
            .Select(p => p.PolicyName)
            .ToList();

        return new RowPolicyEvaluationResult(false, false, string.Join(" AND ", clauses), appliedNames);
    }

    public static IReadOnlyList<string> ExtractRequiredSessionVariables(string predicate)
    {
        if (string.IsNullOrWhiteSpace(predicate))
        {
            return Array.Empty<string>();
        }

        return SessionVarRegex.Matches(predicate)
            .Select(m => m.Groups["name"].Value)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static string ResolvePredicate(string predicate, IReadOnlyDictionary<string, string> sessionVariables)
    {
        if (string.IsNullOrWhiteSpace(predicate))
        {
            throw new ArgumentException("Predicate cannot be null or whitespace.", nameof(predicate));
        }

        ArgumentNullException.ThrowIfNull(sessionVariables);

        return SessionVarRegex.Replace(predicate, match =>
        {
            string varName = match.Groups["name"].Value;
            if (!sessionVariables.TryGetValue(varName, out string? value))
            {
                throw new InvalidOperationException($"Missing required session variable '@{varName}' for RLS predicate.");
            }

            string escaped = value.Replace("'", "''", StringComparison.Ordinal);
            return $"'{escaped}'";
        });
    }

    private static string SelectExpression(RowPolicyDefinition policy, bool forWriteCheck)
    {
        return forWriteCheck && policy.WithCheckExpression is not null
            ? policy.WithCheckExpression
            : policy.UsingExpression;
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
