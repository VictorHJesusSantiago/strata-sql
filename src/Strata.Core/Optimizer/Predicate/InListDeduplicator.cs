using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Strata.Core.Optimizer.Predicate;

public enum InListConversionKind
{
    EmptyAlwaysFalse,
    EmptyAlwaysTrue,
    SingleEquality,
    SingleInequality,
    NullOnlyUnknown,
    NotInContainsNullUnknown,
    CompactInList,
    HashProbeThreshold
}

public sealed record InListOptimizationResult(
    string ColumnName,
    InListConversionKind Kind,
    IReadOnlyList<string> DistinctValues,
    bool IsNegated,
    bool ContainsNull,
    int OriginalCount,
    int RemovedDuplicateCount);

public sealed class InListDeduplicator
{
    public InListOptimizationResult Optimize(
        string columnName,
        IReadOnlyList<string?> rawValues,
        bool isNegated = false,
        int hashProbeThreshold = 64,
        bool numericSort = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(columnName);
        ArgumentNullException.ThrowIfNull(rawValues);

        if (hashProbeThreshold < 2)
        {
            throw new ArgumentOutOfRangeException(
                nameof(hashProbeThreshold),
                "Hash probe threshold must be at least 2.");
        }

        if (rawValues.Count == 0)
        {
            return new InListOptimizationResult(
                columnName,
                isNegated ? InListConversionKind.EmptyAlwaysTrue : InListConversionKind.EmptyAlwaysFalse,
                Array.Empty<string>(),
                isNegated,
                ContainsNull: false,
                OriginalCount: 0,
                RemovedDuplicateCount: 0);
        }

        bool containsNull = false;
        int duplicateCount = 0;
        var distinct = new List<string>(rawValues.Count);
        var seenText = new HashSet<string>(StringComparer.Ordinal);
        var seenNumeric = new HashSet<double>();

        foreach (string? raw in rawValues)
        {
            if (raw is null)
            {
                if (containsNull)
                {
                    duplicateCount++;
                }

                containsNull = true;
                continue;
            }

            if (numericSort && TryParseNumeric(raw, out double numericValue))
            {
                if (!seenNumeric.Add(numericValue))
                {
                    duplicateCount++;
                    continue;
                }

                distinct.Add(numericValue.ToString("G17", CultureInfo.InvariantCulture));
                continue;
            }

            if (!seenText.Add(raw))
            {
                duplicateCount++;
                continue;
            }

            distinct.Add(raw);
        }

        if (isNegated && containsNull)
        {
            return new InListOptimizationResult(
                columnName,
                InListConversionKind.NotInContainsNullUnknown,
                SortValues(distinct, numericSort),
                IsNegated: true,
                ContainsNull: true,
                rawValues.Count,
                duplicateCount);
        }

        if (distinct.Count == 0 && containsNull)
        {
            return new InListOptimizationResult(
                columnName,
                InListConversionKind.NullOnlyUnknown,
                Array.Empty<string>(),
                isNegated,
                ContainsNull: true,
                rawValues.Count,
                duplicateCount);
        }

        var sorted = SortValues(distinct, numericSort);

        if (sorted.Count == 1 && !containsNull)
        {
            return new InListOptimizationResult(
                columnName,
                isNegated ? InListConversionKind.SingleInequality : InListConversionKind.SingleEquality,
                sorted,
                isNegated,
                ContainsNull: false,
                rawValues.Count,
                duplicateCount);
        }

        InListConversionKind kind = sorted.Count >= hashProbeThreshold
            ? InListConversionKind.HashProbeThreshold
            : InListConversionKind.CompactInList;

        return new InListOptimizationResult(
            columnName,
            kind,
            sorted,
            isNegated,
            containsNull,
            rawValues.Count,
            duplicateCount);
    }

    public string FormatSql(InListOptimizationResult result)
    {
        ArgumentNullException.ThrowIfNull(result);

        return result.Kind switch
        {
            InListConversionKind.EmptyAlwaysFalse => "FALSE",
            InListConversionKind.EmptyAlwaysTrue => "TRUE",
            InListConversionKind.NullOnlyUnknown => "UNKNOWN",
            InListConversionKind.NotInContainsNullUnknown => "UNKNOWN",
            InListConversionKind.SingleEquality => $"{result.ColumnName} = {result.DistinctValues[0]}",
            InListConversionKind.SingleInequality => $"{result.ColumnName} <> {result.DistinctValues[0]}",
            InListConversionKind.CompactInList or InListConversionKind.HashProbeThreshold =>
                FormatListPredicate(result),
            _ => throw new InvalidOperationException($"Unsupported IN-list conversion kind: {result.Kind}.")
        };
    }

    private static string FormatListPredicate(InListOptimizationResult result)
    {
        string op = result.IsNegated ? "NOT IN" : "IN";
        string items = string.Join(", ", result.DistinctValues);
        if (result.ContainsNull && !result.IsNegated)
        {
            items = items.Length > 0 ? $"{items}, NULL" : "NULL";
        }

        return $"{result.ColumnName} {op} ({items})";
    }

    private static IReadOnlyList<string> SortValues(List<string> values, bool numericSort)
    {
        if (values.Count <= 1)
        {
            return values;
        }

        if (!numericSort)
        {
            values.Sort(StringComparer.Ordinal);
            return values;
        }

        return values
            .Select(v => (Value: v, IsNum: TryParseNumeric(v, out double n), Num: n))
            .OrderBy(item => item.IsNum ? 0 : 1)
            .ThenBy(item => item.Num)
            .ThenBy(item => item.Value, StringComparer.Ordinal)
            .Select(item => item.Value)
            .ToArray();
    }

    private static bool TryParseNumeric(string text, out double value)
    {
        return double.TryParse(
            text,
            NumberStyles.Float | NumberStyles.AllowLeadingSign,
            CultureInfo.InvariantCulture,
            out value) && !double.IsNaN(value) && !double.IsInfinity(value);
    }
}
