using System;
using System.Collections.Generic;
using Strata.Core.Engine;

namespace Strata.Core.Execution;

/// <summary>
/// Operador físico Sort-Merge Join para junções equitativas sobre fluxos ordenados
/// tratando corretamente múltiplas correspondências (grupos de chaves repetidas).
/// </summary>
public static class SortMergeJoinOperator
{
    public static IReadOnlyList<DbValue[]> ExecuteEquiJoin(
        IReadOnlyList<DbValue[]> leftRows,
        int leftKeyIndex,
        IReadOnlyList<DbValue[]> rightRows,
        int rightKeyIndex)
    {
        ArgumentNullException.ThrowIfNull(leftRows);
        ArgumentNullException.ThrowIfNull(rightRows);

        if (leftRows.Count == 0 || rightRows.Count == 0)
        {
            return Array.Empty<DbValue[]>();
        }

        var sortedLeft = ExternalMergeSorter.Sort(leftRows, new[] { new SortKeySpec(leftKeyIndex) });
        var sortedRight = ExternalMergeSorter.Sort(rightRows, new[] { new SortKeySpec(rightKeyIndex) });

        List<DbValue[]> output = new();
        int i = 0;
        int j = 0;

        while (i < sortedLeft.Count && j < sortedRight.Count)
        {
            DbValue lv = sortedLeft[i][leftKeyIndex];
            DbValue rv = sortedRight[j][rightKeyIndex];
            if (lv.IsNull)
            {
                i += 1;
                continue;
            }
            if (rv.IsNull)
            {
                j += 1;
                continue;
            }

            int cmp = ExternalMergeSorter.CompareValues(lv, rv);
            if (cmp < 0)
            {
                i += 1;
                continue;
            }
            if (cmp > 0)
            {
                j += 1;
                continue;
            }

            int iEnd = i + 1;
            while (iEnd < sortedLeft.Count &&
                   ExternalMergeSorter.CompareValues(sortedLeft[iEnd][leftKeyIndex], lv) == 0)
            {
                iEnd += 1;
            }

            int jEnd = j + 1;
            while (jEnd < sortedRight.Count &&
                   ExternalMergeSorter.CompareValues(sortedRight[jEnd][rightKeyIndex], rv) == 0)
            {
                jEnd += 1;
            }

            for (int li = i; li < iEnd; li++)
            {
                for (int rj = j; rj < jEnd; rj++)
                {
                    output.Add(CombineRows(sortedLeft[li], sortedRight[rj]));
                }
            }

            i = iEnd;
            j = jEnd;
        }

        return output;
    }

    public static IReadOnlyList<DbValue[]> ExecuteLeftAntiJoin(
        IReadOnlyList<DbValue[]> leftRows,
        int leftKeyIndex,
        IReadOnlyList<DbValue[]> rightRows,
        int rightKeyIndex)
    {
        ArgumentNullException.ThrowIfNull(leftRows);
        ArgumentNullException.ThrowIfNull(rightRows);

        var sortedLeft = ExternalMergeSorter.Sort(leftRows, new[] { new SortKeySpec(leftKeyIndex) });
        var sortedRight = ExternalMergeSorter.Sort(rightRows, new[] { new SortKeySpec(rightKeyIndex) });

        List<DbValue[]> unmatched = new();
        int i = 0;
        int j = 0;

        while (i < sortedLeft.Count)
        {
            DbValue lv = sortedLeft[i][leftKeyIndex];
            if (lv.IsNull || j >= sortedRight.Count)
            {
                unmatched.Add(sortedLeft[i++]);
                continue;
            }

            DbValue rv = sortedRight[j][rightKeyIndex];
            if (rv.IsNull)
            {
                j += 1;
                continue;
            }

            int cmp = ExternalMergeSorter.CompareValues(lv, rv);
            if (cmp < 0)
            {
                unmatched.Add(sortedLeft[i++]);
            }
            else if (cmp > 0)
            {
                j += 1;
            }
            else
            {
                while (i < sortedLeft.Count &&
                       ExternalMergeSorter.CompareValues(sortedLeft[i][leftKeyIndex], lv) == 0)
                {
                    i += 1;
                }
            }
        }
        return unmatched;
    }

    private static DbValue[] CombineRows(DbValue[] left, DbValue[] right)
    {
        DbValue[] combined = new DbValue[left.Length + right.Length];
        left.CopyTo(combined, 0);
        right.CopyTo(combined, left.Length);
        return combined;
    }
}
