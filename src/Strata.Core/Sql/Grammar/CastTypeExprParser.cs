using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Strata.Core.Sql.Grammar;

public enum SqlTypeCategory
{
    Integer,
    Decimal,
    FloatingPoint,
    Character,
    Boolean,
    Temporal,
    Binary,
    Json,
    Uuid,
    Unknown
}

public sealed record SqlTypeSpec(
    string RawName,
    string CanonicalName,
    SqlTypeCategory Category,
    int? Precision,
    int? Scale,
    int ArrayDimensions,
    bool WithTimeZone)
{
    public bool IsArray => ArrayDimensions > 0;

    public string FormatCanonical()
    {
        var sb = new StringBuilder(CanonicalName);
        if (Precision.HasValue)
        {
            sb.Append('(').Append(Precision.Value.ToString(CultureInfo.InvariantCulture));
            if (Scale.HasValue)
            {
                sb.Append(", ").Append(Scale.Value.ToString(CultureInfo.InvariantCulture));
            }

            sb.Append(')');
        }

        if (WithTimeZone)
        {
            sb.Append(" WITH TIME ZONE");
        }

        for (int i = 0; i < ArrayDimensions; i++)
        {
            sb.Append("[]");
        }

        return sb.ToString();
    }
}

public sealed record CastExpressionNode(string Expression, SqlTypeSpec TargetType, bool UsedShorthand)
{
    public string ToSql() => UsedShorthand
        ? $"{Expression}::{TargetType.FormatCanonical()}"
        : $"CAST({Expression} AS {TargetType.FormatCanonical()})";
}

public static class CastTypeExprParser
{
    private static readonly Dictionary<string, (string Canonical, SqlTypeCategory Category, bool DefaultTz)> KnownTypes =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["INT"] = ("INTEGER", SqlTypeCategory.Integer, false),
            ["INT2"] = ("SMALLINT", SqlTypeCategory.Integer, false),
            ["SMALLINT"] = ("SMALLINT", SqlTypeCategory.Integer, false),
            ["INT4"] = ("INTEGER", SqlTypeCategory.Integer, false),
            ["INTEGER"] = ("INTEGER", SqlTypeCategory.Integer, false),
            ["INT8"] = ("BIGINT", SqlTypeCategory.Integer, false),
            ["BIGINT"] = ("BIGINT", SqlTypeCategory.Integer, false),
            ["NUMERIC"] = ("NUMERIC", SqlTypeCategory.Decimal, false),
            ["DECIMAL"] = ("NUMERIC", SqlTypeCategory.Decimal, false),
            ["REAL"] = ("REAL", SqlTypeCategory.FloatingPoint, false),
            ["FLOAT4"] = ("REAL", SqlTypeCategory.FloatingPoint, false),
            ["FLOAT"] = ("DOUBLE PRECISION", SqlTypeCategory.FloatingPoint, false),
            ["FLOAT8"] = ("DOUBLE PRECISION", SqlTypeCategory.FloatingPoint, false),
            ["DOUBLE"] = ("DOUBLE PRECISION", SqlTypeCategory.FloatingPoint, false),
            ["DOUBLE PRECISION"] = ("DOUBLE PRECISION", SqlTypeCategory.FloatingPoint, false),
            ["VARCHAR"] = ("VARCHAR", SqlTypeCategory.Character, false),
            ["CHARACTER VARYING"] = ("VARCHAR", SqlTypeCategory.Character, false),
            ["CHAR"] = ("CHAR", SqlTypeCategory.Character, false),
            ["CHARACTER"] = ("CHAR", SqlTypeCategory.Character, false),
            ["TEXT"] = ("TEXT", SqlTypeCategory.Character, false),
            ["BOOL"] = ("BOOLEAN", SqlTypeCategory.Boolean, false),
            ["BOOLEAN"] = ("BOOLEAN", SqlTypeCategory.Boolean, false),
            ["DATE"] = ("DATE", SqlTypeCategory.Temporal, false),
            ["TIME"] = ("TIME", SqlTypeCategory.Temporal, false),
            ["TIMESTAMP"] = ("TIMESTAMP", SqlTypeCategory.Temporal, false),
            ["TIMESTAMPTZ"] = ("TIMESTAMP", SqlTypeCategory.Temporal, true),
            ["BYTEA"] = ("BYTEA", SqlTypeCategory.Binary, false),
            ["BLOB"] = ("BYTEA", SqlTypeCategory.Binary, false),
            ["JSON"] = ("JSON", SqlTypeCategory.Json, false),
            ["JSONB"] = ("JSONB", SqlTypeCategory.Json, false),
            ["UUID"] = ("UUID", SqlTypeCategory.Uuid, false)
        };

    public static bool TryParseType(string typeText, out SqlTypeSpec? spec)
    {
        spec = null;
        if (string.IsNullOrWhiteSpace(typeText))
        {
            return false;
        }

        try
        {
            spec = ParseType(typeText);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    public static SqlTypeSpec ParseType(string typeText)
    {
        if (string.IsNullOrWhiteSpace(typeText))
        {
            throw new FormatException("SQL type expression cannot be empty.");
        }

        string working = CollapseWhitespace(typeText.Trim());
        int arrayDims = 0;
        while (working.EndsWith("[]", StringComparison.Ordinal))
        {
            arrayDims++;
            working = working[..^2].TrimEnd();
        }

        bool withTimeZone = false;
        if (working.EndsWith(" WITH TIME ZONE", StringComparison.OrdinalIgnoreCase))
        {
            withTimeZone = true;
            working = working[..^" WITH TIME ZONE".Length].TrimEnd();
        }
        else if (working.EndsWith(" WITHOUT TIME ZONE", StringComparison.OrdinalIgnoreCase))
        {
            working = working[..^" WITHOUT TIME ZONE".Length].TrimEnd();
        }

        int? precision = null;
        int? scale = null;
        int openParen = working.IndexOf('(');
        string rawName = working;
        if (openParen >= 0)
        {
            if (!working.EndsWith(')'))
            {
                throw new FormatException($"Unclosed type modifier in '{typeText}'.");
            }

            rawName = working[..openParen].TrimEnd();
            string argsText = working[(openParen + 1)..^1].Trim();
            string[] parts = argsText.Split(',', StringSplitOptions.TrimEntries);
            if (parts.Length is < 1 or > 2)
            {
                throw new FormatException($"Type '{rawName}' expects 1 or 2 modifiers.");
            }

            if (!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int p) || p <= 0)
            {
                throw new FormatException($"Invalid precision/length '{parts[0]}' for type '{rawName}'.");
            }

            precision = p;
            if (parts.Length == 2)
            {
                if (!int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int s) || s < 0)
                {
                    throw new FormatException($"Invalid scale '{parts[1]}' for type '{rawName}'.");
                }

                if (s > p)
                {
                    throw new FormatException($"Scale ({s}) cannot exceed precision ({p}) for type '{rawName}'.");
                }

                scale = s;
            }
        }

        if (rawName.Length == 0)
        {
            throw new FormatException("Type name cannot be empty.");
        }

        if (KnownTypes.TryGetValue(rawName, out var info))
        {
            bool effectiveTz = withTimeZone || info.DefaultTz;
            return new SqlTypeSpec(rawName, info.Canonical, info.Category, precision, scale, arrayDims, effectiveTz);
        }

        return new SqlTypeSpec(rawName, rawName.ToUpperInvariant(), SqlTypeCategory.Unknown, precision, scale, arrayDims, withTimeZone);
    }

    public static bool TryParseCast(string input, out CastExpressionNode? node)
    {
        node = null;
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        try
        {
            node = ParseCast(input);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    public static CastExpressionNode ParseCast(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            throw new FormatException("CAST expression cannot be empty.");
        }

        string trimmed = input.Trim();
        if (trimmed.StartsWith("CAST", StringComparison.OrdinalIgnoreCase) &&
            trimmed.Length > 4 &&
            (char.IsWhiteSpace(trimmed[4]) || trimmed[4] == '('))
        {
            int openParen = trimmed.IndexOf('(');
            if (openParen < 0 || !trimmed.EndsWith(')'))
            {
                throw new FormatException("CAST expression must be enclosed in parentheses.");
            }

            string inner = trimmed[(openParen + 1)..^1].Trim();
            int asIdx = FindTopLevelAs(inner);
            if (asIdx < 0)
            {
                throw new FormatException("CAST expression is missing AS keyword.");
            }

            string expr = inner[..asIdx].Trim();
            string typeText = inner[(asIdx + 2)..].Trim();
            if (expr.Length == 0 || typeText.Length == 0)
            {
                throw new FormatException("CAST expression and target type cannot be empty.");
            }

            return new CastExpressionNode(expr, ParseType(typeText), false);
        }

        int colonIdx = FindLastTopLevelDoubleColon(trimmed);
        if (colonIdx > 0)
        {
            string expr = trimmed[..colonIdx].Trim();
            string typeText = trimmed[(colonIdx + 2)..].Trim();
            if (expr.Length == 0 || typeText.Length == 0)
            {
                throw new FormatException("Shorthand cast expression and target type cannot be empty.");
            }

            return new CastExpressionNode(expr, ParseType(typeText), true);
        }

        throw new FormatException("Expression is neither CAST(expr AS type) nor expr::type.");
    }

    public static bool IsImplicitlyWidening(SqlTypeSpec source, SqlTypeSpec target)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);
        if (source.ArrayDimensions != target.ArrayDimensions)
        {
            return false;
        }

        if (string.Equals(source.CanonicalName, target.CanonicalName, StringComparison.OrdinalIgnoreCase))
        {
            if (source.Precision.HasValue && target.Precision.HasValue)
            {
                return target.Precision.Value >= source.Precision.Value &&
                    (target.Scale ?? 0) >= (source.Scale ?? 0);
            }

            return true;
        }

        return (source.CanonicalName, target.CanonicalName) switch
        {
            ("SMALLINT", "INTEGER" or "BIGINT" or "NUMERIC" or "REAL" or "DOUBLE PRECISION") => true,
            ("INTEGER", "BIGINT" or "NUMERIC" or "DOUBLE PRECISION") => true,
            ("BIGINT", "NUMERIC") => true,
            ("REAL", "DOUBLE PRECISION") => true,
            ("CHAR" or "VARCHAR", "TEXT") => true,
            ("JSON", "JSONB") => true,
            ("DATE", "TIMESTAMP") => true,
            _ => false
        };
    }

    private static string CollapseWhitespace(string input)
    {
        var sb = new StringBuilder(input.Length);
        bool prevSpace = false;
        foreach (char c in input)
        {
            if (char.IsWhiteSpace(c))
            {
                if (!prevSpace)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
            }
            else
            {
                sb.Append(c);
                prevSpace = false;
            }
        }

        return sb.ToString();
    }

    private static int FindTopLevelAs(string text)
    {
        int depth = 0;
        bool inSingle = false;
        for (int i = 0; i <= text.Length - 2; i++)
        {
            char c = text[i];
            if (inSingle)
            {
                if (c == '\'' && i + 1 < text.Length && text[i + 1] == '\'')
                {
                    i++;
                }
                else if (c == '\'')
                {
                    inSingle = false;
                }

                continue;
            }

            if (c == '\'')
            {
                inSingle = true;
            }
            else if (c == '(')
            {
                depth++;
            }
            else if (c == ')')
            {
                depth = Math.Max(0, depth - 1);
            }
            else if (depth == 0 &&
                (i == 0 || !char.IsLetterOrDigit(text[i - 1])) &&
                (i + 2 == text.Length || !char.IsLetterOrDigit(text[i + 2])) &&
                string.Compare(text, i, "AS", 0, 2, StringComparison.OrdinalIgnoreCase) == 0)
            {
                return i;
            }
        }

        return -1;
    }

    private static int FindLastTopLevelDoubleColon(string text)
    {
        int depth = 0;
        bool inSingle = false;
        int found = -1;
        for (int i = 0; i < text.Length - 1; i++)
        {
            char c = text[i];
            if (inSingle)
            {
                if (c == '\'' && text[i + 1] == '\'')
                {
                    i++;
                }
                else if (c == '\'')
                {
                    inSingle = false;
                }

                continue;
            }

            if (c == '\'')
            {
                inSingle = true;
            }
            else if (c == '(')
            {
                depth++;
            }
            else if (c == ')')
            {
                depth = Math.Max(0, depth - 1);
            }
            else if (depth == 0 && c == ':' && text[i + 1] == ':')
            {
                found = i;
                i++;
            }
        }

        return found;
    }
}
