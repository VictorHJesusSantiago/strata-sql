using System;
using System.Text;

namespace Strata.Core.Optimizer.Predicate;

public enum LikeMatchKind
{
    ExactEquality,
    PrefixRange,
    FullMatchAny,
    NonSargable
}

public sealed record LikeAnalysisResult(
    string Pattern,
    LikeMatchKind MatchKind,
    string? LiteralPrefix,
    string? ExclusiveUpperBound,
    bool HasResidualFilter,
    bool CaseInsensitive,
    double EstimatedSelectivity);

public sealed class LikePrefixIndexMatcher
{
    private const double EqualitySelectivity = 0.005;
    private const double NonSargableSelectivity = 0.25;
    private const double MaxPrefixSelectivity = 0.50;
    private const double MinPrefixSelectivity = 0.01;

    public LikeAnalysisResult Analyze(string pattern, char? escapeChar = null, bool caseInsensitive = false)
    {
        ArgumentNullException.ThrowIfNull(pattern);

        if (escapeChar.HasValue && (escapeChar.Value == '%' || escapeChar.Value == '_'))
        {
            throw new ArgumentException("Escape character cannot be a SQL wildcard ('%' or '_').", nameof(escapeChar));
        }

        var prefixBuilder = new StringBuilder(pattern.Length);
        bool encounteredWildcard = false;
        bool encounteredPercent = false;
        bool encounteredUnderscore = false;
        bool charsAfterFirstWildcard = false;
        char firstWildcard = '\0';
        int trailingWildcardIndex = -1;

        for (int i = 0; i < pattern.Length; i++)
        {
            char ch = pattern[i];
            if (escapeChar.HasValue && ch == escapeChar.Value)
            {
                if (i + 1 >= pattern.Length)
                {
                    throw new FormatException("LIKE pattern ends with a dangling escape character.");
                }

                char escaped = pattern[++i];
                if (!encounteredWildcard)
                {
                    prefixBuilder.Append(escaped);
                }
                else
                {
                    charsAfterFirstWildcard = true;
                }

                continue;
            }

            if (ch == '%' || ch == '_')
            {
                if (!encounteredWildcard)
                {
                    encounteredWildcard = true;
                    firstWildcard = ch;
                    trailingWildcardIndex = i;
                }
                else if (ch != '%' || firstWildcard != '%')
                {
                    charsAfterFirstWildcard = true;
                }

                if (ch == '%')
                {
                    encounteredPercent = true;
                }
                else
                {
                    encounteredUnderscore = true;
                }
            }
            else if (!encounteredWildcard)
            {
                prefixBuilder.Append(ch);
            }
            else
            {
                charsAfterFirstWildcard = true;
            }
        }

        string prefix = prefixBuilder.ToString();

        if (!encounteredWildcard)
        {
            return new LikeAnalysisResult(
                pattern,
                LikeMatchKind.ExactEquality,
                prefix,
                ExclusiveUpperBound: null,
                HasResidualFilter: caseInsensitive,
                caseInsensitive,
                EqualitySelectivity);
        }

        if (encounteredPercent && !encounteredUnderscore && prefix.Length == 0 && !charsAfterFirstWildcard)
        {
            return new LikeAnalysisResult(
                pattern,
                LikeMatchKind.FullMatchAny,
                LiteralPrefix: null,
                ExclusiveUpperBound: null,
                HasResidualFilter: false,
                caseInsensitive,
                EstimatedSelectivity: 1.0);
        }

        if (caseInsensitive || prefix.Length == 0)
        {
            return new LikeAnalysisResult(
                pattern,
                LikeMatchKind.NonSargable,
                prefix.Length > 0 ? prefix : null,
                ExclusiveUpperBound: null,
                HasResidualFilter: true,
                caseInsensitive,
                NonSargableSelectivity);
        }

        bool isSimpleTrailingPercent =
            firstWildcard == '%' &&
            !encounteredUnderscore &&
            !charsAfterFirstWildcard &&
            trailingWildcardIndex >= 0;

        string? upperBound = ComputeExclusiveUpperBound(prefix);
        double selectivity = EstimatePrefixSelectivity(prefix.Length, !isSimpleTrailingPercent);

        return new LikeAnalysisResult(
            pattern,
            LikeMatchKind.PrefixRange,
            prefix,
            upperBound,
            HasResidualFilter: !isSimpleTrailingPercent,
            CaseInsensitive: false,
            selectivity);
    }

    public static string? ComputeExclusiveUpperBound(string prefix)
    {
        ArgumentNullException.ThrowIfNull(prefix);
        if (prefix.Length == 0)
        {
            return null;
        }

        char[] chars = prefix.ToCharArray();
        for (int i = chars.Length - 1; i >= 0; i--)
        {
            if (chars[i] < char.MaxValue)
            {
                chars[i] = (char)(chars[i] + 1);
                return new string(chars, 0, i + 1);
            }
        }

        return null;
    }

    public string FormatIndexPredicate(string columnName, LikeAnalysisResult analysis)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(columnName);
        ArgumentNullException.ThrowIfNull(analysis);

        return analysis.MatchKind switch
        {
            LikeMatchKind.ExactEquality => $"{columnName} = '{EscapeSqlLiteral(analysis.LiteralPrefix ?? string.Empty)}'",
            LikeMatchKind.FullMatchAny => $"{columnName} IS NOT NULL",
            LikeMatchKind.PrefixRange when analysis.ExclusiveUpperBound is not null =>
                $"{columnName} >= '{EscapeSqlLiteral(analysis.LiteralPrefix ?? string.Empty)}' AND {columnName} < '{EscapeSqlLiteral(analysis.ExclusiveUpperBound)}'",
            LikeMatchKind.PrefixRange =>
                $"{columnName} >= '{EscapeSqlLiteral(analysis.LiteralPrefix ?? string.Empty)}'",
            LikeMatchKind.NonSargable => $"{columnName} LIKE '{EscapeSqlLiteral(analysis.Pattern)}'",
            _ => throw new InvalidOperationException($"Unsupported LIKE match kind: {analysis.MatchKind}.")
        };
    }

    private static double EstimatePrefixSelectivity(int prefixLength, bool hasResidual)
    {
        double baseSelectivity = Math.Max(MinPrefixSelectivity, MaxPrefixSelectivity * Math.Pow(0.5, prefixLength));
        return hasResidual ? baseSelectivity * 0.5 : baseSelectivity;
    }

    private static string EscapeSqlLiteral(string text)
    {
        return text.Replace("'", "''", StringComparison.Ordinal);
    }
}
