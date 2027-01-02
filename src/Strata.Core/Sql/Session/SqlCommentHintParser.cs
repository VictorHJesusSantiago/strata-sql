using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Strata.Core.Sql.Session
{
    public enum HintSyntax
    {
        BlockHint,
        LineHint
    }

    public sealed record SqlHintArgument(string RawValue, bool IsQuoted, bool IsNumeric);

    public sealed record SqlHintDirective(
        string Name,
        IReadOnlyList<SqlHintArgument> Arguments,
        HintSyntax Syntax,
        int StartOffset,
        int Length);

    public sealed record SqlHintParseResult(
        IReadOnlyList<SqlHintDirective> Directives,
        IReadOnlyList<string> Warnings,
        string StrippedSql);

    public sealed class SqlCommentHintParser
    {
        public SqlHintParseResult Parse(string sql)
        {
            if (string.IsNullOrEmpty(sql))
            {
                return new SqlHintParseResult(
                    Array.Empty<SqlHintDirective>(),
                    Array.Empty<string>(),
                    sql ?? string.Empty);
            }

            var directives = new List<SqlHintDirective>();
            var warnings = new List<string>();
            var stripped = new StringBuilder(sql.Length);
            var i = 0;

            while (i < sql.Length)
            {
                var ch = sql[i];
                var next = i + 1 < sql.Length ? sql[i + 1] : '\0';

                if (ch == '\'')
                {
                    CopyQuoted(sql, ref i, '\'', stripped);
                    continue;
                }

                if (ch == '"')
                {
                    CopyQuoted(sql, ref i, '"', stripped);
                    continue;
                }

                if (ch == '/' && next == '*')
                {
                    var start = i;
                    var isHint = i + 2 < sql.Length && sql[i + 2] == '+';
                    var end = sql.IndexOf("*/", i + 2, StringComparison.Ordinal);
                    if (end < 0)
                    {
                        if (isHint)
                        {
                            warnings.Add($"Unterminated block hint comment starting at offset {start}.");
                            var body = sql.Substring(i + 3);
                            ParseHintBody(body, HintSyntax.BlockHint, start, sql.Length - start, directives, warnings);
                            break;
                        }

                        stripped.Append(sql, i, sql.Length - i);
                        break;
                    }

                    if (isHint)
                    {
                        var length = (end + 2) - start;
                        var body = sql.Substring(i + 3, end - (i + 3));
                        ParseHintBody(body, HintSyntax.BlockHint, start, length, directives, warnings);
                        i = end + 2;
                        continue;
                    }

                    stripped.Append(sql, i, (end + 2) - i);
                    i = end + 2;
                    continue;
                }

                if (ch == '-' && next == '-')
                {
                    var start = i;
                    var isHint = i + 2 < sql.Length && sql[i + 2] == '+';
                    var newline = sql.IndexOfAny(new[] { '\r', '\n' }, i + 2);
                    var end = newline < 0 ? sql.Length : newline;

                    if (isHint)
                    {
                        var length = end - start;
                        var body = sql.Substring(i + 3, end - (i + 3));
                        ParseHintBody(body, HintSyntax.LineHint, start, length, directives, warnings);
                        i = end;
                        continue;
                    }

                    stripped.Append(sql, i, end - i);
                    i = end;
                    continue;
                }

                stripped.Append(ch);
                i++;
            }

            return new SqlHintParseResult(directives, warnings, stripped.ToString());
        }

        public string StripHints(string sql) => Parse(sql).StrippedSql;

        public bool HasHint(string sql, string hintName)
        {
            if (string.IsNullOrWhiteSpace(hintName))
            {
                return false;
            }

            var result = Parse(sql);
            return result.Directives.Any(d => string.Equals(d.Name, hintName.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        public bool TryGetIntHint(SqlHintParseResult result, string hintName, out int value)
        {
            ArgumentNullException.ThrowIfNull(result);
            value = 0;
            var directive = FindDirective(result, hintName);
            if (directive is null || directive.Arguments.Count == 0)
            {
                return false;
            }

            return int.TryParse(
                directive.Arguments[0].RawValue,
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out value);
        }

        public bool TryGetStringHint(SqlHintParseResult result, string hintName, out string? value)
        {
            ArgumentNullException.ThrowIfNull(result);
            value = null;
            var directive = FindDirective(result, hintName);
            if (directive is null || directive.Arguments.Count == 0)
            {
                return false;
            }

            value = directive.Arguments[0].RawValue;
            return true;
        }

        private static SqlHintDirective? FindDirective(SqlHintParseResult result, string hintName)
        {
            if (string.IsNullOrWhiteSpace(hintName))
            {
                return null;
            }

            return result.Directives.FirstOrDefault(
                d => string.Equals(d.Name, hintName.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        private static void CopyQuoted(string sql, ref int index, char quote, StringBuilder output)
        {
            output.Append(sql[index]);
            index++;
            while (index < sql.Length)
            {
                var c = sql[index];
                output.Append(c);
                index++;
                if (c == quote)
                {
                    if (index < sql.Length && sql[index] == quote)
                    {
                        output.Append(sql[index]);
                        index++;
                        continue;
                    }

                    break;
                }
            }
        }

        private static void ParseHintBody(
            string body,
            HintSyntax syntax,
            int startOffset,
            int length,
            List<SqlHintDirective> directives,
            List<string> warnings)
        {
            var i = 0;
            while (i < body.Length)
            {
                while (i < body.Length && (char.IsWhiteSpace(body[i]) || body[i] == ','))
                {
                    i++;
                }

                if (i >= body.Length)
                {
                    break;
                }

                var nameStart = i;
                while (i < body.Length && IsIdentifierChar(body[i]))
                {
                    i++;
                }

                if (i == nameStart)
                {
                    warnings.Add($"Unexpected character '{body[i]}' inside hint at offset {startOffset}.");
                    i++;
                    continue;
                }

                var name = body.Substring(nameStart, i - nameStart).ToUpperInvariant();
                while (i < body.Length && char.IsWhiteSpace(body[i]))
                {
                    i++;
                }

                var args = new List<SqlHintArgument>();
                if (i < body.Length && body[i] == '(')
                {
                    i++;
                    var closed = ParseParenthesizedArguments(body, ref i, args, startOffset, warnings);
                    if (!closed)
                    {
                        warnings.Add($"Unclosed parenthesis for hint '{name}' at offset {startOffset}.");
                        directives.Add(new SqlHintDirective(name, args, syntax, startOffset, length));
                        return;
                    }
                }
                else if (i < body.Length && body[i] == '=')
                {
                    i++;
                    while (i < body.Length && char.IsWhiteSpace(body[i]))
                    {
                        i++;
                    }

                    var arg = ReadSingleArgument(body, ref i);
                    if (arg is not null)
                    {
                        args.Add(arg);
                    }
                }

                directives.Add(new SqlHintDirective(name, args, syntax, startOffset, length));
            }
        }

        private static bool ParseParenthesizedArguments(
            string body,
            ref int i,
            List<SqlHintArgument> args,
            int startOffset,
            List<string> warnings)
        {
            while (i < body.Length)
            {
                while (i < body.Length && (char.IsWhiteSpace(body[i]) || body[i] == ','))
                {
                    i++;
                }

                if (i >= body.Length)
                {
                    return false;
                }

                if (body[i] == ')')
                {
                    i++;
                    return true;
                }

                var arg = ReadSingleArgument(body, ref i);
                if (arg is null)
                {
                    warnings.Add($"Empty or invalid argument inside hint at offset {startOffset}.");
                    i++;
                    continue;
                }

                args.Add(arg);
            }

            return false;
        }

        private static SqlHintArgument? ReadSingleArgument(string body, ref int i)
        {
            if (i >= body.Length)
            {
                return null;
            }

            if (body[i] == '\'' || body[i] == '"')
            {
                var quote = body[i];
                i++;
                var sb = new StringBuilder();
                while (i < body.Length)
                {
                    var c = body[i];
                    i++;
                    if (c == quote)
                    {
                        if (i < body.Length && body[i] == quote)
                        {
                            sb.Append(quote);
                            i++;
                            continue;
                        }

                        break;
                    }

                    sb.Append(c);
                }

                return new SqlHintArgument(sb.ToString(), IsQuoted: true, IsNumeric: false);
            }

            var start = i;
            while (i < body.Length && !char.IsWhiteSpace(body[i]) && body[i] != ')' && body[i] != ',')
            {
                i++;
            }

            if (i == start)
            {
                return null;
            }

            var raw = body.Substring(start, i - start);
            var isNumeric = double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out _);
            return new SqlHintArgument(raw, IsQuoted: false, IsNumeric: isNumeric);
        }

        private static bool IsIdentifierChar(char ch) =>
            char.IsLetterOrDigit(ch) || ch == '_' || ch == '-' || ch == '.';
    }
}
