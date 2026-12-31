using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Optimizer.Verifiers
{
    public enum GateDecision
    {
        Pass,
        Warn,
        Fail
    }

    public sealed record PlanBaselineEntry(
        string QueryId,
        double BaselineCost,
        double BaselineRows,
        string BaselinePlanHash,
        string? BaselineFingerprint = null);

    public sealed record PlanCandidateEntry(
        string QueryId,
        double CandidateCost,
        double CandidateRows,
        string CandidatePlanHash,
        string? CandidateFingerprint = null);

    public sealed record QueryRegressionDetail(
        string QueryId,
        GateDecision Decision,
        double CostRatio,
        double RowRatio,
        bool PlanChanged,
        IReadOnlyList<string> Reasons);

    public sealed record PlanRegressionGateReport(
        GateDecision OverallDecision,
        int TotalQueries,
        int PassedCount,
        int WarnedCount,
        int FailedCount,
        int MissingCandidateCount,
        int NewQueryCount,
        double GeoMeanCostRatio,
        IReadOnlyList<QueryRegressionDetail> Details,
        IReadOnlyList<string> MissingQueryIds,
        IReadOnlyList<string> NewQueryIds);

    public sealed class PlanRegressionGate
    {
        private readonly double _warnCostRatio;
        private readonly double _failCostRatio;
        private readonly double _failRowRatio;
        private readonly bool _failOnMissingCandidate;
        private readonly bool _failOnPlanChange;
        private readonly double _absoluteNoiseFloor;

        public PlanRegressionGate(
            double warnCostRatio = 1.15,
            double failCostRatio = 1.50,
            double failRowRatio = 10.0,
            bool failOnMissingCandidate = true,
            bool failOnPlanChange = false,
            double absoluteNoiseFloor = 1.0)
        {
            if (!double.IsFinite(warnCostRatio) || warnCostRatio < 1.0)
            {
                throw new ArgumentOutOfRangeException(nameof(warnCostRatio), "Must be finite and >= 1.0.");
            }
            if (!double.IsFinite(failCostRatio) || failCostRatio < warnCostRatio)
            {
                throw new ArgumentOutOfRangeException(nameof(failCostRatio), "Must be finite and >= warnCostRatio.");
            }
            if (!double.IsFinite(failRowRatio) || failRowRatio < 1.0)
            {
                throw new ArgumentOutOfRangeException(nameof(failRowRatio), "Must be finite and >= 1.0.");
            }
            if (!double.IsFinite(absoluteNoiseFloor) || absoluteNoiseFloor < 0.0)
            {
                throw new ArgumentOutOfRangeException(nameof(absoluteNoiseFloor), "Must be finite and non-negative.");
            }

            _warnCostRatio = warnCostRatio;
            _failCostRatio = failCostRatio;
            _failRowRatio = failRowRatio;
            _failOnMissingCandidate = failOnMissingCandidate;
            _failOnPlanChange = failOnPlanChange;
            _absoluteNoiseFloor = absoluteNoiseFloor;
        }

        public PlanRegressionGateReport Evaluate(
            IReadOnlyList<PlanBaselineEntry> baselines,
            IReadOnlyList<PlanCandidateEntry> candidates)
        {
            ArgumentNullException.ThrowIfNull(baselines);
            ArgumentNullException.ThrowIfNull(candidates);

            var baselineMap = BuildUniqueMap(baselines, b => b.QueryId, "baselines");
            var candidateMap = BuildUniqueMap(candidates, c => c.QueryId, "candidates");

            var details = new List<QueryRegressionDetail>(baselineMap.Count);
            var missingIds = new List<string>();
            double logRatioSum = 0.0;
            int matchedCount = 0;

            int passedCount = 0;
            int warnedCount = 0;
            int failedCount = 0;

            foreach (PlanBaselineEntry baseline in baselines)
            {
                if (!candidateMap.TryGetValue(baseline.QueryId, out PlanCandidateEntry? candidate))
                {
                    missingIds.Add(baseline.QueryId);
                    continue;
                }

                QueryRegressionDetail detail = EvaluatePair(baseline, candidate);
                details.Add(detail);
                matchedCount++;
                logRatioSum += Math.Log(Math.Max(detail.CostRatio, 1e-12));

                switch (detail.Decision)
                {
                    case GateDecision.Pass:
                        passedCount++;
                        break;
                    case GateDecision.Warn:
                        warnedCount++;
                        break;
                    case GateDecision.Fail:
                        failedCount++;
                        break;
                }
            }

            var newQueryIds = candidates
                .Where(c => !baselineMap.ContainsKey(c.QueryId))
                .Select(c => c.QueryId)
                .OrderBy(id => id, StringComparer.Ordinal)
                .ToList();

            missingIds.Sort(StringComparer.Ordinal);
            double geoMean = matchedCount == 0 ? 1.0 : Math.Exp(logRatioSum / matchedCount);

            GateDecision overall = GateDecision.Pass;
            if (failedCount > 0 || (_failOnMissingCandidate && missingIds.Count > 0))
            {
                overall = GateDecision.Fail;
            }
            else if (warnedCount > 0 || missingIds.Count > 0)
            {
                overall = GateDecision.Warn;
            }

            return new PlanRegressionGateReport(
                overall,
                baselines.Count,
                passedCount,
                warnedCount,
                failedCount,
                missingIds.Count,
                newQueryIds.Count,
                geoMean,
                details,
                missingIds,
                newQueryIds);
        }

        public IReadOnlyList<QueryRegressionDetail> TopRegressions(PlanRegressionGateReport report, int topN)
        {
            ArgumentNullException.ThrowIfNull(report);
            if (topN <= 0)
            {
                return Array.Empty<QueryRegressionDetail>();
            }
            return report.Details
                .OrderByDescending(d => d.Decision)
                .ThenByDescending(d => d.CostRatio)
                .ThenByDescending(d => d.RowRatio)
                .Take(topN)
                .ToList();
        }

        private QueryRegressionDetail EvaluatePair(PlanBaselineEntry baseline, PlanCandidateEntry candidate)
        {
            ValidateNonNegativeFinite(baseline.BaselineCost, nameof(baseline.BaselineCost), baseline.QueryId);
            ValidateNonNegativeFinite(candidate.CandidateCost, nameof(candidate.CandidateCost), candidate.QueryId);
            ValidateNonNegativeFinite(baseline.BaselineRows, nameof(baseline.BaselineRows), baseline.QueryId);
            ValidateNonNegativeFinite(candidate.CandidateRows, nameof(candidate.CandidateRows), candidate.QueryId);

            bool withinNoise = baseline.BaselineCost <= _absoluteNoiseFloor &&
                               candidate.CandidateCost <= _absoluteNoiseFloor &&
                               Math.Abs(candidate.CandidateCost - baseline.BaselineCost) <= _absoluteNoiseFloor;

            double costRatio = withinNoise
                ? 1.0
                : Math.Max(candidate.CandidateCost, 1e-9) / Math.Max(baseline.BaselineCost, 1e-9);

            double bRows = Math.Max(baseline.BaselineRows, 1.0);
            double cRows = Math.Max(candidate.CandidateRows, 1.0);
            double rowRatio = Math.Max(cRows / bRows, bRows / cRows);

            bool planChanged = !string.Equals(
                baseline.BaselinePlanHash,
                candidate.CandidatePlanHash,
                StringComparison.Ordinal);

            var reasons = new List<string>();
            GateDecision decision = GateDecision.Pass;

            if (costRatio >= _failCostRatio)
            {
                decision = GateDecision.Fail;
                reasons.Add($"Cost regression ratio {costRatio:F2}x exceeds fail threshold {_failCostRatio:F2}x.");
            }
            else if (costRatio >= _warnCostRatio)
            {
                decision = GateDecision.Warn;
                reasons.Add($"Cost regression ratio {costRatio:F2}x exceeds warn threshold {_warnCostRatio:F2}x.");
            }

            if (rowRatio >= _failRowRatio)
            {
                decision = GateDecision.Fail;
                reasons.Add($"Row estimate drift {rowRatio:F2}x exceeds fail threshold {_failRowRatio:F2}x.");
            }

            if (planChanged)
            {
                if (_failOnPlanChange)
                {
                    decision = GateDecision.Fail;
                    reasons.Add("Plan hash changed and failOnPlanChange is enabled.");
                }
                else if (decision == GateDecision.Pass)
                {
                    decision = GateDecision.Warn;
                    reasons.Add("Plan hash changed without cost regression.");
                }
            }

            return new QueryRegressionDetail(baseline.QueryId, decision, costRatio, rowRatio, planChanged, reasons);
        }

        private static Dictionary<string, T> BuildUniqueMap<T>(
            IReadOnlyList<T> items,
            Func<T, string> keySelector,
            string collectionName)
        {
            var map = new Dictionary<string, T>(items.Count, StringComparer.Ordinal);
            foreach (T item in items)
            {
                string key = keySelector(item);
                if (!map.TryAdd(key, item))
                {
                    throw new ArgumentException($"Duplicate QueryId '{key}' in {collectionName}.", collectionName);
                }
            }
            return map;
        }

        private static void ValidateNonNegativeFinite(double value, string fieldName, string queryId)
        {
            if (!double.IsFinite(value) || value < 0.0)
            {
                throw new ArgumentOutOfRangeException(fieldName, $"Query '{queryId}' has invalid {fieldName}: {value}.");
            }
        }
    }
}
