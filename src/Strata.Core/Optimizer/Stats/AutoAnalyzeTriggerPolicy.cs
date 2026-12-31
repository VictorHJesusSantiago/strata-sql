using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Optimizer.Stats;

public sealed record TableModificationStats(
    string TableName,
    long RowCount,
    long InsertsSinceAnalyze,
    long UpdatesSinceAnalyze,
    long DeletesSinceAnalyze,
    long TruncatesSinceAnalyze,
    DateTimeOffset? LastAnalyzedUtc,
    bool HasStatistics);

public sealed record AutoAnalyzeDecision(
    string TableName,
    bool ShouldAnalyze,
    string Reason,
    double ChangeRatio,
    double EffectiveThreshold,
    double PriorityScore,
    DateTimeOffset? NextEligibleUtc);

public sealed class AutoAnalyzeTriggerPolicy
{
    public long BaseRowThreshold { get; }
    public double ScaleFactor { get; }
    public TimeSpan MinimumCooldown { get; }
    public TimeSpan MaxStalenessAge { get; }
    public double DeleteHeavyMultiplier { get; }
    public long NeverAnalyzedMinRows { get; }
    public bool EnableMaxAgeTrigger { get; }

    public AutoAnalyzeTriggerPolicy(
        long baseRowThreshold = 50,
        double scaleFactor = 0.10,
        TimeSpan? minimumCooldown = null,
        TimeSpan? maxStalenessAge = null,
        double deleteHeavyMultiplier = 1.5,
        long neverAnalyzedMinRows = 10,
        bool enableMaxAgeTrigger = true)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(baseRowThreshold);
        ArgumentOutOfRangeException.ThrowIfNegative(neverAnalyzedMinRows);

        if (double.IsNaN(scaleFactor) || scaleFactor < 0.0 || scaleFactor > 10.0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(scaleFactor),
                "Scale factor must be between 0.0 and 10.0.");
        }

        if (double.IsNaN(deleteHeavyMultiplier) || deleteHeavyMultiplier < 0.0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(deleteHeavyMultiplier),
                "Delete-heavy multiplier cannot be negative.");
        }

        TimeSpan cooldown = minimumCooldown ?? TimeSpan.FromMinutes(5);
        TimeSpan maxAge = maxStalenessAge ?? TimeSpan.FromDays(7);
        if (cooldown < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(minimumCooldown), "Cooldown cannot be negative.");
        }

        if (maxAge <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(maxStalenessAge), "Max staleness age must be positive.");
        }

        BaseRowThreshold = baseRowThreshold;
        ScaleFactor = scaleFactor;
        MinimumCooldown = cooldown;
        MaxStalenessAge = maxAge;
        DeleteHeavyMultiplier = deleteHeavyMultiplier;
        NeverAnalyzedMinRows = neverAnalyzedMinRows;
        EnableMaxAgeTrigger = enableMaxAgeTrigger;
    }

    public double ComputeEffectiveThreshold(long rowCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(rowCount);
        return BaseRowThreshold + (ScaleFactor * rowCount);
    }

    public DateTimeOffset ComputeNextEligibleTime(DateTimeOffset lastAnalyzedUtc)
    {
        return lastAnalyzedUtc.Add(MinimumCooldown);
    }

    public AutoAnalyzeDecision Evaluate(TableModificationStats stats, DateTimeOffset nowUtc)
    {
        ValidateStats(stats);

        double weightedMods = stats.InsertsSinceAnalyze
            + stats.UpdatesSinceAnalyze
            + (stats.DeletesSinceAnalyze * DeleteHeavyMultiplier);
        double effectiveThreshold = ComputeEffectiveThreshold(stats.RowCount);
        double changeRatio = stats.RowCount == 0
            ? (weightedMods > 0 ? 1.0 : 0.0)
            : weightedMods / stats.RowCount;

        if (stats.TruncatesSinceAnalyze > 0)
        {
            double truncatePriority = 1000.0 + ComputeSizeBonus(stats.RowCount);
            return new AutoAnalyzeDecision(
                stats.TableName,
                ShouldAnalyze: true,
                "Table was truncated since last analyze.",
                Math.Max(1.0, changeRatio),
                effectiveThreshold,
                truncatePriority,
                nowUtc);
        }

        if (!stats.HasStatistics || !stats.LastAnalyzedUtc.HasValue)
        {
            if (stats.RowCount >= NeverAnalyzedMinRows)
            {
                double initialPriority = 500.0 + ComputeSizeBonus(stats.RowCount);
                return new AutoAnalyzeDecision(
                    stats.TableName,
                    ShouldAnalyze: true,
                    "Table has no statistics and meets minimum row threshold.",
                    1.0,
                    effectiveThreshold,
                    initialPriority,
                    nowUtc);
            }

            return new AutoAnalyzeDecision(
                stats.TableName,
                ShouldAnalyze: false,
                "Table has no statistics yet but is below minimum row threshold.",
                changeRatio,
                effectiveThreshold,
                0.0,
                nowUtc);
        }

        DateTimeOffset lastAnalyzed = stats.LastAnalyzedUtc.Value;
        DateTimeOffset nextEligible = ComputeNextEligibleTime(lastAnalyzed);
        if (nowUtc < nextEligible)
        {
            return new AutoAnalyzeDecision(
                stats.TableName,
                ShouldAnalyze: false,
                "Table is still within cooldown window.",
                changeRatio,
                effectiveThreshold,
                0.0,
                nextEligible);
        }

        TimeSpan age = nowUtc - lastAnalyzed;
        if (weightedMods >= effectiveThreshold)
        {
            double ratioOverThreshold = effectiveThreshold <= 0.0 ? weightedMods : weightedMods / effectiveThreshold;
            double ageBonus = Math.Min(50.0, age.TotalHours);
            double priority = (100.0 * ratioOverThreshold) + ComputeSizeBonus(stats.RowCount) + ageBonus;
            return new AutoAnalyzeDecision(
                stats.TableName,
                ShouldAnalyze: true,
                "Weighted row modifications exceeded effective threshold.",
                changeRatio,
                effectiveThreshold,
                priority,
                nowUtc);
        }

        if (EnableMaxAgeTrigger && stats.RowCount > 0 && age >= MaxStalenessAge)
        {
            double agePriority = 25.0 + ComputeSizeBonus(stats.RowCount) + (age.TotalDays - MaxStalenessAge.TotalDays);
            return new AutoAnalyzeDecision(
                stats.TableName,
                ShouldAnalyze: true,
                "Statistics exceeded maximum staleness age.",
                changeRatio,
                effectiveThreshold,
                agePriority,
                nowUtc);
        }

        return new AutoAnalyzeDecision(
            stats.TableName,
            ShouldAnalyze: false,
            "Statistics are within freshness tolerances.",
            changeRatio,
            effectiveThreshold,
            0.0,
            lastAnalyzed.Add(MaxStalenessAge));
    }

    public IReadOnlyList<AutoAnalyzeDecision> EvaluateBatch(
        IEnumerable<TableModificationStats> tables,
        DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(tables);
        return tables
            .Select(t => Evaluate(t, nowUtc))
            .OrderByDescending(d => d.ShouldAnalyze)
            .ThenByDescending(d => d.PriorityScore)
            .ThenBy(d => d.TableName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public IReadOnlyList<AutoAnalyzeDecision> SelectNextCandidates(
        IEnumerable<TableModificationStats> tables,
        DateTimeOffset nowUtc,
        int maxConcurrent)
    {
        ArgumentNullException.ThrowIfNull(tables);
        ArgumentOutOfRangeException.ThrowIfNegative(maxConcurrent);

        if (maxConcurrent == 0)
        {
            return Array.Empty<AutoAnalyzeDecision>();
        }

        return EvaluateBatch(tables, nowUtc)
            .Where(d => d.ShouldAnalyze)
            .Take(maxConcurrent)
            .ToList();
    }

    private static double ComputeSizeBonus(long rowCount)
    {
        return Math.Log10(Math.Max(1.0, rowCount)) * 5.0;
    }

    private static void ValidateStats(TableModificationStats stats)
    {
        ArgumentNullException.ThrowIfNull(stats);
        ArgumentException.ThrowIfNullOrWhiteSpace(stats.TableName);
        ArgumentOutOfRangeException.ThrowIfNegative(stats.RowCount);
        ArgumentOutOfRangeException.ThrowIfNegative(stats.InsertsSinceAnalyze);
        ArgumentOutOfRangeException.ThrowIfNegative(stats.UpdatesSinceAnalyze);
        ArgumentOutOfRangeException.ThrowIfNegative(stats.DeletesSinceAnalyze);
        ArgumentOutOfRangeException.ThrowIfNegative(stats.TruncatesSinceAnalyze);
    }
}
