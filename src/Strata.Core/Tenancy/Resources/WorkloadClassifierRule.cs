using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Tenancy.Resources;

public enum WorkloadMatchOperator
{
    Equals,
    StartsWith,
    Contains
}

public sealed record WorkloadRequest(
    string TenantId,
    string UserRole,
    string SqlText,
    long EstimatedCost,
    long EstimatedRows,
    TimeSpan TimeOfDay,
    IReadOnlyDictionary<string, string>? Tags = null);

public sealed record ClassificationResult(
    string PoolName,
    string MatchedRuleId,
    int Priority,
    int Precedence,
    bool UsedDefaultFallback);

public sealed class WorkloadClassifierRule
{
    private readonly HashSet<string> _requiredRoles;

    public WorkloadClassifierRule(
        string ruleId,
        string targetPool,
        int priority = 5,
        int precedence = 0,
        string? tenantPattern = null,
        WorkloadMatchOperator tenantOperator = WorkloadMatchOperator.Equals,
        IEnumerable<string>? requiredRoles = null,
        string? sqlPrefix = null,
        long? minEstimatedCost = null,
        long? maxEstimatedCost = null,
        long? minEstimatedRows = null,
        TimeSpan? windowStart = null,
        TimeSpan? windowEnd = null,
        string? requiredTagKey = null,
        string? requiredTagValue = null,
        bool isEnabled = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ruleId);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPool);
        if (minEstimatedCost.HasValue && maxEstimatedCost.HasValue && minEstimatedCost.Value > maxEstimatedCost.Value)
        {
            throw new ArgumentOutOfRangeException(nameof(minEstimatedCost), "Min estimated cost cannot exceed max estimated cost.");
        }

        if (minEstimatedRows is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(minEstimatedRows), "Min estimated rows cannot be negative.");
        }

        if (windowStart.HasValue != windowEnd.HasValue)
        {
            throw new ArgumentException("Both windowStart and windowEnd must be provided together.");
        }

        RuleId = ruleId;
        TargetPool = targetPool;
        Priority = priority;
        Precedence = precedence;
        TenantPattern = string.IsNullOrWhiteSpace(tenantPattern) ? null : tenantPattern;
        TenantOperator = tenantOperator;
        _requiredRoles = requiredRoles is null
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(requiredRoles.Where(static r => !string.IsNullOrWhiteSpace(r)), StringComparer.OrdinalIgnoreCase);
        SqlPrefix = string.IsNullOrWhiteSpace(sqlPrefix) ? null : sqlPrefix.Trim();
        MinEstimatedCost = minEstimatedCost;
        MaxEstimatedCost = maxEstimatedCost;
        MinEstimatedRows = minEstimatedRows;
        WindowStart = windowStart;
        WindowEnd = windowEnd;
        RequiredTagKey = string.IsNullOrWhiteSpace(requiredTagKey) ? null : requiredTagKey;
        RequiredTagValue = requiredTagValue;
        IsEnabled = isEnabled;
    }

    public string RuleId { get; }
    public string TargetPool { get; }
    public int Priority { get; }
    public int Precedence { get; }
    public string? TenantPattern { get; }
    public WorkloadMatchOperator TenantOperator { get; }
    public IReadOnlyCollection<string> RequiredRoles => _requiredRoles;
    public string? SqlPrefix { get; }
    public long? MinEstimatedCost { get; }
    public long? MaxEstimatedCost { get; }
    public long? MinEstimatedRows { get; }
    public TimeSpan? WindowStart { get; }
    public TimeSpan? WindowEnd { get; }
    public string? RequiredTagKey { get; }
    public string? RequiredTagValue { get; }
    public bool IsEnabled { get; internal set; }

    public int ComputeSpecificity()
    {
        int score = 0;
        if (TenantPattern is not null) score++;
        if (_requiredRoles.Count > 0) score++;
        if (SqlPrefix is not null) score++;
        if (MinEstimatedCost.HasValue) score++;
        if (MaxEstimatedCost.HasValue) score++;
        if (MinEstimatedRows.HasValue) score++;
        if (WindowStart.HasValue) score++;
        if (RequiredTagKey is not null) score++;
        return score;
    }

    public bool Matches(WorkloadRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!IsEnabled)
        {
            return false;
        }

        if (TenantPattern is not null && !MatchesText(request.TenantId, TenantPattern, TenantOperator))
        {
            return false;
        }

        if (_requiredRoles.Count > 0 && !_requiredRoles.Contains(request.UserRole))
        {
            return false;
        }

        if (SqlPrefix is not null)
        {
            string normalizedSql = StripLeadingCommentsAndWhitespace(request.SqlText);
            if (!normalizedSql.StartsWith(SqlPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        if (MinEstimatedCost.HasValue && request.EstimatedCost < MinEstimatedCost.Value)
        {
            return false;
        }

        if (MaxEstimatedCost.HasValue && request.EstimatedCost > MaxEstimatedCost.Value)
        {
            return false;
        }

        if (MinEstimatedRows.HasValue && request.EstimatedRows < MinEstimatedRows.Value)
        {
            return false;
        }

        if (WindowStart.HasValue && WindowEnd.HasValue && !IsWithinWindow(request.TimeOfDay, WindowStart.Value, WindowEnd.Value))
        {
            return false;
        }

        if (RequiredTagKey is not null)
        {
            if (request.Tags is null || !request.Tags.TryGetValue(RequiredTagKey, out string? actualValue))
            {
                return false;
            }

            if (RequiredTagValue is not null && !string.Equals(actualValue, RequiredTagValue, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static bool MatchesText(string value, string pattern, WorkloadMatchOperator op) =>
        op switch
        {
            WorkloadMatchOperator.Equals => string.Equals(value, pattern, StringComparison.OrdinalIgnoreCase),
            WorkloadMatchOperator.StartsWith => value.StartsWith(pattern, StringComparison.OrdinalIgnoreCase),
            WorkloadMatchOperator.Contains => value.Contains(pattern, StringComparison.OrdinalIgnoreCase),
            _ => false
        };

    private static bool IsWithinWindow(TimeSpan time, TimeSpan start, TimeSpan end)
    {
        if (start <= end)
        {
            return time >= start && time <= end;
        }

        return time >= start || time <= end;
    }

    private static string StripLeadingCommentsAndWhitespace(string sql)
    {
        ReadOnlySpan<char> span = sql.AsSpan();
        while (span.Length > 0)
        {
            span = span.TrimStart();
            if (span.StartsWith("--", StringComparison.Ordinal))
            {
                int newline = span.IndexOf('\n');
                span = newline >= 0 ? span[(newline + 1)..] : ReadOnlySpan<char>.Empty;
            }
            else if (span.StartsWith("/*", StringComparison.Ordinal))
            {
                int close = span.IndexOf("*/", StringComparison.Ordinal);
                span = close >= 0 ? span[(close + 2)..] : ReadOnlySpan<char>.Empty;
            }
            else
            {
                break;
            }
        }

        return span.ToString();
    }
}

public sealed class WorkloadClassifierEngine
{
    private readonly List<WorkloadClassifierRule> _rules = [];
    private readonly string _defaultPool;
    private readonly int _defaultPriority;

    public WorkloadClassifierEngine(string defaultPool = "default", int defaultPriority = 5)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(defaultPool);
        _defaultPool = defaultPool;
        _defaultPriority = defaultPriority;
    }

    public void AddRule(WorkloadClassifierRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        if (_rules.Any(r => string.Equals(r.RuleId, rule.RuleId, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException($"Rule '{rule.RuleId}' already exists.");
        }

        _rules.Add(rule);
    }

    public bool RemoveRule(string ruleId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ruleId);
        int idx = _rules.FindIndex(r => string.Equals(r.RuleId, ruleId, StringComparison.Ordinal));
        if (idx < 0)
        {
            return false;
        }

        _rules.RemoveAt(idx);
        return true;
    }

    public bool SetRuleEnabled(string ruleId, bool enabled)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ruleId);
        WorkloadClassifierRule? rule = _rules.FirstOrDefault(r => string.Equals(r.RuleId, ruleId, StringComparison.Ordinal));
        if (rule is null)
        {
            return false;
        }

        rule.IsEnabled = enabled;
        return true;
    }

    public IReadOnlyList<WorkloadClassifierRule> GetRules() =>
        _rules
            .OrderByDescending(static r => r.Precedence)
            .ThenByDescending(static r => r.ComputeSpecificity())
            .ThenBy(static r => r.RuleId, StringComparer.Ordinal)
            .ToList();

    public ClassificationResult Classify(WorkloadRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        foreach (WorkloadClassifierRule rule in GetRules())
        {
            if (rule.Matches(request))
            {
                return new ClassificationResult(rule.TargetPool, rule.RuleId, rule.Priority, rule.Precedence, false);
            }
        }

        return new ClassificationResult(_defaultPool, "fallback", _defaultPriority, int.MinValue, true);
    }
}
