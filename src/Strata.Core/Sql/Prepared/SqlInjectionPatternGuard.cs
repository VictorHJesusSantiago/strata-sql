using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Strata.Core.Sql.Prepared;

public enum InjectionRiskLevel
{
    None = 0,
    Low = 1,
    Medium = 2,
    High = 3,
    Critical = 4
}

public sealed record InjectionFinding(
    string RuleId,
    string Description,
    InjectionRiskLevel RiskLevel,
    int Position,
    string Snippet);

public sealed record InjectionScanResult(
    bool IsSafe,
    InjectionRiskLevel HighestRisk,
    int RiskScore,
    IReadOnlyList<InjectionFinding> Findings);

public sealed record SqlInjectionGuardOptions(
    bool AllowStackedQueries = false,
    bool AllowUnionSelect = false,
    bool AllowComments = false,
    int MaxRiskScore = 15);

public sealed class SqlInjectionPatternGuard
{
    private static readonly Regex StackedDangerousRegex = new(
        @";\s*(DROP|DELETE|ALTER|TRUNCATE|EXEC|EXECUTE|SHUTDOWN|GRANT|REVOKE|CREATE|INSERT|UPDATE)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TautologyRegex = new(
        @"\b(OR|AND)\s+(?:(?:1\s*=\s*1|0\s*=\s*0|TRUE)\b|'([^']*)'\s*=\s*'\2(?:'|$|\s|--|/\*))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex UnionSelectRegex = new(
        @"\bUNION(\s+ALL)?\s+SELECT\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DangerousRoutineRegex = new(
        @"\b(xp_cmdshell|sp_executesql|LOAD_FILE|INTO\s+OUTFILE|INTO\s+DUMPFILE|SLEEP\s*\(|BENCHMARK\s*\(|WAITFOR\s+DELAY|PG_SLEEP\s*\()",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HexEvasionRegex = new(
        @"\b0x[0-9a-fA-F]{8,}\b",
        RegexOptions.Compiled);

    private static readonly Regex CharObfuscationRegex = new(
        @"\bCHAR\s*\(\s*\d+\s*(,\s*\d+\s*){2,}\)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly SqlInjectionGuardOptions _options;

    public SqlInjectionPatternGuard(SqlInjectionGuardOptions? options = null)
    {
        _options = options ?? new SqlInjectionGuardOptions();
    }

    public InjectionScanResult Scan(string sql)
    {
        if (string.IsNullOrEmpty(sql))
        {
            return new InjectionScanResult(true, InjectionRiskLevel.None, 0, Array.Empty<InjectionFinding>());
        }

        List<InjectionFinding> findings = new();
        string codeOnly = StripLiteralsPreserveLength(sql);

        if (!_options.AllowComments)
        {
            CheckComments(sql, findings);
        }

        if (!_options.AllowStackedQueries)
        {
            AddRegexFindings(codeOnly, StackedDangerousRegex, "SQLI-STACKED",
                "Stacked query with potentially destructive statement detected.",
                InjectionRiskLevel.Critical, findings);
        }

        AddRegexFindings(codeOnly, TautologyRegex, "SQLI-TAUTOLOGY",
            "Tautology predicate detected (e.g., OR 1=1).",
            InjectionRiskLevel.High, findings);

        if (!_options.AllowUnionSelect)
        {
            AddRegexFindings(codeOnly, UnionSelectRegex, "SQLI-UNION-SELECT",
                "UNION SELECT clause detected.",
                InjectionRiskLevel.High, findings);
        }

        AddRegexFindings(codeOnly, DangerousRoutineRegex, "SQLI-DANGEROUS-ROUTINE",
            "Dangerous routine, file access, or time-delay function detected.",
            InjectionRiskLevel.Critical, findings);

        AddRegexFindings(codeOnly, HexEvasionRegex, "SQLI-HEX-EVASION",
            "Long hexadecimal literal detected, possible encoding evasion.",
            InjectionRiskLevel.Medium, findings);

        AddRegexFindings(codeOnly, CharObfuscationRegex, "SQLI-CHAR-OBFUSCATION",
            "Multi-argument CHAR() obfuscation sequence detected.",
            InjectionRiskLevel.Medium, findings);

        return BuildResult(findings);
    }

    public InjectionScanResult ScanInputValue(string parameterName, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return new InjectionScanResult(true, InjectionRiskLevel.None, 0, Array.Empty<InjectionFinding>());
        }

        List<InjectionFinding> findings = new();
        string label = string.IsNullOrWhiteSpace(parameterName) ? "input" : parameterName.Trim();

        if (value.Contains('\0'))
        {
            findings.Add(new InjectionFinding("SQLI-NULL-BYTE",
                $"Parameter '{label}' contains a null byte.",
                InjectionRiskLevel.High, value.IndexOf('\0'), "\\0"));
        }

        if (value.Contains("'--", StringComparison.Ordinal) ||
            value.Contains("'/*", StringComparison.Ordinal) ||
            value.Contains("\"--", StringComparison.Ordinal))
        {
            findings.Add(new InjectionFinding("SQLI-COMMENT-TRUNC",
                $"Parameter '{label}' contains quote-comment truncation sequence.",
                InjectionRiskLevel.Critical, 0, ExtractSnippet(value, 0, 32)));
        }

        AddRegexFindings(value, StackedDangerousRegex, "SQLI-INPUT-STACKED",
            $"Parameter '{label}' contains stacked SQL command.",
            InjectionRiskLevel.Critical, findings);

        AddRegexFindings(value, TautologyRegex, "SQLI-INPUT-TAUTOLOGY",
            $"Parameter '{label}' contains tautology payload.",
            InjectionRiskLevel.High, findings);

        AddRegexFindings(value, UnionSelectRegex, "SQLI-INPUT-UNION",
            $"Parameter '{label}' contains UNION SELECT payload.",
            InjectionRiskLevel.High, findings);

        AddRegexFindings(value, DangerousRoutineRegex, "SQLI-INPUT-ROUTINE",
            $"Parameter '{label}' contains dangerous SQL function call.",
            InjectionRiskLevel.Critical, findings);

        return BuildResult(findings);
    }

    public void AssertSafe(string sql, InjectionRiskLevel maxAllowedRisk = InjectionRiskLevel.Low)
    {
        InjectionScanResult result = Scan(sql);
        if (result.HighestRisk > maxAllowedRisk || result.RiskScore > _options.MaxRiskScore)
        {
            string rules = string.Join(", ", result.Findings.Select(f => f.RuleId).Distinct());
            throw new InvalidOperationException(
                $"SQL blocked by injection guard (risk={result.HighestRisk}, score={result.RiskScore}, rules=[{rules}]).");
        }
    }

    private static void CheckComments(string sql, List<InjectionFinding> findings)
    {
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
                    findings.Add(new InjectionFinding("SQLI-COMMENT-LINE",
                        "Inline line comment '--' detected.",
                        InjectionRiskLevel.Medium, i, ExtractSnippet(sql, i, 24)));
                    while (i < sql.Length && sql[i] != '\n')
                    {
                        i++;
                    }
                    continue;
                }

                if (c == '/' && next == '*')
                {
                    findings.Add(new InjectionFinding("SQLI-COMMENT-BLOCK",
                        "Block comment '/* ... */' detected.",
                        InjectionRiskLevel.Medium, i, ExtractSnippet(sql, i, 24)));
                    i += 2;
                    while (i + 1 < sql.Length && !(sql[i] == '*' && sql[i + 1] == '/'))
                    {
                        i++;
                    }
                    i++;
                    continue;
                }
            }

            if (c == '\'' && !inDouble)
            {
                if (inSingle && next == '\'')
                {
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
                    i++;
                }
                else
                {
                    inDouble = !inDouble;
                }
            }
        }
    }

    private static string StripLiteralsPreserveLength(string sql)
    {
        StringBuilder sb = new(sql.Length);
        bool inSingle = false;
        bool inDouble = false;

        for (int i = 0; i < sql.Length; i++)
        {
            char c = sql[i];
            char next = i + 1 < sql.Length ? sql[i + 1] : '\0';

            if (c == '\'' && !inDouble)
            {
                if (inSingle && next == '\'')
                {
                    sb.Append("  ");
                    i++;
                    continue;
                }

                inSingle = !inSingle;
                sb.Append('\'');
                continue;
            }

            if (c == '"' && !inSingle)
            {
                if (inDouble && next == '"')
                {
                    sb.Append("  ");
                    i++;
                    continue;
                }

                inDouble = !inDouble;
                sb.Append('"');
                continue;
            }

            sb.Append(inSingle ? ' ' : c);
        }

        return sb.ToString();
    }

    private static void AddRegexFindings(
        string text,
        Regex regex,
        string ruleId,
        string description,
        InjectionRiskLevel level,
        List<InjectionFinding> findings)
    {
        foreach (Match match in regex.Matches(text))
        {
            findings.Add(new InjectionFinding(
                ruleId,
                description,
                level,
                match.Index,
                ExtractSnippet(text, match.Index, match.Length)));
        }
    }

    private InjectionScanResult BuildResult(List<InjectionFinding> findings)
    {
        if (findings.Count == 0)
        {
            return new InjectionScanResult(true, InjectionRiskLevel.None, 0, Array.Empty<InjectionFinding>());
        }

        int score = findings.Sum(f => f.RiskLevel switch
        {
            InjectionRiskLevel.Low => 10,
            InjectionRiskLevel.Medium => 20,
            InjectionRiskLevel.High => 40,
            InjectionRiskLevel.Critical => 60,
            _ => 0
        });

        InjectionRiskLevel highest = findings.Max(f => f.RiskLevel);
        bool isSafe = highest < InjectionRiskLevel.High && score <= _options.MaxRiskScore;
        return new InjectionScanResult(isSafe, highest, score, findings);
    }

    private static string ExtractSnippet(string text, int start, int length)
    {
        int clampedStart = Math.Max(0, Math.Min(start, text.Length));
        int clampedLength = Math.Max(0, Math.Min(Math.Max(length, 16), text.Length - clampedStart));
        return text.Substring(clampedStart, clampedLength).Replace('\n', ' ').Replace('\r', ' ');
    }
}
