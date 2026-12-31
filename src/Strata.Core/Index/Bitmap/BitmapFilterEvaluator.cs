using System;
using System.Collections.Generic;

namespace Strata.Core.Index.Bitmap;

public enum BitmapPredicateOperator
{
    Equals,
    NotEquals,
    In,
    NotIn,
    IsNull,
    IsNotNull,
    Range,
    Prefix
}

public sealed class BitmapPredicate
{
    private BitmapPredicate(
        string columnName,
        BitmapPredicateOperator op,
        string? value = null,
        IReadOnlyCollection<string>? values = null,
        string? rangeMin = null,
        string? rangeMax = null,
        bool includeMin = true,
        bool includeMax = true)
    {
        if (string.IsNullOrWhiteSpace(columnName))
        {
            throw new ArgumentException("Column name cannot be null or whitespace.", nameof(columnName));
        }

        ColumnName = columnName;
        Operator = op;
        Value = value;
        Values = values;
        RangeMin = rangeMin;
        RangeMax = rangeMax;
        IncludeMin = includeMin;
        IncludeMax = includeMax;
    }

    public string ColumnName { get; }
    public BitmapPredicateOperator Operator { get; }
    public string? Value { get; }
    public IReadOnlyCollection<string>? Values { get; }
    public string? RangeMin { get; }
    public string? RangeMax { get; }
    public bool IncludeMin { get; }
    public bool IncludeMax { get; }

    public static BitmapPredicate Eq(string columnName, string? value)
        => value is null
            ? IsNull(columnName)
            : new BitmapPredicate(columnName, BitmapPredicateOperator.Equals, value: value);

    public static BitmapPredicate Neq(string columnName, string? value)
        => value is null
            ? IsNotNull(columnName)
            : new BitmapPredicate(columnName, BitmapPredicateOperator.NotEquals, value: value);

    public static BitmapPredicate In(string columnName, IReadOnlyCollection<string> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        return new BitmapPredicate(columnName, BitmapPredicateOperator.In, values: values);
    }

    public static BitmapPredicate NotIn(string columnName, IReadOnlyCollection<string> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        return new BitmapPredicate(columnName, BitmapPredicateOperator.NotIn, values: values);
    }

    public static BitmapPredicate IsNull(string columnName)
        => new BitmapPredicate(columnName, BitmapPredicateOperator.IsNull);

    public static BitmapPredicate IsNotNull(string columnName)
        => new BitmapPredicate(columnName, BitmapPredicateOperator.IsNotNull);

    public static BitmapPredicate Range(
        string columnName,
        string? min,
        string? max,
        bool includeMin = true,
        bool includeMax = true)
    {
        if (min is not null && max is not null && StringComparer.Ordinal.Compare(min, max) > 0)
        {
            throw new ArgumentException("Range minimum cannot be greater than maximum.");
        }
        return new BitmapPredicate(
            columnName,
            BitmapPredicateOperator.Range,
            rangeMin: min,
            rangeMax: max,
            includeMin: includeMin,
            includeMax: includeMax);
    }

    public static BitmapPredicate Prefix(string columnName, string prefix)
    {
        ArgumentNullException.ThrowIfNull(prefix);
        return new BitmapPredicate(columnName, BitmapPredicateOperator.Prefix, value: prefix);
    }
}

public sealed record BitmapEvaluationResult(
    RoaringBitmapLite Matches,
    long MatchedCount,
    long UniverseCount,
    double Selectivity,
    int ValuesScanned);

public sealed class BitmapFilterEvaluator
{
    private readonly Dictionary<string, CompressedBitmapIndex> _indexes;

    public BitmapFilterEvaluator()
    {
        _indexes = new Dictionary<string, CompressedBitmapIndex>(StringComparer.OrdinalIgnoreCase);
    }

    public int IndexCount => _indexes.Count;

    public void RegisterIndex(string columnName, CompressedBitmapIndex index)
    {
        if (string.IsNullOrWhiteSpace(columnName))
        {
            throw new ArgumentException("Column name cannot be null or whitespace.", nameof(columnName));
        }
        ArgumentNullException.ThrowIfNull(index);
        _indexes[columnName] = index;
    }

    public bool HasIndex(string columnName)
    {
        if (string.IsNullOrWhiteSpace(columnName))
        {
            return false;
        }
        return _indexes.ContainsKey(columnName);
    }

    public RoaringBitmapLite Evaluate(BitmapPredicate predicate, RoaringBitmapLite universe)
    {
        return EvaluateWithStats(predicate, universe).Matches;
    }

    public long EvaluateCount(BitmapPredicate predicate, RoaringBitmapLite universe)
    {
        return EvaluateWithStats(predicate, universe).MatchedCount;
    }

    public BitmapEvaluationResult EvaluateWithStats(BitmapPredicate predicate, RoaringBitmapLite universe)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        ArgumentNullException.ThrowIfNull(universe);

        if (!_indexes.TryGetValue(predicate.ColumnName, out CompressedBitmapIndex? index))
        {
            throw new KeyNotFoundException($"No bitmap index registered for column '{predicate.ColumnName}'.");
        }

        int valuesScanned = 0;
        RoaringBitmapLite raw;

        switch (predicate.Operator)
        {
            case BitmapPredicateOperator.Equals:
                valuesScanned = 1;
                raw = index.GetBitmap(predicate.Value);
                raw = raw.And(universe);
                break;

            case BitmapPredicateOperator.NotEquals:
                valuesScanned = 1;
                RoaringBitmapLite excluded = index.GetBitmap(predicate.Value);
                RoaringBitmapLite nulls = index.GetNullBitmap();
                raw = universe.AndNot(excluded).AndNot(nulls);
                break;

            case BitmapPredicateOperator.In:
                raw = EvaluateDisjunction(index, predicate.Values, out valuesScanned).And(universe);
                break;

            case BitmapPredicateOperator.NotIn:
                RoaringBitmapLite inSet = EvaluateDisjunction(index, predicate.Values, out valuesScanned);
                raw = universe.AndNot(inSet).AndNot(index.GetNullBitmap());
                break;

            case BitmapPredicateOperator.IsNull:
                valuesScanned = 1;
                raw = index.GetNullBitmap().And(universe);
                break;

            case BitmapPredicateOperator.IsNotNull:
                valuesScanned = 1;
                raw = universe.AndNot(index.GetNullBitmap());
                break;

            case BitmapPredicateOperator.Range:
                raw = EvaluateRange(index, predicate, out valuesScanned).And(universe);
                break;

            case BitmapPredicateOperator.Prefix:
                raw = EvaluatePrefix(index, predicate.Value ?? string.Empty, out valuesScanned).And(universe);
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(predicate), predicate.Operator, "Unsupported predicate operator.");
        }

        long matched = raw.Cardinality;
        long total = universe.Cardinality;
        double selectivity = total == 0 ? 0.0 : (double)matched / total;
        return new BitmapEvaluationResult(raw, matched, total, selectivity, valuesScanned);
    }

    public RoaringBitmapLite EvaluateAll(IEnumerable<BitmapPredicate> predicates, RoaringBitmapLite universe)
    {
        ArgumentNullException.ThrowIfNull(predicates);
        ArgumentNullException.ThrowIfNull(universe);

        RoaringBitmapLite current = universe.Clone();
        foreach (BitmapPredicate predicate in predicates)
        {
            if (current.IsEmpty)
            {
                break;
            }
            current = Evaluate(predicate, current);
        }
        return current;
    }

    public RoaringBitmapLite EvaluateAny(IEnumerable<BitmapPredicate> predicates, RoaringBitmapLite universe)
    {
        ArgumentNullException.ThrowIfNull(predicates);
        ArgumentNullException.ThrowIfNull(universe);

        var accumulator = new RoaringBitmapLite();
        foreach (BitmapPredicate predicate in predicates)
        {
            RoaringBitmapLite match = Evaluate(predicate, universe);
            if (!match.IsEmpty)
            {
                accumulator = accumulator.Or(match);
            }
        }
        return accumulator;
    }

    private static RoaringBitmapLite EvaluateDisjunction(
        CompressedBitmapIndex index,
        IReadOnlyCollection<string>? values,
        out int scanned)
    {
        scanned = 0;
        var result = new RoaringBitmapLite();
        if (values is null || values.Count == 0)
        {
            return result;
        }

        foreach (string value in values)
        {
            scanned++;
            RoaringBitmapLite candidate = index.GetBitmap(value);
            if (!candidate.IsEmpty)
            {
                result = result.Or(candidate);
            }
        }
        return result;
    }

    private static RoaringBitmapLite EvaluateRange(
        CompressedBitmapIndex index,
        BitmapPredicate predicate,
        out int scanned)
    {
        scanned = 0;
        var result = new RoaringBitmapLite();
        StringComparer cmp = StringComparer.Ordinal;

        foreach (string distinct in index.GetDistinctValues())
        {
            if (predicate.RangeMin is not null)
            {
                int minCmp = cmp.Compare(distinct, predicate.RangeMin);
                if (minCmp < 0 || (minCmp == 0 && !predicate.IncludeMin))
                {
                    continue;
                }
            }

            if (predicate.RangeMax is not null)
            {
                int maxCmp = cmp.Compare(distinct, predicate.RangeMax);
                if (maxCmp > 0 || (maxCmp == 0 && !predicate.IncludeMax))
                {
                    break;
                }
            }

            scanned++;
            result = result.Or(index.GetBitmap(distinct));
        }

        return result;
    }

    private static RoaringBitmapLite EvaluatePrefix(
        CompressedBitmapIndex index,
        string prefix,
        out int scanned)
    {
        scanned = 0;
        var result = new RoaringBitmapLite();
        foreach (string distinct in index.GetDistinctValues())
        {
            if (distinct.StartsWith(prefix, StringComparison.Ordinal))
            {
                scanned++;
                result = result.Or(index.GetBitmap(distinct));
            }
        }
        return result;
    }
}
