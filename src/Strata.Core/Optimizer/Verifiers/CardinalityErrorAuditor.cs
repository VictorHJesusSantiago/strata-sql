using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Optimizer.Verifiers
{
    public sealed record CardinalityObservation(
        string OperatorId,
        string OperatorKind,
        double EstimatedRows,
        double ActualRows,
        string? PredicateSignature = null);

    public sealed record CardinalityAnomaly(
        string OperatorId,
        string OperatorKind,
        double EstimatedRows,
        double ActualRows,
        double QError,
        bool IsUnderEstimate,
        string Severity,
        string? PredicateSignature);

    public sealed record OperatorKindCardinalitySummary(
        string OperatorKind,
        int Count,
        double MedianQError,
        double P95QError,
        double MaxQError,
        int UnderEstimateCount,
        int OverEstimateCount);

    public sealed record CardinalityAuditReport(
        int SampleCount,
        double GeometricMeanQError,
        double MedianQError,
        double P90QError,
        double P95QError,
        double P99QError,
        double MaxQError,
        double UnderEstimateRatio,
        double MeanAbsoluteLogError,
        IReadOnlyList<CardinalityAnomaly> Anomalies,
        IReadOnlyList<OperatorKindCardinalitySummary> ByOperatorKind,
        bool PassedThreshold);

    public sealed class CardinalityErrorAuditor
    {
        private readonly double _maxAllowedQError;
        private readonly double _warningQError;
        private readonly double _criticalQError;
        private readonly double _zeroFloor;

        public CardinalityErrorAuditor(
            double maxAllowedQError = 10.0,
            double warningQError = 4.0,
            double criticalQError = 100.0,
            double zeroFloor = 1.0)
        {
            if (!double.IsFinite(maxAllowedQError) || maxAllowedQError < 1.0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxAllowedQError), "Must be finite and >= 1.0.");
            }
            if (!double.IsFinite(warningQError) || warningQError < 1.0)
            {
                throw new ArgumentOutOfRangeException(nameof(warningQError), "Must be finite and >= 1.0.");
            }
            if (!double.IsFinite(criticalQError) || criticalQError < maxAllowedQError)
            {
                throw new ArgumentOutOfRangeException(nameof(criticalQError), "Must be finite and >= maxAllowedQError.");
            }
            if (!double.IsFinite(zeroFloor) || zeroFloor <= 0.0)
            {
                throw new ArgumentOutOfRangeException(nameof(zeroFloor), "Must be finite and > 0.0.");
            }

            _maxAllowedQError = maxAllowedQError;
            _warningQError = warningQError;
            _criticalQError = criticalQError;
            _zeroFloor = zeroFloor;
        }

        public double ComputeQError(double estimatedRows, double actualRows)
        {
            if (!double.IsFinite(estimatedRows) || estimatedRows < 0.0)
            {
                throw new ArgumentOutOfRangeException(nameof(estimatedRows), "Estimated rows must be finite and non-negative.");
            }
            if (!double.IsFinite(actualRows) || actualRows < 0.0)
            {
                throw new ArgumentOutOfRangeException(nameof(actualRows), "Actual rows must be finite and non-negative.");
            }

            double est = Math.Max(estimatedRows, _zeroFloor);
            double act = Math.Max(actualRows, _zeroFloor);
            return Math.Max(est / act, act / est);
        }

        public CardinalityAuditReport Audit(IReadOnlyList<CardinalityObservation> observations)
        {
            ArgumentNullException.ThrowIfNull(observations);

            if (observations.Count == 0)
            {
                return new CardinalityAuditReport(
                    0,
                    1.0,
                    1.0,
                    1.0,
                    1.0,
                    1.0,
                    1.0,
                    0.0,
                    0.0,
                    Array.Empty<CardinalityAnomaly>(),
                    Array.Empty<OperatorKindCardinalitySummary>(),
                    true);
            }

            var qErrors = new List<double>(observations.Count);
            var anomalies = new List<CardinalityAnomaly>();
            var byKind = new Dictionary<string, List<(double QError, bool Under, bool Over)>>(StringComparer.OrdinalIgnoreCase);

            double logQSum = 0.0;
            double absLogRatioSum = 0.0;
            int underCount = 0;

            foreach (CardinalityObservation obs in observations)
            {
                double qError = ComputeQError(obs.EstimatedRows, obs.ActualRows);
                double est = Math.Max(obs.EstimatedRows, _zeroFloor);
                double act = Math.Max(obs.ActualRows, _zeroFloor);
                bool isUnder = est < act;
                bool isOver = est > act;

                qErrors.Add(qError);
                logQSum += Math.Log(qError);
                absLogRatioSum += Math.Abs(Math.Log(est / act));
                if (isUnder)
                {
                    underCount++;
                }

                string kindKey = string.IsNullOrWhiteSpace(obs.OperatorKind) ? "Unknown" : obs.OperatorKind;
                if (!byKind.TryGetValue(kindKey, out var bucket))
                {
                    bucket = new List<(double, bool, bool)>();
                    byKind[kindKey] = bucket;
                }
                bucket.Add((qError, isUnder, isOver));

                if (qError >= _warningQError)
                {
                    string severity = ClassifySeverity(qError);
                    anomalies.Add(new CardinalityAnomaly(
                        obs.OperatorId,
                        kindKey,
                        obs.EstimatedRows,
                        obs.ActualRows,
                        qError,
                        isUnder,
                        severity,
                        obs.PredicateSignature));
                }
            }

            qErrors.Sort();
            double geoMean = Math.Exp(logQSum / observations.Count);
            double median = ComputePercentile(qErrors, 0.50);
            double p90 = ComputePercentile(qErrors, 0.90);
            double p95 = ComputePercentile(qErrors, 0.95);
            double p99 = ComputePercentile(qErrors, 0.99);
            double maxQ = qErrors[^1];
            double underRatio = (double)underCount / observations.Count;
            double male = absLogRatioSum / observations.Count;

            var orderedAnomalies = anomalies
                .OrderByDescending(a => a.QError)
                .ThenBy(a => a.OperatorId, StringComparer.Ordinal)
                .ToList();

            var summaries = BuildOperatorSummaries(byKind);
            bool passed = p95 <= _maxAllowedQError;

            return new CardinalityAuditReport(
                observations.Count,
                geoMean,
                median,
                p90,
                p95,
                p99,
                maxQ,
                underRatio,
                male,
                orderedAnomalies,
                summaries,
                passed);
        }

        private string ClassifySeverity(double qError)
        {
            if (qError >= _criticalQError)
            {
                return "Critical";
            }
            if (qError >= _maxAllowedQError)
            {
                return "Severe";
            }
            return "Warning";
        }

        private static List<OperatorKindCardinalitySummary> BuildOperatorSummaries(
            Dictionary<string, List<(double QError, bool Under, bool Over)>> byKind)
        {
            var result = new List<OperatorKindCardinalitySummary>(byKind.Count);
            foreach (var kvp in byKind)
            {
                var values = kvp.Value.Select(v => v.QError).OrderBy(x => x).ToList();
                int under = kvp.Value.Count(v => v.Under);
                int over = kvp.Value.Count(v => v.Over);
                result.Add(new OperatorKindCardinalitySummary(
                    kvp.Key,
                    values.Count,
                    ComputePercentile(values, 0.50),
                    ComputePercentile(values, 0.95),
                    values[^1],
                    under,
                    over));
            }
            return result
                .OrderByDescending(s => s.P95QError)
                .ThenBy(s => s.OperatorKind, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static double ComputePercentile(List<double> sortedValues, double quantile)
        {
            if (sortedValues.Count == 1)
            {
                return sortedValues[0];
            }
            double index = quantile * (sortedValues.Count - 1);
            int lower = (int)Math.Floor(index);
            int upper = (int)Math.Ceiling(index);
            if (lower == upper)
            {
                return sortedValues[lower];
            }
            double weight = index - lower;
            return sortedValues[lower] * (1.0 - weight) + sortedValues[upper] * weight;
        }
    }
}
