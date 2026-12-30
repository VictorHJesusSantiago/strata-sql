using System;

namespace Strata.Core.Connectors.Fdw;

public sealed record ExternalTableStats(
    long EstimatedRows,
    int AverageRowBytes,
    double NetworkLatencyMs,
    double BandwidthMbps,
    double CacheHitRatio = 0.0);

public sealed record ExternalCostBreakdown(
    double StartupCost,
    double TransferCost,
    double CpuCost,
    double NetworkPenalty,
    double TotalCost,
    long ExpectedOutputRows);

public sealed record PushdownPlanComparison(
    ExternalCostBreakdown WithPushdown,
    ExternalCostBreakdown WithoutPushdown,
    double SavingsPercent);

public sealed class ExternalCostEstimator
{
    private const double BytesPerMegabitSecond = 125_000.0;
    private const double MsPerSecond = 1_000.0;
    private const double ResidualFilterCpuPerRow = 0.015;

    public ExternalCostBreakdown Estimate(
        ForeignWrapperType wrapperType,
        ExternalTableStats stats,
        int projectedColumns,
        int totalColumns,
        double pushdownSelectivity,
        double residualSelectivity,
        bool hasIndexHint = false)
    {
        ArgumentNullException.ThrowIfNull(stats);
        ValidateStats(stats);

        if (totalColumns <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(totalColumns), "Total columns must be positive.");
        }

        if (projectedColumns <= 0 || projectedColumns > totalColumns)
        {
            throw new ArgumentOutOfRangeException(nameof(projectedColumns), "Projected columns must be between 1 and totalColumns.");
        }

        ValidateRatio(pushdownSelectivity, nameof(pushdownSelectivity));
        ValidateRatio(residualSelectivity, nameof(residualSelectivity));

        double cacheMissRatio = 1.0 - stats.CacheHitRatio;
        double baseStartup = GetWrapperStartupCost(wrapperType);
        double latencyComponent = stats.NetworkLatencyMs * cacheMissRatio;
        double startupCost = baseStartup + (hasIndexHint ? latencyComponent * 0.5 : latencyComponent);

        double columnRatio = (double)projectedColumns / totalColumns;
        double effectiveColumnFactor = GetColumnPruningFactor(wrapperType, columnRatio);
        double rowsAfterPushdown = stats.EstimatedRows * (hasIndexHint ? pushdownSelectivity * 0.65 : pushdownSelectivity);
        double bytesPerRow = stats.AverageRowBytes * effectiveColumnFactor;
        double transferredBytes = rowsAfterPushdown * bytesPerRow * cacheMissRatio;

        double transferMs = transferredBytes / (stats.BandwidthMbps * BytesPerMegabitSecond) * MsPerSecond;
        double transferCost = transferMs * 0.25;

        double decodeCostPerRow = GetDecodeCpuPerRow(wrapperType);
        double cpuCost = (rowsAfterPushdown * decodeCostPerRow) + (rowsAfterPushdown * ResidualFilterCpuPerRow);
        double networkPenalty = stats.NetworkLatencyMs * Math.Log2(Math.Max(2.0, transferredBytes / 65_536.0 + 1.0)) * 0.1 * cacheMissRatio;

        double totalCost = startupCost + transferCost + cpuCost + networkPenalty;
        long expectedOutputRows = (long)Math.Round(stats.EstimatedRows * pushdownSelectivity * residualSelectivity);

        return new ExternalCostBreakdown(
            Math.Round(startupCost, 4),
            Math.Round(transferCost, 4),
            Math.Round(cpuCost, 4),
            Math.Round(networkPenalty, 4),
            Math.Round(totalCost, 4),
            Math.Max(0, expectedOutputRows));
    }

    public PushdownPlanComparison ComparePlans(
        ForeignWrapperType wrapperType,
        ExternalTableStats stats,
        int projectedColumns,
        int totalColumns,
        double pushdownSelectivity,
        double residualSelectivity)
    {
        ExternalCostBreakdown withPushdown = Estimate(
            wrapperType,
            stats,
            projectedColumns,
            totalColumns,
            pushdownSelectivity,
            residualSelectivity);

        double combinedResidual = pushdownSelectivity * residualSelectivity;
        ExternalCostBreakdown withoutPushdown = Estimate(
            wrapperType,
            stats,
            projectedColumns,
            totalColumns,
            1.0,
            combinedResidual);

        double savingsPercent = withoutPushdown.TotalCost <= 0.0
            ? 0.0
            : Math.Round(((withoutPushdown.TotalCost - withPushdown.TotalCost) / withoutPushdown.TotalCost) * 100.0, 2);

        return new PushdownPlanComparison(withPushdown, withoutPushdown, savingsPercent);
    }

    public double EstimateSelectivity(PushdownPredicate? predicate, ExternalTableStats stats)
    {
        ArgumentNullException.ThrowIfNull(stats);
        ValidateStats(stats);

        if (predicate is null)
        {
            return 1.0;
        }

        double raw = predicate switch
        {
            ComparisonPredicate comp => EstimateComparisonSelectivity(comp, stats.EstimatedRows),
            NotPredicate notPred => 1.0 - EstimateSelectivity(notPred.Inner, stats),
            LogicalPredicate logical => EstimateLogicalSelectivity(logical, stats),
            _ => 0.5
        };

        return Math.Clamp(raw, 0.0001, 1.0);
    }

    private double EstimateLogicalSelectivity(LogicalPredicate logical, ExternalTableStats stats)
    {
        if (logical.Children.Count == 0)
        {
            return 1.0;
        }

        if (logical.Combinator == LogicalCombinator.And)
        {
            double product = 1.0;
            foreach (PushdownPredicate child in logical.Children)
            {
                product *= EstimateSelectivity(child, stats);
            }
            return product;
        }

        double complement = 1.0;
        foreach (PushdownPredicate child in logical.Children)
        {
            complement *= 1.0 - EstimateSelectivity(child, stats);
        }
        return 1.0 - complement;
    }

    private static double EstimateComparisonSelectivity(ComparisonPredicate comp, long estimatedRows)
    {
        double rowFloor = estimatedRows > 0 ? Math.Max(0.001, 1.0 / estimatedRows) : 0.01;
        return comp.Operator switch
        {
            PushdownOperator.Equal => Math.Max(0.05, rowFloor),
            PushdownOperator.NotEqual => 0.90,
            PushdownOperator.LessThan or PushdownOperator.LessOrEqual or PushdownOperator.GreaterThan or PushdownOperator.GreaterOrEqual => 0.30,
            PushdownOperator.Like => 0.15,
            PushdownOperator.In => Math.Min(0.85, (comp.ValueList?.Count ?? 1) * 0.05),
            PushdownOperator.IsNull => 0.05,
            PushdownOperator.IsNotNull => 0.95,
            _ => 0.50
        };
    }

    private static double GetWrapperStartupCost(ForeignWrapperType wrapperType) => wrapperType switch
    {
        ForeignWrapperType.Csv => 4.0,
        ForeignWrapperType.Json => 6.0,
        ForeignWrapperType.Parquet => 10.0,
        ForeignWrapperType.Postgres => 12.0,
        ForeignWrapperType.HttpApi => 18.0,
        _ => 8.0
    };

    private static double GetDecodeCpuPerRow(ForeignWrapperType wrapperType) => wrapperType switch
    {
        ForeignWrapperType.Parquet => 0.008,
        ForeignWrapperType.Postgres => 0.012,
        ForeignWrapperType.Csv => 0.025,
        ForeignWrapperType.Json => 0.045,
        ForeignWrapperType.HttpApi => 0.055,
        _ => 0.030
    };

    private static double GetColumnPruningFactor(ForeignWrapperType wrapperType, double columnRatio) => wrapperType switch
    {
        ForeignWrapperType.Parquet => Math.Max(0.10, columnRatio),
        ForeignWrapperType.Postgres or ForeignWrapperType.HttpApi => 0.25 + (0.75 * columnRatio),
        ForeignWrapperType.Csv or ForeignWrapperType.Json => 1.0,
        _ => 0.50 + (0.50 * columnRatio)
    };

    private static void ValidateStats(ExternalTableStats stats)
    {
        if (stats.EstimatedRows < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(stats), "EstimatedRows cannot be negative.");
        }

        if (stats.AverageRowBytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(stats), "AverageRowBytes cannot be negative.");
        }

        if (stats.NetworkLatencyMs < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(stats), "NetworkLatencyMs cannot be negative.");
        }

        if (stats.BandwidthMbps <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(stats), "BandwidthMbps must be positive.");
        }

        ValidateRatio(stats.CacheHitRatio, nameof(stats.CacheHitRatio));
    }

    private static void ValidateRatio(double value, string paramName)
    {
        if (double.IsNaN(value) || value < 0.0 || value > 1.0)
        {
            throw new ArgumentOutOfRangeException(paramName, "Ratio must be between 0.0 and 1.0.");
        }
    }
}
