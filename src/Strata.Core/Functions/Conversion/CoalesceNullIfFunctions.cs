using System;
using System.Collections.Generic;
using Strata.Core.Catalog;
using Strata.Core.DataTypes.Decimal;
using Strata.Core.DataTypes.Misc;
using Strata.Core.Engine;
using Strata.Core.Storage;

namespace Strata.Core.Functions.Conversion;

public enum NullComparisonPolicy
{
    IgnoreNull = 1,
    PropagateNull = 2
}

/// <summary>
/// Implements SQL null-coalescing, conditional nullification, and null-safe comparison functions:
/// COALESCE, NULLIF, IFNULL, ISNULL, NVL2, ZEROIFNULL, NULLIFZERO, GREATEST, LEAST, and IS [NOT] DISTINCT FROM.
/// </summary>
public static class CoalesceNullIfFunctions
{
    public static T? Coalesce<T>(params Func<T?>[] valueFactories)
    {
        ArgumentNullException.ThrowIfNull(valueFactories);
        if (valueFactories.Length == 0)
        {
            throw new StrataStorageException("ST5201", "COALESCE requer ao menos um argumento.");
        }

        for (int i = 0; i < valueFactories.Length; i++)
        {
            Func<T?> factory = valueFactories[i]
                ?? throw new StrataStorageException("ST5201", $"Fábrica de argumento COALESCE no índice {i} não pode ser nula.");
            T? candidate = factory();
            if (candidate is not null)
            {
                return candidate;
            }
        }

        return default;
    }

    public static T? CoalesceValues<T>(IReadOnlyList<T?> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (values.Count == 0)
        {
            throw new StrataStorageException("ST5201", "COALESCE requer ao menos um argumento.");
        }

        for (int i = 0; i < values.Count; i++)
        {
            T? candidate = values[i];
            if (candidate is not null)
            {
                return candidate;
            }
        }

        return default;
    }

    public static DbValue CoalesceDb(IReadOnlyList<DbValue> values, TypeCoercionMatrix? matrix = null)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (values.Count == 0)
        {
            throw new StrataStorageException("ST5201", "COALESCE requer ao menos um argumento.");
        }

        TypeCoercionMatrix resolver = matrix ?? new TypeCoercionMatrix();
        List<SqlTypeKind> candidateKinds = new(values.Count);
        DbValue? firstNonNull = null;

        for (int i = 0; i < values.Count; i++)
        {
            DbValue item = values[i]
                ?? throw new StrataStorageException("ST5202", $"Elemento COALESCE no índice {i} não pode ser referência nula.");
            if (!item.IsNull)
            {
                firstNonNull ??= item;
                candidateKinds.Add(TypeCoercionMatrix.FromColumnType(item.Type));
            }
        }

        if (firstNonNull is null)
        {
            return DbValue.Null(values[0].Type);
        }

        SqlTypeKind commonType = resolver.ResolveCommonSupertypeOrThrow(candidateKinds);
        return resolver.CoerceDbValue(firstNonNull, commonType, CoercionContext.Implicit);
    }

    public static T? NullIf<T>(T? left, T? right, IEqualityComparer<T>? comparer = null)
    {
        if (left is null)
        {
            return default;
        }
        if (right is null)
        {
            return left;
        }

        IEqualityComparer<T> eq = comparer ?? EqualityComparer<T>.Default;
        return eq.Equals(left, right) ? default : left;
    }

    public static string? NullIfText(
        string? left,
        string? right,
        StringComparison comparison = StringComparison.Ordinal)
    {
        if (left is null)
        {
            return null;
        }
        if (right is null)
        {
            return left;
        }
        return string.Equals(left, right, comparison) ? null : left;
    }

    public static DbValue NullIfDb(DbValue left, DbValue right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);

        if (left.IsNull)
        {
            return DbValue.Null(left.Type);
        }
        if (right.IsNull)
        {
            return left;
        }

        bool equal;
        try
        {
            equal = ConditionalCaseEvaluator.AreDbValuesEqualForCase(left, right);
        }
        catch (StrataStorageException ex)
        {
            throw new StrataStorageException("ST5203", ex.Message);
        }

        return equal ? DbValue.Null(left.Type) : left;
    }

    public static T? IfNull<T>(T? expression, Func<T?> fallbackFactory)
    {
        ArgumentNullException.ThrowIfNull(fallbackFactory);
        return expression is not null ? expression : fallbackFactory();
    }

    public static T? IfNullValue<T>(T? expression, T? fallback)
    {
        return expression is not null ? expression : fallback;
    }

    public static DbValue IfNullDb(
        DbValue expression,
        DbValue fallback,
        TypeCoercionMatrix? matrix = null)
    {
        ArgumentNullException.ThrowIfNull(expression);
        ArgumentNullException.ThrowIfNull(fallback);

        if (!expression.IsNull)
        {
            return expression;
        }

        TypeCoercionMatrix resolver = matrix ?? new TypeCoercionMatrix();
        SqlTypeKind targetKind = TypeCoercionMatrix.FromColumnType(expression.Type);
        return resolver.CoerceDbValue(fallback, targetKind, CoercionContext.Assignment);
    }

    public static TResult Nvl2<TInput, TResult>(
        TInput? expression,
        Func<TResult> notNullFactory,
        Func<TResult> nullFactory)
    {
        ArgumentNullException.ThrowIfNull(notNullFactory);
        ArgumentNullException.ThrowIfNull(nullFactory);
        return expression is not null ? notNullFactory() : nullFactory();
    }

    public static DbValue Nvl2Db(
        DbValue expression,
        Func<DbValue> notNullFactory,
        Func<DbValue> nullFactory)
    {
        ArgumentNullException.ThrowIfNull(expression);
        ArgumentNullException.ThrowIfNull(notNullFactory);
        ArgumentNullException.ThrowIfNull(nullFactory);
        return !expression.IsNull ? notNullFactory() : nullFactory();
    }

    public static bool IsDistinctFrom<T>(T? left, T? right, IEqualityComparer<T>? comparer = null)
    {
        if (left is null && right is null)
        {
            return false;
        }
        if (left is null || right is null)
        {
            return true;
        }

        IEqualityComparer<T> eq = comparer ?? EqualityComparer<T>.Default;
        return !eq.Equals(left, right);
    }

    public static bool IsNotDistinctFrom<T>(T? left, T? right, IEqualityComparer<T>? comparer = null)
    {
        return !IsDistinctFrom(left, right, comparer);
    }

    public static bool IsDistinctFromDb(DbValue left, DbValue right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);

        if (left.IsNull && right.IsNull)
        {
            return false;
        }
        if (left.IsNull || right.IsNull)
        {
            return true;
        }
        return !ConditionalCaseEvaluator.AreDbValuesEqualForCase(left, right);
    }

    public static long ZeroIfNull(long? value) => value ?? 0L;
    public static double ZeroIfNull(double? value) => value ?? 0.0;
    public static Decimal128 ZeroIfNull(Decimal128? value) => value ?? Decimal128.Zero;

    public static long? NullIfZero(long value) => value == 0L ? null : value;

    public static double? NullIfZero(double value, double tolerance = 0.0)
    {
        if (tolerance < 0.0 || double.IsNaN(tolerance))
        {
            throw new StrataStorageException("ST5204", $"Tolerância inválida para NullIfZero: {tolerance}.");
        }
        return System.Math.Abs(value) <= tolerance ? null : value;
    }

    public static Decimal128? NullIfZero(Decimal128 value) => value.IsZero ? null : value;

    public static string EmptyIfNull(string? value) => value ?? string.Empty;

    public static string? NullIfEmpty(string? value, bool trimWhitespace = false)
    {
        if (value is null)
        {
            return null;
        }
        bool isEmpty = trimWhitespace ? string.IsNullOrWhiteSpace(value) : value.Length == 0;
        return isEmpty ? null : value;
    }

    public static T? Greatest<T>(
        IReadOnlyList<T?> values,
        NullComparisonPolicy policy = NullComparisonPolicy.IgnoreNull,
        IComparer<T>? comparer = null)
    {
        return SelectExtreme(values, pickMax: true, policy, comparer);
    }

    public static T? Least<T>(
        IReadOnlyList<T?> values,
        NullComparisonPolicy policy = NullComparisonPolicy.IgnoreNull,
        IComparer<T>? comparer = null)
    {
        return SelectExtreme(values, pickMax: false, policy, comparer);
    }

    private static T? SelectExtreme<T>(
        IReadOnlyList<T?> values,
        bool pickMax,
        NullComparisonPolicy policy,
        IComparer<T>? comparer)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (values.Count == 0)
        {
            throw new StrataStorageException("ST5201", "GREATEST/LEAST requer ao menos um argumento.");
        }

        IComparer<T> cmp = comparer ?? Comparer<T>.Default;
        T? best = default;
        bool hasBest = false;

        for (int i = 0; i < values.Count; i++)
        {
            T? item = values[i];
            if (item is null)
            {
                if (policy == NullComparisonPolicy.PropagateNull)
                {
                    return default;
                }
                continue;
            }

            if (!hasBest)
            {
                best = item;
                hasBest = true;
                continue;
            }

            int comparison = cmp.Compare(item, best);
            if ((pickMax && comparison > 0) || (!pickMax && comparison < 0))
            {
                best = item;
            }
        }

        return hasBest ? best : default;
    }
}
