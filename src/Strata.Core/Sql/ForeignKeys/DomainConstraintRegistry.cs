using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Strata.Core.Sql.ForeignKeys;

public sealed record DomainCheckRule(
    string Name,
    Func<object?, bool> Predicate,
    string ErrorMessage);

public sealed record DomainValidationResult(
    bool IsValid,
    string DomainName,
    IReadOnlyList<string> Errors);

public sealed class DomainDefinition
{
    private readonly List<DomainCheckRule> _rules;
    private readonly HashSet<string> _dependentColumns = new(StringComparer.OrdinalIgnoreCase);

    internal DomainDefinition(
        string name,
        string baseType,
        bool isNullable,
        object? defaultValue,
        string? parentDomainName,
        IEnumerable<DomainCheckRule>? rules)
    {
        Name = name;
        BaseType = baseType;
        IsNullable = isNullable;
        DefaultValue = defaultValue;
        ParentDomainName = parentDomainName;
        _rules = rules?.ToList() ?? new List<DomainCheckRule>();
    }

    public string Name { get; }

    public string BaseType { get; }

    public bool IsNullable { get; }

    public object? DefaultValue { get; }

    public string? ParentDomainName { get; }

    public IReadOnlyList<DomainCheckRule> Rules => _rules;

    public IReadOnlyCollection<string> DependentColumns => _dependentColumns;

    internal void AddRule(DomainCheckRule rule)
    {
        if (_rules.Any(r => string.Equals(r.Name, rule.Name, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException($"Check rule '{rule.Name}' already exists on domain '{Name}'.");
        }

        _rules.Add(rule);
    }

    internal bool RemoveRule(string ruleName)
    {
        int removed = _rules.RemoveAll(r => string.Equals(r.Name, ruleName, StringComparison.OrdinalIgnoreCase));
        return removed > 0;
    }

    internal void AddColumnUsage(string qualifiedColumnName)
    {
        _dependentColumns.Add(qualifiedColumnName);
    }

    internal void RemoveColumnUsage(string qualifiedColumnName)
    {
        _dependentColumns.Remove(qualifiedColumnName);
    }
}

public sealed class DomainConstraintRegistry
{
    private readonly Dictionary<string, DomainDefinition> _domains = new(StringComparer.OrdinalIgnoreCase);

    public int Count => _domains.Count;

    public void CreateDomain(
        string name,
        string baseType,
        bool isNullable = true,
        object? defaultValue = null,
        string? parentDomainName = null,
        IEnumerable<DomainCheckRule>? rules = null)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Domain name cannot be null or whitespace.", nameof(name));
        }

        if (string.IsNullOrWhiteSpace(baseType))
        {
            throw new ArgumentException("Base type cannot be null or whitespace.", nameof(baseType));
        }

        if (_domains.ContainsKey(name))
        {
            throw new InvalidOperationException($"Domain '{name}' already exists.");
        }

        if (parentDomainName is not null)
        {
            DomainDefinition parent = GetDomain(parentDomainName);
            if (!string.Equals(parent.BaseType, baseType, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Child domain '{name}' base type '{baseType}' does not match parent domain '{parent.Name}' base type '{parent.BaseType}'.");
            }
        }

        List<DomainCheckRule> ruleList = new();
        if (rules is not null)
        {
            HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
            foreach (DomainCheckRule rule in rules)
            {
                ArgumentNullException.ThrowIfNull(rule);
                if (string.IsNullOrWhiteSpace(rule.Name))
                {
                    throw new ArgumentException("Check rule name cannot be null or whitespace.", nameof(rules));
                }

                if (!seen.Add(rule.Name))
                {
                    throw new InvalidOperationException($"Duplicate check rule '{rule.Name}' on domain '{name}'.");
                }

                ruleList.Add(rule);
            }
        }

        DomainDefinition definition = new(name, baseType, isNullable, defaultValue, parentDomainName, ruleList);
        _domains[name] = definition;

        if (defaultValue is not null)
        {
            DomainValidationResult check = ValidateValue(name, defaultValue);
            if (!check.IsValid)
            {
                _domains.Remove(name);
                throw new InvalidOperationException(
                    $"Default value for domain '{name}' violates constraints: {string.Join("; ", check.Errors)}");
            }
        }
    }

    public DomainDefinition GetDomain(string domainName)
    {
        if (!_domains.TryGetValue(domainName, out DomainDefinition? domain))
        {
            throw new KeyNotFoundException($"Domain '{domainName}' does not exist.");
        }

        return domain;
    }

    public IReadOnlyList<string> GetDomainNames()
    {
        return _domains.Keys.OrderBy(static k => k, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public void AddCheckRule(string domainName, DomainCheckRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        if (string.IsNullOrWhiteSpace(rule.Name))
        {
            throw new ArgumentException("Check rule name cannot be null or whitespace.", nameof(rule));
        }

        GetDomain(domainName).AddRule(rule);
    }

    public bool RemoveCheckRule(string domainName, string ruleName)
    {
        return GetDomain(domainName).RemoveRule(ruleName);
    }

    public void RegisterColumnUsage(string domainName, string qualifiedColumnName)
    {
        if (string.IsNullOrWhiteSpace(qualifiedColumnName))
        {
            throw new ArgumentException("Qualified column name cannot be null or whitespace.", nameof(qualifiedColumnName));
        }

        GetDomain(domainName).AddColumnUsage(qualifiedColumnName);
    }

    public void UnregisterColumnUsage(string domainName, string qualifiedColumnName)
    {
        GetDomain(domainName).RemoveColumnUsage(qualifiedColumnName);
    }

    public IReadOnlyList<string> DropDomain(string domainName, bool cascade = false)
    {
        DomainDefinition target = GetDomain(domainName);
        List<DomainDefinition> children = _domains.Values
            .Where(d => string.Equals(d.ParentDomainName, target.Name, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (!cascade && (children.Count > 0 || target.DependentColumns.Count > 0))
        {
            throw new InvalidOperationException(
                $"Cannot drop domain '{target.Name}' because it has {children.Count} child domain(s) and {target.DependentColumns.Count} dependent column(s). Use CASCADE.");
        }

        List<string> dropped = new();
        foreach (DomainDefinition child in children)
        {
            dropped.AddRange(DropDomain(child.Name, true));
        }

        _domains.Remove(target.Name);
        dropped.Add(target.Name);
        return dropped;
    }

    public DomainValidationResult ValidateValue(string domainName, object? value)
    {
        List<DomainDefinition> chain = BuildInheritanceChain(domainName);
        List<string> errors = new();

        foreach (DomainDefinition domain in chain)
        {
            if (value is null && !domain.IsNullable)
            {
                errors.Add($"Domain '{domain.Name}' does not allow NULL values.");
                continue;
            }

            foreach (DomainCheckRule rule in domain.Rules)
            {
                if (!rule.Predicate(value))
                {
                    errors.Add($"[{domain.Name}.{rule.Name}] {rule.ErrorMessage}");
                }
            }
        }

        return new DomainValidationResult(errors.Count == 0, domainName, errors);
    }

    public object? ResolveDefaultValue(string domainName)
    {
        DomainDefinition? current = GetDomain(domainName);
        while (current is not null)
        {
            if (current.DefaultValue is not null)
            {
                return current.DefaultValue;
            }

            current = current.ParentDomainName is not null ? GetDomain(current.ParentDomainName) : null;
        }

        return null;
    }

    public static DomainCheckRule CreateRangeRule(string name, decimal min, decimal max)
    {
        if (min > max)
        {
            throw new ArgumentException("Minimum value cannot exceed maximum value.", nameof(min));
        }

        return new DomainCheckRule(
            name,
            value =>
            {
                if (value is null)
                {
                    return true;
                }

                decimal numeric = Convert.ToDecimal(value, CultureInfo.InvariantCulture);
                return numeric >= min && numeric <= max;
            },
            $"Value must be between {min} and {max}.");
    }

    public static DomainCheckRule CreateLengthRule(string name, int minLength, int maxLength)
    {
        if (minLength < 0 || maxLength < minLength)
        {
            throw new ArgumentException("Invalid length bounds specified.");
        }

        return new DomainCheckRule(
            name,
            value =>
            {
                if (value is null)
                {
                    return true;
                }

                string text = value.ToString() ?? string.Empty;
                return text.Length >= minLength && text.Length <= maxLength;
            },
            $"Length must be between {minLength} and {maxLength} characters.");
    }

    public static DomainCheckRule CreateAllowedValuesRule(string name, IEnumerable<string> allowedValues, bool ignoreCase = false)
    {
        ArgumentNullException.ThrowIfNull(allowedValues);
        StringComparer comparer = ignoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        HashSet<string> set = new(allowedValues, comparer);
        return new DomainCheckRule(
            name,
            value => value is null || set.Contains(value.ToString() ?? string.Empty),
            $"Value must be one of: {string.Join(", ", set.OrderBy(static v => v, StringComparer.Ordinal))}.");
    }

    private List<DomainDefinition> BuildInheritanceChain(string domainName)
    {
        List<DomainDefinition> chain = new();
        HashSet<string> visited = new(StringComparer.OrdinalIgnoreCase);
        DomainDefinition? current = GetDomain(domainName);

        while (current is not null)
        {
            if (!visited.Add(current.Name))
            {
                throw new InvalidOperationException($"Domain inheritance cycle detected at '{current.Name}'.");
            }

            chain.Add(current);
            current = current.ParentDomainName is not null ? GetDomain(current.ParentDomainName) : null;
        }

        chain.Reverse();
        return chain;
    }
}
