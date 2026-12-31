using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Index.Advisors;

public sealed record QueryPredicateSample(
    string TableName,
    IReadOnlyList<string> EqualityColumns,
    IReadOnlyList<string> RangeColumns,
    IReadOnlyList<string> IncludedColumns,
    long EstimatedScanRows,
    long EstimatedReturnedRows,
    long ExecutionCount);

public sealed record ExistingIndexSignature(
    string Name,
    string TableName,
    IReadOnlyList<string> KeyColumns,
    IReadOnlyList<string> IncludedColumns,
    bool IsUnique);

public sealed record IndexRecommendation(
    string TableName,
    IReadOnlyList<string> KeyColumns,
    IReadOnlyList<string> IncludedColumns,
    double EstimatedBenefitScore,
    double EstimatedScanReduction,
    string SuggestedName,
    string Reason,
    int SupportingQueryCount);

public sealed class MissingIndexRecommender
{
    private readonly double _minBenefitScore;
    private readonly int _maxKeyColumns;
    private readonly int _maxIncludedColumns;

    public MissingIndexRecommender(
        double minBenefitScore = 10.0,
        int maxKeyColumns = 4,
        int maxIncludedColumns = 6)
    {
        if (double.IsNaN(minBenefitScore) || minBenefitScore < 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(minBenefitScore), "Minimum benefit score must be non-negative.");
        }

        if (maxKeyColumns < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxKeyColumns), "Maximum key columns must be at least 1.");
        }

        if (maxIncludedColumns < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxIncludedColumns), "Maximum included columns cannot be negative.");
        }

        _minBenefitScore = minBenefitScore;
        _maxKeyColumns = maxKeyColumns;
        _maxIncludedColumns = maxIncludedColumns;
    }

    public IReadOnlyList<IndexRecommendation> Recommend(
        IReadOnlyList<QueryPredicateSample> samples,
        IReadOnlyList<ExistingIndexSignature> existingIndexes)
    {
        ArgumentNullException.ThrowIfNull(samples);
        ArgumentNullException.ThrowIfNull(existingIndexes);

        if (samples.Count == 0)
        {
            return Array.Empty<IndexRecommendation>();
        }

        var existingByTable = existingIndexes
            .GroupBy(static i => NormalizeIdentifier(i.TableName), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static g => g.Key, static g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        var candidates = new Dictionary<string, CandidateAccumulator>(StringComparer.OrdinalIgnoreCase);

        foreach (var sample in samples)
        {
            ValidateSample(sample);
            if (sample.ExecutionCount == 0 || sample.EstimatedScanRows <= 0)
            {
                continue;
            }

            var tableKey = NormalizeIdentifier(sample.TableName);
            var equalityCols = NormalizeColumns(sample.EqualityColumns);
            var rangeCols = NormalizeColumns(sample.RangeColumns)
                .Where(c => !equalityCols.Contains(c, StringComparer.OrdinalIgnoreCase))
                .ToList();

            if (equalityCols.Count == 0 && rangeCols.Count == 0)
            {
                continue;
            }

            var includedCols = NormalizeColumns(sample.IncludedColumns)
                .Where(c => !equalityCols.Contains(c, StringComparer.OrdinalIgnoreCase) &&
                            !rangeCols.Contains(c, StringComparer.OrdinalIgnoreCase))
                .ToList();

            if (existingByTable.TryGetValue(tableKey, out var tableIndexes) &&
                IsCoveredByExisting(equalityCols, rangeCols, includedCols, tableIndexes))
            {
                continue;
            }

            var keyColumns = BuildCandidateKey(equalityCols, rangeCols);
            var signature = BuildSignature(tableKey, keyColumns);

            if (!candidates.TryGetValue(signature, out var acc))
            {
                acc = new CandidateAccumulator(tableKey, keyColumns, rangeCols.Count > 0);
                candidates[signature] = acc;
            }

            var clampedReturned = Math.Clamp(sample.EstimatedReturnedRows, 0L, sample.EstimatedScanRows);
            var reduction = 1.0 - (double)clampedReturned / sample.EstimatedScanRows;
            var benefit = ComputeBenefitScore(reduction, sample.ExecutionCount, sample.EstimatedScanRows, keyColumns.Count, rangeCols.Count > 0, includedCols.Count > 0);

            acc.AddObservation(benefit, reduction, includedCols, rangeCols.Count > 0);
        }

        var recommendations = new List<IndexRecommendation>();
        foreach (var acc in candidates.Values)
        {
            if (acc.TotalBenefit < _minBenefitScore)
            {
                continue;
            }

            var orderedIncluded = acc.IncludedFrequencies
                .OrderByDescending(static kv => kv.Value)
                .ThenBy(static kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Take(_maxIncludedColumns)
                .Select(static kv => kv.Key)
                .ToArray();

            var avgReduction = acc.QueryCount > 0 ? acc.TotalReduction / acc.QueryCount : 0.0;
            var reason = acc.HasRangePredicate
                ? $"Accelerates {acc.QueryCount} query pattern(s) with equality/range predicates."
                : $"Accelerates {acc.QueryCount} equality lookup query pattern(s).";

            recommendations.Add(new IndexRecommendation(
                TableName: acc.TableName,
                KeyColumns: acc.KeyColumns,
                IncludedColumns: orderedIncluded,
                EstimatedBenefitScore: Math.Round(acc.TotalBenefit, 2),
                EstimatedScanReduction: Math.Round(avgReduction, 4),
                SuggestedName: BuildIndexName(acc.TableName, acc.KeyColumns),
                Reason: reason,
                SupportingQueryCount: acc.QueryCount));
        }

        return recommendations
            .OrderByDescending(static r => r.EstimatedBenefitScore)
            .ThenBy(static r => r.TableName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static r => r.SuggestedName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static void ValidateSample(QueryPredicateSample sample)
    {
        ArgumentNullException.ThrowIfNull(sample);
        if (string.IsNullOrWhiteSpace(sample.TableName))
        {
            throw new ArgumentException("Table name must not be empty.", nameof(sample));
        }

        if (sample.EstimatedScanRows < 0 || sample.EstimatedReturnedRows < 0 || sample.ExecutionCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sample), "Row estimates and execution count must be non-negative.");
        }
    }

    private List<string> BuildCandidateKey(List<string> equalityCols, List<string> rangeCols)
    {
        var keys = new List<string>(_maxKeyColumns);
        foreach (var col in equalityCols)
        {
            if (keys.Count >= _maxKeyColumns)
            {
                break;
            }

            keys.Add(col);
        }

        foreach (var col in rangeCols)
        {
            if (keys.Count >= _maxKeyColumns)
            {
                break;
            }

            keys.Add(col);
        }

        return keys;
    }

    private static bool IsCoveredByExisting(
        List<string> equalityCols,
        List<string> rangeCols,
        List<string> includedCols,
        List<ExistingIndexSignature> tableIndexes)
    {
        var requiredPrefix = new HashSet<string>(equalityCols, StringComparer.OrdinalIgnoreCase);
        var requiredRange = new HashSet<string>(rangeCols, StringComparer.OrdinalIgnoreCase);

        foreach (var idx in tableIndexes)
        {
            var existingKeys = NormalizeColumns(idx.KeyColumns);
            if (existingKeys.Count < equalityCols.Count)
            {
                continue;
            }

            var leadingSet = new HashSet<string>(existingKeys.Take(equalityCols.Count), StringComparer.OrdinalIgnoreCase);
            if (!requiredPrefix.SetEquals(leadingSet))
            {
                continue;
            }

            var rangeCovered = requiredRange.Count == 0 ||
                (existingKeys.Count > equalityCols.Count && requiredRange.Contains(existingKeys[equalityCols.Count]));

            if (!rangeCovered)
            {
                continue;
            }

            var allProvided = new HashSet<string>(existingKeys, StringComparer.OrdinalIgnoreCase);
            foreach (var inc in NormalizeColumns(idx.IncludedColumns))
            {
                allProvided.Add(inc);
            }

            if (includedCols.All(c => allProvided.Contains(c)))
            {
                return true;
            }
        }

        return false;
    }

    private static double ComputeBenefitScore(
        double reduction,
        long executionCount,
        long scanRows,
        int keyColumnCount,
        bool hasRange,
        bool isCovering)
    {
        var rowFactor = Math.Log10(Math.Max(10.0, scanRows));
        var execFactor = Math.Log2(Math.Max(2.0, executionCount + 1.0));
        var rangeMultiplier = hasRange ? 0.85 : 1.0;
        var coveringBonus = isCovering ? 1.15 : 1.0;
        var widthPenalty = Math.Max(0.75, 1.0 - (keyColumnCount - 1) * 0.05);

        return Math.Max(0.0, reduction * rowFactor * execFactor * rangeMultiplier * coveringBonus * widthPenalty * 10.0);
    }

    private static string NormalizeIdentifier(string value)
    {
        return value.Trim().ToLowerInvariant();
    }

    private static List<string> NormalizeColumns(IReadOnlyList<string>? columns)
    {
        if (columns is null || columns.Count == 0)
        {
            return new List<string>();
        }

        var result = new List<string>(columns.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in columns)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var normalized = NormalizeIdentifier(raw);
            if (seen.Add(normalized))
            {
                result.Add(normalized);
            }
        }

        return result;
    }

    private static string BuildSignature(string tableName, List<string> keyColumns)
    {
        return $"{tableName}|{string.Join(",", keyColumns)}";
    }

    private static string BuildIndexName(string tableName, IReadOnlyList<string> keyColumns)
    {
        var suffix = string.Join("_", keyColumns);
        var candidate = $"idx_{tableName}_{suffix}";
        return candidate.Length <= 64 ? candidate : candidate[..64];
    }

    private sealed class CandidateAccumulator
    {
        public string TableName { get; }
        public List<string> KeyColumns { get; }
        public double TotalBenefit { get; private set; }
        public double TotalReduction { get; private set; }
        public int QueryCount { get; private set; }
        public bool HasRangePredicate { get; private set; }
        public Dictionary<string, int> IncludedFrequencies { get; } = new(StringComparer.OrdinalIgnoreCase);

        public CandidateAccumulator(string tableName, List<string> keyColumns, bool hasRangePredicate)
        {
            TableName = tableName;
            KeyColumns = keyColumns;
            HasRangePredicate = hasRangePredicate;
        }

        public void AddObservation(double benefit, double reduction, List<string> includedCols, bool hasRange)
        {
            TotalBenefit += benefit;
            TotalReduction += reduction;
            QueryCount++;
            HasRangePredicate |= hasRange;

            foreach (var col in includedCols)
            {
                IncludedFrequencies[col] = IncludedFrequencies.TryGetValue(col, out var count) ? count + 1 : 1;
            }
        }
    }
}
