using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Strata.Core.Migrations.Compare;

public sealed record RenameCandidate(
    string TableName,
    string OldColumnName,
    string NewColumnName,
    double Confidence,
    IReadOnlyList<string> Reasons);

public sealed class ColumnRenameHeuristic
{
    private readonly double _minConfidence;

    public ColumnRenameHeuristic(double minConfidence = 0.60)
    {
        if (double.IsNaN(minConfidence) || double.IsInfinity(minConfidence) || minConfidence < 0.0 || minConfidence > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(minConfidence), "Minimum confidence must be within [0.0, 1.0].");
        }

        _minConfidence = minConfidence;
    }

    public double MinimumConfidence => _minConfidence;

    public IReadOnlyList<RenameCandidate> DetectRenames(CatalogSnapshot baseline, CatalogSnapshot target)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(target);

        List<RenameCandidate> allCandidates = new();
        Dictionary<string, TableSnapshot> targetTables = target.Tables.ToDictionary(t => t.FullName, StringComparer.OrdinalIgnoreCase);

        foreach (TableSnapshot oldTable in baseline.Tables)
        {
            if (targetTables.TryGetValue(oldTable.FullName, out TableSnapshot? newTable))
            {
                allCandidates.AddRange(DetectRenames(oldTable, newTable));
            }
        }

        return allCandidates
            .OrderByDescending(c => c.Confidence)
            .ThenBy(c => c.TableName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(c => c.OldColumnName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public IReadOnlyList<RenameCandidate> DetectRenames(TableSnapshot baselineTable, TableSnapshot targetTable)
    {
        ArgumentNullException.ThrowIfNull(baselineTable);
        ArgumentNullException.ThrowIfNull(targetTable);

        HashSet<string> targetNames = new(targetTable.Columns.Select(c => c.Name), StringComparer.OrdinalIgnoreCase);
        HashSet<string> baselineNames = new(baselineTable.Columns.Select(c => c.Name), StringComparer.OrdinalIgnoreCase);

        List<ColumnSnapshot> dropped = baselineTable.Columns
            .Where(c => !targetNames.Contains(c.Name))
            .ToList();

        List<ColumnSnapshot> added = targetTable.Columns
            .Where(c => !baselineNames.Contains(c.Name))
            .ToList();

        if (dropped.Count == 0 || added.Count == 0)
        {
            return Array.Empty<RenameCandidate>();
        }

        List<RenameCandidate> scoredPairs = new();
        foreach (ColumnSnapshot oldCol in dropped)
        {
            foreach (ColumnSnapshot newCol in added)
            {
                RenameCandidate candidate = ScorePair(baselineTable.FullName, oldCol, newCol);
                if (candidate.Confidence >= _minConfidence)
                {
                    scoredPairs.Add(candidate);
                }
            }
        }

        HashSet<string> matchedOld = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> matchedNew = new(StringComparer.OrdinalIgnoreCase);
        List<RenameCandidate> selected = new();

        foreach (RenameCandidate pair in scoredPairs
            .OrderByDescending(p => p.Confidence)
            .ThenBy(p => p.OldColumnName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.NewColumnName, StringComparer.OrdinalIgnoreCase))
        {
            if (matchedOld.Contains(pair.OldColumnName) || matchedNew.Contains(pair.NewColumnName))
            {
                continue;
            }

            matchedOld.Add(pair.OldColumnName);
            matchedNew.Add(pair.NewColumnName);
            selected.Add(pair);
        }

        return selected;
    }

    public static int ComputeLevenshteinDistance(string source, string target)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);

        if (source.Length == 0)
        {
            return target.Length;
        }

        if (target.Length == 0)
        {
            return source.Length;
        }

        int[] previousRow = new int[target.Length + 1];
        int[] currentRow = new int[target.Length + 1];

        for (int j = 0; j <= target.Length; j++)
        {
            previousRow[j] = j;
        }

        for (int i = 1; i <= source.Length; i++)
        {
            currentRow[0] = i;
            for (int j = 1; j <= target.Length; j++)
            {
                int substitutionCost = char.ToLowerInvariant(source[i - 1]) == char.ToLowerInvariant(target[j - 1]) ? 0 : 1;
                int deletion = previousRow[j] + 1;
                int insertion = currentRow[j - 1] + 1;
                int substitution = previousRow[j - 1] + substitutionCost;
                currentRow[j] = Math.Min(Math.Min(deletion, insertion), substitution);
            }

            (previousRow, currentRow) = (currentRow, previousRow);
        }

        return previousRow[target.Length];
    }

    public static double ComputeNameSimilarity(string left, string right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);

        int maxLength = Math.Max(left.Length, right.Length);
        if (maxLength == 0)
        {
            return 1.0;
        }

        int distance = ComputeLevenshteinDistance(left, right);
        return Math.Clamp(1.0 - ((double)distance / maxLength), 0.0, 1.0);
    }

    public static double ComputeTokenSimilarity(string left, string right)
    {
        HashSet<string> leftTokens = TokenizeIdentifier(left);
        HashSet<string> rightTokens = TokenizeIdentifier(right);

        if (leftTokens.Count == 0 && rightTokens.Count == 0)
        {
            return 1.0;
        }

        if (leftTokens.Count == 0 || rightTokens.Count == 0)
        {
            return 0.0;
        }

        int intersection = leftTokens.Count(token => rightTokens.Contains(token));
        int union = leftTokens.Count + rightTokens.Count - intersection;
        return union == 0 ? 0.0 : (double)intersection / union;
    }

    private static RenameCandidate ScorePair(string tableName, ColumnSnapshot oldCol, ColumnSnapshot newCol)
    {
        List<string> reasons = new();
        double editSimilarity = ComputeNameSimilarity(oldCol.Name, newCol.Name);
        double tokenSimilarity = ComputeTokenSimilarity(oldCol.Name, newCol.Name);
        double nameScore = Math.Max(editSimilarity, (editSimilarity * 0.45) + (tokenSimilarity * 0.55));

        double score = nameScore * 0.55;
        if (editSimilarity >= 0.7)
        {
            reasons.Add($"High edit similarity ({editSimilarity:F2})");
        }

        if (tokenSimilarity >= 0.5)
        {
            reasons.Add($"Shared identifier tokens ({tokenSimilarity:F2})");
        }

        if (string.Equals(oldCol.DataType, newCol.DataType, StringComparison.OrdinalIgnoreCase))
        {
            score += 0.25;
            reasons.Add($"Exact type match ({oldCol.DataType})");
        }
        else if (oldCol.MaxLength.HasValue && newCol.MaxLength.HasValue && oldCol.DataType.Contains("char", StringComparison.OrdinalIgnoreCase) && newCol.DataType.Contains("char", StringComparison.OrdinalIgnoreCase))
        {
            score += 0.15;
            reasons.Add("Compatible character types");
        }

        if (oldCol.IsNullable == newCol.IsNullable)
        {
            score += 0.10;
            reasons.Add("Matching nullability");
        }

        if (oldCol.Ordinal == newCol.Ordinal)
        {
            score += 0.10;
            reasons.Add($"Same ordinal position ({oldCol.Ordinal})");
        }
        else if (Math.Abs(oldCol.Ordinal - newCol.Ordinal) == 1)
        {
            score += 0.04;
            reasons.Add("Adjacent ordinal position");
        }

        double confidence = Math.Round(Math.Clamp(score, 0.0, 1.0), 4);
        return new RenameCandidate(tableName, oldCol.Name, newCol.Name, confidence, reasons);
    }

    private static HashSet<string> TokenizeIdentifier(string identifier)
    {
        HashSet<string> tokens = new(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(identifier))
        {
            return tokens;
        }

        StringBuilder buffer = new();
        for (int i = 0; i < identifier.Length; i++)
        {
            char ch = identifier[i];
            if (!char.IsLetterOrDigit(ch))
            {
                FlushToken(buffer, tokens);
                continue;
            }

            if (buffer.Length > 0 && char.IsUpper(ch) && char.IsLower(identifier[i - 1]))
            {
                FlushToken(buffer, tokens);
            }

            buffer.Append(char.ToLowerInvariant(ch));
        }

        FlushToken(buffer, tokens);
        return tokens;
    }

    private static void FlushToken(StringBuilder buffer, HashSet<string> tokens)
    {
        if (buffer.Length > 0)
        {
            tokens.Add(buffer.ToString());
            buffer.Clear();
        }
    }
}
