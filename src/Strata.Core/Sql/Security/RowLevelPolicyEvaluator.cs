using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Sql.Security
{
    public enum PolicyOperation
    {
        Select = 0,
        Insert = 1,
        Update = 2,
        Delete = 3,
        All = 4
    }

    public enum PolicyEffect
    {
        Permissive = 0,
        Restrictive = 1
    }

    public sealed class SecurityContext
    {
        public SecurityContext(
            string userId,
            IEnumerable<string>? roles = null,
            string? tenantId = null,
            IReadOnlyDictionary<string, string>? attributes = null)
        {
            if (string.IsNullOrWhiteSpace(userId))
            {
                throw new ArgumentException("User ID cannot be null or whitespace.", nameof(userId));
            }

            UserId = userId.Trim();
            Roles = roles is null
                ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(roles.Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => r.Trim()), StringComparer.OrdinalIgnoreCase);
            TenantId = string.IsNullOrWhiteSpace(tenantId) ? null : tenantId.Trim();
            Attributes = attributes is null
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(attributes, StringComparer.OrdinalIgnoreCase);
        }

        public string UserId { get; }
        public IReadOnlySet<string> Roles { get; }
        public string? TenantId { get; }
        public IReadOnlyDictionary<string, string> Attributes { get; }

        public bool HasRole(string role)
        {
            return !string.IsNullOrWhiteSpace(role) && Roles.Contains(role.Trim());
        }
    }

    public sealed record RowLevelPolicy(
        string Name,
        string TableName,
        PolicyOperation Operation,
        PolicyEffect Effect,
        Func<SecurityContext, IReadOnlyDictionary<string, object?>, bool> Predicate,
        bool Enabled = true,
        int Priority = 0);

    public sealed record PolicyEvaluationResult(
        bool Allowed,
        bool MatchedPermissive,
        string? FailedRestrictive,
        IReadOnlyList<string> AppliedPolicies,
        string Reason);

    public sealed class RowLevelPolicyEvaluator
    {
        private readonly object _sync = new object();
        private readonly Dictionary<string, RowLevelPolicy> _policies =
            new Dictionary<string, RowLevelPolicy>(StringComparer.OrdinalIgnoreCase);
        private readonly bool _allowWhenNoPolicies;

        public RowLevelPolicyEvaluator(bool allowWhenNoPolicies = true)
        {
            _allowWhenNoPolicies = allowWhenNoPolicies;
        }

        public void AddPolicy(RowLevelPolicy policy, bool replaceIfExists = false)
        {
            ArgumentNullException.ThrowIfNull(policy);

            if (string.IsNullOrWhiteSpace(policy.Name))
            {
                throw new ArgumentException("Policy name cannot be null or whitespace.", nameof(policy));
            }

            if (string.IsNullOrWhiteSpace(policy.TableName))
            {
                throw new ArgumentException("Table name cannot be null or whitespace.", nameof(policy));
            }

            ArgumentNullException.ThrowIfNull(policy.Predicate);

            lock (_sync)
            {
                string key = policy.Name.Trim();
                if (_policies.ContainsKey(key) && !replaceIfExists)
                {
                    throw new InvalidOperationException($"Policy '{key}' already exists.");
                }

                _policies[key] = policy with { Name = key, TableName = policy.TableName.Trim() };
            }
        }

        public bool RemovePolicy(string policyName)
        {
            if (string.IsNullOrWhiteSpace(policyName))
            {
                return false;
            }

            lock (_sync)
            {
                return _policies.Remove(policyName.Trim());
            }
        }

        public void SetPolicyEnabled(string policyName, bool enabled)
        {
            if (string.IsNullOrWhiteSpace(policyName))
            {
                throw new ArgumentException("Policy name cannot be null or whitespace.", nameof(policyName));
            }

            lock (_sync)
            {
                string key = policyName.Trim();
                if (!_policies.TryGetValue(key, out RowLevelPolicy? existing))
                {
                    throw new KeyNotFoundException($"Policy '{key}' does not exist.");
                }

                _policies[key] = existing with { Enabled = enabled };
            }
        }

        public IReadOnlyList<RowLevelPolicy> ListPolicies(string? tableName = null)
        {
            lock (_sync)
            {
                IEnumerable<RowLevelPolicy> query = _policies.Values;
                if (!string.IsNullOrWhiteSpace(tableName))
                {
                    query = query.Where(p => string.Equals(p.TableName, tableName.Trim(), StringComparison.OrdinalIgnoreCase));
                }

                return query
                    .OrderBy(p => p.TableName, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(p => p.Priority)
                    .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
        }

        public PolicyEvaluationResult EvaluateRow(
            string tableName,
            PolicyOperation operation,
            SecurityContext context,
            IReadOnlyDictionary<string, object?> row)
        {
            if (string.IsNullOrWhiteSpace(tableName))
            {
                throw new ArgumentException("Table name cannot be null or whitespace.", nameof(tableName));
            }

            ArgumentNullException.ThrowIfNull(context);
            ArgumentNullException.ThrowIfNull(row);

            List<RowLevelPolicy> applicable = GetApplicablePolicies(tableName, operation);
            if (applicable.Count == 0)
            {
                return new PolicyEvaluationResult(
                    Allowed: _allowWhenNoPolicies,
                    MatchedPermissive: _allowWhenNoPolicies,
                    FailedRestrictive: null,
                    AppliedPolicies: Array.Empty<string>(),
                    Reason: _allowWhenNoPolicies
                        ? "No active RLS policies; default allow."
                        : "No active RLS policies; default deny.");
            }

            List<string> applied = applicable.Select(p => p.Name).ToList();
            List<RowLevelPolicy> restrictive = applicable.Where(p => p.Effect == PolicyEffect.Restrictive).ToList();
            List<RowLevelPolicy> permissive = applicable.Where(p => p.Effect == PolicyEffect.Permissive).ToList();

            foreach (RowLevelPolicy policy in restrictive)
            {
                if (!policy.Predicate(context, row))
                {
                    return new PolicyEvaluationResult(
                        Allowed: false,
                        MatchedPermissive: false,
                        FailedRestrictive: policy.Name,
                        AppliedPolicies: applied,
                        Reason: $"Denied by restrictive policy '{policy.Name}'.");
                }
            }

            if (permissive.Count == 0)
            {
                return new PolicyEvaluationResult(
                    Allowed: true,
                    MatchedPermissive: true,
                    FailedRestrictive: null,
                    AppliedPolicies: applied,
                    Reason: "All restrictive policies passed.");
            }

            foreach (RowLevelPolicy policy in permissive)
            {
                if (policy.Predicate(context, row))
                {
                    return new PolicyEvaluationResult(
                        Allowed: true,
                        MatchedPermissive: true,
                        FailedRestrictive: null,
                        AppliedPolicies: applied,
                        Reason: $"Allowed by permissive policy '{policy.Name}'.");
                }
            }

            return new PolicyEvaluationResult(
                Allowed: false,
                MatchedPermissive: false,
                FailedRestrictive: null,
                AppliedPolicies: applied,
                Reason: "No permissive policy matched the row.");
        }

        public IReadOnlyList<IReadOnlyDictionary<string, object?>> FilterRows(
            string tableName,
            PolicyOperation operation,
            SecurityContext context,
            IEnumerable<IReadOnlyDictionary<string, object?>> rows)
        {
            ArgumentNullException.ThrowIfNull(rows);

            List<IReadOnlyDictionary<string, object?>> result = new List<IReadOnlyDictionary<string, object?>>();
            foreach (IReadOnlyDictionary<string, object?> row in rows)
            {
                if (EvaluateRow(tableName, operation, context, row).Allowed)
                {
                    result.Add(row);
                }
            }

            return result;
        }

        public static Func<SecurityContext, IReadOnlyDictionary<string, object?>, bool> TenantMatches(string columnName)
        {
            return (ctx, row) =>
            {
                if (ctx.TenantId is null || !row.TryGetValue(columnName, out object? value) || value is null)
                {
                    return false;
                }

                return string.Equals(value.ToString(), ctx.TenantId, StringComparison.OrdinalIgnoreCase);
            };
        }

        public static Func<SecurityContext, IReadOnlyDictionary<string, object?>, bool> OwnerMatches(string columnName)
        {
            return (ctx, row) =>
            {
                if (!row.TryGetValue(columnName, out object? value) || value is null)
                {
                    return false;
                }

                return string.Equals(value.ToString(), ctx.UserId, StringComparison.OrdinalIgnoreCase);
            };
        }

        public static Func<SecurityContext, IReadOnlyDictionary<string, object?>, bool> RoleIn(params string[] roles)
        {
            HashSet<string> allowed = new HashSet<string>(roles, StringComparer.OrdinalIgnoreCase);
            return (ctx, _) => ctx.Roles.Any(r => allowed.Contains(r));
        }

        public static Func<SecurityContext, IReadOnlyDictionary<string, object?>, bool> And(
            params Func<SecurityContext, IReadOnlyDictionary<string, object?>, bool>[] predicates)
        {
            return (ctx, row) => predicates.All(p => p(ctx, row));
        }

        public static Func<SecurityContext, IReadOnlyDictionary<string, object?>, bool> Or(
            params Func<SecurityContext, IReadOnlyDictionary<string, object?>, bool>[] predicates)
        {
            return (ctx, row) => predicates.Any(p => p(ctx, row));
        }

        public static Func<SecurityContext, IReadOnlyDictionary<string, object?>, bool> Not(
            Func<SecurityContext, IReadOnlyDictionary<string, object?>, bool> predicate)
        {
            return (ctx, row) => !predicate(ctx, row);
        }

        private List<RowLevelPolicy> GetApplicablePolicies(string tableName, PolicyOperation operation)
        {
            lock (_sync)
            {
                return _policies.Values
                    .Where(p =>
                        p.Enabled &&
                        string.Equals(p.TableName, tableName.Trim(), StringComparison.OrdinalIgnoreCase) &&
                        (p.Operation == PolicyOperation.All || p.Operation == operation))
                    .OrderBy(p => p.Priority)
                    .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
        }
    }
}
