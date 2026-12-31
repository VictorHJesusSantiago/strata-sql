using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Strata.Core.Runtime.PlanCache;

public sealed record SqlLiteralInfo(string Placeholder, string Kind, string RawText);

public sealed record SqlFingerprintResult(
    string NormalizedSql,
    ulong Hash,
    string HexHash,
    int LiteralCount,
    IReadOnlyList<SqlLiteralInfo> ExtractedLiterals,
    bool HasDynamicInList);

public sealed class NormalizedSqlFingerprinter
{
    private const ulong FnvOffsetBasis = 14695981039346656037UL;
    private const ulong FnvPrime = 1099511628211UL;

    public SqlFingerprintResult Fingerprint(string sql, bool collapseInLists = true)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            throw new ArgumentException("SQL text must not be null or whitespace.", nameof(sql));
        }

        List<SqlLiteralInfo> literals = new List<SqlLiteralInfo>();
        List<string> tokens = TokenizeAndNormalize(sql, literals);
        bool hasDynamicInList = false;

        if (collapseInLists)
        {
            tokens = CollapseInListPlaceholders(tokens, out hasDynamicInList);
        }

        string normalized = JoinTokens(tokens);
        ulong hash = ComputeFnv1a64(normalized);
        string hexHash = hash.ToString("x16");

        return new SqlFingerprintResult(
            normalized,
            hash,
            hexHash,
            literals.Count,
            literals,
            hasDynamicInList);
    }

    public bool AreEquivalent(string sqlA, string sqlB, bool collapseInLists = true)
    {
        SqlFingerprintResult fpA = Fingerprint(sqlA, collapseInLists);
        SqlFingerprintResult fpB = Fingerprint(sqlB, collapseInLists);
        return fpA.Hash == fpB.Hash && string.Equals(fpA.NormalizedSql, fpB.NormalizedSql, StringComparison.Ordinal);
    }

    public static ulong ComputeFnv1a64(string text)
    {
        if (text is null)
        {
            throw new ArgumentNullException(nameof(text));
        }

        ulong hash = FnvOffsetBasis;
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        for (int i = 0; i < bytes.Length; i++)
        {
            hash ^= bytes[i];
            hash *= FnvPrime;
        }

        return hash;
    }

    private static List<string> TokenizeAndNormalize(string sql, List<SqlLiteralInfo> literals)
    {
        List<string> tokens = new List<string>();
        int i = 0;
        int length = sql.Length;

        while (i < length)
        {
            char c = sql[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            if (c == '-' && i + 1 < length && sql[i + 1] == '-')
            {
                i = SkipLineComment(sql, i + 2);
                continue;
            }

            if (c == '/' && i + 1 < length && sql[i + 1] == '*')
            {
                i = SkipBlockComment(sql, i + 2);
                continue;
            }

            if (c == '\'')
            {
                int start = i;
                i = ReadQuoted(sql, i, '\'');
                string placeholder = RegisterLiteral(literals, "string", sql.Substring(start, i - start));
                tokens.Add(placeholder);
                continue;
            }

            if (c == '"')
            {
                int start = i;
                i = ReadQuoted(sql, i, '"');
                tokens.Add(sql.Substring(start, i - start));
                continue;
            }

            if (c == '[')
            {
                int start = i;
                int close = sql.IndexOf(']', i + 1);
                i = close >= 0 ? close + 1 : length;
                tokens.Add(sql.Substring(start, i - start));
                continue;
            }

            if (char.IsDigit(c) || (c == '.' && i + 1 < length && char.IsDigit(sql[i + 1])))
            {
                int start = i;
                i = ReadNumericLiteral(sql, i);
                string placeholder = RegisterLiteral(literals, "number", sql.Substring(start, i - start));
                tokens.Add(placeholder);
                continue;
            }

            if ((c == '$' || c == '@') && i + 1 < length && char.IsLetterOrDigit(sql[i + 1]))
            {
                int start = i;
                i++;
                while (i < length && (char.IsLetterOrDigit(sql[i]) || sql[i] == '_'))
                {
                    i++;
                }

                string placeholder = RegisterLiteral(literals, "param", sql.Substring(start, i - start));
                tokens.Add(placeholder);
                continue;
            }

            if (c == '?')
            {
                i++;
                tokens.Add(RegisterLiteral(literals, "param", "?"));
                continue;
            }

            if (char.IsLetter(c) || c == '_')
            {
                int start = i;
                while (i < length && (char.IsLetterOrDigit(sql[i]) || sql[i] == '_'))
                {
                    i++;
                }

                tokens.Add(sql.Substring(start, i - start).ToLowerInvariant());
                continue;
            }

            if (i + 1 < length)
            {
                string two = sql.Substring(i, 2);
                if (two is "<=" or ">=" or "<>" or "!=" or "||" or "::")
                {
                    tokens.Add(two);
                    i += 2;
                    continue;
                }
            }

            tokens.Add(c.ToString());
            i++;
        }

        return tokens;
    }

    private static string RegisterLiteral(List<SqlLiteralInfo> literals, string kind, string raw)
    {
        string placeholder = "$p" + (literals.Count + 1);
        literals.Add(new SqlLiteralInfo(placeholder, kind, raw));
        return placeholder;
    }

    private static int SkipLineComment(string sql, int i)
    {
        while (i < sql.Length && sql[i] != '\n' && sql[i] != '\r')
        {
            i++;
        }

        return i;
    }

    private static int SkipBlockComment(string sql, int i)
    {
        int depth = 1;
        while (i < sql.Length && depth > 0)
        {
            if (sql[i] == '/' && i + 1 < sql.Length && sql[i + 1] == '*')
            {
                depth++;
                i += 2;
            }
            else if (sql[i] == '*' && i + 1 < sql.Length && sql[i + 1] == '/')
            {
                depth--;
                i += 2;
            }
            else
            {
                i++;
            }
        }

        return i;
    }

    private static int ReadQuoted(string sql, int i, char quote)
    {
        i++;
        while (i < sql.Length)
        {
            if (sql[i] == quote)
            {
                if (i + 1 < sql.Length && sql[i + 1] == quote)
                {
                    i += 2;
                    continue;
                }

                return i + 1;
            }

            i++;
        }

        return sql.Length;
    }

    private static int ReadNumericLiteral(string sql, int i)
    {
        if (sql[i] == '0' && i + 1 < sql.Length && (sql[i + 1] == 'x' || sql[i + 1] == 'X'))
        {
            i += 2;
            while (i < sql.Length && Uri.IsHexDigit(sql[i]))
            {
                i++;
            }

            return i;
        }

        bool seenDot = false;
        while (i < sql.Length)
        {
            char c = sql[i];
            if (char.IsDigit(c))
            {
                i++;
            }
            else if (c == '.' && !seenDot)
            {
                seenDot = true;
                i++;
            }
            else if ((c == 'e' || c == 'E') && i + 1 < sql.Length)
            {
                i++;
                if (sql[i] == '+' || sql[i] == '-')
                {
                    i++;
                }
            }
            else
            {
                break;
            }
        }

        return i;
    }

    private static List<string> CollapseInListPlaceholders(List<string> tokens, out bool collapsed)
    {
        collapsed = false;
        List<string> result = new List<string>(tokens.Count);
        int i = 0;

        while (i < tokens.Count)
        {
            result.Add(tokens[i]);
            if (string.Equals(tokens[i], "in", StringComparison.Ordinal) &&
                i + 1 < tokens.Count &&
                tokens[i + 1] == "(")
            {
                result.Add("(");
                int j = i + 2;
                int placeholderCount = 0;
                bool isHomogeneous = true;

                while (j < tokens.Count && tokens[j] != ")")
                {
                    string tok = tokens[j];
                    if (tok == ",")
                    {
                        j++;
                        continue;
                    }

                    if (tok.StartsWith("$p", StringComparison.Ordinal))
                    {
                        placeholderCount++;
                        j++;
                    }
                    else
                    {
                        isHomogeneous = false;
                        break;
                    }
                }

                if (isHomogeneous && placeholderCount > 1 && j < tokens.Count && tokens[j] == ")")
                {
                    result.Add("$p*");
                    result.Add(")");
                    collapsed = true;
                    i = j + 1;
                    continue;
                }

                i += 2;
                continue;
            }

            i++;
        }

        return result;
    }

    private static string JoinTokens(List<string> tokens)
    {
        if (tokens.Count == 0)
        {
            return string.Empty;
        }

        StringBuilder sb = new StringBuilder();
        for (int i = 0; i < tokens.Count; i++)
        {
            string curr = tokens[i];
            if (i > 0)
            {
                string prev = tokens[i - 1];
                bool noSpace = curr is "," or ")" or ";" or "." || prev is "(" or ".";
                if (!noSpace)
                {
                    sb.Append(' ');
                }
            }

            sb.Append(curr);
        }

        return sb.ToString();
    }
}
