using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Strata.Core.Tenancy.Governance;

public enum ScanLimitAction
{
    Allow,
    Warn,
    Reject
}

public sealed record ScanLimitPolicy(
    long GlobalMaxRows,
    double WarningThresholdRatio = 0.8,
    bool AllowOverrideForExactKeyLookup = true);

public sealed record TableScanRequest(
    string TableName,
    long EstimatedRows,
    bool IsExactKeyLookup = false,
    bool PartitionFilterApplied = false);

public sealed record ScanEvaluationResult(
    ScanLimitAction Action,
    long TotalEstimatedRows,
    long EffectiveLimit,
    long RemainingRows,
    IReadOnlyList<string> ViolatingTables,
    string Reason);

public sealed class MaxScanRowLimiter
{
    private readonly ScanLimitPolicy _policy;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, long> _tenantLimits = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string TenantId, string QueryId), QueryScanState> _activeQueries = new();

    private sealed class QueryScanState
    {
        public required long Limit { get; init; }
        public long ConsumedRows { get; set; }
    }

    public MaxScanRowLimiter(ScanLimitPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (policy.GlobalMaxRows <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(policy), "GlobalMaxRows must be greater than zero.");
        }

        if (policy.WarningThresholdRatio <= 0.0 || policy.WarningThresholdRatio >= 1.0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(policy),
                "WarningThresholdRatio must be strictly between 0.0 and 1.0.");
        }

        _policy = policy;
    }

    public ScanLimitPolicy Policy => _policy;

    public void SetTenantLimit(string tenantId, long maxRows)
    {
        ValidateIdentifier(tenantId, nameof(tenantId));
        if (maxRows <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxRows), "Tenant max rows must be greater than zero.");
        }

        lock (_gate)
        {
            _tenantLimits[tenantId] = maxRows;
        }
    }

    public bool RemoveTenantLimit(string tenantId)
    {
        ValidateIdentifier(tenantId, nameof(tenantId));
        lock (_gate)
        {
            return _tenantLimits.Remove(tenantId);
        }
    }

    public long GetEffectiveLimit(string tenantId)
    {
        ValidateIdentifier(tenantId, nameof(tenantId));
        lock (_gate)
        {
            return _tenantLimits.TryGetValue(tenantId, out long limit)
                ? Math.Min(limit, _policy.GlobalMaxRows)
                : _policy.GlobalMaxRows;
        }
    }

    public ScanEvaluationResult EvaluatePlan(string tenantId, IReadOnlyList<TableScanRequest> scans)
    {
        ValidateIdentifier(tenantId, nameof(tenantId));
        ArgumentNullException.ThrowIfNull(scans);

        long effectiveLimit = GetEffectiveLimit(tenantId);
        long warningThreshold = (long)Math.Floor(effectiveLimit * _policy.WarningThresholdRatio);
        long totalEstimated = 0;
        List<string> violatingTables = [];

        foreach (TableScanRequest scan in scans)
        {
            if (string.IsNullOrWhiteSpace(scan.TableName))
            {
                throw new ArgumentException("TableName must not be empty.", nameof(scans));
            }

            if (scan.EstimatedRows < 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(scans),
                    $"EstimatedRows for table '{scan.TableName}' cannot be negative.");
            }

            if (_policy.AllowOverrideForExactKeyLookup && scan.IsExactKeyLookup && scan.EstimatedRows <= 1)
            {
                continue;
            }

            totalEstimated = SaturatingAdd(totalEstimated, scan.EstimatedRows);
            if (scan.EstimatedRows > effectiveLimit && !violatingTables.Contains(scan.TableName, StringComparer.OrdinalIgnoreCase))
            {
                violatingTables.Add(scan.TableName);
            }
        }

        if (totalEstimated > effectiveLimit)
        {
            if (violatingTables.Count == 0 && scans.Count > 0)
            {
                violatingTables.AddRange(
                    scans.OrderByDescending(static s => s.EstimatedRows)
                         .Select(static s => s.TableName)
                         .Distinct(StringComparer.OrdinalIgnoreCase));
            }

            return new ScanEvaluationResult(
                ScanLimitAction.Reject,
                totalEstimated,
                effectiveLimit,
                0,
                violatingTables,
                $"Estimated scan of {totalEstimated} rows exceeds effective limit of {effectiveLimit} for tenant '{tenantId}'.");
        }

        long remaining = effectiveLimit - totalEstimated;
        if (totalEstimated >= warningThreshold)
        {
            return new ScanEvaluationResult(
                ScanLimitAction.Warn,
                totalEstimated,
                effectiveLimit,
                remaining,
                violatingTables,
                $"Estimated scan of {totalEstimated} rows reached warning threshold ({warningThreshold}) for tenant '{tenantId}'.");
        }

        return new ScanEvaluationResult(
            ScanLimitAction.Allow,
            totalEstimated,
            effectiveLimit,
            remaining,
            [],
            "Scan estimate is within configured limits.");
    }

    public void BeginQuery(string tenantId, string queryId, long? customLimitOverride = null)
    {
        ValidateIdentifier(tenantId, nameof(tenantId));
        ValidateIdentifier(queryId, nameof(queryId));

        long baseLimit = GetEffectiveLimit(tenantId);
        long resolvedLimit = customLimitOverride.HasValue
            ? (customLimitOverride.Value > 0
                ? Math.Min(customLimitOverride.Value, baseLimit)
                : throw new ArgumentOutOfRangeException(nameof(customLimitOverride), "Custom limit must be positive."))
            : baseLimit;

        lock (_gate)
        {
            var key = (tenantId.ToUpperInvariant(), queryId);
            if (!_activeQueries.TryAdd(key, new QueryScanState { Limit = resolvedLimit }))
            {
                throw new InvalidOperationException($"Query '{queryId}' is already active for tenant '{tenantId}'.");
            }
        }
    }

    public ScanEvaluationResult RecordRowsScanned(string tenantId, string queryId, long rowCount)
    {
        ValidateIdentifier(tenantId, nameof(tenantId));
        ValidateIdentifier(queryId, nameof(queryId));
        if (rowCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(rowCount), "Row count cannot be negative.");
        }

        lock (_gate)
        {
            var key = (tenantId.ToUpperInvariant(), queryId);
            if (!_activeQueries.TryGetValue(key, out QueryScanState? state))
            {
                throw new InvalidOperationException($"Query '{queryId}' is not active for tenant '{tenantId}'.");
            }

            long nextTotal = SaturatingAdd(state.ConsumedRows, rowCount);
            state.ConsumedRows = nextTotal;

            if (nextTotal > state.Limit)
            {
                return new ScanEvaluationResult(
                    ScanLimitAction.Reject,
                    nextTotal,
                    state.Limit,
                    0,
                    [],
                    $"Runtime scan of {nextTotal} rows exceeded limit {state.Limit} for query '{queryId}'.");
            }

            long warningThreshold = (long)Math.Floor(state.Limit * _policy.WarningThresholdRatio);
            long remaining = state.Limit - nextTotal;
            ScanLimitAction action = nextTotal >= warningThreshold ? ScanLimitAction.Warn : ScanLimitAction.Allow;
            string reason = action == ScanLimitAction.Warn
                ? $"Runtime scan approaching limit ({nextTotal}/{state.Limit})."
                : "Runtime scan within limit.";

            return new ScanEvaluationResult(action, nextTotal, state.Limit, remaining, [], reason);
        }
    }

    public bool CompleteQuery(string tenantId, string queryId)
    {
        ValidateIdentifier(tenantId, nameof(tenantId));
        ValidateIdentifier(queryId, nameof(queryId));
        lock (_gate)
        {
            return _activeQueries.Remove((tenantId.ToUpperInvariant(), queryId));
        }
    }

    public long GetQueryConsumedRows(string tenantId, string queryId)
    {
        ValidateIdentifier(tenantId, nameof(tenantId));
        ValidateIdentifier(queryId, nameof(queryId));
        lock (_gate)
        {
            return _activeQueries.TryGetValue((tenantId.ToUpperInvariant(), queryId), out QueryScanState? state)
                ? state.ConsumedRows
                : 0;
        }
    }

    public int GetTenantActiveQueryCount(string tenantId)
    {
        ValidateIdentifier(tenantId, nameof(tenantId));
        string normalized = tenantId.ToUpperInvariant();
        lock (_gate)
        {
            return _activeQueries.Keys.Count(k => k.TenantId == normalized);
        }
    }

    private static long SaturatingAdd(long a, long b)
    {
        return long.MaxValue - a < b ? long.MaxValue : a + b;
    }

    private static void ValidateIdentifier(string value, string paramName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("Identifier must not be null or whitespace.", paramName);
        }
    }
}
