using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Index.Advisors;

public sealed record ColumnDistribution(
    string ColumnName,
    long TotalRows,
    long DistinctCount,
    long NullCount,
    long TopValueFrequency,
    bool HasMonotonicTrend = false);

public sealed record ColumnSelectivityMetric(
    string ColumnName,
    double DistinctRatio,
    double NullFraction,
    double SkewRatio,
    double EffectiveSelectivity,
    double EstimatedRowsPerValue);

public sealed record KeyOrderEvaluation(
    IReadOnlyList<string> OrderedColumns,
    double CompositeSelectivity,
    double LeadingSelectivity,
    double EstimatedCardinality,
    double AverageProbeCost,
    double Score,
    string Notes);

public sealed class KeySelectivityScorer
{
    private readonly double _correlationDampening;
    private readonly double _skewPenaltyWeight;
    private readonly double _nullPenaltyWeight;

    public KeySelectivityScorer(
        double correlationDampening = 0.72,
        double skewPenaltyWeight = 0.35,
        double nullPenaltyWeight = 0.25)
    {
        if (correlationDampening is <= 0.0 or > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(correlationDampening), "Correlation dampening must be in (0, 1].");
        }

        if (skewPenaltyWeight is < 0.0 or > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(skewPenaltyWeight), "Skew penalty weight must be in [0, 1].");
        }

        if (nullPenaltyWeight is < 0.0 or > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(nullPenaltyWeight), "Null penalty weight must be in [0, 1].");
        }

        _correlationDampening = correlationDampening;
        _skewPenaltyWeight = skewPenaltyWeight;
        _nullPenaltyWeight = nullPenaltyWeight;
    }

    public ColumnSelectivityMetric EvaluateColumn(ColumnDistribution distribution)
    {
        ValidateDistribution(distribution);

        if (distribution.TotalRows == 0)
        {
            return new ColumnSelectivityMetric(distribution.ColumnName.Trim(), 0.0, 0.0, 0.0, 0.0, 0.0);
        }

        var nonNullRows = Math.Max(0L, distribution.TotalRows - distribution.NullCount);
        var nullFraction = (double)distribution.NullCount / distribution.TotalRows;

        if (nonNullRows == 0 || distribution.DistinctCount == 0)
        {
            return new ColumnSelectivityMetric(distribution.ColumnName.Trim(), 0.0, Math.Round(nullFraction, 4), 1.0, 0.0, distribution.TotalRows);
        }

        var clampedDistinct = Math.Clamp(distribution.DistinctCount, 1L, nonNullRows);
        var clampedTopFreq = Math.Clamp(distribution.TopValueFrequency, 1L, nonNullRows);

        var distinctRatio = (double)clampedDistinct / nonNullRows;
        var skewRatio = (double)clampedTopFreq / nonNullRows;
        var expectedFreq = (double)nonNullRows / clampedDistinct;
        var skewExcess = Math.Max(0.0, skewRatio - (1.0 / clampedDistinct));

        var effective = distinctRatio * (1.0 - _skewPenaltyWeight * skewExcess) * (1.0 - _nullPenaltyWeight * nullFraction);
        effective = Math.Clamp(effective, 0.0, 1.0);

        return new ColumnSelectivityMetric(
            distribution.ColumnName.Trim(),
            Math.Round(distinctRatio, 6),
            Math.Round(nullFraction, 4),
            Math.Round(skewRatio, 4),
            Math.Round(effective, 6),
            Math.Round(expectedFreq, 2));
    }

    public KeyOrderEvaluation ScoreColumnOrder(
        IReadOnlyList<ColumnDistribution> distributions,
        IReadOnlyList<string> orderedColumns,
        IReadOnlySet<string>? rangeColumns = null)
    {
        ArgumentNullException.ThrowIfNull(distributions);
        ArgumentNullException.ThrowIfNull(orderedColumns);

        if (orderedColumns.Count == 0)
        {
            throw new ArgumentException("Ordered column list must not be empty.", nameof(orderedColumns));
        }

        var lookup = BuildDistributionLookup(distributions);
        var metrics = new List<ColumnSelectivityMetric>(orderedColumns.Count);
        var totalRows = 0L;
        var hasRangeBeforeEquality = false;
        var seenRange = false;

        foreach (var rawName in orderedColumns)
        {
            var key = rawName.Trim();
            if (!lookup.TryGetValue(key, out var dist))
            {
                throw new KeyNotFoundException($"Column distribution for '{key}' was not provided.");
            }

            totalRows = Math.Max(totalRows, dist.TotalRows);
            metrics.Add(EvaluateColumn(dist));

            var isRange = rangeColumns is not null && rangeColumns.Contains(key);
            if (isRange)
            {
                seenRange = true;
            }
            else if (seenRange)
            {
                hasRangeBeforeEquality = true;
            }
        }

        var leading = metrics[0].EffectiveSelectivity;
        var remainingUnmatched = 1.0;

        for (var i = 0; i < metrics.Count; i++)
        {
            var power = Math.Pow(_correlationDampening, i);
            var marginal = Math.Clamp(metrics[i].EffectiveSelectivity * power, 0.0, 1.0);
            var reduction = remainingUnmatched * marginal;
            remainingUnmatched = Math.Max(1e-9, remainingUnmatched - reduction);
        }

        var compositeSelectivity = Math.Clamp(1.0 - remainingUnmatched, 0.0, 1.0);
        var estimatedCardinality = totalRows > 0 ? Math.Max(1.0, Math.Round(totalRows * compositeSelectivity, 2)) : 0.0;
        var expectedLeafRows = totalRows > 0 ? Math.Max(1.0, totalRows * (1.0 - compositeSelectivity)) : 1.0;
        var averageProbeCost = totalRows > 0 ? Math.Log2(Math.Max(2.0, totalRows)) + Math.Log2(expectedLeafRows + 1.0) : 0.0;

        var equalityOrderMultiplier = hasRangeBeforeEquality ? 0.45 : 1.0;
        var nullLeadPenalty = metrics[0].NullFraction > 0.35 ? 0.85 : 1.0;
        var score = (leading * 55.0 + compositeSelectivity * 45.0) * equalityOrderMultiplier * nullLeadPenalty;

        var notes = hasRangeBeforeEquality
            ? "Warning: range predicate precedes equality column; consider placing equality columns first."
            : metrics[0].NullFraction > 0.35
                ? "Note: leading column has high null density."
                : "Good leading selectivity and predicate order.";

        return new KeyOrderEvaluation(
            orderedColumns.Select(static c => c.Trim()).ToArray(),
            Math.Round(compositeSelectivity, 6),
            Math.Round(leading, 6),
            estimatedCardinality,
            Math.Round(averageProbeCost, 3),
            Math.Round(score, 2),
            notes);
    }

    public KeyOrderEvaluation RecommendBestOrder(
        IReadOnlyList<ColumnDistribution> distributions,
        int maxColumns = 4,
        IReadOnlyCollection<string>? equalityColumns = null,
        IReadOnlyCollection<string>? rangeColumns = null)
    {
        ArgumentNullException.ThrowIfNull(distributions);
        if (distributions.Count == 0)
        {
            throw new ArgumentException("At least one column distribution is required.", nameof(distributions));
        }

        if (maxColumns < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxColumns), "Maximum columns must be at least 1.");
        }

        var eqSet = equalityColumns is null
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(equalityColumns.Select(static c => c.Trim()), StringComparer.OrdinalIgnoreCase);

        var rngSet = rangeColumns is null
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(rangeColumns.Select(static c => c.Trim()), StringComparer.OrdinalIgnoreCase);

        var rankedMetrics = distributions
            .Select(d => (Distribution: d, Metric: EvaluateColumn(d)))
            .OrderByDescending(x => eqSet.Contains(x.Distribution.ColumnName.Trim()) ? 1 : 0)
            .ThenBy(x => rngSet.Contains(x.Distribution.ColumnName.Trim()) ? 1 : 0)
            .ThenByDescending(static x => x.Metric.EffectiveSelectivity)
            .ThenBy(static x => x.Metric.NullFraction)
            .ThenBy(static x => x.Distribution.ColumnName, StringComparer.OrdinalIgnoreCase)
            .Take(maxColumns)
            .Select(static x => x.Distribution.ColumnName.Trim())
            .ToArray();

        return ScoreColumnOrder(distributions, rankedMetrics, rngSet);
    }

    public IReadOnlyList<KeyOrderEvaluation> RankCandidates(
        IReadOnlyList<ColumnDistribution> distributions,
        IReadOnlyList<IReadOnlyList<string>> candidateOrders,
        IReadOnlySet<string>? rangeColumns = null)
    {
        ArgumentNullException.ThrowIfNull(candidateOrders);
        var results = new List<KeyOrderEvaluation>(candidateOrders.Count);
        foreach (var order in candidateOrders)
        {
            results.Add(ScoreColumnOrder(distributions, order, rangeColumns));
        }

        return results
            .OrderByDescending(static r => r.Score)
            .ThenBy(static r => r.AverageProbeCost)
            .ToArray();
    }

    private static Dictionary<string, ColumnDistribution> BuildDistributionLookup(IReadOnlyList<ColumnDistribution> distributions)
    {
        var lookup = new Dictionary<string, ColumnDistribution>(StringComparer.OrdinalIgnoreCase);
        foreach (var dist in distributions)
        {
            ValidateDistribution(dist);
            lookup[dist.ColumnName.Trim()] = dist;
        }

        return lookup;
    }

    private static void ValidateDistribution(ColumnDistribution distribution)
    {
        ArgumentNullException.ThrowIfNull(distribution);
        if (string.IsNullOrWhiteSpace(distribution.ColumnName))
        {
            throw new ArgumentException("Column name must not be empty.", nameof(distribution));
        }

        if (distribution.TotalRows < 0 || distribution.DistinctCount < 0 ||
            distribution.NullCount < 0 || distribution.TopValueFrequency < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(distribution), "Distribution counts must be non-negative.");
        }

        if (distribution.NullCount > distribution.TotalRows)
        {
            throw new ArgumentOutOfRangeException(nameof(distribution), "Null count cannot exceed total rows.");
        }
    }
}
