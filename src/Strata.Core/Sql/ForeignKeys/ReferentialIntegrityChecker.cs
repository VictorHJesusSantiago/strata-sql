using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Strata.Core.Sql.ForeignKeys;

public enum MatchMode
{
    Simple,
    Full,
    Partial
}

public enum MatchEvaluation
{
    SatisfiedWithoutLookup,
    RequiresParentLookup,
    InvalidPartialNull
}

public sealed record ForeignKeyDefinition(
    string ConstraintName,
    string ChildTable,
    IReadOnlyList<string> ChildColumns,
    string ParentTable,
    IReadOnlyList<string> ParentColumns,
    MatchMode MatchMode = MatchMode.Simple,
    ReferentialAction OnDelete = ReferentialAction.Restrict,
    ReferentialAction OnUpdate = ReferentialAction.Restrict);

public sealed record IntegrityViolation(
    string ConstraintName,
    string ChildTable,
    string ParentTable,
    string Reason,
    IReadOnlyDictionary<string, object?> KeyValues);

public sealed class ReferentialIntegrityChecker
{
    public static string BuildCompositeKey(IReadOnlyList<object?> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        StringBuilder sb = new();
        for (int i = 0; i < values.Count; i++)
        {
            if (i > 0)
            {
                sb.Append('|');
            }

            object? value = values[i];
            if (value is null)
            {
                sb.Append("N:");
                continue;
            }

            string formatted = Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
            sb.Append("V").Append(formatted.Length).Append(':').Append(formatted);
        }

        return sb.ToString();
    }

    public MatchEvaluation EvaluateMatchSemantics(IReadOnlyList<object?> childValues, MatchMode mode)
    {
        ArgumentNullException.ThrowIfNull(childValues);
        if (childValues.Count == 0)
        {
            throw new ArgumentException("Child key values cannot be empty.", nameof(childValues));
        }

        int nullCount = 0;
        foreach (object? value in childValues)
        {
            if (value is null)
            {
                nullCount++;
            }
        }

        if (nullCount == childValues.Count)
        {
            return MatchEvaluation.SatisfiedWithoutLookup;
        }

        if (nullCount == 0)
        {
            return MatchEvaluation.RequiresParentLookup;
        }

        return mode switch
        {
            MatchMode.Simple => MatchEvaluation.SatisfiedWithoutLookup,
            MatchMode.Full => MatchEvaluation.InvalidPartialNull,
            MatchMode.Partial => MatchEvaluation.RequiresParentLookup,
            _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unsupported MATCH mode.")
        };
    }

    public IntegrityViolation? CheckChildRow(
        ForeignKeyDefinition fk,
        IReadOnlyDictionary<string, object?> childRow,
        IReadOnlyList<IReadOnlyDictionary<string, object?>> parentRows)
    {
        ValidateDefinition(fk);
        ArgumentNullException.ThrowIfNull(childRow);
        ArgumentNullException.ThrowIfNull(parentRows);

        List<object?> childValues = ExtractValues(childRow, fk.ChildColumns);
        MatchEvaluation evaluation = EvaluateMatchSemantics(childValues, fk.MatchMode);

        if (evaluation == MatchEvaluation.SatisfiedWithoutLookup)
        {
            return null;
        }

        if (evaluation == MatchEvaluation.InvalidPartialNull)
        {
            return new IntegrityViolation(
                fk.ConstraintName,
                fk.ChildTable,
                fk.ParentTable,
                "MATCH FULL rejects referencing rows where some foreign key columns are NULL and others are non-NULL.",
                ToKeyDictionary(fk.ChildColumns, childValues));
        }

        bool matched = fk.MatchMode == MatchMode.Partial
            ? MatchesAnyParentPartial(fk.ParentColumns, childValues, parentRows)
            : MatchesAnyParentExact(fk.ParentColumns, childValues, parentRows);

        if (matched)
        {
            return null;
        }

        return new IntegrityViolation(
            fk.ConstraintName,
            fk.ChildTable,
            fk.ParentTable,
            $"No matching parent row found in '{fk.ParentTable}'.",
            ToKeyDictionary(fk.ChildColumns, childValues));
    }

    public IReadOnlyList<IntegrityViolation> ValidateTable(
        ForeignKeyDefinition fk,
        IReadOnlyList<IReadOnlyDictionary<string, object?>> childRows,
        IReadOnlyList<IReadOnlyDictionary<string, object?>> parentRows)
    {
        ValidateDefinition(fk);
        ArgumentNullException.ThrowIfNull(childRows);
        ArgumentNullException.ThrowIfNull(parentRows);

        List<IntegrityViolation> violations = new();
        foreach (IReadOnlyDictionary<string, object?> childRow in childRows)
        {
            IntegrityViolation? violation = CheckChildRow(fk, childRow, parentRows);
            if (violation is not null)
            {
                violations.Add(violation);
            }
        }

        return violations;
    }

    public IReadOnlyList<IntegrityViolation> CheckParentDelete(
        ForeignKeyDefinition fk,
        IReadOnlyDictionary<string, object?> parentRow,
        IReadOnlyList<IReadOnlyDictionary<string, object?>> childRows)
    {
        ValidateDefinition(fk);
        ArgumentNullException.ThrowIfNull(parentRow);
        ArgumentNullException.ThrowIfNull(childRows);

        if (fk.OnDelete != ReferentialAction.Restrict && fk.OnDelete != ReferentialAction.NoAction)
        {
            return Array.Empty<IntegrityViolation>();
        }

        List<object?> parentValues = ExtractValues(parentRow, fk.ParentColumns);
        if (parentValues.Any(static v => v is null))
        {
            return Array.Empty<IntegrityViolation>();
        }

        List<IntegrityViolation> violations = new();
        foreach (IReadOnlyDictionary<string, object?> childRow in childRows)
        {
            List<object?> childValues = ExtractValues(childRow, fk.ChildColumns);
            if (childValues.Any(static v => v is null))
            {
                continue;
            }

            if (TupleEquals(parentValues, childValues))
            {
                violations.Add(new IntegrityViolation(
                    fk.ConstraintName,
                    fk.ChildTable,
                    fk.ParentTable,
                    $"Delete on '{fk.ParentTable}' blocked by referencing row in '{fk.ChildTable}' ({fk.OnDelete}).",
                    ToKeyDictionary(fk.ParentColumns, parentValues)));
            }
        }

        return violations;
    }

    public bool AreParentKeysUnique(
        IReadOnlyList<string> parentColumns,
        IReadOnlyList<IReadOnlyDictionary<string, object?>> parentRows,
        out string? duplicateKey)
    {
        ArgumentNullException.ThrowIfNull(parentColumns);
        ArgumentNullException.ThrowIfNull(parentRows);

        if (parentColumns.Count == 0)
        {
            throw new ArgumentException("Parent columns cannot be empty.", nameof(parentColumns));
        }

        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (IReadOnlyDictionary<string, object?> row in parentRows)
        {
            List<object?> values = ExtractValues(row, parentColumns);
            if (values.Any(static v => v is null))
            {
                continue;
            }

            string key = BuildCompositeKey(values);
            if (!seen.Add(key))
            {
                duplicateKey = key;
                return false;
            }
        }

        duplicateKey = null;
        return true;
    }

    private static void ValidateDefinition(ForeignKeyDefinition fk)
    {
        ArgumentNullException.ThrowIfNull(fk);
        if (string.IsNullOrWhiteSpace(fk.ConstraintName))
        {
            throw new ArgumentException("Constraint name cannot be null or whitespace.", nameof(fk));
        }

        if (fk.ChildColumns.Count == 0 || fk.ChildColumns.Count != fk.ParentColumns.Count)
        {
            throw new ArgumentException("Child and parent column lists must be non-empty and have equal length.", nameof(fk));
        }
    }

    private static List<object?> ExtractValues(
        IReadOnlyDictionary<string, object?> row,
        IReadOnlyList<string> columns)
    {
        List<object?> values = new(columns.Count);
        foreach (string col in columns)
        {
            row.TryGetValue(col, out object? val);
            values.Add(val);
        }

        return values;
    }

    private static bool MatchesAnyParentExact(
        IReadOnlyList<string> parentColumns,
        IReadOnlyList<object?> childValues,
        IReadOnlyList<IReadOnlyDictionary<string, object?>> parentRows)
    {
        foreach (IReadOnlyDictionary<string, object?> parentRow in parentRows)
        {
            List<object?> parentValues = ExtractValues(parentRow, parentColumns);
            if (TupleEquals(childValues, parentValues))
            {
                return true;
            }
        }

        return false;
    }

    private static bool MatchesAnyParentPartial(
        IReadOnlyList<string> parentColumns,
        IReadOnlyList<object?> childValues,
        IReadOnlyList<IReadOnlyDictionary<string, object?>> parentRows)
    {
        foreach (IReadOnlyDictionary<string, object?> parentRow in parentRows)
        {
            List<object?> parentValues = ExtractValues(parentRow, parentColumns);
            bool allNonNullMatch = true;
            for (int i = 0; i < childValues.Count; i++)
            {
                if (childValues[i] is null)
                {
                    continue;
                }

                if (!ValuesEqual(childValues[i], parentValues[i]))
                {
                    allNonNullMatch = false;
                    break;
                }
            }

            if (allNonNullMatch)
            {
                return true;
            }
        }

        return false;
    }

    private static bool TupleEquals(IReadOnlyList<object?> left, IReadOnlyList<object?> right)
    {
        for (int i = 0; i < left.Count; i++)
        {
            if (!ValuesEqual(left[i], right[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool ValuesEqual(object? left, object? right)
    {
        if (left is null && right is null)
        {
            return true;
        }

        if (left is null || right is null)
        {
            return false;
        }

        if (left is string ls && right is string rs)
        {
            return string.Equals(ls, rs, StringComparison.Ordinal);
        }

        if (IsNumeric(left) && IsNumeric(right))
        {
            decimal ld = Convert.ToDecimal(left, CultureInfo.InvariantCulture);
            decimal rd = Convert.ToDecimal(right, CultureInfo.InvariantCulture);
            return ld == rd;
        }

        return left.Equals(right);
    }

    private static bool IsNumeric(object value)
    {
        return value is sbyte or byte or short or ushort or int or uint or long or ulong or float or double or decimal;
    }

    private static Dictionary<string, object?> ToKeyDictionary(
        IReadOnlyList<string> columns,
        IReadOnlyList<object?> values)
    {
        Dictionary<string, object?> result = new(columns.Count, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < columns.Count; i++)
        {
            result[columns[i]] = values[i];
        }

        return result;
    }
}
