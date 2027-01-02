using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Sql;

namespace Strata.Core.Sql.Ddl;

public enum ViewCheckOption
{
    None = 0,
    Local = 1,
    Cascaded = 2
}

public sealed record CreateViewStatement(
    string? SchemaName,
    string ViewName,
    bool OrReplace,
    bool IsTemporary,
    bool IsMaterialized,
    bool IsRecursive,
    bool IfNotExists,
    IReadOnlyList<string> ColumnNames,
    string QuerySql,
    ViewCheckOption CheckOption,
    bool WithNoData,
    IReadOnlyDictionary<string, string> StorageOptions);

public sealed class CreateViewStmtParser
{
    public CreateViewStatement Parse(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            throw new ArgumentException("CREATE VIEW statement cannot be null or whitespace.", nameof(sql));
        }

        List<SqlToken> tokens = new SqlLexer(sql).TokenizeAll().ToList();
        int index = 0;

        ExpectKeyword(tokens, ref index, "CREATE");

        bool orReplace = false;
        if (MatchKeyword(tokens, ref index, "OR"))
        {
            ExpectKeyword(tokens, ref index, "REPLACE");
            orReplace = true;
        }

        bool isTemporary = MatchKeyword(tokens, ref index, "TEMP") || MatchKeyword(tokens, ref index, "TEMPORARY");
        bool isRecursive = MatchKeyword(tokens, ref index, "RECURSIVE");
        bool isMaterialized = MatchKeyword(tokens, ref index, "MATERIALIZED");

        if (isMaterialized && orReplace)
        {
            throw new FormatException("CREATE OR REPLACE is not supported for MATERIALIZED VIEW.");
        }

        if (isMaterialized && isTemporary)
        {
            throw new FormatException("TEMPORARY is not supported for MATERIALIZED VIEW.");
        }

        ExpectKeyword(tokens, ref index, "VIEW");

        bool ifNotExists = false;
        if (MatchKeyword(tokens, ref index, "IF"))
        {
            ExpectKeyword(tokens, ref index, "NOT");
            ExpectKeyword(tokens, ref index, "EXISTS");
            ifNotExists = true;
        }

        (string? schemaName, string viewName) = ParseQualifiedName(tokens, ref index, "view name");

        List<string> columnNames = new();
        if (Current(tokens, index).Kind == SqlTokenKind.LeftParen)
        {
            columnNames = ParseColumnList(tokens, ref index);
        }

        Dictionary<string, string> storageOptions = new(StringComparer.OrdinalIgnoreCase);
        if (isMaterialized && MatchKeyword(tokens, ref index, "WITH"))
        {
            ParseStorageOptions(tokens, ref index, storageOptions);
        }

        ExpectKeyword(tokens, ref index, "AS");

        SqlToken queryStartTok = Current(tokens, index);
        if (!IsKeyword(queryStartTok, "SELECT") &&
            !IsKeyword(queryStartTok, "WITH") &&
            queryStartTok.Kind != SqlTokenKind.LeftParen)
        {
            throw new FormatException($"View query must start with SELECT, WITH, or '(', found '{queryStartTok.Lexeme}'.");
        }

        int queryStart = queryStartTok.Position;
        int queryEnd = FindTrailingWithClauseOrEnd(sql, tokens, ref index, out ViewCheckOption checkOption, out bool withNoData);

        if (isMaterialized && checkOption != ViewCheckOption.None)
        {
            throw new FormatException("WITH CHECK OPTION is not supported for MATERIALIZED VIEW.");
        }

        if (!isMaterialized && withNoData)
        {
            throw new FormatException("WITH NO DATA is only supported for MATERIALIZED VIEW.");
        }

        string querySql = sql[queryStart..Math.Min(queryEnd, sql.Length)].Trim();
        if (querySql.Length == 0)
        {
            throw new FormatException("CREATE VIEW query body cannot be empty.");
        }

        if (Current(tokens, index).Kind == SqlTokenKind.Semicolon)
        {
            index++;
        }

        if (Current(tokens, index).Kind != SqlTokenKind.Eof)
        {
            SqlToken unexpected = Current(tokens, index);
            throw new FormatException($"Unexpected token '{unexpected.Lexeme}' at position {unexpected.Position}.");
        }

        return new CreateViewStatement(
            schemaName,
            viewName,
            orReplace,
            isTemporary,
            isMaterialized,
            isRecursive,
            ifNotExists,
            columnNames,
            querySql,
            checkOption,
            withNoData,
            storageOptions);
    }

    private static int FindTrailingWithClauseOrEnd(
        string sql,
        List<SqlToken> tokens,
        ref int index,
        out ViewCheckOption checkOption,
        out bool withNoData)
    {
        checkOption = ViewCheckOption.None;
        withNoData = false;
        int depth = 0;

        while (Current(tokens, index).Kind != SqlTokenKind.Eof &&
               Current(tokens, index).Kind != SqlTokenKind.Semicolon)
        {
            SqlToken tok = Current(tokens, index);
            if (tok.Kind == SqlTokenKind.LeftParen)
            {
                depth++;
            }
            else if (tok.Kind == SqlTokenKind.RightParen)
            {
                depth = Math.Max(0, depth - 1);
            }
            else if (depth == 0 && IsKeyword(tok, "WITH") && IsTrailingViewOption(tokens, index))
            {
                int cutPos = tok.Position;
                index++;

                if (MatchKeyword(tokens, ref index, "NO"))
                {
                    ExpectKeyword(tokens, ref index, "DATA");
                    withNoData = true;
                }
                else if (MatchKeyword(tokens, ref index, "DATA"))
                {
                    withNoData = false;
                }
                else if (MatchKeyword(tokens, ref index, "LOCAL"))
                {
                    ExpectKeyword(tokens, ref index, "CHECK");
                    ExpectKeyword(tokens, ref index, "OPTION");
                    checkOption = ViewCheckOption.Local;
                }
                else if (MatchKeyword(tokens, ref index, "CASCADED"))
                {
                    ExpectKeyword(tokens, ref index, "CHECK");
                    ExpectKeyword(tokens, ref index, "OPTION");
                    checkOption = ViewCheckOption.Cascaded;
                }
                else
                {
                    ExpectKeyword(tokens, ref index, "CHECK");
                    ExpectKeyword(tokens, ref index, "OPTION");
                    checkOption = ViewCheckOption.Cascaded;
                }

                return cutPos;
            }

            index++;
        }

        return Current(tokens, index).Kind == SqlTokenKind.Eof
            ? sql.Length
            : Current(tokens, index).Position;
    }

    private static bool IsTrailingViewOption(List<SqlToken> tokens, int withIndex)
    {
        SqlToken next = Current(tokens, withIndex + 1);
        return IsKeyword(next, "CHECK") ||
               IsKeyword(next, "LOCAL") ||
               IsKeyword(next, "CASCADED") ||
               IsKeyword(next, "NO") ||
               IsKeyword(next, "DATA");
    }

    private static List<string> ParseColumnList(List<SqlToken> tokens, ref int index)
    {
        ExpectKind(tokens, ref index, SqlTokenKind.LeftParen, "'('");
        List<string> columns = new();
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        while (true)
        {
            SqlToken col = ExpectIdentifierOrKeyword(tokens, ref index, "view column name");
            if (!seen.Add(col.Lexeme))
            {
                throw new FormatException($"Duplicate view column name '{col.Lexeme}'.");
            }

            columns.Add(col.Lexeme);
            if (Current(tokens, index).Kind == SqlTokenKind.Comma)
            {
                index++;
                continue;
            }

            ExpectKind(tokens, ref index, SqlTokenKind.RightParen, "')'");
            break;
        }

        return columns;
    }

    private static void ParseStorageOptions(
        List<SqlToken> tokens,
        ref int index,
        Dictionary<string, string> target)
    {
        ExpectKind(tokens, ref index, SqlTokenKind.LeftParen, "'('");
        while (true)
        {
            SqlToken key = ExpectIdentifierOrKeyword(tokens, ref index, "storage option key");
            ExpectKind(tokens, ref index, SqlTokenKind.Equal, "'='");
            SqlToken value = Current(tokens, index);
            if (value.Kind is not (SqlTokenKind.Identifier or SqlTokenKind.Keyword or
                SqlTokenKind.IntegerLiteral or SqlTokenKind.RealLiteral or SqlTokenKind.StringLiteral))
            {
                throw new FormatException($"Invalid storage option value '{value.Lexeme}'.");
            }

            target[key.Lexeme] = value.Lexeme;
            index++;

            if (Current(tokens, index).Kind == SqlTokenKind.Comma)
            {
                index++;
                continue;
            }

            ExpectKind(tokens, ref index, SqlTokenKind.RightParen, "')'");
            break;
        }
    }

    private static (string? Schema, string Name) ParseQualifiedName(List<SqlToken> tokens, ref int index, string label)
    {
        SqlToken first = ExpectIdentifierOrKeyword(tokens, ref index, label);
        if (Current(tokens, index).Kind == SqlTokenKind.Dot)
        {
            index++;
            SqlToken second = ExpectIdentifierOrKeyword(tokens, ref index, label);
            return (first.Lexeme, second.Lexeme);
        }

        return (null, first.Lexeme);
    }

    private static SqlToken Current(List<SqlToken> tokens, int index)
    {
        return index < tokens.Count ? tokens[index] : tokens[^1];
    }

    private static bool IsKeyword(SqlToken token, string keyword)
    {
        return token.Kind is SqlTokenKind.Keyword or SqlTokenKind.Identifier &&
               string.Equals(token.Lexeme, keyword, StringComparison.OrdinalIgnoreCase);
    }

    private static bool MatchKeyword(List<SqlToken> tokens, ref int index, string keyword)
    {
        if (IsKeyword(Current(tokens, index), keyword))
        {
            index++;
            return true;
        }

        return false;
    }

    private static void ExpectKeyword(List<SqlToken> tokens, ref int index, string keyword)
    {
        SqlToken tok = Current(tokens, index);
        if (!IsKeyword(tok, keyword))
        {
            throw new FormatException($"Expected keyword '{keyword}' but found '{tok.Lexeme}' at position {tok.Position}.");
        }

        index++;
    }

    private static void ExpectKind(List<SqlToken> tokens, ref int index, SqlTokenKind kind, string expected)
    {
        SqlToken tok = Current(tokens, index);
        if (tok.Kind != kind)
        {
            throw new FormatException($"Expected {expected} but found '{tok.Lexeme}' at position {tok.Position}.");
        }

        index++;
    }

    private static SqlToken ExpectIdentifierOrKeyword(List<SqlToken> tokens, ref int index, string label)
    {
        SqlToken tok = Current(tokens, index);
        if (tok.Kind is not (SqlTokenKind.Identifier or SqlTokenKind.Keyword))
        {
            throw new FormatException($"Expected {label} but found '{tok.Lexeme}' at position {tok.Position}.");
        }

        index++;
        return tok;
    }
}
