using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Index.Advisors;

public enum TuningActionType
{
    CreateIndex,
    DropIndex,
    KeepIndex
}

public sealed record TuningBudget(
    int MaxNewIndexes,
    double MaxExtraWriteIosPerSecond,
    long MaxStorageBytes,
    double MinNetBenefitScore = 5.0,
    bool AllowDrops = true);

public sealed record WorkloadTuningInput(
    string TableName,
    IReadOnlyList<QueryPredicateSample> QuerySamples,
    IReadOnlyList<IndexCatalogEntry> ExistingIndexes,
    IReadOnlyList<ColumnDistribution> ColumnDistributions,
    TableWriteWorkload WriteWorkload,
    TuningBudget Budget);

public sealed record TuningAction(
    TuningActionType ActionType,
    string IndexName,
    string TableName,
    IReadOnlyList<string> KeyColumns,
    IReadOnlyList<string> IncludedColumns,
    double EstimatedBenefit,
    double EstimatedWriteCost,
    long StorageDeltaBytes,
    string Rationale);

public sealed record TuningPlan(
    string TableName,
    IReadOnlyList<TuningAction> Actions,
    double TotalEstimatedBenefit,
    double TotalWriteIoDelta,
    long TotalStorageDeltaBytes,
    int CreatedCount,
    int DroppedCount,
    IReadOnlyList<string> UnappliedRecommendations);

public sealed class WorkloadIndexTuner
{
    private const int DefaultAvgKeyBytes = 24;
    private const int DefaultAvgIncludedBytes = 16;

    private readonly MissingIndexRecommender _recommender;
    private readonly RedundantIndexDetector _redundancyDetector;
    private readonly KeySelectivityScorer _selectivityScorer;
    private readonly IndexWriteOverheadEstimator _writeEstimator;

    public WorkloadIndexTuner(
        MissingIndexRecommender? recommender = null,
        RedundantIndexDetector? redundancyDetector = null,
        KeySelectivityScorer? selectivityScorer = null,
        IndexWriteOverheadEstimator? writeEstimator = null)
    {
        _recommender = recommender ?? new MissingIndexRecommender();
        _redundancyDetector = redundancyDetector ?? new RedundantIndexDetector();
        _selectivityScorer = selectivityScorer ?? new KeySelectivityScorer();
        _writeEstimator = writeEstimator ?? new IndexWriteOverheadEstimator();
    }

    public TuningPlan Tune(WorkloadTuningInput input)
    {
        ValidateInput(input);

        var actions = new List<TuningAction>();
        var unapplied = new List<string>();
        var droppedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        double totalBenefit = 0.0;
        double totalWriteIoDelta = 0.0;
        long totalStorageDelta = 0L;
        var createdCount = 0;

        var tableIndexes = input.ExistingIndexes
            .Where(i => string.Equals(i.TableName.Trim(), input.TableName.Trim(), StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (input.Budget.AllowDrops)
        {
            var findings = _redundancyDetector.Detect(tableIndexes);
            foreach (var finding in findings)
            {
                var entry = tableIndexes.First(i => string.Equals(i.Name, finding.RedundantIndexName, StringComparison.OrdinalIgnoreCase));
                var writeSavings = EstimateExistingIndexWriteCost(input.WriteWorkload, entry);

                actions.Add(new TuningAction(
                    TuningActionType.DropIndex,
                    entry.Name,
                    input.TableName,
                    entry.KeyColumns,
                    entry.IncludedColumns,
                    EstimatedBenefit: Math.Round(writeSavings * 0.25 + finding.ReclaimableBytes / (1024.0 * 1024.0), 2),
                    EstimatedWriteCost: -Math.Round(writeSavings, 2),
                    StorageDeltaBytes: -entry.SizeBytes,
                    Rationale: finding.Explanation));

                droppedNames.Add(entry.Name);
                totalWriteIoDelta -= writeSavings;
                totalStorageDelta -= entry.SizeBytes;
            }
        }

        var remainingSignatures = tableIndexes
            .Where(i => !droppedNames.Contains(i.Name))
            .Select(static i => new ExistingIndexSignature(i.Name, i.TableName, i.KeyColumns, i.IncludedColumns, i.IsUnique))
            .ToList();

        var recommendations = _recommender.Recommend(input.QuerySamples, remainingSignatures)
            .Where(r => string.Equals(r.TableName, input.TableName.Trim(), StringComparison.OrdinalIgnoreCase))
            .ToList();

        var scoredCandidates = new List<(IndexRecommendation Rec, IReadOnlyList<string> OrderedKeys, double NetBenefit, double WriteCost, long EstBytes)>();
        var estimatedRowCount = input.ColumnDistributions.Count > 0 ? input.ColumnDistributions.Max(static d => d.TotalRows) : 10_000L;

        foreach (var rec in recommendations)
        {
            var orderedKeys = RefineKeyOrder(rec.KeyColumns, input.ColumnDistributions);
            var estBytes = EstimateIndexStorageBytes(estimatedRowCount, orderedKeys.Count, rec.IncludedColumns.Count);
            var profile = new IndexWriteProfile(
                rec.SuggestedName,
                input.TableName,
                orderedKeys.Count,
                rec.IncludedColumns.Count,
                orderedKeys.Count * DefaultAvgKeyBytes,
                rec.IncludedColumns.Count * DefaultAvgIncludedBytes,
                IsUnique: false,
                IsClustered: false,
                TreeHeight: ComputeTreeHeight(estimatedRowCount),
                ExistingIndexBytes: estBytes);

            var writeEst = _writeEstimator.Estimate(input.WriteWorkload, profile);
            var netBenefit = rec.EstimatedBenefitScore - writeEst.ExtraIosPerSecond * 0.015;
            scoredCandidates.Add((rec, orderedKeys, netBenefit, writeEst.ExtraIosPerSecond, estBytes));
        }

        var orderedCandidates = scoredCandidates
            .OrderByDescending(static c => c.NetBenefit / Math.Max(1.0, c.WriteCost * 0.01 + 1.0))
            .ThenByDescending(static c => c.NetBenefit)
            .ToList();

        foreach (var candidate in orderedCandidates)
        {
            if (candidate.NetBenefit < input.Budget.MinNetBenefitScore)
            {
                unapplied.Add($"{candidate.Rec.SuggestedName}: net benefit {candidate.NetBenefit:0.00} below threshold {input.Budget.MinNetBenefitScore:0.00}.");
                continue;
            }

            if (createdCount >= input.Budget.MaxNewIndexes)
            {
                unapplied.Add($"{candidate.Rec.SuggestedName}: max new indexes ({input.Budget.MaxNewIndexes}) reached.");
                continue;
            }

            if (totalWriteIoDelta + candidate.WriteCost > input.Budget.MaxExtraWriteIosPerSecond)
            {
                unapplied.Add($"{candidate.Rec.SuggestedName}: exceeds write I/O budget ({input.Budget.MaxExtraWriteIosPerSecond:0.0}/s).");
                continue;
            }

            if (totalStorageDelta + candidate.EstBytes > input.Budget.MaxStorageBytes)
            {
                unapplied.Add($"{candidate.Rec.SuggestedName}: exceeds storage budget ({input.Budget.MaxStorageBytes} bytes).");
                continue;
            }

            actions.Add(new TuningAction(
                TuningActionType.CreateIndex,
                candidate.Rec.SuggestedName,
                input.TableName,
                candidate.OrderedKeys,
                candidate.Rec.IncludedColumns,
                Math.Round(candidate.NetBenefit, 2),
                Math.Round(candidate.WriteCost, 2),
                candidate.EstBytes,
                candidate.Rec.Reason));

            createdCount++;
            totalBenefit += candidate.NetBenefit;
            totalWriteIoDelta += candidate.WriteCost;
            totalStorageDelta += candidate.EstBytes;
        }

        return new TuningPlan(
            input.TableName,
            actions,
            Math.Round(totalBenefit, 2),
            Math.Round(totalWriteIoDelta, 2),
            totalStorageDelta,
            createdCount,
            droppedNames.Count,
            unapplied);
    }

    private IReadOnlyList<string> RefineKeyOrder(
        IReadOnlyList<string> keyColumns,
        IReadOnlyList<ColumnDistribution> distributions)
    {
        if (keyColumns.Count <= 1 || distributions.Count == 0)
        {
            return keyColumns;
        }

        var available = distributions
            .Where(d => keyColumns.Contains(d.ColumnName.Trim(), StringComparer.OrdinalIgnoreCase))
            .ToList();

        if (available.Count < keyColumns.Count)
        {
            return keyColumns;
        }

        return _selectivityScorer.RecommendBestOrder(available, keyColumns.Count).OrderedColumns;
    }

    private double EstimateExistingIndexWriteCost(TableWriteWorkload workload, IndexCatalogEntry entry)
    {
        var profile = new IndexWriteProfile(
            entry.Name,
            entry.TableName,
            Math.Max(1, entry.KeyColumns.Count),
            entry.IncludedColumns.Count,
            Math.Max(1, entry.KeyColumns.Count) * DefaultAvgKeyBytes,
            entry.IncludedColumns.Count * DefaultAvgIncludedBytes,
            entry.IsUnique,
            entry.IsClustered,
            TreeHeight: Math.Max(2, ComputeTreeHeight(Math.Max(1000L, entry.SizeBytes / 64))),
            ExistingIndexBytes: entry.SizeBytes);

        return _writeEstimator.Estimate(workload, profile).ExtraIosPerSecond;
    }

    private static long EstimateIndexStorageBytes(long rowCount, int keyCols, int includedCols)
    {
        var bytesPerEntry = keyCols * DefaultAvgKeyBytes + includedCols * DefaultAvgIncludedBytes + 16;
        return Math.Max(8192L, (long)(Math.Max(100L, rowCount) * bytesPerEntry * 1.18));
    }

    private static int ComputeTreeHeight(long rowCount)
    {
        if (rowCount <= 200)
        {
            return 1;
        }

        return Math.Clamp((int)Math.Ceiling(Math.Log(rowCount, 128)), 2, 6);
    }

    private static void ValidateInput(WorkloadTuningInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (string.IsNullOrWhiteSpace(input.TableName))
        {
            throw new ArgumentException("Table name must not be empty.", nameof(input));
        }

        ArgumentNullException.ThrowIfNull(input.QuerySamples);
        ArgumentNullException.ThrowIfNull(input.ExistingIndexes);
        ArgumentNullException.ThrowIfNull(input.ColumnDistributions);
        ArgumentNullException.ThrowIfNull(input.WriteWorkload);
        ArgumentNullException.ThrowIfNull(input.Budget);

        if (input.Budget.MaxNewIndexes < 0 || input.Budget.MaxExtraWriteIosPerSecond < 0 || input.Budget.MaxStorageBytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(input), "Budget limits must be non-negative.");
        }
    }
}
