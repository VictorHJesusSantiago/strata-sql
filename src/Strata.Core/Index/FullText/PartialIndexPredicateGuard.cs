using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Strata.Core.Index.FullText;

public enum PredicateOperator
{
    Equals,
    NotEquals,
    GreaterThan,
    GreaterOrEqual,
    LessThan,
    LessOrEqual,
    IsNull,
    IsNotNull
}

public enum PartialIndexUpdateAction
{
    None,
    Insert,
    Delete,
    Update
}

public sealed record PredicateClause(string Column, PredicateOperator Operator, object? Value = null);

public sealed record PredicateEvaluationResult(bool IsMatch, string? Reason);

public sealed class PartialIndexPredicateGuard
{
    private readonly List<PredicateClause> _clauses;
    private readonly StringComparer _columnComparer;

    public PartialIndexPredicateGuard(IEnumerable<PredicateClause> clauses, bool ignoreCaseColumns = true)
    {
        ArgumentNullException.ThrowIfNull(clauses);
        _columnComparer = ignoreCaseColumns ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        _clauses = new List<PredicateClause>();

        foreach (PredicateClause clause in clauses)
        {
            ValidateClause(clause);
            _clauses.Add(clause);
        }

        if (_clauses.Count == 0)
        {
            throw new ArgumentException("At least one predicate clause is required.", nameof(clauses));
        }
    }

    public IReadOnlyList<PredicateClause> Clauses => _clauses.AsReadOnly();

    public bool MatchesRow(IReadOnlyDictionary<string, object?> row)
    {
        return EvaluateRowDetailed(row).IsMatch;
    }

    public PredicateEvaluationResult EvaluateRowDetailed(IReadOnlyDictionary<string, object?> row)
    {
        ArgumentNullException.ThrowIfNull(row);

        foreach (PredicateClause clause in _clauses)
        {
            if (!TryGetColumnValue(row, clause.Column, out object? actual))
            {
                return new PredicateEvaluationResult(false, $"Missing column '{clause.Column}'.");
            }

            if (!EvaluateSingleClause(clause, actual, out string? failureReason))
            {
                return new PredicateEvaluationResult(false, failureReason);
            }
        }

        return new PredicateEvaluationResult(true, null);
    }

    public PartialIndexUpdateAction RequiresIndexUpdate(
        IReadOnlyDictionary<string, object?> oldRow,
        IReadOnlyDictionary<string, object?> newRow)
    {
        ArgumentNullException.ThrowIfNull(oldRow);
        ArgumentNullException.ThrowIfNull(newRow);

        bool oldMatches = MatchesRow(oldRow);
        bool newMatches = MatchesRow(newRow);

        return (oldMatches, newMatches) switch
        {
            (false, false) => PartialIndexUpdateAction.None,
            (false, true) => PartialIndexUpdateAction.Insert,
            (true, false) => PartialIndexUpdateAction.Delete,
            (true, true) => PartialIndexUpdateAction.Update
        };
    }

    public bool CanSatisfyQuery(IReadOnlyList<PredicateClause> queryPredicates)
    {
        ArgumentNullException.ThrowIfNull(queryPredicates);
        if (queryPredicates.Count == 0)
        {
            return false;
        }

        foreach (PredicateClause guard in _clauses)
        {
            bool implied = queryPredicates.Any(q => DoesClauseImply(q, guard));
            if (!implied)
            {
                return false;
            }
        }

        return true;
    }

    public string ToSqlPredicate()
    {
        return string.Join(" AND ", _clauses.Select(FormatClause));
    }

    private bool TryGetColumnValue(
        IReadOnlyDictionary<string, object?> row,
        string column,
        out object? value)
    {
        if (row.TryGetValue(column, out value))
        {
            return true;
        }

        foreach (KeyValuePair<string, object?> entry in row)
        {
            if (_columnComparer.Equals(entry.Key, column))
            {
                value = entry.Value;
                return true;
            }
        }

        value = null;
        return false;
    }

    private bool DoesClauseImply(PredicateClause queryClause, PredicateClause guardClause)
    {
        if (!_columnComparer.Equals(queryClause.Column, guardClause.Column))
        {
            return false;
        }

        if (guardClause.Operator == PredicateOperator.IsNull)
        {
            return queryClause.Operator == PredicateOperator.IsNull;
        }

        if (guardClause.Operator == PredicateOperator.IsNotNull)
        {
            return queryClause.Operator != PredicateOperator.IsNull;
        }

        if (queryClause.Operator == PredicateOperator.IsNull || queryClause.Operator == PredicateOperator.IsNotNull)
        {
            return false;
        }

        if (queryClause.Operator == guardClause.Operator && ValuesEqual(queryClause.Value, guardClause.Value))
        {
            return true;
        }

        if (queryClause.Operator == PredicateOperator.Equals && queryClause.Value is not null)
        {
            return EvaluateSingleClause(guardClause, queryClause.Value, out _);
        }

        if (!TryCompareValues(queryClause.Value, guardClause.Value, out int cmp))
        {
            return false;
        }

        return (guardClause.Operator, queryClause.Operator) switch
        {
            (PredicateOperator.GreaterThan, PredicateOperator.GreaterThan) => cmp >= 0,
            (PredicateOperator.GreaterThan, PredicateOperator.GreaterOrEqual) => cmp > 0,
            (PredicateOperator.GreaterOrEqual, PredicateOperator.GreaterThan) => cmp >= 0,
            (PredicateOperator.GreaterOrEqual, PredicateOperator.GreaterOrEqual) => cmp >= 0,
            (PredicateOperator.LessThan, PredicateOperator.LessThan) => cmp <= 0,
            (PredicateOperator.LessThan, PredicateOperator.LessOrEqual) => cmp < 0,
            (PredicateOperator.LessOrEqual, PredicateOperator.LessThan) => cmp <= 0,
            (PredicateOperator.LessOrEqual, PredicateOperator.LessOrEqual) => cmp <= 0,
            _ => false
        };
    }

    private static bool EvaluateSingleClause(PredicateClause clause, object? actual, out string? failureReason)
    {
        switch (clause.Operator)
        {
            case PredicateOperator.IsNull:
                failureReason = actual is null ? null : $"Column '{clause.Column}' expected NULL.";
                return actual is null;

            case PredicateOperator.IsNotNull:
                failureReason = actual is not null ? null : $"Column '{clause.Column}' expected NOT NULL.";
                return actual is not null;

            case PredicateOperator.Equals:
                bool eq = ValuesEqual(actual, clause.Value);
                failureReason = eq ? null : $"Column '{clause.Column}' value did not equal expected value.";
                return eq;

            case PredicateOperator.NotEquals:
                bool neq = actual is not null && !ValuesEqual(actual, clause.Value);
                failureReason = neq ? null : $"Column '{clause.Column}' failed inequality check.";
                return neq;

            case PredicateOperator.GreaterThan:
            case PredicateOperator.GreaterOrEqual:
            case PredicateOperator.LessThan:
            case PredicateOperator.LessOrEqual:
                if (!TryCompareValues(actual, clause.Value, out int cmp))
                {
                    failureReason = $"Column '{clause.Column}' could not be compared.";
                    return false;
                }

                bool ok = clause.Operator switch
                {
                    PredicateOperator.GreaterThan => cmp > 0,
                    PredicateOperator.GreaterOrEqual => cmp >= 0,
                    PredicateOperator.LessThan => cmp < 0,
                    PredicateOperator.LessOrEqual => cmp <= 0,
                    _ => false
                };
                failureReason = ok ? null : $"Column '{clause.Column}' failed range check ({clause.Operator}).";
                return ok;

            default:
                failureReason = $"Unsupported operator '{clause.Operator}'.";
                return false;
        }
    }

    private static bool ValuesEqual(object? left, object? right)
    {
        if (left is null || right is null)
        {
            return false;
        }

        if (TryConvertNumeric(left, out double leftNum) && TryConvertNumeric(right, out double rightNum))
        {
            return leftNum.CompareTo(rightNum) == 0;
        }

        return Equals(left, right);
    }

    private static bool TryCompareValues(object? left, object? right, out int comparison)
    {
        if (left is null || right is null)
        {
            comparison = 0;
            return false;
        }

        if (TryConvertNumeric(left, out double leftNum) && TryConvertNumeric(right, out double rightNum))
        {
            comparison = leftNum.CompareTo(rightNum);
            return true;
        }

        if (left is IComparable comparable && left.GetType() == right.GetType())
        {
            comparison = comparable.CompareTo(right);
            return true;
        }

        comparison = 0;
        return false;
    }

    private static bool TryConvertNumeric(object value, out double number)
    {
        if (value is sbyte or byte or short or ushort or int or uint or long or ulong or float or double or decimal)
        {
            number = Convert.ToDouble(value, CultureInfo.InvariantCulture);
            return true;
        }

        number = 0.0;
        return false;
    }

    private static void ValidateClause(PredicateClause clause)
    {
        ArgumentNullException.ThrowIfNull(clause);
        ArgumentException.ThrowIfNullOrWhiteSpace(clause.Column);

        if (clause.Operator is PredicateOperator.IsNull or PredicateOperator.IsNotNull)
        {
            if (clause.Value is not null)
            {
                throw new ArgumentException($"Operator {clause.Operator} must not specify a value.", nameof(clause));
            }

            return;
        }

        if (clause.Value is null)
        {
            throw new ArgumentException($"Operator {clause.Operator} requires a non-null value.", nameof(clause));
        }
    }

    private static string FormatClause(PredicateClause clause)
    {
        return clause.Operator switch
        {
            PredicateOperator.IsNull => $"{clause.Column} IS NULL",
            PredicateOperator.IsNotNull => $"{clause.Column} IS NOT NULL",
            PredicateOperator.Equals => $"{clause.Column} = {FormatLiteral(clause.Value)}",
            PredicateOperator.NotEquals => $"{clause.Column} <> {FormatLiteral(clause.Value)}",
            PredicateOperator.GreaterThan => $"{clause.Column} > {FormatLiteral(clause.Value)}",
            PredicateOperator.GreaterOrEqual => $"{clause.Column} >= {FormatLiteral(clause.Value)}",
            PredicateOperator.LessThan => $"{clause.Column} < {FormatLiteral(clause.Value)}",
            PredicateOperator.LessOrEqual => $"{clause.Column} <= {FormatLiteral(clause.Value)}",
            _ => throw new InvalidOperationException($"Unsupported operator: {clause.Operator}")
        };
    }

    private static string FormatLiteral(object? value)
    {
        return value switch
        {
            string s => $"'{s.Replace("'", "''", StringComparison.Ordinal)}'",
            bool b => b ? "TRUE" : "FALSE",
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => value?.ToString() ?? "NULL"
        };
    }
}
