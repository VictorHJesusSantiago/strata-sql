using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Strata.Core.Sql.Prepared;

public sealed record SqlFormatOptions(
    int IndentSize = 2,
    bool UppercaseKeywords = true,
    bool NewlineBeforeAndOr = true,
    int MaxInlineColumns = 3,
    bool TrailingSemicolon = false);

public sealed class SqlFormattingPrettyPrinter
{
    private enum TokenKind
    {
        Word,
        StringLiteral,
        QuotedIdentifier,
        Number,
        Symbol,
        Comma,
        OpenParen,
        CloseParen,
        Semicolon,
        Comment
    }

    private readonly record struct Token(TokenKind Kind, string Value);

    private static readonly HashSet<string> Keywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "SELECT", "DISTINCT", "FROM", "WHERE", "GROUP", "BY", "HAVING", "ORDER", "ASC", "DESC",
        "LIMIT", "OFFSET", "UNION", "ALL", "INTERSECT", "EXCEPT", "INSERT", "INTO", "VALUES",
        "UPDATE", "SET", "DELETE", "JOIN", "INNER", "LEFT", "RIGHT", "FULL", "OUTER", "CROSS",
        "ON", "AS", "AND", "OR", "NOT", "NULL", "IS", "IN", "EXISTS", "BETWEEN", "LIKE", "CASE",
        "WHEN", "THEN", "ELSE", "END", "RETURNING", "CONFLICT", "DO", "NOTHING", "TRUE", "FALSE",
        "CREATE", "TABLE", "ALTER", "DROP", "PRIMARY", "KEY", "FOREIGN", "REFERENCES", "UNIQUE",
        "DEFAULT", "CHECK", "CONSTRAINT", "INDEX", "WITH", "RECURSIVE", "CAST"
    };

    private static readonly HashSet<string> MajorClauses = new(StringComparer.OrdinalIgnoreCase)
    {
        "SELECT", "FROM", "WHERE", "HAVING", "LIMIT", "OFFSET", "VALUES", "SET", "RETURNING",
        "UNION", "INTERSECT", "EXCEPT"
    };

    private static readonly HashSet<string> JoinModifiers = new(StringComparer.OrdinalIgnoreCase)
    {
        "INNER", "LEFT", "RIGHT", "FULL", "CROSS"
    };

    private readonly SqlFormatOptions _options;

    public SqlFormattingPrettyPrinter(SqlFormatOptions? options = null)
    {
        _options = options ?? new SqlFormatOptions();
        if (_options.IndentSize < 1 || _options.IndentSize > 8)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "IndentSize must be between 1 and 8.");
        }
    }

    public string Format(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            throw new ArgumentException("SQL text cannot be null or empty.", nameof(sql));
        }

        List<Token> tokens = Tokenize(sql).Where(t => t.Kind != TokenKind.Comment).ToList();
        if (tokens.Count == 0)
        {
            return string.Empty;
        }

        StringBuilder sb = new(sql.Length + 64);
        int indentLevel = 0;
        Stack<int> subqueryIndents = new();
        bool inSelectList = false;
        int selectColumns = CountTopLevelSelectColumns(tokens, 0);

        for (int i = 0; i < tokens.Count; i++)
        {
            Token token = tokens[i];
            Token? prev = i > 0 ? tokens[i - 1] : null;
            Token? next = i + 1 < tokens.Count ? tokens[i + 1] : null;
            string rendered = token.Kind == TokenKind.Word && _options.UppercaseKeywords && Keywords.Contains(token.Value)
                ? token.Value.ToUpperInvariant()
                : token.Value;

            if (token.Kind == TokenKind.Word && IsMajorStart(token.Value, prev, next))
            {
                if (sb.Length > 0)
                {
                    AppendNewlineAndIndent(sb, indentLevel);
                }

                sb.Append(rendered);
                if (token.Value.Equals("SELECT", StringComparison.OrdinalIgnoreCase))
                {
                    inSelectList = true;
                    selectColumns = CountTopLevelSelectColumns(tokens, i);
                }
                else
                {
                    inSelectList = false;
                }
                continue;
            }

            if (token.Kind == TokenKind.Word && _options.NewlineBeforeAndOr &&
                (token.Value.Equals("AND", StringComparison.OrdinalIgnoreCase) ||
                 token.Value.Equals("OR", StringComparison.OrdinalIgnoreCase)) &&
                !inSelectList)
            {
                AppendNewlineAndIndent(sb, indentLevel + 1);
                sb.Append(rendered);
                continue;
            }

            if (token.Kind == TokenKind.Comma)
            {
                sb.Append(',');
                if (inSelectList && selectColumns > _options.MaxInlineColumns)
                {
                    AppendNewlineAndIndent(sb, indentLevel + 1);
                }
                continue;
            }

            if (token.Kind == TokenKind.OpenParen)
            {
                if (NeedsLeadingSpace(prev, token))
                {
                    sb.Append(' ');
                }

                sb.Append('(');
                if (next.HasValue && next.Value.Kind == TokenKind.Word &&
                    next.Value.Value.Equals("SELECT", StringComparison.OrdinalIgnoreCase))
                {
                    subqueryIndents.Push(indentLevel);
                    indentLevel++;
                    AppendNewlineAndIndent(sb, indentLevel);
                }
                continue;
            }

            if (token.Kind == TokenKind.CloseParen)
            {
                if (subqueryIndents.Count > 0 && subqueryIndents.Peek() == indentLevel - 1)
                {
                    indentLevel = subqueryIndents.Pop();
                    AppendNewlineAndIndent(sb, indentLevel);
                }

                sb.Append(')');
                continue;
            }

            if (token.Kind == TokenKind.Semicolon)
            {
                sb.Append(';');
                if (i + 1 < tokens.Count)
                {
                    AppendNewlineAndIndent(sb, 0);
                    indentLevel = 0;
                }
                continue;
            }

            bool skipLeadingSpace = prev.HasValue && prev.Value.Kind == TokenKind.Comma &&
                                    inSelectList && selectColumns > _options.MaxInlineColumns;
            if (!skipLeadingSpace && NeedsLeadingSpace(prev, token))
            {
                sb.Append(' ');
            }

            sb.Append(rendered);
        }

        string output = sb.ToString().Trim();
        if (_options.TrailingSemicolon && !output.EndsWith(';'))
        {
            output += ";";
        }

        return output;
    }

    public string Minify(string sql)
    {
        return PreparedStatementCache.NormalizeSql(sql);
    }

    public static bool HasBalancedParentheses(string sql)
    {
        if (string.IsNullOrEmpty(sql))
        {
            return true;
        }

        int depth = 0;
        foreach (Token token in Tokenize(sql))
        {
            if (token.Kind == TokenKind.OpenParen)
            {
                depth++;
            }
            else if (token.Kind == TokenKind.CloseParen)
            {
                depth--;
                if (depth < 0)
                {
                    return false;
                }
            }
        }

        return depth == 0;
    }

    private void AppendNewlineAndIndent(StringBuilder sb, int level)
    {
        sb.Append('\n');
        sb.Append(' ', Math.Max(0, level) * _options.IndentSize);
    }

    private static bool IsMajorStart(string word, Token? prev, Token? next)
    {
        if (MajorClauses.Contains(word))
        {
            if (word.Equals("SELECT", StringComparison.OrdinalIgnoreCase) &&
                prev.HasValue && prev.Value.Kind == TokenKind.OpenParen)
            {
                return false;
            }

            if (word.Equals("SELECT", StringComparison.OrdinalIgnoreCase) &&
                prev.HasValue && prev.Value.Kind == TokenKind.Word &&
                (prev.Value.Value.Equals("UNION", StringComparison.OrdinalIgnoreCase) ||
                 prev.Value.Value.Equals("ALL", StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }

            return true;
        }

        if (word.Equals("GROUP", StringComparison.OrdinalIgnoreCase) ||
            word.Equals("ORDER", StringComparison.OrdinalIgnoreCase))
        {
            return next.HasValue && next.Value.Value.Equals("BY", StringComparison.OrdinalIgnoreCase);
        }

        if (JoinModifiers.Contains(word))
        {
            return next.HasValue &&
                   (next.Value.Value.Equals("JOIN", StringComparison.OrdinalIgnoreCase) ||
                    next.Value.Value.Equals("OUTER", StringComparison.OrdinalIgnoreCase));
        }

        if (word.Equals("JOIN", StringComparison.OrdinalIgnoreCase))
        {
            return !prev.HasValue || !(JoinModifiers.Contains(prev.Value.Value) ||
                                       prev.Value.Value.Equals("OUTER", StringComparison.OrdinalIgnoreCase));
        }

        return false;
    }

    private static bool NeedsLeadingSpace(Token? prev, Token current)
    {
        if (!prev.HasValue)
        {
            return false;
        }

        if (prev.Value.Kind is TokenKind.OpenParen or TokenKind.Semicolon)
        {
            return false;
        }

        if (current.Kind is TokenKind.Comma or TokenKind.CloseParen or TokenKind.Semicolon)
        {
            return false;
        }

        if (current.Kind == TokenKind.OpenParen && prev.Value.Kind == TokenKind.Word &&
            !Keywords.Contains(prev.Value.Value))
        {
            return false;
        }

        return true;
    }

    private static int CountTopLevelSelectColumns(List<Token> tokens, int selectIndex)
    {
        int depth = 0;
        int commas = 0;
        for (int i = selectIndex + 1; i < tokens.Count; i++)
        {
            Token t = tokens[i];
            if (t.Kind == TokenKind.OpenParen)
            {
                depth++;
            }
            else if (t.Kind == TokenKind.CloseParen)
            {
                depth--;
            }
            else if (depth == 0)
            {
                if (t.Kind == TokenKind.Comma)
                {
                    commas++;
                }
                else if (t.Kind == TokenKind.Word && t.Value.Equals("FROM", StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }
            }
        }

        return commas + 1;
    }

    private static List<Token> Tokenize(string sql)
    {
        List<Token> tokens = new();
        for (int i = 0; i < sql.Length; i++)
        {
            char c = sql[i];
            char next = i + 1 < sql.Length ? sql[i + 1] : '\0';

            if (char.IsWhiteSpace(c))
            {
                continue;
            }

            if (c == '-' && next == '-')
            {
                int start = i;
                while (i < sql.Length && sql[i] != '\n')
                {
                    i++;
                }
                tokens.Add(new Token(TokenKind.Comment, sql[start..i]));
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
                tokens.Add(new Token(TokenKind.Comment, sql[start..end]));
                i = end - 1;
                continue;
            }

            if (c == '\'')
            {
                int start = i++;
                while (i < sql.Length)
                {
                    if (sql[i] == '\'' && i + 1 < sql.Length && sql[i + 1] == '\'')
                    {
                        i += 2;
                        continue;
                    }
                    if (sql[i] == '\'')
                    {
                        i++;
                        break;
                    }
                    i++;
                }
                tokens.Add(new Token(TokenKind.StringLiteral, sql[start..i]));
                i--;
                continue;
            }

            if (c == '"')
            {
                int start = i++;
                while (i < sql.Length)
                {
                    if (sql[i] == '"' && i + 1 < sql.Length && sql[i + 1] == '"')
                    {
                        i += 2;
                        continue;
                    }
                    if (sql[i] == '"')
                    {
                        i++;
                        break;
                    }
                    i++;
                }
                tokens.Add(new Token(TokenKind.QuotedIdentifier, sql[start..i]));
                i--;
                continue;
            }

            if (c == ',')
            {
                tokens.Add(new Token(TokenKind.Comma, ","));
            }
            else if (c == '(')
            {
                tokens.Add(new Token(TokenKind.OpenParen, "("));
            }
            else if (c == ')')
            {
                tokens.Add(new Token(TokenKind.CloseParen, ")"));
            }
            else if (c == ';')
            {
                tokens.Add(new Token(TokenKind.Semicolon, ";"));
            }
            else if (char.IsDigit(c))
            {
                int start = i;
                while (i < sql.Length && (char.IsDigit(sql[i]) || sql[i] == '.'))
                {
                    i++;
                }
                tokens.Add(new Token(TokenKind.Number, sql[start..i]));
                i--;
            }
            else if (char.IsLetter(c) || c is '_' or '@' or ':' or '$' or '?')
            {
                int start = i;
                i++;
                while (i < sql.Length && (char.IsLetterOrDigit(sql[i]) || sql[i] is '_' or '.'))
                {
                    i++;
                }
                tokens.Add(new Token(TokenKind.Word, sql[start..i]));
                i--;
            }
            else if ((c is '<' or '>' or '!' or '=' or '|' or ':') && next is '=' or '>' or '|' or ':')
            {
                tokens.Add(new Token(TokenKind.Symbol, sql.Substring(i, 2)));
                i++;
            }
            else
            {
                tokens.Add(new Token(TokenKind.Symbol, c.ToString()));
            }
        }

        return tokens;
    }
}
