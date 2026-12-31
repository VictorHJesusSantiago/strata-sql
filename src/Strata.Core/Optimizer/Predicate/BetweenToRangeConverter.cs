using System;
using System.Collections.Generic;
using System.Globalization;

namespace Strata.Core.Optimizer.Predicate;

public enum BetweenConversionStatus
{
    Converted,
    SimplifiedToEquality,
    AlwaysFalse,
    SplitDisjunction
}

public sealed record RangeBound(
    string ColumnName,
    string Operator,
    string ValueText);

public sealed record NumericRangeInterval(
    string ColumnName,
    double? Lower,
    bool LowerInclusive,
    double? Upper,
    bool UpperInclusive)
{
    public bool IsEmpty =>
        Lower.HasValue && Upper.HasValue &&
        (Lower.Value > Upper.Value ||
         (Lower.Value == Upper.Value && (!LowerInclusive || !UpperInclusive)));
}

public sealed record BetweenConversionResult(
    string ColumnName,
    BetweenConversionStatus Status,
    IReadOnlyList<RangeBound> Bounds,
    bool IsNegated,
    bool IsSymmetric);

public sealed class BetweenToRangeConverter
{
    public BetweenConversionResult Convert<T>(
        string columnName,
        T lower,
        T upper,
        bool isNegated = false,
        bool isSymmetric = false,
        IComparer<T>? comparer = null) where T : notnull
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(columnName);
        ArgumentNullException.ThrowIfNull(lower);
        ArgumentNullException.ThrowIfNull(upper);

        var effectiveComparer = comparer ?? Comparer<T>.Default;
        int cmp = effectiveComparer.Compare(lower, upper);

        T effectiveLower = lower;
        T effectiveUpper = upper;

        if (cmp > 0)
        {
            if (isSymmetric)
            {
                effectiveLower = upper;
                effectiveUpper = lower;
                cmp = -cmp;
            }
            else
            {
                return new BetweenConversionResult(
                    columnName,
                    isNegated ? BetweenConversionStatus.SplitDisjunction : BetweenConversionStatus.AlwaysFalse,
                    isNegated
                        ? new[]
                        {
                            new RangeBound(columnName, "<", FormatValue(lower)),
                            new RangeBound(columnName, ">", FormatValue(upper))
                        }
                        : Array.Empty<RangeBound>(),
                    isNegated,
                    isSymmetric);
            }
        }

        string lowerText = FormatValue(effectiveLower);
        string upperText = FormatValue(effectiveUpper);

        if (cmp == 0)
        {
            if (isNegated)
            {
                return new BetweenConversionResult(
                    columnName,
                    BetweenConversionStatus.SplitDisjunction,
                    new[]
                    {
                        new RangeBound(columnName, "<", lowerText),
                        new RangeBound(columnName, ">", upperText)
                    },
                    IsNegated: true,
                    isSymmetric);
            }

            return new BetweenConversionResult(
                columnName,
                BetweenConversionStatus.SimplifiedToEquality,
                new[] { new RangeBound(columnName, "=", lowerText) },
                IsNegated: false,
                isSymmetric);
        }

        if (isNegated)
        {
            return new BetweenConversionResult(
                columnName,
                BetweenConversionStatus.SplitDisjunction,
                new[]
                {
                    new RangeBound(columnName, "<", lowerText),
                    new RangeBound(columnName, ">", upperText)
                },
                IsNegated: true,
                isSymmetric);
        }

        return new BetweenConversionResult(
            columnName,
            BetweenConversionStatus.Converted,
            new[]
            {
                new RangeBound(columnName, ">=", lowerText),
                new RangeBound(columnName, "<=", upperText)
            },
            IsNegated: false,
            isSymmetric);
    }

    public NumericRangeInterval IntersectNumeric(IReadOnlyList<NumericRangeInterval> intervals)
    {
        ArgumentNullException.ThrowIfNull(intervals);
        if (intervals.Count == 0)
        {
            throw new ArgumentException("At least one interval is required for intersection.", nameof(intervals));
        }

        string columnName = intervals[0].ColumnName;
        ArgumentException.ThrowIfNullOrWhiteSpace(columnName);

        double? min = null;
        bool minInclusive = false;
        double? max = null;
        bool maxInclusive = false;

        foreach (var interval in intervals)
        {
            if (!string.Equals(interval.ColumnName, columnName, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException(
                    $"All intervals must reference column '{columnName}', found '{interval.ColumnName}'.",
                    nameof(intervals));
            }

            if (interval.Lower.HasValue)
            {
                if (double.IsNaN(interval.Lower.Value))
                {
                    throw new ArgumentException("Interval lower bound cannot be NaN.", nameof(intervals));
                }

                if (!min.HasValue || interval.Lower.Value > min.Value)
                {
                    min = interval.Lower.Value;
                    minInclusive = interval.LowerInclusive;
                }
                else if (interval.Lower.Value == min.Value)
                {
                    minInclusive = minInclusive && interval.LowerInclusive;
                }
            }

            if (interval.Upper.HasValue)
            {
                if (double.IsNaN(interval.Upper.Value))
                {
                    throw new ArgumentException("Interval upper bound cannot be NaN.", nameof(intervals));
                }

                if (!max.HasValue || interval.Upper.Value < max.Value)
                {
                    max = interval.Upper.Value;
                    maxInclusive = interval.UpperInclusive;
                }
                else if (interval.Upper.Value == max.Value)
                {
                    maxInclusive = maxInclusive && interval.UpperInclusive;
                }
            }
        }

        return new NumericRangeInterval(columnName, min, minInclusive, max, maxInclusive);
    }

    public string FormatSql(BetweenConversionResult result)
    {
        ArgumentNullException.ThrowIfNull(result);

        return result.Status switch
        {
            BetweenConversionStatus.AlwaysFalse => "FALSE",
            BetweenConversionStatus.SimplifiedToEquality when result.Bounds.Count == 1 =>
                $"{result.Bounds[0].ColumnName} = {result.Bounds[0].ValueText}",
            BetweenConversionStatus.Converted when result.Bounds.Count == 2 =>
                $"{result.Bounds[0].ColumnName} {result.Bounds[0].Operator} {result.Bounds[0].ValueText} AND {result.Bounds[1].ColumnName} {result.Bounds[1].Operator} {result.Bounds[1].ValueText}",
            BetweenConversionStatus.SplitDisjunction when result.Bounds.Count == 2 =>
                $"{result.Bounds[0].ColumnName} {result.Bounds[0].Operator} {result.Bounds[0].ValueText} OR {result.Bounds[1].ColumnName} {result.Bounds[1].Operator} {result.Bounds[1].ValueText}",
            _ => throw new InvalidOperationException($"Unsupported conversion result state: {result.Status}.")
        };
    }

    private static string FormatValue<T>(T value) where T : notnull
    {
        return value switch
        {
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString() ?? string.Empty
        };
    }
}
