using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Maintenance.Bloat
{
    public enum FragmentationGrade
    {
        Optimal = 0,
        Low = 1,
        Moderate = 2,
        High = 3,
        Severe = 4
    }

    public sealed record FragmentationWeights(
        double DensityWeight,
        double OrderWeight,
        double GapWeight,
        double DeadTupleWeight,
        double FreeListWeight)
    {
        public static FragmentationWeights Default { get; } = new FragmentationWeights(
            DensityWeight: 0.25,
            OrderWeight: 0.25,
            GapWeight: 0.20,
            DeadTupleWeight: 0.20,
            FreeListWeight: 0.10);

        public double TotalWeight => DensityWeight + OrderWeight + GapWeight + DeadTupleWeight + FreeListWeight;
    }

    public sealed record FragmentationMetrics(
        string ObjectName,
        long LogicalPages,
        long PhysicalPages,
        int OutOfOrderExtentCount,
        int TotalExtentCount,
        double AveragePageDensityPercent,
        long FreeSpaceGapBytes,
        long TotalAllocatedBytes,
        int FreeListFragmentCount,
        double DeadTupleRatio,
        bool HasSequentialScanPressure = false);

    public sealed record FragmentationScoreResult(
        string ObjectName,
        double OverallScore,
        double DensityComponent,
        double OrderComponent,
        double GapComponent,
        double DeadTupleComponent,
        double FreeListComponent,
        FragmentationGrade Grade,
        bool NeedsOnlineRebuild,
        IReadOnlyList<string> Notes);

    public sealed class FragmentationScoreCalculator
    {
        private readonly FragmentationWeights _weights;
        private readonly double _rebuildScoreThreshold;

        public FragmentationScoreCalculator(
            FragmentationWeights? weights = null,
            double rebuildScoreThreshold = 60.0)
        {
            FragmentationWeights effective = weights ?? FragmentationWeights.Default;
            ValidateWeights(effective);

            if (rebuildScoreThreshold <= 0.0 || rebuildScoreThreshold > 100.0)
            {
                throw new ArgumentOutOfRangeException(nameof(rebuildScoreThreshold), "Rebuild threshold must be in (0, 100].");
            }

            double total = effective.TotalWeight;
            _weights = new FragmentationWeights(
                effective.DensityWeight / total,
                effective.OrderWeight / total,
                effective.GapWeight / total,
                effective.DeadTupleWeight / total,
                effective.FreeListWeight / total);
            _rebuildScoreThreshold = rebuildScoreThreshold;
        }

        public FragmentationScoreResult Calculate(FragmentationMetrics metrics)
        {
            ArgumentNullException.ThrowIfNull(metrics);
            ValidateMetrics(metrics);

            List<string> notes = new List<string>();

            double densityScore = Math.Clamp(100.0 - metrics.AveragePageDensityPercent, 0.0, 100.0);
            double orderScore = ComputeOrderComponent(metrics, notes);
            double gapScore = ComputeGapComponent(metrics, notes);
            double deadTupleScore = Math.Clamp(metrics.DeadTupleRatio * 100.0, 0.0, 100.0);
            double freeListScore = ComputeFreeListComponent(metrics, notes);

            double weighted = (densityScore * _weights.DensityWeight)
                + (orderScore * _weights.OrderWeight)
                + (gapScore * _weights.GapWeight)
                + (deadTupleScore * _weights.DeadTupleWeight)
                + (freeListScore * _weights.FreeListWeight);

            if (metrics.HasSequentialScanPressure && orderScore >= 25.0)
            {
                weighted = Math.Min(100.0, weighted + 8.0);
                notes.Add("Applied sequential scan pressure surcharge for out-of-order extents.");
            }

            double overallScore = Math.Round(Math.Clamp(weighted, 0.0, 100.0), 2);
            FragmentationGrade grade = ClassifyGrade(overallScore);
            bool needsRebuild = overallScore >= _rebuildScoreThreshold || grade == FragmentationGrade.Severe;

            if (densityScore >= 40.0)
            {
                notes.Add($"Low average page density ({metrics.AveragePageDensityPercent:F1}%).");
            }

            if (deadTupleScore >= 30.0)
            {
                notes.Add($"Elevated dead tuple ratio ({metrics.DeadTupleRatio:P1}).");
            }

            return new FragmentationScoreResult(
                metrics.ObjectName,
                overallScore,
                Math.Round(densityScore, 2),
                Math.Round(orderScore, 2),
                Math.Round(gapScore, 2),
                Math.Round(deadTupleScore, 2),
                Math.Round(freeListScore, 2),
                grade,
                needsRebuild,
                notes);
        }

        public IReadOnlyList<FragmentationScoreResult> CalculateBatch(IEnumerable<FragmentationMetrics> metricsList)
        {
            ArgumentNullException.ThrowIfNull(metricsList);

            return metricsList
                .Select(Calculate)
                .OrderByDescending(static r => r.OverallScore)
                .ThenBy(static r => r.ObjectName, StringComparer.Ordinal)
                .ToList();
        }

        public double CalculateWeightedFleetScore(
            IEnumerable<FragmentationScoreResult> results,
            IReadOnlyDictionary<string, long> objectBytes)
        {
            ArgumentNullException.ThrowIfNull(results);
            ArgumentNullException.ThrowIfNull(objectBytes);

            double weightedSum = 0.0;
            long totalWeight = 0;

            foreach (FragmentationScoreResult result in results)
            {
                ArgumentNullException.ThrowIfNull(result);
                if (!objectBytes.TryGetValue(result.ObjectName, out long size) || size <= 0)
                {
                    continue;
                }

                weightedSum += result.OverallScore * size;
                totalWeight = checked(totalWeight + size);
            }

            return totalWeight == 0 ? 0.0 : Math.Round(weightedSum / totalWeight, 2);
        }

        private static double ComputeOrderComponent(FragmentationMetrics metrics, List<string> notes)
        {
            if (metrics.TotalExtentCount == 0)
            {
                return 0.0;
            }

            double ratio = (double)metrics.OutOfOrderExtentCount / metrics.TotalExtentCount;
            double score = Math.Clamp(ratio * 100.0, 0.0, 100.0);
            if (score >= 30.0)
            {
                notes.Add($"Extent ordering degraded ({metrics.OutOfOrderExtentCount}/{metrics.TotalExtentCount} out of order).");
            }

            return score;
        }

        private static double ComputeGapComponent(FragmentationMetrics metrics, List<string> notes)
        {
            double gapRatio = metrics.TotalAllocatedBytes == 0
                ? 0.0
                : (double)metrics.FreeSpaceGapBytes / metrics.TotalAllocatedBytes;

            double pageInflation = metrics.PhysicalPages == 0 || metrics.LogicalPages >= metrics.PhysicalPages
                ? 0.0
                : (double)(metrics.PhysicalPages - metrics.LogicalPages) / metrics.PhysicalPages;

            double combined = Math.Max(gapRatio, pageInflation * 0.85 + gapRatio * 0.15);
            double score = Math.Clamp(combined * 100.0, 0.0, 100.0);
            if (pageInflation >= 0.25)
            {
                notes.Add($"Physical pages exceed logical pages by {pageInflation:P1}.");
            }

            return score;
        }

        private static double ComputeFreeListComponent(FragmentationMetrics metrics, List<string> notes)
        {
            if (metrics.PhysicalPages == 0 || metrics.FreeListFragmentCount == 0)
            {
                return 0.0;
            }

            double density = (double)metrics.FreeListFragmentCount / metrics.PhysicalPages;
            double score = Math.Clamp(density * 200.0, 0.0, 100.0);
            if (score >= 50.0)
            {
                notes.Add($"Free list contains {metrics.FreeListFragmentCount} fragmented entries.");
            }

            return score;
        }

        private static FragmentationGrade ClassifyGrade(double score)
        {
            if (score < 15.0)
            {
                return FragmentationGrade.Optimal;
            }

            if (score < 35.0)
            {
                return FragmentationGrade.Low;
            }

            if (score < 60.0)
            {
                return FragmentationGrade.Moderate;
            }

            if (score < 80.0)
            {
                return FragmentationGrade.High;
            }

            return FragmentationGrade.Severe;
        }

        private static void ValidateWeights(FragmentationWeights weights)
        {
            if (weights.DensityWeight < 0 || weights.OrderWeight < 0 || weights.GapWeight < 0
                || weights.DeadTupleWeight < 0 || weights.FreeListWeight < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(weights), "All fragmentation weights must be non-negative.");
            }

            if (weights.TotalWeight <= 0.0)
            {
                throw new ArgumentException("Sum of fragmentation weights must be positive.", nameof(weights));
            }
        }

        private static void ValidateMetrics(FragmentationMetrics metrics)
        {
            if (string.IsNullOrWhiteSpace(metrics.ObjectName))
            {
                throw new ArgumentException("Object name must not be empty.", nameof(metrics));
            }

            if (metrics.LogicalPages < 0 || metrics.PhysicalPages < 0 || metrics.OutOfOrderExtentCount < 0
                || metrics.TotalExtentCount < 0 || metrics.FreeSpaceGapBytes < 0
                || metrics.TotalAllocatedBytes < 0 || metrics.FreeListFragmentCount < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(metrics), "Counts and byte sizes must be non-negative.");
            }

            if (metrics.OutOfOrderExtentCount > metrics.TotalExtentCount)
            {
                throw new ArgumentOutOfRangeException(nameof(metrics), "Out-of-order extents cannot exceed total extents.");
            }

            if (metrics.AveragePageDensityPercent < 0.0 || metrics.AveragePageDensityPercent > 100.0)
            {
                throw new ArgumentOutOfRangeException(nameof(metrics), "Average page density must be between 0 and 100.");
            }

            if (metrics.FreeSpaceGapBytes > metrics.TotalAllocatedBytes)
            {
                throw new ArgumentOutOfRangeException(nameof(metrics), "Free space gap cannot exceed total allocated bytes.");
            }

            if (metrics.DeadTupleRatio < 0.0 || metrics.DeadTupleRatio > 1.0)
            {
                throw new ArgumentOutOfRangeException(nameof(metrics), "Dead tuple ratio must be between 0 and 1.");
            }
        }
    }
}
