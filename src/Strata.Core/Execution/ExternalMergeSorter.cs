using System;
using System.Collections.Generic;
using Strata.Core.Catalog;
using Strata.Core.Engine;

namespace Strata.Core.Execution;

public sealed record SortKeySpec(int ColumnIndex, bool Descending = false);

/// <summary>
/// Ordenador por fusão externa em K-vias (External Merge Sort) com orçamento de
/// memória por run para consultas ORDER BY em grandes volumes.
/// </summary>
public static class ExternalMergeSorter
{
    public static IReadOnlyList<DbValue[]> Sort(
        IReadOnlyList<DbValue[]> rows,
        IReadOnlyList<SortKeySpec> keys,
        int runCapacity = 256)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(keys);
        if (rows.Count <= 1 || keys.Count == 0)
        {
            return rows;
        }

        int cap = Math.Max(2, runCapacity);
        List<List<DbValue[]>> runs = new();
        for (int i = 0; i < rows.Count; i += cap)
        {
            int count = Math.Min(cap, rows.Count - i);
            List<DbValue[]> run = new(count);
            for (int j = 0; j < count; j++)
            {
                run.Add(rows[i + j]);
            }
            run.Sort((a, b) => CompareRows(a, b, keys));
            runs.Add(run);
        }

        while (runs.Count > 1)
        {
            List<List<DbValue[]>> nextLevel = new((runs.Count + 1) / 2);
            for (int i = 0; i < runs.Count; i += 2)
            {
                if (i + 1 < runs.Count)
                {
                    nextLevel.Add(MergeTwoRuns(runs[i], runs[i + 1], keys));
                }
                else
                {
                    nextLevel.Add(runs[i]);
                }
            }
            runs = nextLevel;
        }

        return runs[0];
    }

    private static List<DbValue[]> MergeTwoRuns(
        List<DbValue[]> left,
        List<DbValue[]> right,
        IReadOnlyList<SortKeySpec> keys)
    {
        List<DbValue[]> merged = new(left.Count + right.Count);
        int i = 0;
        int j = 0;
        while (i < left.Count && j < right.Count)
        {
            if (CompareRows(left[i], right[j], keys) <= 0)
            {
                merged.Add(left[i++]);
            }
            else
            {
                merged.Add(right[j++]);
            }
        }
        while (i < left.Count) merged.Add(left[i++]);
        while (j < right.Count) merged.Add(right[j++]);
        return merged;
    }

    public static int CompareRows(DbValue[] a, DbValue[] b, IReadOnlyList<SortKeySpec> keys)
    {
        foreach (SortKeySpec spec in keys)
        {
            int cmp = CompareValues(a[spec.ColumnIndex], b[spec.ColumnIndex]);
            if (cmp != 0)
            {
                return spec.Descending ? -cmp : cmp;
            }
        }
        return 0;
    }

    public static int CompareValues(DbValue a, DbValue b)
    {
        if (a.IsNull && b.IsNull) return 0;
        if (a.IsNull) return -1;
        if (b.IsNull) return 1;

        return a.Type switch
        {
            ColumnType.Int => a.IntValue.CompareTo(b.IntValue),
            ColumnType.Real => a.RealValue.CompareTo(b.RealValue),
            ColumnType.Bool => a.BoolValue.CompareTo(b.BoolValue),
            _ => string.Compare(a.TextValue, b.TextValue, StringComparison.Ordinal)
        };
    }

    public static bool IsSorted(IReadOnlyList<DbValue[]> rows, IReadOnlyList<SortKeySpec> keys)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(keys);
        for (int i = 1; i < rows.Count; i++)
        {
            if (CompareRows(rows[i - 1], rows[i], keys) > 0)
            {
                return false;
            }
        }
        return true;
    }
}
