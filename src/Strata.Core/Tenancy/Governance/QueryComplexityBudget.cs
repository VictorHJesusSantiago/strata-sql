using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Strata.Core.Tenancy.Governance;

public sealed record ComplexityWeights(
    double BaseQueryCost = 1.0,
    double PerJoinCost = 8.0,
    double PerAggregationCost = 5.0,
    double PerSortCost = 4.0,
    double PerWindowFunctionCost = 10.0,
    double PerUnionBranchCost = 6.0,
    double RowsPerComplexityPoint = 10_000.0,
    double DepthExponentBase = 2.0,
    double DistinctPenalty = 6.0,
    double RecursiveCtePenalty = 25.0);

public sealed record QueryShape(
    int JoinCount = 0,
    int SubqueryDepth = 0,
    int AggregationCount = 0,
    int SortCount = 0,
    int WindowFunctionCount = 0,
    int UnionBranchCount = 0,
    long EstimatedScanRows = 0,
    bool ContainsDistinct = false,
    bool ContainsRecursiveCte = false);

public sealed record ComplexityScore(
    double TotalScore,
    IReadOnlyDictionary<string, double> Breakdown,
    bool ExceedsSingleQueryLimit,
    bool ExceedsTenantWindowBudget);

public sealed record TenantBudgetState(
    string TenantId,
    double WindowBudget,
    double UsedInWindow,
    double RemainingBudget,
    int QueryCountInWindow,
    DateTimeOffset WindowResetUtc);

public sealed class QueryComplexityBudget
{
    private readonly ComplexityWeights _weights;
    private readonly double _maxSingleQueryScore;
    private readonly double _defaultTenantWindowBudget;
    private readonly TimeSpan _windowDuration;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, double> _tenantBudgets = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<(DateTimeOffset Timestamp, double Score)>> _ledger = new(StringComparer.OrdinalIgnoreCase);

    public QueryComplexityBudget(
        ComplexityWeights weights,
        double maxSingleQueryScore,
        double defaultTenantWindowBudget,
        TimeSpan windowDuration,
        Func<DateTimeOffset>? clock = null)
    {
        ArgumentNullException.ThrowIfNull(weights);
        if (weights.RowsPerComplexityPoint <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(weights), "RowsPerComplexityPoint must be positive.");
        }

        if (weights.DepthExponentBase < 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(weights), "DepthExponentBase must be >= 1.0.");
        }

        if (maxSingleQueryScore <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxSingleQueryScore), "Max single query score must be positive.");
        }

        if (defaultTenantWindowBudget <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(defaultTenantWindowBudget), "Default tenant window budget must be positive.");
        }

        if (windowDuration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(windowDuration), "Window duration must be positive.");
        }

        _weights = weights;
        _maxSingleQueryScore = maxSingleQueryScore;
        _defaultTenantWindowBudget = defaultTenantWindowBudget;
        _windowDuration = windowDuration;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public void SetTenantWindowBudget(string tenantId, double budget)
    {
        ValidateTenantId(tenantId);
        if (budget <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(budget), "Tenant window budget must be positive.");
        }

        lock (_gate)
        {
            _tenantBudgets[tenantId] = budget;
        }
    }

    public ComplexityScore CalculateScore(QueryShape shape)
    {
        ArgumentNullException.ThrowIfNull(shape);
        ValidateShape(shape);

        double subqueryCost = shape.SubqueryDepth > 0
            ? (Math.Pow(_weights.DepthExponentBase, shape.SubqueryDepth) - 1.0) * 5.0
            : 0.0;

        Dictionary<string, double> breakdown = new(StringComparer.Ordinal)
        {
            ["base"] = _weights.BaseQueryCost,
            ["joins"] = shape.JoinCount * _weights.PerJoinCost,
            ["subqueries"] = subqueryCost,
            ["aggregations"] = shape.AggregationCount * _weights.PerAggregationCost,
            ["sorts"] = shape.SortCount * _weights.PerSortCost,
            ["windows"] = shape.WindowFunctionCount * _weights.PerWindowFunctionCost,
            ["unions"] = shape.UnionBranchCount * _weights.PerUnionBranchCost,
            ["scan"] = shape.EstimatedScanRows / _weights.RowsPerComplexityPoint,
            ["distinct"] = shape.ContainsDistinct ? _weights.DistinctPenalty : 0.0,
            ["recursive"] = shape.ContainsRecursiveCte ? _weights.RecursiveCtePenalty : 0.0
        };

        double total = breakdown.Values.Sum();
        return new ComplexityScore(
            total,
            breakdown,
            total > _maxSingleQueryScore,
            false);
    }

    public bool TryAcquireBudget(
        string tenantId,
        QueryShape shape,
        out ComplexityScore score,
        out string? rejectionReason)
    {
        ValidateTenantId(tenantId);
        ComplexityScore baseScore = CalculateScore(shape);

        if (baseScore.ExceedsSingleQueryLimit)
        {
            score = baseScore;
            rejectionReason = $"Query complexity {baseScore.TotalScore:F2} exceeds single-query limit {_maxSingleQueryScore:F2}.";
            return false;
        }

        lock (_gate)
        {
            DateTimeOffset now = _clock();
            List<(DateTimeOffset Timestamp, double Score)> entries = GetPrunedLedgerLocked(tenantId, now);
            double limit = GetTenantBudgetLocked(tenantId);
            double used = entries.Sum(static e => e.Score);

            if (used + baseScore.TotalScore > limit)
            {
                score = baseScore with { ExceedsTenantWindowBudget = true };
                rejectionReason =
                    $"Tenant '{tenantId}' budget exhausted ({used:F2} + {baseScore.TotalScore:F2} > {limit:F2}).";
                return false;
            }

            entries.Add((now, baseScore.TotalScore));
            score = baseScore;
            rejectionReason = null;
            return true;
        }
    }

    public TenantBudgetState GetTenantBudgetState(string tenantId)
    {
        ValidateTenantId(tenantId);
        lock (_gate)
        {
            DateTimeOffset now = _clock();
            List<(DateTimeOffset Timestamp, double Score)> entries = GetPrunedLedgerLocked(tenantId, now);
            double limit = GetTenantBudgetLocked(tenantId);
            double used = entries.Sum(static e => e.Score);
            DateTimeOffset resetAt = entries.Count > 0
                ? entries[0].Timestamp + _windowDuration
                : now + _windowDuration;

            return new TenantBudgetState(
                tenantId,
                limit,
                used,
                Math.Max(0.0, limit - used),
                entries.Count,
                resetAt);
        }
    }

    public void ResetTenantBudget(string tenantId)
    {
        ValidateTenantId(tenantId);
        lock (_gate)
        {
            _ledger.Remove(tenantId);
        }
    }

    public bool RefundLatestQuery(string tenantId)
    {
        ValidateTenantId(tenantId);
        lock (_gate)
        {
            DateTimeOffset now = _clock();
            List<(DateTimeOffset Timestamp, double Score)> entries = GetPrunedLedgerLocked(tenantId, now);
            if (entries.Count == 0)
            {
                return false;
            }

            entries.RemoveAt(entries.Count - 1);
            return true;
        }
    }

    private double GetTenantBudgetLocked(string tenantId) =>
        _tenantBudgets.TryGetValue(tenantId, out double budget) ? budget : _defaultTenantWindowBudget;

    private List<(DateTimeOffset Timestamp, double Score)> GetPrunedLedgerLocked(string tenantId, DateTimeOffset now)
    {
        if (!_ledger.TryGetValue(tenantId, out List<(DateTimeOffset Timestamp, double Score)>? entries))
        {
            entries = [];
            _ledger[tenantId] = entries;
            return entries;
        }

        DateTimeOffset cutoff = now - _windowDuration;
        entries.RemoveAll(e => e.Timestamp <= cutoff);
        return entries;
    }

    private static void ValidateShape(QueryShape shape)
    {
        if (shape.JoinCount < 0 || shape.SubqueryDepth < 0 || shape.AggregationCount < 0 ||
            shape.SortCount < 0 || shape.WindowFunctionCount < 0 || shape.UnionBranchCount < 0 ||
            shape.EstimatedScanRows < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(shape), "QueryShape counts and row estimates cannot be negative.");
        }
    }

    private static void ValidateTenantId(string tenantId)
    {
        if (string.IsNullOrWhiteSpace(tenantId))
        {
            throw new ArgumentException("TenantId must not be null or whitespace.", nameof(tenantId));
        }
    }
}
