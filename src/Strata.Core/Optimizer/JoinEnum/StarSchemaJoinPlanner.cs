using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Optimizer.JoinEnum
{
    public sealed record DimensionSpec(
        int Index,
        string Name,
        double BaseCardinality,
        double FilterSelectivity,
        double JoinSelectivity,
        double RowWidthBytes = 48.0,
        bool IsPrimaryKeyLookup = false);

    public sealed record FactTableSpec(
        int Index,
        string Name,
        double BaseCardinality,
        double FilterSelectivity = 1.0,
        double RowWidthBytes = 128.0);

    public sealed record StarJoinStep(
        int StepOrder,
        string DimensionName,
        double InputFactRows,
        double DimensionRows,
        double OutputRows,
        double StepCost,
        string Strategy);

    public sealed record StarSchemaPlan(
        string FactTableName,
        IReadOnlyList<StarJoinStep> Steps,
        double TotalCost,
        double FinalCardinality,
        bool UsedBitmapStarTransform);

    public sealed class StarSchemaJoinPlanner
    {
        public double BitmapTransformThreshold { get; }
        public double BroadcastRowThreshold { get; }

        public StarSchemaJoinPlanner(
            double bitmapTransformThreshold = 0.25,
            double broadcastRowThreshold = 50_000.0)
        {
            if (double.IsNaN(bitmapTransformThreshold) || bitmapTransformThreshold <= 0.0 || bitmapTransformThreshold > 1.0)
            {
                throw new ArgumentOutOfRangeException(nameof(bitmapTransformThreshold), "Threshold must be in (0.0, 1.0].");
            }
            if (double.IsNaN(broadcastRowThreshold) || broadcastRowThreshold <= 0.0)
            {
                throw new ArgumentOutOfRangeException(nameof(broadcastRowThreshold), "Broadcast threshold must be positive.");
            }

            BitmapTransformThreshold = bitmapTransformThreshold;
            BroadcastRowThreshold = broadcastRowThreshold;
        }

        public StarSchemaPlan Plan(
            FactTableSpec fact,
            IReadOnlyList<DimensionSpec> dimensions,
            bool allowBitmapStarTransformation = true)
        {
            ValidateInputs(fact, dimensions);

            double initialFactRows = Math.Max(0.0, fact.BaseCardinality * fact.FilterSelectivity);
            IReadOnlyList<DimensionSpec> rankedDims = RankDimensionsByReductionRatio(dimensions);
            bool useBitmap = allowBitmapStarTransformation && ShouldApplyBitmapStarTransform(fact, rankedDims);

            var steps = new List<StarJoinStep>(rankedDims.Count);
            double currentFactRows = initialFactRows;
            double totalCost = initialFactRows * 0.02;

            if (useBitmap)
            {
                double bitmapFilterFactor = 1.0;
                double bitmapBuildCost = 0.0;
                for (int i = 0; i < rankedDims.Count; i++)
                {
                    DimensionSpec dim = rankedDims[i];
                    if (dim.FilterSelectivity < 0.999)
                    {
                        double dimRows = Math.Max(1.0, dim.BaseCardinality * dim.FilterSelectivity);
                        bitmapFilterFactor *= EstimateDimensionFilterReduction(dim);
                        bitmapBuildCost += dimRows * 0.5 + initialFactRows * 0.015;
                    }
                }

                currentFactRows = initialFactRows == 0.0
                    ? 0.0
                    : Math.Max(1.0, initialFactRows * bitmapFilterFactor);
                totalCost += bitmapBuildCost;
            }

            for (int i = 0; i < rankedDims.Count; i++)
            {
                DimensionSpec dim = rankedDims[i];
                double survivingDimRows = Math.Max(0.0, dim.BaseCardinality * dim.FilterSelectivity);
                double outputRows = ComputeStepOutputRows(currentFactRows, survivingDimRows, dim, useBitmap);
                (double stepCost, string strategy) = EvaluateDimensionJoin(currentFactRows, survivingDimRows, dim, useBitmap);

                steps.Add(new StarJoinStep(
                    i + 1,
                    dim.Name,
                    currentFactRows,
                    survivingDimRows,
                    outputRows,
                    stepCost,
                    strategy));

                totalCost += stepCost;
                currentFactRows = outputRows;
            }

            return new StarSchemaPlan(
                fact.Name,
                steps,
                totalCost,
                currentFactRows,
                useBitmap);
        }

        public double EstimateDimensionFilterReduction(DimensionSpec dim)
        {
            if (dim is null)
            {
                throw new ArgumentNullException(nameof(dim));
            }
            return Math.Clamp(dim.FilterSelectivity * dim.JoinSelectivity, 1e-9, 1.0);
        }

        public IReadOnlyList<DimensionSpec> RankDimensionsByReductionRatio(IReadOnlyList<DimensionSpec> dimensions)
        {
            if (dimensions is null)
            {
                throw new ArgumentNullException(nameof(dimensions));
            }

            return dimensions
                .OrderBy(d => ScoreDimension(d))
                .ThenBy(d => d.BaseCardinality * d.FilterSelectivity)
                .ThenBy(d => d.Index)
                .ToList();
        }

        public bool ShouldApplyBitmapStarTransform(
            FactTableSpec fact,
            IReadOnlyList<DimensionSpec> dimensions)
        {
            if (fact is null)
            {
                throw new ArgumentNullException(nameof(fact));
            }
            if (dimensions is null || dimensions.Count < 2)
            {
                return false;
            }
            if (fact.BaseCardinality < 10_000.0)
            {
                return false;
            }

            int selectiveCount = 0;
            double combinedReduction = 1.0;
            for (int i = 0; i < dimensions.Count; i++)
            {
                DimensionSpec dim = dimensions[i];
                if (dim.FilterSelectivity < 0.8)
                {
                    selectiveCount++;
                    combinedReduction *= EstimateDimensionFilterReduction(dim);
                }
            }

            return selectiveCount >= 2 && combinedReduction <= BitmapTransformThreshold;
        }

        private double ScoreDimension(DimensionSpec dim)
        {
            double reduction = EstimateDimensionFilterReduction(dim);
            double survivingDimRows = Math.Max(1.0, dim.BaseCardinality * dim.FilterSelectivity);
            double buildWeight = Math.Log10(survivingDimRows + 10.0);
            return reduction * buildWeight;
        }

        private double ComputeStepOutputRows(
            double currentFactRows,
            double survivingDimRows,
            DimensionSpec dim,
            bool bitmapAlreadyApplied)
        {
            if (currentFactRows <= 0.0 || survivingDimRows <= 0.0)
            {
                return 0.0;
            }

            double effectiveFactor = bitmapAlreadyApplied && dim.FilterSelectivity < 0.999
                ? 1.0
                : EstimateDimensionFilterReduction(dim);

            return Math.Max(1.0, currentFactRows * effectiveFactor);
        }

        private (double Cost, string Strategy) EvaluateDimensionJoin(
            double factRows,
            double dimRows,
            DimensionSpec dim,
            bool bitmapAlreadyApplied)
        {
            if (dim.IsPrimaryKeyLookup && factRows <= dimRows * 2.0)
            {
                double indexCost = factRows * Math.Max(1.0, Math.Log2(dim.BaseCardinality + 2.0)) * 0.45;
                return (indexCost, "IndexNestedLoop");
            }

            double widthFactor = Math.Max(0.5, dim.RowWidthBytes / 64.0);
            if (dimRows <= BroadcastRowThreshold)
            {
                double broadcastCost = dimRows * 1.4 * widthFactor + factRows * 0.65;
                string label = bitmapAlreadyApplied ? "BitmapFilteredBroadcastHash" : "BroadcastHashJoin";
                return (broadcastCost, label);
            }

            double partitionedCost = (dimRows * 1.9 + factRows * 1.3) * widthFactor;
            return (partitionedCost, "PartitionedHashJoin");
        }

        private static void ValidateInputs(FactTableSpec fact, IReadOnlyList<DimensionSpec> dimensions)
        {
            if (fact is null)
            {
                throw new ArgumentNullException(nameof(fact));
            }
            if (string.IsNullOrWhiteSpace(fact.Name))
            {
                throw new ArgumentException("Fact table name must be non-empty.", nameof(fact));
            }
            if (double.IsNaN(fact.BaseCardinality) || double.IsInfinity(fact.BaseCardinality) || fact.BaseCardinality < 0.0)
            {
                throw new ArgumentOutOfRangeException(nameof(fact), "Fact table cardinality must be non-negative.");
            }
            if (double.IsNaN(fact.FilterSelectivity) || fact.FilterSelectivity <= 0.0 || fact.FilterSelectivity > 1.0)
            {
                throw new ArgumentOutOfRangeException(nameof(fact), "Fact filter selectivity must be in (0.0, 1.0].");
            }
            if (dimensions is null || dimensions.Count == 0)
            {
                throw new ArgumentException("At least one dimension table is required.", nameof(dimensions));
            }

            var seen = new HashSet<int> { fact.Index };
            for (int i = 0; i < dimensions.Count; i++)
            {
                DimensionSpec dim = dimensions[i]
                    ?? throw new ArgumentException($"Dimension at index {i} is null.", nameof(dimensions));
                if (string.IsNullOrWhiteSpace(dim.Name))
                {
                    throw new ArgumentException($"Dimension at index {i} must have a non-empty name.", nameof(dimensions));
                }
                if (!seen.Add(dim.Index))
                {
                    throw new ArgumentException($"Duplicate table index {dim.Index} detected.", nameof(dimensions));
                }
                if (double.IsNaN(dim.BaseCardinality) || double.IsInfinity(dim.BaseCardinality) || dim.BaseCardinality < 0.0)
                {
                    throw new ArgumentOutOfRangeException(nameof(dimensions), $"Dimension '{dim.Name}' has invalid cardinality.");
                }
                if (double.IsNaN(dim.FilterSelectivity) || dim.FilterSelectivity <= 0.0 || dim.FilterSelectivity > 1.0)
                {
                    throw new ArgumentOutOfRangeException(nameof(dimensions), $"Dimension '{dim.Name}' filter selectivity must be in (0.0, 1.0].");
                }
                if (double.IsNaN(dim.JoinSelectivity) || dim.JoinSelectivity <= 0.0 || dim.JoinSelectivity > 1.0)
                {
                    throw new ArgumentOutOfRangeException(nameof(dimensions), $"Dimension '{dim.Name}' join selectivity must be in (0.0, 1.0].");
                }
            }
        }
    }
}
