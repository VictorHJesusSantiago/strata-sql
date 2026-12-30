using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Columnar.Stats
{
    public enum ColumnPredicateOp
    {
        Equals,
        NotEquals,
        LessThan,
        LessThanOrEqual,
        GreaterThan,
        GreaterThanOrEqual,
        Between,
        In,
        IsNull,
        IsNotNull
    }

    public enum LogicalCombine
    {
        And,
        Or
    }

    public sealed record ColumnPredicate(
        string ColumnName,
        ColumnPredicateOp Op,
        object? Value = null,
        object? UpperValue = null,
        IReadOnlyList<object?>? Values = null);

    public sealed record PushdownDecision(
        int RowGroupId,
        bool CanSkip,
        string Reason,
        double EstimatedSelectivity);

    public sealed record PushdownPlan(
        IReadOnlyList<int> SurvivingRowGroups,
        IReadOnlyList<int> SkippedRowGroups,
        IReadOnlyList<PushdownDecision> Decisions,
        double PruneRatio,
        double AverageSelectivity);

    public sealed class PredicatePushdownColumnar
    {
        private readonly RowGroupMinMaxIndex? _minMaxIndex;
        private readonly ColumnNullDensityStats? _nullStats;
        private readonly BloomFilterRowGroupGuard? _bloomGuard;
        private readonly Dictionary<string, ColumnCardinalitySketch> _sketches = new(StringComparer.Ordinal);

        public PredicatePushdownColumnar(
            RowGroupMinMaxIndex? minMaxIndex = null,
            ColumnNullDensityStats? nullStats = null,
            BloomFilterRowGroupGuard? bloomGuard = null)
        {
            _minMaxIndex = minMaxIndex;
            _nullStats = nullStats;
            _bloomGuard = bloomGuard;
        }

        public void RegisterCardinalitySketch(string columnName, ColumnCardinalitySketch sketch)
        {
            ArgumentNullException.ThrowIfNull(sketch);
            if (string.IsNullOrWhiteSpace(columnName))
            {
                throw new ArgumentException("Column name cannot be null or whitespace.", nameof(columnName));
            }
            _sketches[columnName.Trim().ToLowerInvariant()] = sketch;
        }

        public PushdownDecision EvaluateRowGroup(int rowGroupId, ColumnPredicate predicate)
        {
            ArgumentNullException.ThrowIfNull(predicate);
            if (rowGroupId < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(rowGroupId), "Row group ID must be non-negative.");
            }
            if (string.IsNullOrWhiteSpace(predicate.ColumnName))
            {
                throw new ArgumentException("Predicate column name cannot be null or whitespace.", nameof(predicate));
            }

            return predicate.Op switch
            {
                ColumnPredicateOp.IsNull => EvaluateIsNull(rowGroupId, predicate.ColumnName),
                ColumnPredicateOp.IsNotNull => EvaluateIsNotNull(rowGroupId, predicate.ColumnName),
                ColumnPredicateOp.Equals => EvaluateEquals(rowGroupId, predicate.ColumnName, predicate.Value),
                ColumnPredicateOp.NotEquals => EvaluateNotEquals(rowGroupId, predicate.ColumnName, predicate.Value),
                ColumnPredicateOp.LessThan => EvaluateBound(rowGroupId, predicate.ColumnName, predicate.Value, false, isUpper: true),
                ColumnPredicateOp.LessThanOrEqual => EvaluateBound(rowGroupId, predicate.ColumnName, predicate.Value, true, isUpper: true),
                ColumnPredicateOp.GreaterThan => EvaluateBound(rowGroupId, predicate.ColumnName, predicate.Value, false, isUpper: false),
                ColumnPredicateOp.GreaterThanOrEqual => EvaluateBound(rowGroupId, predicate.ColumnName, predicate.Value, true, isUpper: false),
                ColumnPredicateOp.Between => EvaluateBetween(rowGroupId, predicate.ColumnName, predicate.Value, predicate.UpperValue),
                ColumnPredicateOp.In => EvaluateIn(rowGroupId, predicate.ColumnName, predicate.Values),
                _ => throw new NotSupportedException($"Unsupported predicate operator: {predicate.Op}")
            };
        }

        public PushdownDecision EvaluateRowGroupCompound(
            int rowGroupId,
            IReadOnlyList<ColumnPredicate> predicates,
            LogicalCombine combine = LogicalCombine.And)
        {
            ArgumentNullException.ThrowIfNull(predicates);
            if (predicates.Count == 0)
            {
                return new PushdownDecision(rowGroupId, false, "No predicates supplied.", 1.0);
            }

            if (combine == LogicalCombine.And)
            {
                double combinedSelectivity = 1.0;
                foreach (ColumnPredicate predicate in predicates)
                {
                    PushdownDecision decision = EvaluateRowGroup(rowGroupId, predicate);
                    if (decision.CanSkip)
                    {
                        return decision;
                    }
                    combinedSelectivity *= Math.Clamp(decision.EstimatedSelectivity, 0.0, 1.0);
                }
                return new PushdownDecision(rowGroupId, false, "All AND predicates may match.", combinedSelectivity);
            }

            double complementProduct = 1.0;
            bool allSkipped = true;
            var reasons = new List<string>(predicates.Count);

            foreach (ColumnPredicate predicate in predicates)
            {
                PushdownDecision decision = EvaluateRowGroup(rowGroupId, predicate);
                if (!decision.CanSkip)
                {
                    allSkipped = false;
                }
                else
                {
                    reasons.Add(decision.Reason);
                }
                complementProduct *= 1.0 - Math.Clamp(decision.EstimatedSelectivity, 0.0, 1.0);
            }

            if (allSkipped)
            {
                return new PushdownDecision(rowGroupId, true, $"All OR predicates pruned: {string.Join("; ", reasons)}", 0.0);
            }

            return new PushdownDecision(rowGroupId, false, "At least one OR predicate may match.", 1.0 - complementProduct);
        }

        public PushdownPlan BuildPlan(
            IEnumerable<int> rowGroupIds,
            IReadOnlyList<ColumnPredicate> predicates,
            LogicalCombine combine = LogicalCombine.And)
        {
            ArgumentNullException.ThrowIfNull(rowGroupIds);
            ArgumentNullException.ThrowIfNull(predicates);

            List<int> distinctIds = rowGroupIds.Distinct().OrderBy(id => id).ToList();
            var surviving = new List<int>();
            var skipped = new List<int>();
            var decisions = new List<PushdownDecision>(distinctIds.Count);
            double selectivitySum = 0.0;

            foreach (int rgId in distinctIds)
            {
                PushdownDecision decision = EvaluateRowGroupCompound(rgId, predicates, combine);
                decisions.Add(decision);
                selectivitySum += decision.EstimatedSelectivity;
                if (decision.CanSkip)
                {
                    skipped.Add(rgId);
                }
                else
                {
                    surviving.Add(rgId);
                }
            }

            double pruneRatio = distinctIds.Count == 0 ? 0.0 : (double)skipped.Count / distinctIds.Count;
            double avgSelectivity = distinctIds.Count == 0 ? 0.0 : selectivitySum / distinctIds.Count;
            return new PushdownPlan(surviving, skipped, decisions, pruneRatio, avgSelectivity);
        }

        private PushdownDecision EvaluateIsNull(int rowGroupId, string column)
        {
            if (_nullStats is not null && _nullStats.CanPruneIsNull(rowGroupId, column))
            {
                return new PushdownDecision(rowGroupId, true, $"Null density stats prove no nulls in '{column}'.", 0.0);
            }
            double selectivity = _nullStats?.EstimateEffectiveSelectivity(rowGroupId, column, true) ?? 1.0;
            return new PushdownDecision(rowGroupId, false, $"Row group may contain nulls in '{column}'.", selectivity);
        }

        private PushdownDecision EvaluateIsNotNull(int rowGroupId, string column)
        {
            if (_nullStats is not null && _nullStats.CanPruneIsNotNull(rowGroupId, column))
            {
                return new PushdownDecision(rowGroupId, true, $"Null density stats prove all values are null in '{column}'.", 0.0);
            }
            double selectivity = _nullStats?.EstimateEffectiveSelectivity(rowGroupId, column, false) ?? 1.0;
            return new PushdownDecision(rowGroupId, false, $"Row group may contain non-null values in '{column}'.", selectivity);
        }

        private PushdownDecision EvaluateEquals(int rowGroupId, string column, object? value)
        {
            if (value is null)
            {
                return EvaluateIsNull(rowGroupId, column);
            }
            if (_nullStats is not null && _nullStats.CanPruneIsNotNull(rowGroupId, column))
            {
                return new PushdownDecision(rowGroupId, true, $"All values are null in '{column}'.", 0.0);
            }
            if (_minMaxIndex is not null && _minMaxIndex.CanPruneEquals(rowGroupId, column, value))
            {
                return new PushdownDecision(rowGroupId, true, $"Value outside min/max zone map for '{column}'.", 0.0);
            }
            if (_bloomGuard is not null && value is string strValue && _bloomGuard.CanPruneEquals(rowGroupId, column, strValue))
            {
                return new PushdownDecision(rowGroupId, true, $"Bloom filter proved '{strValue}' absent in '{column}'.", 0.0);
            }

            return new PushdownDecision(rowGroupId, false, $"Equality predicate may match in '{column}'.", EstimateEqualitySelectivity(column));
        }

        private PushdownDecision EvaluateNotEquals(int rowGroupId, string column, object? value)
        {
            if (value is null)
            {
                return EvaluateIsNotNull(rowGroupId, column);
            }
            if (_minMaxIndex is not null && _minMaxIndex.CanPruneNotEquals(rowGroupId, column, value))
            {
                return new PushdownDecision(rowGroupId, true, $"Zone map is constant equal to excluded value in '{column}'.", 0.0);
            }

            double selectivity = Math.Clamp(1.0 - EstimateEqualitySelectivity(column), 0.0, 1.0);
            return new PushdownDecision(rowGroupId, false, $"Not-equals predicate may match in '{column}'.", selectivity);
        }

        private PushdownDecision EvaluateBound(int rowGroupId, string column, object? bound, bool inclusive, bool isUpper)
        {
            if (bound is null)
            {
                throw new ArgumentException("Range predicate requires a non-null Value.", nameof(bound));
            }
            if (_nullStats is not null && _nullStats.CanPruneIsNotNull(rowGroupId, column))
            {
                return new PushdownDecision(rowGroupId, true, $"All values are null in '{column}'.", 0.0);
            }
            if (_minMaxIndex is not null)
            {
                bool pruned = isUpper
                    ? _minMaxIndex.CanPruneLessThan(rowGroupId, column, bound, inclusive)
                    : _minMaxIndex.CanPruneGreaterThan(rowGroupId, column, bound, inclusive);
                if (pruned)
                {
                    return new PushdownDecision(rowGroupId, true, $"Zone map eliminated bound predicate on '{column}'.", 0.0);
                }
            }

            return new PushdownDecision(rowGroupId, false, $"Bound predicate may match in '{column}'.", 0.33);
        }

        private PushdownDecision EvaluateBetween(int rowGroupId, string column, object? lower, object? upper)
        {
            if (lower is null || upper is null)
            {
                throw new ArgumentException("BETWEEN predicate requires both non-null Value and UpperValue.");
            }
            if (_nullStats is not null && _nullStats.CanPruneIsNotNull(rowGroupId, column))
            {
                return new PushdownDecision(rowGroupId, true, $"All values are null in '{column}'.", 0.0);
            }
            if (_minMaxIndex is not null && _minMaxIndex.CanPruneRange(rowGroupId, column, lower, true, upper, true))
            {
                return new PushdownDecision(rowGroupId, true, $"Zone map eliminated BETWEEN range on '{column}'.", 0.0);
            }

            double selectivity = 0.25;
            if (_minMaxIndex is not null && TryConvertDouble(lower, out double lo) && TryConvertDouble(upper, out double hi))
            {
                selectivity = _minMaxIndex.EstimateRangeSelectivity(rowGroupId, column, lo, hi);
            }
            return new PushdownDecision(rowGroupId, false, $"BETWEEN predicate may match in '{column}'.", selectivity);
        }

        private PushdownDecision EvaluateIn(int rowGroupId, string column, IReadOnlyList<object?>? values)
        {
            if (values is null || values.Count == 0)
            {
                return new PushdownDecision(rowGroupId, true, "Empty IN list never matches.", 0.0);
            }

            bool anyMayMatch = false;
            double complement = 1.0;
            foreach (object? value in values)
            {
                PushdownDecision itemDecision = EvaluateEquals(rowGroupId, column, value);
                if (!itemDecision.CanSkip)
                {
                    anyMayMatch = true;
                    complement *= 1.0 - Math.Clamp(itemDecision.EstimatedSelectivity, 0.0, 1.0);
                }
            }

            if (!anyMayMatch)
            {
                return new PushdownDecision(rowGroupId, true, $"Every candidate in IN list was pruned for '{column}'.", 0.0);
            }
            return new PushdownDecision(rowGroupId, false, $"At least one IN value may match in '{column}'.", 1.0 - complement);
        }

        private double EstimateEqualitySelectivity(string column)
        {
            if (_sketches.TryGetValue(column.Trim().ToLowerInvariant(), out ColumnCardinalitySketch? sketch))
            {
                long ndv = Math.Max(1, sketch.EstimateCardinality());
                return Math.Clamp(1.0 / ndv, 0.0, 1.0);
            }
            return 0.1;
        }

        private static bool TryConvertDouble(object value, out double result)
        {
            switch (value)
            {
                case int v: result = v; return true;
                case long v: result = v; return true;
                case float v: result = v; return true;
                case double v: result = v; return true;
                case decimal v: result = (double)v; return true;
                default: result = 0.0; return false;
            }
        }
    }
}
