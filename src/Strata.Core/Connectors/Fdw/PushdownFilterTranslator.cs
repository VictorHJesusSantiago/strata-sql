using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Strata.Core.Connectors.Fdw;

public enum PushdownOperator
{
    Equal,
    NotEqual,
    LessThan,
    LessOrEqual,
    GreaterThan,
    GreaterOrEqual,
    Like,
    In,
    IsNull,
    IsNotNull
}

public enum LogicalCombinator
{
    And,
    Or
}

public abstract record PushdownPredicate;

public sealed record ComparisonPredicate(
    string LocalColumn,
    PushdownOperator Operator,
    object? Value,
    IReadOnlyList<object?>? ValueList = null) : PushdownPredicate;

public sealed record LogicalPredicate(
    LogicalCombinator Combinator,
    IReadOnlyList<PushdownPredicate> Children) : PushdownPredicate;

public sealed record NotPredicate(PushdownPredicate Inner) : PushdownPredicate;

public sealed record PushdownTranslationResult(
    string? RemoteFilterExpression,
    IReadOnlyDictionary<string, string> QueryParameters,
    IReadOnlyList<PushdownPredicate> PushedPredicates,
    IReadOnlyList<PushdownPredicate> ResidualPredicates);

public sealed class PushdownFilterTranslator
{
    public PushdownTranslationResult Translate(
        PushdownPredicate? root,
        ForeignWrapperType wrapperType,
        ForeignTableSchemaMap schemaMap)
    {
        ArgumentNullException.ThrowIfNull(schemaMap);
        if (root is null)
        {
            return new PushdownTranslationResult(
                null,
                new Dictionary<string, string>(StringComparer.Ordinal),
                [],
                []);
        }

        IReadOnlyList<PushdownPredicate> terms = FlattenConjunctions(root);
        List<PushdownPredicate> pushed = [];
        List<PushdownPredicate> residual = [];

        foreach (PushdownPredicate term in terms)
        {
            if (CanPushDown(term, wrapperType, schemaMap))
            {
                pushed.Add(term);
            }
            else
            {
                residual.Add(term);
            }
        }

        if (pushed.Count == 0)
        {
            return new PushdownTranslationResult(
                null,
                new Dictionary<string, string>(StringComparer.Ordinal),
                pushed,
                residual);
        }

        if (wrapperType == ForeignWrapperType.Postgres)
        {
            IEnumerable<string> expressions = pushed.Select(p => RenderPostgres(p, schemaMap));
            string joined = string.Join(" AND ", expressions);
            return new PushdownTranslationResult(
                joined,
                new Dictionary<string, string>(StringComparer.Ordinal),
                pushed,
                residual);
        }

        if (wrapperType == ForeignWrapperType.HttpApi)
        {
            Dictionary<string, string> queryParams = new(StringComparer.Ordinal);
            foreach (PushdownPredicate predicate in pushed)
            {
                AppendHttpParameters(predicate, schemaMap, queryParams);
            }

            string expression = string.Join("&", queryParams.Select(kv =>
                $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));
            return new PushdownTranslationResult(expression, queryParams, pushed, residual);
        }

        return new PushdownTranslationResult(
            null,
            new Dictionary<string, string>(StringComparer.Ordinal),
            [],
            terms);
    }

    public bool CanPushDown(
        PushdownPredicate predicate,
        ForeignWrapperType wrapperType,
        ForeignTableSchemaMap schemaMap)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        ArgumentNullException.ThrowIfNull(schemaMap);

        if (wrapperType is ForeignWrapperType.Csv or ForeignWrapperType.Json or ForeignWrapperType.Custom)
        {
            return false;
        }

        return predicate switch
        {
            ComparisonPredicate comp => CanPushComparison(comp, wrapperType, schemaMap),
            NotPredicate notPred => wrapperType == ForeignWrapperType.Postgres && CanPushDown(notPred.Inner, wrapperType, schemaMap),
            LogicalPredicate logical => wrapperType == ForeignWrapperType.Postgres &&
                logical.Children.Count > 0 &&
                logical.Children.All(child => CanPushDown(child, wrapperType, schemaMap)),
            _ => false
        };
    }

    public static IReadOnlyList<PushdownPredicate> FlattenConjunctions(PushdownPredicate root)
    {
        ArgumentNullException.ThrowIfNull(root);
        List<PushdownPredicate> result = [];
        CollectConjunctions(root, result);
        return result;
    }

    public static string QuoteIdentifier(string identifier)
    {
        if (string.IsNullOrWhiteSpace(identifier))
        {
            throw new ArgumentException("Identifier cannot be null or whitespace.", nameof(identifier));
        }

        return $"\"{identifier.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
    }

    public static string FormatSqlLiteral(object? value)
    {
        return value switch
        {
            null => "NULL",
            bool b => b ? "TRUE" : "FALSE",
            byte or sbyte or short or ushort or int or uint or long or ulong =>
                Convert.ToString(value, CultureInfo.InvariantCulture) ?? "0",
            float or double or decimal =>
                Convert.ToString(value, CultureInfo.InvariantCulture) ?? "0",
            DateTime dt => $"'{dt.ToString("O", CultureInfo.InvariantCulture)}'",
            DateOnly d => $"'{d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}'",
            string s => $"'{s.Replace("'", "''", StringComparison.Ordinal)}'",
            _ => $"'{(value.ToString() ?? string.Empty).Replace("'", "''", StringComparison.Ordinal)}'"
        };
    }

    private static bool CanPushComparison(
        ComparisonPredicate comp,
        ForeignWrapperType wrapperType,
        ForeignTableSchemaMap schemaMap)
    {
        if (!schemaMap.TryGetByLocalName(comp.LocalColumn, out _))
        {
            return false;
        }

        if (comp.Operator == PushdownOperator.In && (comp.ValueList is null || comp.ValueList.Count == 0))
        {
            return false;
        }

        return wrapperType switch
        {
            ForeignWrapperType.Postgres => true,
            ForeignWrapperType.HttpApi => comp.Operator is PushdownOperator.Equal
                or PushdownOperator.NotEqual
                or PushdownOperator.LessThan
                or PushdownOperator.LessOrEqual
                or PushdownOperator.GreaterThan
                or PushdownOperator.GreaterOrEqual
                or PushdownOperator.In,
            _ => false
        };
    }

    private static void CollectConjunctions(PushdownPredicate predicate, List<PushdownPredicate> target)
    {
        if (predicate is LogicalPredicate { Combinator: LogicalCombinator.And } logical)
        {
            foreach (PushdownPredicate child in logical.Children)
            {
                CollectConjunctions(child, target);
            }
            return;
        }

        target.Add(predicate);
    }

    private static string RenderPostgres(PushdownPredicate predicate, ForeignTableSchemaMap schemaMap)
    {
        return predicate switch
        {
            ComparisonPredicate comp => RenderPostgresComparison(comp, schemaMap),
            NotPredicate notPred => $"NOT ({RenderPostgres(notPred.Inner, schemaMap)})",
            LogicalPredicate logical =>
                $"({string.Join(logical.Combinator == LogicalCombinator.And ? " AND " : " OR ", logical.Children.Select(c => RenderPostgres(c, schemaMap)))})",
            _ => throw new NotSupportedException($"Unsupported predicate type '{predicate.GetType().Name}'.")
        };
    }

    private static string RenderPostgresComparison(ComparisonPredicate comp, ForeignTableSchemaMap schemaMap)
    {
        schemaMap.TryGetByLocalName(comp.LocalColumn, out ForeignColumnMapping? mapping);
        string col = QuoteIdentifier(mapping?.RemoteName ?? comp.LocalColumn);

        return comp.Operator switch
        {
            PushdownOperator.Equal => $"{col} = {FormatSqlLiteral(comp.Value)}",
            PushdownOperator.NotEqual => $"{col} <> {FormatSqlLiteral(comp.Value)}",
            PushdownOperator.LessThan => $"{col} < {FormatSqlLiteral(comp.Value)}",
            PushdownOperator.LessOrEqual => $"{col} <= {FormatSqlLiteral(comp.Value)}",
            PushdownOperator.GreaterThan => $"{col} > {FormatSqlLiteral(comp.Value)}",
            PushdownOperator.GreaterOrEqual => $"{col} >= {FormatSqlLiteral(comp.Value)}",
            PushdownOperator.Like => $"{col} LIKE {FormatSqlLiteral(comp.Value)}",
            PushdownOperator.In => $"{col} IN ({string.Join(", ", (comp.ValueList ?? []).Select(FormatSqlLiteral))})",
            PushdownOperator.IsNull => $"{col} IS NULL",
            PushdownOperator.IsNotNull => $"{col} IS NOT NULL",
            _ => throw new NotSupportedException($"Unsupported operator '{comp.Operator}'.")
        };
    }

    private static void AppendHttpParameters(
        PushdownPredicate predicate,
        ForeignTableSchemaMap schemaMap,
        Dictionary<string, string> queryParams)
    {
        if (predicate is not ComparisonPredicate comp)
        {
            return;
        }

        schemaMap.TryGetByLocalName(comp.LocalColumn, out ForeignColumnMapping? mapping);
        string remote = mapping?.RemoteName ?? comp.LocalColumn;
        string suffix = comp.Operator switch
        {
            PushdownOperator.Equal => string.Empty,
            PushdownOperator.NotEqual => "__ne",
            PushdownOperator.LessThan => "__lt",
            PushdownOperator.LessOrEqual => "__lte",
            PushdownOperator.GreaterThan => "__gt",
            PushdownOperator.GreaterOrEqual => "__gte",
            PushdownOperator.In => "__in",
            _ => throw new NotSupportedException($"Operator '{comp.Operator}' is not supported for HTTP API pushdown.")
        };

        string rawValue = comp.Operator == PushdownOperator.In
            ? string.Join(",", (comp.ValueList ?? []).Select(v => Convert.ToString(v, CultureInfo.InvariantCulture) ?? string.Empty))
            : Convert.ToString(comp.Value, CultureInfo.InvariantCulture) ?? string.Empty;

        queryParams[$"{remote}{suffix}"] = rawValue;
    }
}
