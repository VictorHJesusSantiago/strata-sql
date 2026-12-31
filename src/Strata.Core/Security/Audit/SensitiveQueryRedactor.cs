using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Strata.Core.Security.Audit;

public enum RedactionCategory
{
    PasswordLiteral,
    ApiKeyOrToken,
    CreditCard,
    Email,
    Ssn,
    ConnectionSecret,
    StringLiteral
}

public sealed record RedactionMatch(
    RedactionCategory Category,
    int StartIndex,
    int Length,
    string Placeholder);

public sealed record RedactionResult(
    string RedactedSql,
    int TotalRedactions,
    IReadOnlyDictionary<RedactionCategory, int> CountsByCategory,
    IReadOnlyList<RedactionMatch> Matches);

public sealed class RedactionOptions
{
    public bool RedactPasswordAssignments { get; init; } = true;
    public bool RedactTokensAndKeys { get; init; } = true;
    public bool RedactCreditCards { get; init; } = true;
    public bool RedactEmails { get; init; } = true;
    public bool RedactSsns { get; init; } = true;
    public bool RedactAllStringLiterals { get; init; } = false;
    public string PlaceholderPrefix { get; init; } = "[REDACTED:";
    public string PlaceholderSuffix { get; init; } = "]";
    public IReadOnlyCollection<string> CustomSensitiveColumns { get; init; } = Array.Empty<string>();
}

public sealed class SensitiveQueryRedactor
{
    private static readonly Regex PasswordAssignmentRegex = new(
        @"(?i)\b(?:password|passwd|pwd)\s*(?:=|IDENTIFIED\s+BY)\s*(?<value>'(?:''|[^'])*'|""(?:""""|[^""])*""|[^\s,;)]+)",
        RegexOptions.Compiled);

    private static readonly Regex TokenAssignmentRegex = new(
        @"(?i)\b(?:api_?key|access_?token|auth_?token|secret_?key|client_?secret|bearer_?token)\s*=\s*(?<value>'(?:''|[^'])*'|""(?:""""|[^""])*""|[^\s,;)]+)",
        RegexOptions.Compiled);

    private static readonly Regex EmailRegex = new(
        @"\b[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}\b",
        RegexOptions.Compiled);

    private static readonly Regex SsnRegex = new(
        @"\b\d{3}-\d{2}-\d{4}\b",
        RegexOptions.Compiled);

    private static readonly Regex CreditCardCandidateRegex = new(
        @"\b(?:\d[ \-]?){13,18}\d\b",
        RegexOptions.Compiled);

    private static readonly Regex StringLiteralRegex = new(
        @"'(?:''|[^'])*'",
        RegexOptions.Compiled);

    private readonly RedactionOptions _options;
    private readonly List<Regex> _customColumnRegexes;

    public SensitiveQueryRedactor(RedactionOptions? options = null)
    {
        _options = options ?? new RedactionOptions();
        _customColumnRegexes = BuildCustomColumnRegexes(_options.CustomSensitiveColumns);
    }

    public string Redact(string sql)
    {
        return RedactWithReport(sql).RedactedSql;
    }

    public bool ContainsSensitiveData(string sql)
    {
        ArgumentNullException.ThrowIfNull(sql);
        return RedactWithReport(sql).TotalRedactions > 0;
    }

    public RedactionResult RedactWithReport(string sql)
    {
        ArgumentNullException.ThrowIfNull(sql);

        if (sql.Length == 0)
        {
            return new RedactionResult(
                string.Empty,
                0,
                new Dictionary<RedactionCategory, int>(),
                Array.Empty<RedactionMatch>());
        }

        var candidates = new List<RedactionMatch>();

        if (_options.RedactPasswordAssignments)
        {
            CollectGroupMatches(sql, PasswordAssignmentRegex, "value", RedactionCategory.PasswordLiteral, candidates);
        }

        if (_options.RedactTokensAndKeys)
        {
            CollectGroupMatches(sql, TokenAssignmentRegex, "value", RedactionCategory.ApiKeyOrToken, candidates);
        }

        foreach (Regex customRegex in _customColumnRegexes)
        {
            CollectGroupMatches(sql, customRegex, "value", RedactionCategory.ConnectionSecret, candidates);
        }

        if (_options.RedactEmails)
        {
            CollectWholeMatches(sql, EmailRegex, RedactionCategory.Email, candidates);
        }

        if (_options.RedactSsns)
        {
            CollectWholeMatches(sql, SsnRegex, RedactionCategory.Ssn, candidates);
        }

        if (_options.RedactCreditCards)
        {
            foreach (Match match in CreditCardCandidateRegex.Matches(sql))
            {
                if (match.Success && PassesLuhnCheck(match.Value))
                {
                    candidates.Add(CreateMatch(RedactionCategory.CreditCard, match.Index, match.Length));
                }
            }
        }

        if (_options.RedactAllStringLiterals)
        {
            CollectWholeMatches(sql, StringLiteralRegex, RedactionCategory.StringLiteral, candidates);
        }

        List<RedactionMatch> resolved = ResolveOverlaps(candidates);
        if (resolved.Count == 0)
        {
            return new RedactionResult(
                sql,
                0,
                new Dictionary<RedactionCategory, int>(),
                Array.Empty<RedactionMatch>());
        }

        var builder = new StringBuilder(sql.Length);
        var counts = new Dictionary<RedactionCategory, int>();
        int cursor = 0;

        foreach (RedactionMatch item in resolved)
        {
            if (item.StartIndex > cursor)
            {
                builder.Append(sql, cursor, item.StartIndex - cursor);
            }

            builder.Append(item.Placeholder);
            cursor = item.StartIndex + item.Length;

            counts.TryGetValue(item.Category, out int currentCount);
            counts[item.Category] = currentCount + 1;
        }

        if (cursor < sql.Length)
        {
            builder.Append(sql, cursor, sql.Length - cursor);
        }

        return new RedactionResult(builder.ToString(), resolved.Count, counts, resolved);
    }

    public static bool PassesLuhnCheck(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        Span<int> digits = stackalloc int[19];
        int digitCount = 0;

        foreach (char c in input)
        {
            if (c is ' ' or '-')
            {
                continue;
            }

            if (c < '0' || c > '9')
            {
                return false;
            }

            if (digitCount >= digits.Length)
            {
                return false;
            }

            digits[digitCount++] = c - '0';
        }

        if (digitCount < 13 || digitCount > 19)
        {
            return false;
        }

        int sum = 0;
        bool doubleDigit = false;
        for (int i = digitCount - 1; i >= 0; i--)
        {
            int d = digits[i];
            if (doubleDigit)
            {
                d *= 2;
                if (d > 9)
                {
                    d -= 9;
                }
            }

            sum += d;
            doubleDigit = !doubleDigit;
        }

        return sum % 10 == 0;
    }

    private void CollectGroupMatches(
        string sql,
        Regex regex,
        string groupName,
        RedactionCategory category,
        List<RedactionMatch> target)
    {
        foreach (Match match in regex.Matches(sql))
        {
            Group group = match.Groups[groupName];
            if (group.Success && group.Length > 0)
            {
                target.Add(CreateMatch(category, group.Index, group.Length));
            }
        }
    }

    private void CollectWholeMatches(
        string sql,
        Regex regex,
        RedactionCategory category,
        List<RedactionMatch> target)
    {
        foreach (Match match in regex.Matches(sql))
        {
            if (match.Success && match.Length > 0)
            {
                target.Add(CreateMatch(category, match.Index, match.Length));
            }
        }
    }

    private RedactionMatch CreateMatch(RedactionCategory category, int startIndex, int length)
    {
        string placeholder = $"{_options.PlaceholderPrefix}{category}{_options.PlaceholderSuffix}";
        return new RedactionMatch(category, startIndex, length, placeholder);
    }

    private static List<RedactionMatch> ResolveOverlaps(List<RedactionMatch> candidates)
    {
        if (candidates.Count <= 1)
        {
            return candidates;
        }

        var ordered = candidates
            .OrderBy(c => c.StartIndex)
            .ThenByDescending(c => c.Length)
            .ThenBy(c => c.Category)
            .ToList();

        var accepted = new List<RedactionMatch>(ordered.Count);
        int lastEnd = -1;

        foreach (RedactionMatch candidate in ordered)
        {
            if (candidate.StartIndex >= lastEnd)
            {
                accepted.Add(candidate);
                lastEnd = candidate.StartIndex + candidate.Length;
            }
        }

        return accepted;
    }

    private static List<Regex> BuildCustomColumnRegexes(IReadOnlyCollection<string>? columns)
    {
        var result = new List<Regex>();
        if (columns is null || columns.Count == 0)
        {
            return result;
        }

        foreach (string col in columns)
        {
            if (string.IsNullOrWhiteSpace(col))
            {
                continue;
            }

            string escaped = Regex.Escape(col.Trim());
            string pattern = $@"(?i)\b{escaped}\s*=\s*(?<value>'(?:''|[^'])*'|""(?:""""|[^""])*""|[^\s,;)]+)";
            result.Add(new Regex(pattern, RegexOptions.Compiled));
        }

        return result;
    }
}
