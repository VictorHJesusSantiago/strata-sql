using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Sql.Grammar;

public sealed record BetweenPredicate(string Subject, string Low, string High, bool Negated);

public sealed record InPredicate(string Subject, IReadOnlyList<string> Items, bool IsSubquery, bool Negated);

public sealed record LikePredicate(string Subject, string Pattern, char? EscapeChar, bool CaseInsensitive, bool Negated);

public static class BetweenInLikeParser
{
    public static bool TryParseBetween(string input, out BetweenPredicate? predicate)
    {
        predicate = null;
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        try
        {
            predicate = ParseBetween(input);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    public static BetweenPredicate ParseBetween(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            throw new FormatException("BETWEEN expression cannot be empty.");
        }

        string trimmed = input.Trim();
        int betweenIdx = FindTopLevelKeyword(trimmed, "BETWEEN", 0);
        if (betweenIdx < 0)
        {
            throw new FormatException("Expected BETWEEN keyword.");
        }

        (string subject, bool negated) = ExtractTrailingNot(trimmed[..betweenIdx]);
        if (string.IsNullOrWhiteSpace(subject))
        {
            throw new FormatException("BETWEEN subject expression cannot be empty.");
        }

        string rhs = trimmed[(betweenIdx + "BETWEEN".Length)..].Trim();
        int andIdx = FindTopLevelKeyword(rhs, "AND", 0);
        if (andIdx < 0)
        {
            throw new FormatException("BETWEEN expression is missing AND clause.");
        }

        string low = rhs[..andIdx].Trim();
        string high = rhs[(andIdx + "AND".Length)..].Trim();
        if (low.Length == 0 || high.Length == 0)
        {
            throw new FormatException("BETWEEN bounds cannot be empty.");
        }

        return new BetweenPredicate(subject, low, high, negated);
    }

    public static bool TryParseIn(string input, out InPredicate? predicate)
    {
        predicate = null;
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        try
        {
            predicate = ParseIn(input);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    public static InPredicate ParseIn(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            throw new FormatException("IN expression cannot be empty.");
        }

        string trimmed = input.Trim();
        int inIdx = FindTopLevelKeyword(trimmed, "IN", 0);
        if (inIdx < 0)
        {
            throw new FormatException("Expected IN keyword.");
        }

        (string subject, bool negated) = ExtractTrailingNot(trimmed[..inIdx]);
        if (string.IsNullOrWhiteSpace(subject))
        {
            throw new FormatException("IN subject expression cannot be empty.");
        }

        string rhs = trimmed[(inIdx + 2)..].Trim();
        if (rhs.Length < 2 || rhs[0] != '(' || FindMatchingCloseParen(rhs, 0) != rhs.Length - 1)
        {
            throw new FormatException("IN list must be enclosed in matching parentheses.");
        }

        string inner = rhs[1..^1].Trim();
        if (inner.Length == 0)
        {
            throw new FormatException("IN list cannot be empty.");
        }

        if (StartsWithKeyword(inner, "SELECT") || StartsWithKeyword(inner, "WITH"))
        {
            return new InPredicate(subject, new[] { inner }, true, negated);
        }

        IReadOnlyList<string> items = SplitTopLevelComma(inner);
        if (items.Any(item => item.Length == 0))
        {
            throw new FormatException("IN list contains an empty item.");
        }

        return new InPredicate(subject, items, false, negated);
    }

    public static bool TryParseLike(string input, out LikePredicate? predicate)
    {
        predicate = null;
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        try
        {
            predicate = ParseLike(input);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    public static LikePredicate ParseLike(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            throw new FormatException("LIKE expression cannot be empty.");
        }

        string trimmed = input.Trim();
        int opIdx = FindTopLevelKeyword(trimmed, "ILIKE", 0);
        bool caseInsensitive = opIdx >= 0;
        string op = caseInsensitive ? "ILIKE" : "LIKE";
        if (opIdx < 0)
        {
            opIdx = FindTopLevelKeyword(trimmed, "LIKE", 0);
        }

        if (opIdx < 0)
        {
            throw new FormatException("Expected LIKE or ILIKE keyword.");
        }

        (string subject, bool negated) = ExtractTrailingNot(trimmed[..opIdx]);
        if (string.IsNullOrWhiteSpace(subject))
        {
            throw new FormatException("LIKE subject expression cannot be empty.");
        }

        string rhs = trimmed[(opIdx + op.Length)..].Trim();
        int escapeIdx = FindTopLevelKeyword(rhs, "ESCAPE", 0);
        char? escapeChar = null;
        string patternPart = rhs;
        if (escapeIdx >= 0)
        {
            patternPart = rhs[..escapeIdx].Trim();
            string escapeRaw = UnquoteSingleLiteral(rhs[(escapeIdx + "ESCAPE".Length)..].Trim());
            if (escapeRaw.Length != 1)
            {
                throw new FormatException("ESCAPE clause must specify a single character.");
            }

            escapeChar = escapeRaw[0];
        }

        if (patternPart.Length == 0)
        {
            throw new FormatException("LIKE pattern cannot be empty.");
        }

        string pattern = patternPart.StartsWith('\'') ? UnquoteSingleLiteral(patternPart) : patternPart;
        return new LikePredicate(subject, pattern, escapeChar, caseInsensitive, negated);
    }

    public static bool MatchesLikePattern(string value, string pattern, char? escapeChar = null, bool caseInsensitive = false)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(pattern);

        StringComparison comparison = caseInsensitive ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        int vLen = value.Length;
        int pLen = pattern.Length;
        var tokens = new List<(char Ch, bool IsWildcardAny, bool IsWildcardOne)>(pLen);
        for (int i = 0; i < pLen; i++)
        {
            char c = pattern[i];
            if (escapeChar.HasValue && c == escapeChar.Value)
            {
                if (i + 1 >= pLen)
                {
                    throw new FormatException("Dangling escape character at end of LIKE pattern.");
                }

                i++;
                tokens.Add((pattern[i], false, false));
            }
            else if (c == '%')
            {
                if (tokens.Count == 0 || !tokens[^1].IsWildcardAny)
                {
                    tokens.Add((c, true, false));
                }
            }
            else if (c == '_')
            {
                tokens.Add((c, false, true));
            }
            else
            {
                tokens.Add((c, false, false));
            }
        }

        bool[] prev = new bool[vLen + 1];
        bool[] curr = new bool[vLen + 1];
        prev[0] = true;

        foreach (var token in tokens)
        {
            Array.Clear(curr, 0, curr.Length);
            if (token.IsWildcardAny)
            {
                curr[0] = prev[0];
                for (int j = 1; j <= vLen; j++)
                {
                    curr[j] = prev[j] || curr[j - 1];
                }
            }
            else
            {
                for (int j = 1; j <= vLen; j++)
                {
                    bool chMatch = token.IsWildcardOne ||
                        string.Compare(value, j - 1, token.Ch.ToString(), 0, 1, comparison) == 0;
                    curr[j] = prev[j - 1] && chMatch;
                }
            }

            (prev, curr) = (curr, prev);
        }

        return prev[vLen];
    }

    private static (string Subject, bool Negated) ExtractTrailingNot(string beforeOp)
    {
        string trimmed = beforeOp.TrimEnd();
        if (trimmed.Length >= 3 && trimmed.EndsWith("NOT", StringComparison.OrdinalIgnoreCase))
        {
            bool hasBoundary = trimmed.Length == 3 || char.IsWhiteSpace(trimmed[^4]) || trimmed[^4] == ')';
            if (hasBoundary)
            {
                return (trimmed[..^3].TrimEnd(), true);
            }
        }

        return (trimmed, false);
    }

    private static string UnquoteSingleLiteral(string literal)
    {
        string trimmed = literal.Trim();
        if (trimmed.Length < 2 || trimmed[0] != '\'' || trimmed[^1] != '\'')
        {
            throw new FormatException($"Expected single-quoted literal, got '{trimmed}'.");
        }

        return trimmed[1..^1].Replace("''", "'", StringComparison.Ordinal);
    }

    private static bool StartsWithKeyword(string text, string keyword)
    {
        if (!text.StartsWith(keyword, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return text.Length == keyword.Length || !IsIdentifierChar(text[keyword.Length]);
    }

    private static int FindTopLevelKeyword(string text, string keyword, int startIndex)
    {
        int depth = 0;
        bool inSingle = false;
        bool inDouble = false;
        for (int i = startIndex; i <= text.Length - keyword.Length; i++)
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

            if (inDouble)
            {
                if (c == '"')
                {
                    inDouble = false;
                }

                continue;
            }

            if (c == '\'')
            {
                inSingle = true;
            }
            else if (c == '"')
            {
                inDouble = true;
            }
            else if (c == '(')
            {
                depth++;
            }
            else if (c == ')')
            {
                depth = Math.Max(0, depth - 1);
            }
            else if (depth == 0 && MatchesKeywordBoundary(text, i, keyword))
            {
                return i;
            }
        }

        return -1;
    }

    private static int FindMatchingCloseParen(string text, int openIndex)
    {
        int depth = 0;
        bool inSingle = false;
        for (int i = openIndex; i < text.Length; i++)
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
                depth--;
                if (depth == 0)
                {
                    return i;
                }
            }
        }

        return -1;
    }

    private static IReadOnlyList<string> SplitTopLevelComma(string text)
    {
        var items = new List<string>();
        int depth = 0;
        bool inSingle = false;
        int start = 0;
        for (int i = 0; i < text.Length; i++)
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
            else if (c == ',' && depth == 0)
            {
                items.Add(text[start..i].Trim());
                start = i + 1;
            }
        }

        items.Add(text[start..].Trim());
        return items;
    }

    private static bool MatchesKeywordBoundary(string text, int index, string keyword)
    {
        if (index > 0 && IsIdentifierChar(text[index - 1]))
        {
            return false;
        }

        int end = index + keyword.Length;
        if (end < text.Length && IsIdentifierChar(text[end]))
        {
            return false;
        }

        return string.Compare(text, index, keyword, 0, keyword.Length, StringComparison.OrdinalIgnoreCase) == 0;
    }

    private static bool IsIdentifierChar(char c) => char.IsLetterOrDigit(c) || c == '_';
}
