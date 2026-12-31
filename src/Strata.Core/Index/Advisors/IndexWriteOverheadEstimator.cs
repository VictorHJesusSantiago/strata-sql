using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Index.Advisors;

public enum WriteOverheadSeverity
{
    Low,
    Moderate,
    High,
    Critical
}

public sealed record IndexWriteProfile(
    string IndexName,
    string TableName,
    int KeyColumnCount,
    int IncludedColumnCount,
    int AverageKeyBytes,
    int AverageIncludedBytes,
    bool IsUnique,
    bool IsClustered,
    int TreeHeight,
    double FillFactor = 0.85,
    long ExistingIndexBytes = 0);

public sealed record TableWriteWorkload(
    string TableName,
    double InsertsPerSecond,
    double UpdatesPerSecond,
    double DeletesPerSecond,
    double KeyUpdateFraction,
    double HotPageRatio = 0.1,
    int PageSizeBytes = 8192);

public sealed record WriteOverheadEstimate(
    string IndexName,
    string TableName,
    double WriteAmplificationFactor,
    double ExtraIosPerSecond,
    double CpuCostUnitsPerSecond,
    double EstimatedPageSplitsPerSecond,
    double LockContentionScore,
    double BytesPerSecondWritten,
    WriteOverheadSeverity Severity,
    string Recommendation);

public sealed record TableWriteOverheadSummary(
    string TableName,
    int IndexCount,
    double TotalExtraIosPerSecond,
    double TotalCpuCostUnitsPerSecond,
    double TotalPageSplitsPerSecond,
    double TotalWriteAmplification,
    double TotalBytesPerSecondWritten,
    WriteOverheadSeverity WorstSeverity);

public sealed class IndexWriteOverheadEstimator
{
    private const int EntryHeaderBytes = 12;
    private const int PageHeaderBytes = 96;

    public WriteOverheadEstimate Estimate(TableWriteWorkload workload, IndexWriteProfile profile)
    {
        ValidateWorkload(workload);
        ValidateProfile(profile);

        var totalBaseWrites = workload.InsertsPerSecond + workload.UpdatesPerSecond + workload.DeletesPerSecond;
        if (totalBaseWrites <= 0.0)
        {
            return new WriteOverheadEstimate(
                profile.IndexName,
                profile.TableName,
                1.0,
                0.0,
                0.0,
                0.0,
                0.0,
                0.0,
                WriteOverheadSeverity.Low,
                "No write activity detected; index incurs negligible maintenance cost.");
        }

        var entryBytes = Math.Max(8, profile.AverageKeyBytes + profile.AverageIncludedBytes + EntryHeaderBytes);
        var usablePageBytes = Math.Max(256.0, (workload.PageSizeBytes - PageHeaderBytes) * profile.FillFactor);
        var entriesPerPage = Math.Max(1.0, usablePageBytes / entryBytes);

        var headroomFactor = Math.Clamp(1.0 - profile.FillFactor, 0.05, 0.5);
        var splitProbability = (1.0 / entriesPerPage) * (1.0 + workload.HotPageRatio * 2.5) * (0.25 / headroomFactor);
        splitProbability = Math.Clamp(splitProbability, 0.0, 0.45);

        var effectiveKeyUpdates = workload.UpdatesPerSecond * workload.KeyUpdateFraction;
        var includedOnlyUpdates = workload.UpdatesPerSecond * (1.0 - workload.KeyUpdateFraction) *
            (profile.IncludedColumnCount > 0 ? 0.35 : 0.0);

        var insertSplits = (workload.InsertsPerSecond + effectiveKeyUpdates) * splitProbability;
        var uniquenessProbeIos = profile.IsUnique
            ? (workload.InsertsPerSecond + effectiveKeyUpdates) * Math.Max(0.2, profile.TreeHeight * 0.25)
            : 0.0;

        var insertIos = workload.InsertsPerSecond * (1.0 + Math.Max(0.0, profile.TreeHeight - 1) * 0.15) + insertSplits * 2.5;
        var updateIos = effectiveKeyUpdates * 2.0 + includedOnlyUpdates * 0.8;
        var deleteIos = workload.DeletesPerSecond * (1.0 + Math.Max(0.0, profile.TreeHeight - 1) * 0.1);
        var extraIos = insertIos + updateIos + deleteIos + uniquenessProbeIos;

        if (profile.IsClustered)
        {
            extraIos *= 0.85;
        }

        var cpuPerOp = 1.0 + profile.KeyColumnCount * 0.35 + profile.IncludedColumnCount * 0.15 + (profile.IsUnique ? 0.4 : 0.0);
        var cpuCost = (workload.InsertsPerSecond + effectiveKeyUpdates * 1.6 + includedOnlyUpdates + workload.DeletesPerSecond) * cpuPerOp;

        var bytesPerSec = (workload.InsertsPerSecond + effectiveKeyUpdates + workload.DeletesPerSecond) * entryBytes +
                          insertSplits * workload.PageSizeBytes;

        var writeAmplification = 1.0 + (extraIos / totalBaseWrites);
        var contention = ComputeLockContention(workload, profile, insertSplits);
        var severity = ClassifySeverity(extraIos, insertSplits, contention, writeAmplification);
        var recommendation = BuildRecommendation(severity, profile, workload, insertSplits);

        return new WriteOverheadEstimate(
            profile.IndexName,
            profile.TableName,
            Math.Round(writeAmplification, 3),
            Math.Round(extraIos, 2),
            Math.Round(cpuCost, 2),
            Math.Round(insertSplits, 3),
            Math.Round(contention, 2),
            Math.Round(bytesPerSec, 2),
            severity,
            recommendation);
    }

    public TableWriteOverheadSummary EstimateTableTotal(
        TableWriteWorkload workload,
        IReadOnlyList<IndexWriteProfile> profiles)
    {
        ValidateWorkload(workload);
        ArgumentNullException.ThrowIfNull(profiles);

        if (profiles.Count == 0)
        {
            return new TableWriteOverheadSummary(workload.TableName, 0, 0.0, 0.0, 0.0, 1.0, 0.0, WriteOverheadSeverity.Low);
        }

        double totalIos = 0.0;
        double totalCpu = 0.0;
        double totalSplits = 0.0;
        double totalBytes = 0.0;
        var worst = WriteOverheadSeverity.Low;

        foreach (var profile in profiles)
        {
            var est = Estimate(workload, profile);
            totalIos += est.ExtraIosPerSecond;
            totalCpu += est.CpuCostUnitsPerSecond;
            totalSplits += est.EstimatedPageSplitsPerSecond;
            totalBytes += est.BytesPerSecondWritten;
            if (est.Severity > worst)
            {
                worst = est.Severity;
            }
        }

        var baseWrites = workload.InsertsPerSecond + workload.UpdatesPerSecond + workload.DeletesPerSecond;
        var totalAmp = baseWrites > 0.0 ? 1.0 + totalIos / baseWrites : 1.0;

        return new TableWriteOverheadSummary(
            workload.TableName,
            profiles.Count,
            Math.Round(totalIos, 2),
            Math.Round(totalCpu, 2),
            Math.Round(totalSplits, 3),
            Math.Round(totalAmp, 3),
            Math.Round(totalBytes, 2),
            worst);
    }

    private static double ComputeLockContention(TableWriteWorkload workload, IndexWriteProfile profile, double splitsPerSec)
    {
        var baseRate = workload.InsertsPerSecond + workload.UpdatesPerSecond * workload.KeyUpdateFraction + workload.DeletesPerSecond;
        var logLoad = Math.Log10(Math.Max(1.0, baseRate + 1.0));
        var hotFactor = 1.0 + workload.HotPageRatio * 4.0;
        var splitFactor = 1.0 + Math.Min(3.0, splitsPerSec * 0.1);
        var uniqueFactor = profile.IsUnique ? 1.25 : 1.0;

        return Math.Clamp(logLoad * hotFactor * splitFactor * uniqueFactor * (0.6 + profile.TreeHeight * 0.1), 0.0, 100.0);
    }

    private static WriteOverheadSeverity ClassifySeverity(
        double extraIos,
        double splitsPerSec,
        double contention,
        double amplification)
    {
        if (amplification >= 4.5 || splitsPerSec >= 25.0 || contention >= 75.0 || extraIos >= 5000.0)
        {
            return WriteOverheadSeverity.Critical;
        }

        if (amplification >= 3.0 || splitsPerSec >= 8.0 || contention >= 45.0 || extraIos >= 1500.0)
        {
            return WriteOverheadSeverity.High;
        }

        if (amplification >= 2.3 || splitsPerSec >= 2.0 || contention >= 20.0 || extraIos >= 300.0)
        {
            return WriteOverheadSeverity.Moderate;
        }

        return WriteOverheadSeverity.Low;
    }

    private static string BuildRecommendation(
        WriteOverheadSeverity severity,
        IndexWriteProfile profile,
        TableWriteWorkload workload,
        double splitsPerSec)
    {
        if (severity == WriteOverheadSeverity.Critical)
        {
            return $"Critical write overhead on '{profile.IndexName}'. Consider dropping, narrowing included columns, or lowering fill factor below {profile.FillFactor:0.00}.";
        }

        if (splitsPerSec >= 5.0 && profile.FillFactor > 0.8)
        {
            return $"Frequent page splits ({splitsPerSec:0.0}/s); consider rebuilding '{profile.IndexName}' with lower fill factor.";
        }

        if (workload.KeyUpdateFraction >= 0.4 && profile.KeyColumnCount >= 3)
        {
            return $"High key update rate ({workload.KeyUpdateFraction:P0}) amplifies maintenance on wide composite key '{profile.IndexName}'.";
        }

        return severity == WriteOverheadSeverity.Low
            ? $"Index '{profile.IndexName}' has low write maintenance overhead."
            : $"Monitor '{profile.IndexName}' write overhead ({severity}) as write volume grows.";
    }

    private static void ValidateWorkload(TableWriteWorkload workload)
    {
        ArgumentNullException.ThrowIfNull(workload);
        if (string.IsNullOrWhiteSpace(workload.TableName))
        {
            throw new ArgumentException("Table name must not be empty.", nameof(workload));
        }

        if (workload.InsertsPerSecond < 0 || workload.UpdatesPerSecond < 0 || workload.DeletesPerSecond < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(workload), "Write rates must be non-negative.");
        }

        if (workload.KeyUpdateFraction is < 0.0 or > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(workload), "Key update fraction must be in [0, 1].");
        }

        if (workload.HotPageRatio is < 0.0 or > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(workload), "Hot page ratio must be in [0, 1].");
        }

        if (workload.PageSizeBytes < 512)
        {
            throw new ArgumentOutOfRangeException(nameof(workload), "Page size must be at least 512 bytes.");
        }
    }

    private static void ValidateProfile(IndexWriteProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (string.IsNullOrWhiteSpace(profile.IndexName) || string.IsNullOrWhiteSpace(profile.TableName))
        {
            throw new ArgumentException("Index name and table name must not be empty.", nameof(profile));
        }

        if (profile.KeyColumnCount < 1 || profile.IncludedColumnCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(profile), "Key column count must be >= 1 and included column count >= 0.");
        }

        if (profile.AverageKeyBytes < 0 || profile.AverageIncludedBytes < 0 || profile.ExistingIndexBytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(profile), "Byte estimates must be non-negative.");
        }

        if (profile.TreeHeight < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(profile), "Tree height must be at least 1.");
        }

        if (profile.FillFactor is <= 0.0 or > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(profile), "Fill factor must be in (0, 1].");
        }
    }
}
