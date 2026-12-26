using System;
using System.Collections.Generic;
using Strata.Core.Catalog;
using Strata.Core.DataTypes.Misc;
using Strata.Core.Engine;
using Strata.Core.Storage;

namespace Strata.Core.Functions.Conversion;

public enum SqlTriState
{
    False = 0,
    True = 1,
    Unknown = 2
}

public sealed record CaseWhenBranch<TResult>(
    Func<bool?> Predicate,
    Func<TResult> ResultFactory);

public sealed record SimpleCaseBranch<TKey, TResult>(
    Func<TKey> MatchKeyFactory,
    Func<TResult> ResultFactory);

public sealed record CaseWhenDbBranch(
    Func<DbValue> PredicateEvaluator,
    Func<DbValue> ResultFactory);

public sealed record SimpleCaseDbBranch(
    Func<DbValue> MatchKeyFactory,
    Func<DbValue> ResultFactory);

/// <summary>
/// Evaluates SQL conditional expressions (searched CASE, simple CASE, DECODE, IIF, CHOOSE)
/// using three-valued logic (TRUE / FALSE / UNKNOWN) and strict short-circuit evaluation.
/// </summary>
public sealed class ConditionalCaseEvaluator
{
    private const double RealComparisonEpsilon = 1e-12;

    private readonly TypeCoercionMatrix _coercionMatrix;

    public ConditionalCaseEvaluator()
        : this(new TypeCoercionMatrix())
    {
    }

    public ConditionalCaseEvaluator(TypeCoercionMatrix coercionMatrix)
    {
        _coercionMatrix = coercionMatrix ?? throw new ArgumentNullException(nameof(coercionMatrix));
    }

    public static SqlTriState FromNullableBool(bool? value)
    {
        if (!value.HasValue)
        {
            return SqlTriState.Unknown;
        }
        return value.Value ? SqlTriState.True : SqlTriState.False;
    }

    public static bool? ToNullableBool(SqlTriState state) => state switch
    {
        SqlTriState.True => true,
        SqlTriState.False => false,
        SqlTriState.Unknown => null,
        _ => throw new StrataStorageException("ST5101", $"Estado tri-valorado SQL inválido: {state}.")
    };

    public static SqlTriState FromDbValue(DbValue value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.IsNull)
        {
            return SqlTriState.Unknown;
        }

        return value.Type switch
        {
            ColumnType.Bool => value.BoolValue ? SqlTriState.True : SqlTriState.False,
            ColumnType.Int => value.IntValue != 0 ? SqlTriState.True : SqlTriState.False,
            _ => throw new StrataStorageException(
                "ST5101",
                $"Tipo '{value.Type}' não pode ser avaliado diretamente como predicado booleano SQL.")
        };
    }

    public static SqlTriState And(SqlTriState left, SqlTriState right)
    {
        if (left == SqlTriState.False || right == SqlTriState.False)
        {
            return SqlTriState.False;
        }
        if (left == SqlTriState.True && right == SqlTriState.True)
        {
            return SqlTriState.True;
        }
        return SqlTriState.Unknown;
    }

    public static SqlTriState Or(SqlTriState left, SqlTriState right)
    {
        if (left == SqlTriState.True || right == SqlTriState.True)
        {
            return SqlTriState.True;
        }
        if (left == SqlTriState.False && right == SqlTriState.False)
        {
            return SqlTriState.False;
        }
        return SqlTriState.Unknown;
    }

    public static SqlTriState Not(SqlTriState value) => value switch
    {
        SqlTriState.True => SqlTriState.False,
        SqlTriState.False => SqlTriState.True,
        SqlTriState.Unknown => SqlTriState.Unknown,
        _ => throw new StrataStorageException("ST5101", $"Estado tri-valorado SQL inválido: {value}.")
    };

    public static bool IsTrue(SqlTriState value) => value == SqlTriState.True;
    public static bool IsFalse(SqlTriState value) => value == SqlTriState.False;
    public static bool IsUnknown(SqlTriState value) => value == SqlTriState.Unknown;
    public static bool IsNotTrue(SqlTriState value) => value != SqlTriState.True;
    public static bool IsNotFalse(SqlTriState value) => value != SqlTriState.False;
    public static bool IsNotUnknown(SqlTriState value) => value != SqlTriState.Unknown;

    public TResult? EvaluateSearched<TResult>(
        IReadOnlyList<CaseWhenBranch<TResult>> branches,
        Func<TResult>? elseFactory = null)
    {
        ArgumentNullException.ThrowIfNull(branches);
        if (branches.Count == 0)
        {
            throw new StrataStorageException("ST5102", "Expressão CASE WHEN deve possuir ao menos um ramo WHEN.");
        }

        for (int i = 0; i < branches.Count; i++)
        {
            CaseWhenBranch<TResult> branch = branches[i]
                ?? throw new StrataStorageException("ST5102", $"Ramo WHEN no índice {i} não pode ser nulo.");
            ArgumentNullException.ThrowIfNull(branch.Predicate);
            ArgumentNullException.ThrowIfNull(branch.ResultFactory);

            if (FromNullableBool(branch.Predicate()) == SqlTriState.True)
            {
                return branch.ResultFactory();
            }
        }

        return elseFactory is not null ? elseFactory() : default;
    }

    public DbValue EvaluateSearchedDb(
        IReadOnlyList<CaseWhenDbBranch> branches,
        Func<DbValue>? elseFactory = null,
        ColumnType fallbackNullType = ColumnType.Text)
    {
        ArgumentNullException.ThrowIfNull(branches);
        if (branches.Count == 0)
        {
            throw new StrataStorageException("ST5102", "Expressão CASE WHEN deve possuir ao menos um ramo WHEN.");
        }

        for (int i = 0; i < branches.Count; i++)
        {
            CaseWhenDbBranch branch = branches[i]
                ?? throw new StrataStorageException("ST5102", $"Ramo WHEN no índice {i} não pode ser nulo.");
            ArgumentNullException.ThrowIfNull(branch.PredicateEvaluator);
            ArgumentNullException.ThrowIfNull(branch.ResultFactory);

            DbValue condition = branch.PredicateEvaluator();
            if (FromDbValue(condition) == SqlTriState.True)
            {
                return branch.ResultFactory()
                    ?? throw new StrataStorageException("ST5104", "Resultado de ramo THEN não pode ser referência C# nula.");
            }
        }

        if (elseFactory is not null)
        {
            return elseFactory()
                ?? throw new StrataStorageException("ST5104", "Resultado de ramo ELSE não pode ser referência C# nula.");
        }

        return DbValue.Null(fallbackNullType);
    }

    public TResult? EvaluateSimple<TKey, TResult>(
        Func<TKey> selectorFactory,
        IReadOnlyList<SimpleCaseBranch<TKey, TResult>> branches,
        Func<TResult>? elseFactory = null,
        IEqualityComparer<TKey>? comparer = null,
        bool nullMatchesNull = false)
    {
        ArgumentNullException.ThrowIfNull(selectorFactory);
        ArgumentNullException.ThrowIfNull(branches);
        if (branches.Count == 0)
        {
            throw new StrataStorageException("ST5102", "Expressão CASE simples deve possuir ao menos um ramo WHEN.");
        }

        TKey selector = selectorFactory();
        if (selector is null && !nullMatchesNull)
        {
            return elseFactory is not null ? elseFactory() : default;
        }

        IEqualityComparer<TKey> eq = comparer ?? EqualityComparer<TKey>.Default;
        for (int i = 0; i < branches.Count; i++)
        {
            SimpleCaseBranch<TKey, TResult> branch = branches[i]
                ?? throw new StrataStorageException("ST5102", $"Ramo WHEN no índice {i} não pode ser nulo.");
            ArgumentNullException.ThrowIfNull(branch.MatchKeyFactory);
            ArgumentNullException.ThrowIfNull(branch.ResultFactory);

            TKey candidate = branch.MatchKeyFactory();
            if (selector is null)
            {
                if (candidate is null && nullMatchesNull)
                {
                    return branch.ResultFactory();
                }
                continue;
            }

            if (candidate is not null && eq.Equals(selector, candidate))
            {
                return branch.ResultFactory();
            }
        }

        return elseFactory is not null ? elseFactory() : default;
    }

    public DbValue EvaluateSimpleDb(
        Func<DbValue> selectorFactory,
        IReadOnlyList<SimpleCaseDbBranch> branches,
        Func<DbValue>? elseFactory = null,
        bool nullMatchesNull = false,
        ColumnType fallbackNullType = ColumnType.Text)
    {
        ArgumentNullException.ThrowIfNull(selectorFactory);
        ArgumentNullException.ThrowIfNull(branches);
        if (branches.Count == 0)
        {
            throw new StrataStorageException("ST5102", "Expressão CASE simples deve possuir ao menos um ramo WHEN.");
        }

        DbValue selector = selectorFactory()
            ?? throw new StrataStorageException("ST5104", "Seletor de CASE simples não pode ser referência C# nula.");

        if (selector.IsNull && !nullMatchesNull)
        {
            return elseFactory is not null ? elseFactory() : DbValue.Null(fallbackNullType);
        }

        for (int i = 0; i < branches.Count; i++)
        {
            SimpleCaseDbBranch branch = branches[i]
                ?? throw new StrataStorageException("ST5102", $"Ramo WHEN no índice {i} não pode ser nulo.");
            ArgumentNullException.ThrowIfNull(branch.MatchKeyFactory);
            ArgumentNullException.ThrowIfNull(branch.ResultFactory);

            DbValue candidate = branch.MatchKeyFactory()
                ?? throw new StrataStorageException("ST5104", "Chave WHEN não pode ser referência C# nula.");

            if (selector.IsNull)
            {
                if (candidate.IsNull && nullMatchesNull)
                {
                    return branch.ResultFactory();
                }
                continue;
            }

            if (!candidate.IsNull && AreDbValuesEqualForCase(selector, candidate))
            {
                return branch.ResultFactory();
            }
        }

        return elseFactory is not null ? elseFactory() : DbValue.Null(fallbackNullType);
    }

    public TResult? Decode<TKey, TResult>(
        TKey selector,
        IReadOnlyList<(TKey Match, TResult Result)> pairs,
        TResult? defaultResult = default,
        IEqualityComparer<TKey>? comparer = null)
    {
        ArgumentNullException.ThrowIfNull(pairs);
        if (pairs.Count == 0)
        {
            throw new StrataStorageException("ST5102", "Função DECODE exige ao menos um par (busca, resultado).");
        }

        IEqualityComparer<TKey> eq = comparer ?? EqualityComparer<TKey>.Default;
        for (int i = 0; i < pairs.Count; i++)
        {
            TKey key = pairs[i].Match;
            if (selector is null && key is null)
            {
                return pairs[i].Result;
            }
            if (selector is not null && key is not null && eq.Equals(selector, key))
            {
                return pairs[i].Result;
            }
        }

        return defaultResult;
    }

    public DbValue DecodeDb(
        DbValue selector,
        IReadOnlyList<(DbValue Match, DbValue Result)> pairs,
        DbValue? defaultResult = null)
    {
        ArgumentNullException.ThrowIfNull(selector);
        ArgumentNullException.ThrowIfNull(pairs);
        if (pairs.Count == 0)
        {
            throw new StrataStorageException("ST5102", "Função DECODE exige ao menos um par (busca, resultado).");
        }

        for (int i = 0; i < pairs.Count; i++)
        {
            DbValue key = pairs[i].Match;
            if (selector.IsNull && key.IsNull)
            {
                return pairs[i].Result;
            }
            if (!selector.IsNull && !key.IsNull && AreDbValuesEqualForCase(selector, key))
            {
                return pairs[i].Result;
            }
        }

        return defaultResult ?? DbValue.Null(pairs[0].Result.Type);
    }

    public TResult Iif<TResult>(bool? condition, Func<TResult> trueFactory, Func<TResult> falseFactory)
    {
        ArgumentNullException.ThrowIfNull(trueFactory);
        ArgumentNullException.ThrowIfNull(falseFactory);
        return FromNullableBool(condition) == SqlTriState.True ? trueFactory() : falseFactory();
    }

    public TResult IifValue<TResult>(bool? condition, TResult trueValue, TResult falseValue)
    {
        return FromNullableBool(condition) == SqlTriState.True ? trueValue : falseValue;
    }

    public DbValue IifDb(DbValue condition, Func<DbValue> trueFactory, Func<DbValue> falseFactory)
    {
        ArgumentNullException.ThrowIfNull(condition);
        ArgumentNullException.ThrowIfNull(trueFactory);
        ArgumentNullException.ThrowIfNull(falseFactory);
        return FromDbValue(condition) == SqlTriState.True ? trueFactory() : falseFactory();
    }

    public TResult? Choose<TResult>(int? oneBasedIndex, IReadOnlyList<TResult> candidates)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        if (!oneBasedIndex.HasValue || oneBasedIndex.Value < 1 || oneBasedIndex.Value > candidates.Count)
        {
            return default;
        }
        return candidates[oneBasedIndex.Value - 1];
    }

    public DbValue ChooseDb(
        DbValue oneBasedIndex,
        IReadOnlyList<DbValue> candidates,
        ColumnType fallbackNullType = ColumnType.Text)
    {
        ArgumentNullException.ThrowIfNull(oneBasedIndex);
        ArgumentNullException.ThrowIfNull(candidates);

        ColumnType nullType = candidates.Count > 0 ? candidates[0].Type : fallbackNullType;
        if (oneBasedIndex.IsNull)
        {
            return DbValue.Null(nullType);
        }
        if (oneBasedIndex.Type != ColumnType.Int)
        {
            throw new StrataStorageException(
                "ST5103",
                $"Índice de CHOOSE deve ser inteiro, recebido '{oneBasedIndex.Type}'.");
        }

        long idx = oneBasedIndex.IntValue;
        if (idx < 1 || idx > candidates.Count)
        {
            return DbValue.Null(nullType);
        }

        return candidates[(int)idx - 1];
    }

    public SqlTypeKind ResolveResultType(
        IReadOnlyList<SqlTypeKind> branchResultTypes,
        SqlTypeKind allNullFallback = SqlTypeKind.Text)
    {
        ArgumentNullException.ThrowIfNull(branchResultTypes);
        if (branchResultTypes.Count == 0)
        {
            throw new StrataStorageException("ST5102", "Ao menos um tipo de resultado é necessário para inferência de CASE.");
        }
        return _coercionMatrix.ResolveCommonSupertypeOrThrow(branchResultTypes, allNullFallback);
    }

    public static bool AreDbValuesEqualForCase(DbValue left, DbValue right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        if (left.IsNull || right.IsNull)
        {
            return false;
        }

        if (left.Type == right.Type)
        {
            return left.Type switch
            {
                ColumnType.Int => left.IntValue == right.IntValue,
                ColumnType.Text => string.Equals(left.TextValue, right.TextValue, StringComparison.Ordinal),
                ColumnType.Real => System.Math.Abs(left.RealValue - right.RealValue) <= RealComparisonEpsilon,
                ColumnType.Bool => left.BoolValue == right.BoolValue,
                _ => throw new StrataStorageException("ST5103", $"Tipo desconhecido em comparação CASE: {left.Type}.")
            };
        }

        if ((left.Type == ColumnType.Int && right.Type == ColumnType.Real) ||
            (left.Type == ColumnType.Real && right.Type == ColumnType.Int))
        {
            double l = left.Type == ColumnType.Int ? left.IntValue : left.RealValue;
            double r = right.Type == ColumnType.Int ? right.IntValue : right.RealValue;
            return System.Math.Abs(l - r) <= RealComparisonEpsilon;
        }

        throw new StrataStorageException(
            "ST5103",
            $"Tipos incompatíveis na comparação CASE: {left.Type} e {right.Type}.");
    }
}
