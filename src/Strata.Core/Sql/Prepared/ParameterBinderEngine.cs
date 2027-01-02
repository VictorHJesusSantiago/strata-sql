using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Strata.Core.Sql.Prepared;

public enum ParameterBindingMode
{
    Auto,
    Positional,
    Named
}

public enum ParameterValueKind
{
    Null,
    Boolean,
    Integer,
    Double,
    Decimal,
    String,
    Bytes,
    DateTime,
    Guid
}

public sealed record BoundParameter(
    string Key,
    ParameterValueKind Kind,
    string LiteralSql,
    object? RawValue);

public sealed record ParameterBindResult(
    string Sql,
    ParameterBindingMode Mode,
    IReadOnlyList<BoundParameter> BoundParameters);

public sealed class ParameterBinderEngine
{
    public ParameterBindResult Bind(
        string sql,
        IReadOnlyDictionary<string, object?> namedParameters,
        bool strictUnused = false)
    {
        ValidateSql(sql);
        ArgumentNullException.ThrowIfNull(namedParameters);

        Dictionary<string, object?> lookup = new(StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, object?> pair in namedParameters)
        {
            string normalizedKey = NormalizeParameterName(pair.Key);
            lookup[normalizedKey] = pair.Value;
        }

        StringBuilder sb = new(sql.Length + 32);
        List<BoundParameter> bound = new();
        HashSet<string> used = new(StringComparer.OrdinalIgnoreCase);
        bool inSingle = false;
        bool inDouble = false;

        for (int i = 0; i < sql.Length; i++)
        {
            char c = sql[i];
            char next = i + 1 < sql.Length ? sql[i + 1] : '\0';

            if (!inSingle && !inDouble)
            {
                if (c == '-' && next == '-')
                {
                    int start = i;
                    while (i < sql.Length && sql[i] != '\n')
                    {
                        i++;
                    }
                    sb.Append(sql, start, i - start);
                    if (i < sql.Length)
                    {
                        sb.Append(sql[i]);
                    }
                    continue;
                }

                if (c == '/' && next == '*')
                {
                    int start = i;
                    i += 2;
                    while (i + 1 < sql.Length && !(sql[i] == '*' && sql[i + 1] == '/'))
                    {
                        i++;
                    }
                    int end = Math.Min(i + 2, sql.Length);
                    sb.Append(sql, start, end - start);
                    i = end - 1;
                    continue;
                }

                if (c == '?' || (c == '$' && char.IsDigit(next)))
                {
                    throw new ArgumentException("Positional placeholders are not allowed in named parameter binding mode.", nameof(sql));
                }

                if ((c == '@' || c == ':') && (char.IsLetter(next) || next == '_'))
                {
                    int start = i;
                    i++;
                    while (i < sql.Length && (char.IsLetterOrDigit(sql[i]) || sql[i] == '_'))
                    {
                        i++;
                    }

                    string rawToken = sql[start..i];
                    string key = rawToken[1..];
                    if (!lookup.TryGetValue(key, out object? value))
                    {
                        throw new ArgumentException($"Missing value for named parameter '{rawToken}'.", nameof(namedParameters));
                    }

                    (ParameterValueKind kind, string literal) = FormatValue(value);
                    sb.Append(literal);
                    bound.Add(new BoundParameter(key, kind, literal, value));
                    used.Add(key);
                    i--;
                    continue;
                }
            }

            sb.Append(c);
            UpdateQuoteState(c, next, ref inSingle, ref inDouble, sb, ref i);
        }

        if (strictUnused)
        {
            List<string> unused = lookup.Keys.Where(k => !used.Contains(k)).ToList();
            if (unused.Count > 0)
            {
                throw new ArgumentException($"Unused named parameter(s): {string.Join(", ", unused)}.", nameof(namedParameters));
            }
        }

        return new ParameterBindResult(sb.ToString(), ParameterBindingMode.Named, bound);
    }

    public ParameterBindResult BindPositional(
        string sql,
        IReadOnlyList<object?> positionalParameters,
        bool strictUnused = false)
    {
        ValidateSql(sql);
        ArgumentNullException.ThrowIfNull(positionalParameters);

        StringBuilder sb = new(sql.Length + 32);
        List<BoundParameter> bound = new();
        HashSet<int> usedIndices = new();
        int nextIndex = 0;
        bool inSingle = false;
        bool inDouble = false;

        for (int i = 0; i < sql.Length; i++)
        {
            char c = sql[i];
            char next = i + 1 < sql.Length ? sql[i + 1] : '\0';

            if (!inSingle && !inDouble)
            {
                if (c == '-' && next == '-')
                {
                    int start = i;
                    while (i < sql.Length && sql[i] != '\n')
                    {
                        i++;
                    }
                    sb.Append(sql, start, i - start);
                    if (i < sql.Length)
                    {
                        sb.Append(sql[i]);
                    }
                    continue;
                }

                if (c == '/' && next == '*')
                {
                    int start = i;
                    i += 2;
                    while (i + 1 < sql.Length && !(sql[i] == '*' && sql[i + 1] == '/'))
                    {
                        i++;
                    }
                    int end = Math.Min(i + 2, sql.Length);
                    sb.Append(sql, start, end - start);
                    i = end - 1;
                    continue;
                }

                if ((c == '@' || c == ':') && (char.IsLetter(next) || next == '_'))
                {
                    throw new ArgumentException("Named placeholders are not allowed in positional parameter binding mode.", nameof(sql));
                }

                if (c == '?')
                {
                    if (nextIndex >= positionalParameters.Count)
                    {
                        throw new ArgumentException($"Missing value for positional parameter index {nextIndex + 1}.", nameof(positionalParameters));
                    }

                    object? value = positionalParameters[nextIndex];
                    (ParameterValueKind kind, string literal) = FormatValue(value);
                    sb.Append(literal);
                    bound.Add(new BoundParameter($"${nextIndex + 1}", kind, literal, value));
                    usedIndices.Add(nextIndex);
                    nextIndex++;
                    continue;
                }

                if (c == '$' && char.IsDigit(next))
                {
                    int start = i;
                    i++;
                    while (i < sql.Length && char.IsDigit(sql[i]))
                    {
                        i++;
                    }

                    string numberText = sql[(start + 1)..i];
                    if (!int.TryParse(numberText, NumberStyles.None, CultureInfo.InvariantCulture, out int oneBased) || oneBased < 1)
                    {
                        throw new ArgumentException($"Invalid positional parameter placeholder '${numberText}'.", nameof(sql));
                    }

                    int zeroBased = oneBased - 1;
                    if (zeroBased >= positionalParameters.Count)
                    {
                        throw new ArgumentException($"Missing value for positional parameter '${oneBased}'.", nameof(positionalParameters));
                    }

                    object? value = positionalParameters[zeroBased];
                    (ParameterValueKind kind, string literal) = FormatValue(value);
                    sb.Append(literal);
                    bound.Add(new BoundParameter($"${oneBased}", kind, literal, value));
                    usedIndices.Add(zeroBased);
                    i--;
                    continue;
                }
            }

            sb.Append(c);
            UpdateQuoteState(c, next, ref inSingle, ref inDouble, sb, ref i);
        }

        if (strictUnused && usedIndices.Count < positionalParameters.Count)
        {
            throw new ArgumentException(
                $"Expected {usedIndices.Count} positional parameter(s), but received {positionalParameters.Count}.",
                nameof(positionalParameters));
        }

        return new ParameterBindResult(sb.ToString(), ParameterBindingMode.Positional, bound);
    }

    public ParameterBindResult BindAuto(
        string sql,
        IReadOnlyDictionary<string, object?>? namedParameters = null,
        IReadOnlyList<object?>? positionalParameters = null,
        bool strictUnused = false)
    {
        ValidateSql(sql);
        IReadOnlyList<string> placeholders = PreparedStatementCache.ExtractParameterPlaceholders(sql);
        bool hasNamed = placeholders.Any(p => p.StartsWith('@') || p.StartsWith(':'));
        bool hasPositional = placeholders.Any(p => p == "?" || p.StartsWith('$'));

        if (hasNamed && hasPositional)
        {
            throw new ArgumentException("Cannot mix named and positional placeholders in the same SQL statement.", nameof(sql));
        }

        if (hasNamed)
        {
            return Bind(sql, namedParameters ?? new Dictionary<string, object?>(), strictUnused);
        }

        if (hasPositional)
        {
            return BindPositional(sql, positionalParameters ?? Array.Empty<object?>(), strictUnused);
        }

        return new ParameterBindResult(sql, ParameterBindingMode.Auto, Array.Empty<BoundParameter>());
    }

    public static string FormatLiteral(object? value) => FormatValue(value).Literal;

    public static (ParameterValueKind Kind, string Literal) FormatValue(object? value)
    {
        switch (value)
        {
            case null or DBNull:
                return (ParameterValueKind.Null, "NULL");
            case bool b:
                return (ParameterValueKind.Boolean, b ? "TRUE" : "FALSE");
            case sbyte or byte or short or ushort or int or uint or long or ulong:
                return (ParameterValueKind.Integer, Convert.ToString(value, CultureInfo.InvariantCulture) ?? "0");
            case float f:
                if (float.IsNaN(f) || float.IsInfinity(f))
                {
                    throw new ArgumentException("Floating-point parameter cannot be NaN or Infinity.");
                }
                return (ParameterValueKind.Double, f.ToString("R", CultureInfo.InvariantCulture));
            case double d:
                if (double.IsNaN(d) || double.IsInfinity(d))
                {
                    throw new ArgumentException("Floating-point parameter cannot be NaN or Infinity.");
                }
                return (ParameterValueKind.Double, d.ToString("R", CultureInfo.InvariantCulture));
            case decimal m:
                return (ParameterValueKind.Decimal, m.ToString(CultureInfo.InvariantCulture));
            case byte[] bytes:
                return (ParameterValueKind.Bytes, $"X'{Convert.ToHexString(bytes)}'");
            case DateTime dt:
                DateTime utc = dt.Kind == DateTimeKind.Utc ? dt : dt.ToUniversalTime();
                return (ParameterValueKind.DateTime, $"'{utc:yyyy-MM-ddTHH:mm:ss.fffZ}'");
            case DateTimeOffset dto:
                return (ParameterValueKind.DateTime, $"'{dto.ToUniversalTime():yyyy-MM-ddTHH:mm:ss.fffZ}'");
            case Guid guid:
                return (ParameterValueKind.Guid, $"'{guid:D}'");
            case string s:
                return (ParameterValueKind.String, $"'{s.Replace("'", "''", StringComparison.Ordinal)}'");
            default:
                throw new ArgumentException($"Unsupported parameter type '{value.GetType().FullName}'.");
        }
    }

    private static string NormalizeParameterName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Parameter name cannot be null or empty.");
        }

        string trimmed = name.Trim();
        return trimmed[0] is '@' or ':' ? trimmed[1..] : trimmed;
    }

    private static void ValidateSql(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            throw new ArgumentException("SQL text cannot be null or empty.", nameof(sql));
        }
    }

    private static void UpdateQuoteState(char c, char next, ref bool inSingle, ref bool inDouble, StringBuilder sb, ref int i)
    {
        if (c == '\'' && !inDouble)
        {
            if (inSingle && next == '\'')
            {
                sb.Append(next);
                i++;
            }
            else
            {
                inSingle = !inSingle;
            }
        }
        else if (c == '"' && !inSingle)
        {
            if (inDouble && next == '"')
            {
                sb.Append(next);
                i++;
            }
            else
            {
                inDouble = !inDouble;
            }
        }
    }
}
