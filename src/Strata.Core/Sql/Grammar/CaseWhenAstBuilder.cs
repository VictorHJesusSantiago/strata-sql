using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Strata.Core.Sql.Grammar;

public sealed record CaseWhenBranch(string Condition, string Result);

public sealed record CaseExpressionNode(
    string? InputExpression,
    IReadOnlyList<CaseWhenBranch> Branches,
    string? ElseExpression)
{
    public bool IsSimple => !string.IsNullOrWhiteSpace(InputExpression);

    public bool HasElse => ElseExpression is not null;

    public string ToSql()
    {
        var sb = new StringBuilder("CASE");
        if (IsSimple)
        {
            sb.Append(' ').Append(InputExpression!.Trim());
        }

        foreach (CaseWhenBranch branch in Branches)
        {
            sb.Append(" WHEN ").Append(branch.Condition.Trim())
              .Append(" THEN ").Append(branch.Result.Trim());
        }

        if (HasElse)
        {
            sb.Append(" ELSE ").Append(ElseExpression!.Trim());
        }

        sb.Append(" END");
        return sb.ToString();
    }
}

public sealed class CaseWhenAstBuilder
{
    private readonly List<CaseWhenBranch> _branches = new();
    private string? _inputExpression;
    private string? _elseExpression;

    public CaseWhenAstBuilder WithInput(string inputExpression)
    {
        if (string.IsNullOrWhiteSpace(inputExpression))
        {
            throw new ArgumentException("Input expression cannot be blank.", nameof(inputExpression));
        }

        _inputExpression = inputExpression.Trim();
        return this;
    }

    public CaseWhenAstBuilder When(string condition, string result)
    {
        if (string.IsNullOrWhiteSpace(condition))
        {
            throw new ArgumentException("WHEN condition cannot be blank.", nameof(condition));
        }

        if (string.IsNullOrWhiteSpace(result))
        {
            throw new ArgumentException("THEN result cannot be blank.", nameof(result));
        }

        _branches.Add(new CaseWhenBranch(condition.Trim(), result.Trim()));
        return this;
    }

    public CaseWhenAstBuilder Else(string elseExpression)
    {
        if (string.IsNullOrWhiteSpace(elseExpression))
        {
            throw new ArgumentException("ELSE expression cannot be blank.", nameof(elseExpression));
        }

        _elseExpression = elseExpression.Trim();
        return this;
    }

    public CaseWhenAstBuilder Reset()
    {
        _branches.Clear();
        _inputExpression = null;
        _elseExpression = null;
        return this;
    }

    public CaseExpressionNode Build()
    {
        if (_branches.Count == 0)
        {
            throw new InvalidOperationException("CASE expression requires at least one WHEN branch.");
        }

        return new CaseExpressionNode(_inputExpression, _branches.ToList(), _elseExpression);
    }

    public static bool TryParse(string sql, out CaseExpressionNode? node)
    {
        node = null;
        if (string.IsNullOrWhiteSpace(sql))
        {
            return false;
        }

        try
        {
            node = Parse(sql);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    public static CaseExpressionNode Parse(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            throw new FormatException("CASE expression cannot be empty.");
        }

        string trimmed = sql.Trim();
        if (!MatchesKeywordAt(trimmed, 0, "CASE"))
        {
            throw new FormatException("Expression must start with CASE keyword.");
        }

        int endIdx = FindMatchingEnd(trimmed, 0);
        if (endIdx < 0)
        {
            throw new FormatException("CASE expression is missing matching END keyword.");
        }

        if (endIdx + 3 < trimmed.Length && trimmed[(endIdx + 3)..].Trim().Length > 0)
        {
            throw new FormatException("Unexpected trailing tokens after END keyword.");
        }

        string body = trimmed[4..endIdx].Trim();
        if (body.Length == 0)
        {
            throw new FormatException("CASE expression body cannot be empty.");
        }

        int firstWhen = FindTopLevelKeyword(body, "WHEN", 0);
        if (firstWhen < 0)
        {
            throw new FormatException("CASE expression must contain at least one WHEN clause.");
        }

        string? inputExpr = firstWhen == 0 ? null : body[..firstWhen].Trim();
        var branches = new List<CaseWhenBranch>();
        string? elseExpr = null;

        int cursor = firstWhen;
        while (cursor >= 0 && cursor < body.Length)
        {
            if (!MatchesKeywordAt(body, cursor, "WHEN"))
            {
                throw new FormatException("Expected WHEN keyword in CASE branch.");
            }

            int thenIdx = FindTopLevelKeyword(body, "THEN", cursor + 4);
            if (thenIdx < 0)
            {
                throw new FormatException("WHEN clause is missing matching THEN keyword.");
            }

            string cond = body[(cursor + 4)..thenIdx].Trim();
            if (cond.Length == 0)
            {
                throw new FormatException("WHEN condition cannot be empty.");
            }

            int nextWhen = FindTopLevelKeyword(body, "WHEN", thenIdx + 4);
            int nextElse = FindTopLevelKeyword(body, "ELSE", thenIdx + 4);

            int resultEnd;
            bool hitElse = false;
            if (nextWhen >= 0 && (nextElse < 0 || nextWhen < nextElse))
            {
                resultEnd = nextWhen;
            }
            else if (nextElse >= 0)
            {
                resultEnd = nextElse;
                hitElse = true;
            }
            else
            {
                resultEnd = body.Length;
            }

            string result = body[(thenIdx + 4)..resultEnd].Trim();
            if (result.Length == 0)
            {
                throw new FormatException("THEN result expression cannot be empty.");
            }

            branches.Add(new CaseWhenBranch(cond, result));
            if (hitElse)
            {
                elseExpr = body[(nextElse + 4)..].Trim();
                if (elseExpr.Length == 0)
                {
                    throw new FormatException("ELSE expression cannot be empty.");
                }

                break;
            }

            cursor = nextWhen;
        }

        return new CaseExpressionNode(inputExpr, branches, elseExpr);
    }

    public static IReadOnlyList<string> Validate(CaseExpressionNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        var issues = new List<string>();
        if (node.Branches.Count == 0)
        {
            issues.Add("CASE expression has no WHEN branches.");
            return issues;
        }

        var seenConditions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool sawAlwaysTrue = false;
        for (int i = 0; i < node.Branches.Count; i++)
        {
            CaseWhenBranch branch = node.Branches[i];
            if (string.IsNullOrWhiteSpace(branch.Condition))
            {
                issues.Add($"Branch {i + 1} has an empty WHEN condition.");
            }

            if (string.IsNullOrWhiteSpace(branch.Result))
            {
                issues.Add($"Branch {i + 1} has an empty THEN result.");
            }

            if (sawAlwaysTrue)
            {
                issues.Add($"Branch {i + 1} is unreachable after an unconditional TRUE branch.");
            }

            string normalized = NormalizeCondition(branch.Condition);
            if (!seenConditions.Add(normalized))
            {
                issues.Add($"Branch {i + 1} duplicates condition '{branch.Condition.Trim()}'.");
            }

            if (!node.IsSimple && (normalized == "TRUE" || normalized == "1=1"))
            {
                sawAlwaysTrue = true;
            }
        }

        return issues;
    }

    public static string? EvaluateSimple(CaseExpressionNode node, string inputValue, StringComparer? comparer = null)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (!node.IsSimple)
        {
            throw new InvalidOperationException("EvaluateSimple can only evaluate simple CASE expressions.");
        }

        StringComparer cmp = comparer ?? StringComparer.Ordinal;
        foreach (CaseWhenBranch branch in node.Branches)
        {
            if (cmp.Equals(branch.Condition.Trim(), inputValue))
            {
                return branch.Result;
            }
        }

        return node.ElseExpression;
    }

    private static string NormalizeCondition(string condition)
    {
        var sb = new StringBuilder(condition.Length);
        foreach (char c in condition)
        {
            if (!char.IsWhiteSpace(c))
            {
                sb.Append(char.ToUpperInvariant(c));
            }
        }

        return sb.ToString();
    }

    private static int FindMatchingEnd(string text, int caseStart)
    {
        int caseDepth = 0;
        int parenDepth = 0;
        bool inSingle = false;
        for (int i = caseStart; i < text.Length; i++)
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
                parenDepth++;
            }
            else if (c == ')')
            {
                parenDepth = Math.Max(0, parenDepth - 1);
            }
            else if (parenDepth == 0 && MatchesKeywordAt(text, i, "CASE"))
            {
                caseDepth++;
                i += 3;
            }
            else if (parenDepth == 0 && MatchesKeywordAt(text, i, "END"))
            {
                caseDepth--;
                if (caseDepth == 0)
                {
                    return i;
                }

                i += 2;
            }
        }

        return -1;
    }

    private static int FindTopLevelKeyword(string text, string keyword, int startIndex)
    {
        int caseDepth = 0;
        int parenDepth = 0;
        bool inSingle = false;
        for (int i = startIndex; i < text.Length; i++)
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
                parenDepth++;
            }
            else if (c == ')')
            {
                parenDepth = Math.Max(0, parenDepth - 1);
            }
            else if (parenDepth == 0)
            {
                if (caseDepth == 0 && MatchesKeywordAt(text, i, keyword))
                {
                    return i;
                }

                if (MatchesKeywordAt(text, i, "CASE"))
                {
                    caseDepth++;
                    i += 3;
                }
                else if (MatchesKeywordAt(text, i, "END") && caseDepth > 0)
                {
                    caseDepth--;
                    i += 2;
                }
            }
        }

        return -1;
    }

    private static bool MatchesKeywordAt(string text, int index, string keyword)
    {
        if (index + keyword.Length > text.Length)
        {
            return false;
        }

        if (index > 0 && IsIdentChar(text[index - 1]))
        {
            return false;
        }

        int end = index + keyword.Length;
        if (end < text.Length && IsIdentChar(text[end]))
        {
            return false;
        }

        return string.Compare(text, index, keyword, 0, keyword.Length, StringComparison.OrdinalIgnoreCase) == 0;
    }

    private static bool IsIdentChar(char c) => char.IsLetterOrDigit(c) || c == '_';
}
