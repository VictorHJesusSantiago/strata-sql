using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Optimizer.Stats;

public sealed record FunctionalDependencyEntry(
    IReadOnlyList<string> DeterminantColumns,
    string DependentColumn,
    double Degree,
    long SampleSize);

public sealed class MultiColumnDependencyStat
{
    private readonly IReadOnlyDictionary<string, int> _columnIndex;

    public string TableName { get; }
    public IReadOnlyList<string> ColumnNames { get; }
    public long TotalRows { get; }
    public IReadOnlyList<FunctionalDependencyEntry> Dependencies { get; }

    private MultiColumnDependencyStat(
        string tableName,
        IReadOnlyList<string> columnNames,
        long totalRows,
        IReadOnlyList<FunctionalDependencyEntry> dependencies)
    {
        TableName = tableName;
        ColumnNames = columnNames;
        TotalRows = totalRows;
        Dependencies = dependencies;

        Dictionary<string, int> index = new(columnNames.Count, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < columnNames.Count; i++)
        {
            index[columnNames[i]] = i;
        }

        _columnIndex = index;
    }

    public static MultiColumnDependencyStat Analyze(
        string tableName,
        IReadOnlyList<string> columnNames,
        IReadOnlyList<IReadOnlyList<string?>> rows,
        double minDependencyDegree = 0.0,
        int maxDeterminantSize = 2)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        ArgumentNullException.ThrowIfNull(columnNames);
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxDeterminantSize);

        if (double.IsNaN(minDependencyDegree) || minDependencyDegree < 0.0 || minDependencyDegree > 1.0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(minDependencyDegree),
                "Minimum dependency degree must be between 0.0 and 1.0.");
        }

        if (columnNames.Count < 2)
        {
            throw new ArgumentException("At least two columns are required to analyze dependencies.", nameof(columnNames));
        }

        HashSet<string> uniqueCols = new(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < columnNames.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(columnNames[i]))
            {
                throw new ArgumentException("Column names cannot be null or whitespace.", nameof(columnNames));
            }

            if (!uniqueCols.Add(columnNames[i]))
            {
                throw new ArgumentException($"Duplicate column name '{columnNames[i]}'.", nameof(columnNames));
            }
        }

        for (int r = 0; r < rows.Count; r++)
        {
            if (rows[r] is null || rows[r].Count != columnNames.Count)
            {
                throw new ArgumentException(
                    $"Row {r} has width {rows[r]?.Count ?? 0}, expected {columnNames.Count}.",
                    nameof(rows));
            }
        }

        List<FunctionalDependencyEntry> entries = new();
        int maxSize = Math.Min(maxDeterminantSize, columnNames.Count - 1);

        if (rows.Count > 0)
        {
            for (int detSize = 1; detSize <= maxSize; detSize++)
            {
                foreach (int[] detIndices in GenerateCombinations(columnNames.Count, detSize))
                {
                    for (int depIdx = 0; depIdx < columnNames.Count; depIdx++)
                    {
                        if (Array.IndexOf(detIndices, depIdx) >= 0)
                        {
                            continue;
                        }

                        (double degree, long sampleSize) = ComputeDependencyDegree(rows, detIndices, depIdx);
                        if (sampleSize > 0 && degree >= minDependencyDegree)
                        {
                            string[] detCols = detIndices.Select(idx => columnNames[idx]).ToArray();
                            entries.Add(new FunctionalDependencyEntry(
                                detCols,
                                columnNames[depIdx],
                                degree,
                                sampleSize));
                        }
                    }
                }
            }
        }

        List<FunctionalDependencyEntry> sorted = entries
            .OrderByDescending(e => e.Degree)
            .ThenBy(e => e.DeterminantColumns.Count)
            .ThenBy(e => e.DependentColumn, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new MultiColumnDependencyStat(tableName, columnNames.ToArray(), rows.Count, sorted);
    }

    public bool TryGetDependencyDegree(
        IReadOnlyList<string> determinantColumns,
        string dependentColumn,
        out double degree)
    {
        ArgumentNullException.ThrowIfNull(determinantColumns);
        ArgumentException.ThrowIfNullOrWhiteSpace(dependentColumn);

        if (determinantColumns.Count == 0 || !_columnIndex.ContainsKey(dependentColumn))
        {
            degree = 0.0;
            return false;
        }

        HashSet<string> targetSet = new(determinantColumns, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < Dependencies.Count; i++)
        {
            FunctionalDependencyEntry entry = Dependencies[i];
            if (!string.Equals(entry.DependentColumn, dependentColumn, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (entry.DeterminantColumns.Count == targetSet.Count
                && entry.DeterminantColumns.All(targetSet.Contains))
            {
                degree = entry.Degree;
                return true;
            }
        }

        degree = 0.0;
        return false;
    }

    public FunctionalDependencyEntry? FindBestDependency(
        IReadOnlyCollection<string> predicateColumns,
        string targetColumn)
    {
        ArgumentNullException.ThrowIfNull(predicateColumns);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetColumn);

        HashSet<string> available = new(predicateColumns, StringComparer.OrdinalIgnoreCase);
        FunctionalDependencyEntry? best = null;

        for (int i = 0; i < Dependencies.Count; i++)
        {
            FunctionalDependencyEntry entry = Dependencies[i];
            if (!string.Equals(entry.DependentColumn, targetColumn, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (available.Contains(targetColumn))
            {
                if (entry.DeterminantColumns.Any(c => string.Equals(c, targetColumn, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }
            }

            if (entry.DeterminantColumns.All(available.Contains))
            {
                if (best is null || entry.Degree > best.Degree)
                {
                    best = entry;
                }
            }
        }

        return best;
    }

    public double AdjustCombinedSelectivity(IReadOnlyDictionary<string, double> singleColumnSelectivities)
    {
        ArgumentNullException.ThrowIfNull(singleColumnSelectivities);
        if (singleColumnSelectivities.Count == 0)
        {
            return 1.0;
        }

        List<KeyValuePair<string, double>> ordered = new(singleColumnSelectivities.Count);
        foreach (KeyValuePair<string, double> kvp in singleColumnSelectivities)
        {
            if (double.IsNaN(kvp.Value) || kvp.Value < 0.0 || kvp.Value > 1.0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(singleColumnSelectivities),
                    $"Selectivity for column '{kvp.Key}' must be between 0.0 and 1.0.");
            }

            ordered.Add(kvp);
        }

        ordered.Sort((a, b) => a.Value.CompareTo(b.Value));
        double combined = ordered[0].Value;
        HashSet<string> applied = new(StringComparer.OrdinalIgnoreCase) { ordered[0].Key };

        for (int i = 1; i < ordered.Count; i++)
        {
            string col = ordered[i].Key;
            double colSel = ordered[i].Value;
            FunctionalDependencyEntry? dep = FindBestDependency(applied, col);

            if (dep is not null && dep.Degree > 0.0)
            {
                double adjustedFactor = dep.Degree + ((1.0 - dep.Degree) * colSel);
                combined *= adjustedFactor;
            }
            else
            {
                combined *= colSel;
            }

            applied.Add(col);
        }

        return Math.Clamp(combined, 0.0, 1.0);
    }

    public long EstimateCompositeDistinctCount(
        IReadOnlyList<string> targetColumns,
        IReadOnlyDictionary<string, long> singleColumnDistinctCounts)
    {
        ArgumentNullException.ThrowIfNull(targetColumns);
        ArgumentNullException.ThrowIfNull(singleColumnDistinctCounts);

        if (targetColumns.Count == 0)
        {
            return 0;
        }

        long maxSingle = 1;
        double product = 1.0;
        for (int i = 0; i < targetColumns.Count; i++)
        {
            string col = targetColumns[i];
            if (!singleColumnDistinctCounts.TryGetValue(col, out long ndv) || ndv < 0)
            {
                throw new ArgumentException($"Missing or invalid distinct count for column '{col}'.", nameof(singleColumnDistinctCounts));
            }

            if (ndv > maxSingle)
            {
                maxSingle = ndv;
            }

            product *= Math.Max(1.0, ndv);
        }

        double maxDegree = 0.0;
        for (int i = 0; i < targetColumns.Count; i++)
        {
            string dependent = targetColumns[i];
            FunctionalDependencyEntry? best = FindBestDependency(targetColumns, dependent);
            if (best is not null && best.Degree > maxDegree)
            {
                maxDegree = best.Degree;
            }
        }

        double independentBound = TotalRows > 0 ? Math.Min(TotalRows, product) : product;
        double estimated = (maxDegree * maxSingle) + ((1.0 - maxDegree) * independentBound);
        return Math.Max(1L, (long)Math.Round(estimated));
    }

    private static (double Degree, long SampleSize) ComputeDependencyDegree(
        IReadOnlyList<IReadOnlyList<string?>> rows,
        int[] determinantIndices,
        int dependentIndex)
    {
        Dictionary<string, Dictionary<string, long>> groups = new(StringComparer.Ordinal);
        long sampleSize = 0;

        for (int r = 0; r < rows.Count; r++)
        {
            IReadOnlyList<string?> row = rows[r];
            string? depValue = row[dependentIndex];
            if (depValue is null)
            {
                continue;
            }

            bool hasNullDeterminant = false;
            string[] keyParts = new string[determinantIndices.Length];
            for (int k = 0; k < determinantIndices.Length; k++)
            {
                string? detVal = row[determinantIndices[k]];
                if (detVal is null)
                {
                    hasNullDeterminant = true;
                    break;
                }

                keyParts[k] = detVal.Length.ToString() + ":" + detVal;
            }

            if (hasNullDeterminant)
            {
                continue;
            }

            string groupKey = string.Join("|", keyParts);
            if (!groups.TryGetValue(groupKey, out Dictionary<string, long>? valueCounts))
            {
                valueCounts = new Dictionary<string, long>(StringComparer.Ordinal);
                groups[groupKey] = valueCounts;
            }

            valueCounts.TryGetValue(depValue, out long existing);
            valueCounts[depValue] = existing + 1;
            sampleSize++;
        }

        if (sampleSize == 0)
        {
            return (0.0, 0);
        }

        long consistentCount = 0;
        foreach (Dictionary<string, long> counts in groups.Values)
        {
            long maxCount = 0;
            foreach (long c in counts.Values)
            {
                if (c > maxCount)
                {
                    maxCount = c;
                }
            }

            consistentCount += maxCount;
        }

        return ((double)consistentCount / sampleSize, sampleSize);
    }

    private static IEnumerable<int[]> GenerateCombinations(int n, int k)
    {
        int[] indices = new int[k];
        for (int i = 0; i < k; i++)
        {
            indices[i] = i;
        }

        while (true)
        {
            yield return (int[])indices.Clone();

            int pos = k - 1;
            while (pos >= 0 && indices[pos] == pos + n - k)
            {
                pos--;
            }

            if (pos < 0)
            {
                yield break;
            }

            indices[pos]++;
            for (int i = pos + 1; i < k; i++)
            {
                indices[i] = indices[i - 1] + 1;
            }
        }
    }
}
