using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Sql;

namespace Strata.Core.Sql.Ddl;

public enum IndexSortDirection
{
    Asc = 0,
    Desc = 1
}

public enum IndexNullsOrdering
{
    Default = 0,
    First = 1,
    Last = 2
}

public sealed record IndexKeyColumn(
    string Expression,
    IndexSortDirection Direction,
    IndexNullsOrdering NullsOrdering,
    string? Collation);

public sealed record CreateIndexStatement(
    string? SchemaName,
    string IndexName,
    string? TableSchema,
    string TableName,
    bool IsUnique,
    bool IfNotExists,
    bool Concurrently,
    string? UsingMethod,
    IReadOnlyList<IndexKeyColumn> KeyColumns,
    IReadOnlyList<string> IncludeColumns,
    string? WherePredicate,
    IReadOnlyDictionary<string, string> StorageOptions);

public sealed class CreateIndexStmtParser
{
    public CreateIndexStatement Parse(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            throw new ArgumentException("CREATE INDEX statement cannot be null or whitespace.", nameof(sql));
        }

        List<SqlToken> tokens = new SqlLexer(sql).TokenizeAll().ToList();
        int index = 0;

        ExpectKeyword(tokens, ref index, "CREATE");
        bool isUnique = MatchKeyword(tokens, ref index, "UNIQUE");
        ExpectKeyword(tokens, ref index, "INDEX");
        bool concurrently = MatchKeyword(tokens, ref index, "CONCURRENTLY");

        bool ifNotExists = false;
        if (MatchKeyword(tokens, ref index, "IF"))
        {
            ExpectKeyword(tokens, ref index, "NOT");
            ExpectKeyword(tokens, ref index, "EXISTS");
            ifNotExists = true;
        }

        (string? indexSchema, string indexName) = ParseQualifiedName(tokens, ref index, "index name");
        ExpectKeyword(tokens, ref index, "ON");
        (string? tableSchema, string tableName) = ParseQualifiedName(tokens, ref index, "table name");

        string? usingMethod = null;
        if (MatchKeyword(tokens, ref index, "USING"))
        {
            SqlToken methodToken = ExpectIdentifierOrKeyword(tokens, ref index, "index access method");
            usingMethod = methodToken.Lexeme;
        }

        List<IndexKeyColumn> keyColumns = ParseKeyColumns(sql, tokens, ref index);
        if (keyColumns.Count == 0)
        {
            throw new FormatException("CREATE INDEX requires at least one key column or expression.");
        }

        List<string> includeColumns = new();
        if (MatchKeyword(tokens, ref index, "INCLUDE"))
        {
            includeColumns = ParseIncludeColumns(tokens, ref index);
        }

        Dictionary<string, string> storageOptions = new(StringComparer.OrdinalIgnoreCase);
        if (MatchKeyword(tokens, ref index, "WITH"))
        {
            ParseStorageOptions(tokens, ref index, storageOptions);
        }

        string? wherePredicate = null;
        if (MatchKeyword(tokens, ref index, "WHERE"))
        {
            int predicateStart = Current(tokens, index).Position;
            while (Current(tokens, index).Kind != SqlTokenKind.Eof &&
                   Current(tokens, index).Kind != SqlTokenKind.Semicolon)
            {
                index++;
            }

            int predicateEnd = Current(tokens, index).Kind == SqlTokenKind.Eof
                ? sql.Length
                : Current(tokens, index).Position;
            wherePredicate = sql[predicateStart..predicateEnd].Trim();
            if (wherePredicate.Length == 0)
            {
                throw new FormatException("WHERE clause in CREATE INDEX cannot be empty.");
            }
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

        return new CreateIndexStatement(
            indexSchema,
            indexName,
            tableSchema,
            tableName,
            isUnique,
            ifNotExists,
            concurrently,
            usingMethod,
            keyColumns,
            includeColumns,
            wherePredicate,
            storageOptions);
    }

    private static List<IndexKeyColumn> ParseKeyColumns(string sql, List<SqlToken> tokens, ref int index)
    {
        ExpectKind(tokens, ref index, SqlTokenKind.LeftParen, "'('");
        List<IndexKeyColumn> columns = new();
        if (Current(tokens, index).Kind == SqlTokenKind.RightParen)
        {
            index++;
            return columns;
        }

        while (true)
        {
            int exprStart = Current(tokens, index).Position;
            int exprEnd = exprStart;
            int parenDepth = 0;

            while (Current(tokens, index).Kind != SqlTokenKind.Eof)
            {
                SqlToken tok = Current(tokens, index);
                if (tok.Kind == SqlTokenKind.LeftParen)
                {
                    parenDepth++;
                }
                else if (tok.Kind == SqlTokenKind.RightParen)
                {
                    if (parenDepth == 0)
                    {
                        break;
                    }
                    parenDepth--;
                }
                else if (parenDepth == 0 &&
                         (tok.Kind == SqlTokenKind.Comma ||
                          IsKeyword(tok, "COLLATE") ||
                          IsKeyword(tok, "ASC") ||
                          IsKeyword(tok, "DESC") ||
                          IsKeyword(tok, "NULLS")))
                {
                    break;
                }

                exprEnd = tok.Position + GetTokenRawLength(tok);
                index++;
            }

            if (parenDepth != 0)
            {
                throw new FormatException("Unbalanced parentheses in CREATE INDEX key expression.");
            }

            string expression = sql[exprStart..Math.Min(exprEnd, sql.Length)].Trim();
            if (expression.Length == 0)
            {
                throw new FormatException($"Empty key column expression at position {exprStart}.");
            }

            string? collation = null;
            if (MatchKeyword(tokens, ref index, "COLLATE"))
            {
                collation = ExpectIdentifierOrKeyword(tokens, ref index, "collation name").Lexeme;
            }

            IndexSortDirection direction = IndexSortDirection.Asc;
            if (MatchKeyword(tokens, ref index, "DESC"))
            {
                direction = IndexSortDirection.Desc;
            }
            else
            {
                MatchKeyword(tokens, ref index, "ASC");
            }

            IndexNullsOrdering nullsOrdering = IndexNullsOrdering.Default;
            if (MatchKeyword(tokens, ref index, "NULLS"))
            {
                if (MatchKeyword(tokens, ref index, "FIRST"))
                {
                    nullsOrdering = IndexNullsOrdering.First;
                }
                else if (MatchKeyword(tokens, ref index, "LAST"))
                {
                    nullsOrdering = IndexNullsOrdering.Last;
                }
                else
                {
                    SqlToken bad = Current(tokens, index);
                    throw new FormatException($"Expected FIRST or LAST after NULLS at position {bad.Position}.");
                }
            }

            columns.Add(new IndexKeyColumn(expression, direction, nullsOrdering, collation));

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

    private static List<string> ParseIncludeColumns(List<SqlToken> tokens, ref int index)
    {
        ExpectKind(tokens, ref index, SqlTokenKind.LeftParen, "'('");
        List<string> cols = new();
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        while (true)
        {
            SqlToken colToken = ExpectIdentifierOrKeyword(tokens, ref index, "INCLUDE column name");
            if (!seen.Add(colToken.Lexeme))
            {
                throw new FormatException($"Duplicate INCLUDE column '{colToken.Lexeme}'.");
            }

            cols.Add(colToken.Lexeme);
            if (Current(tokens, index).Kind == SqlTokenKind.Comma)
            {
                index++;
                continue;
            }

            ExpectKind(tokens, ref index, SqlTokenKind.RightParen, "')'");
            break;
        }

        return cols;
    }

    private static void ParseStorageOptions(
        List<SqlToken> tokens,
        ref int index,
        Dictionary<string, string> target)
    {
        ExpectKind(tokens, ref index, SqlTokenKind.LeftParen, "'('");
        while (true)
        {
            SqlToken keyTok = ExpectIdentifierOrKeyword(tokens, ref index, "storage option name");
            if (target.ContainsKey(keyTok.Lexeme))
            {
                throw new FormatException($"Duplicate storage option '{keyTok.Lexeme}'.");
            }

            ExpectKind(tokens, ref index, SqlTokenKind.Equal, "'='");
            SqlToken valTok = Current(tokens, index);
            if (valTok.Kind is not (SqlTokenKind.Identifier or SqlTokenKind.Keyword or
                SqlTokenKind.IntegerLiteral or SqlTokenKind.RealLiteral or SqlTokenKind.StringLiteral))
            {
                throw new FormatException($"Invalid storage option value '{valTok.Lexeme}' at position {valTok.Position}.");
            }

            target[keyTok.Lexeme] = valTok.Lexeme;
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

    private static int GetTokenRawLength(SqlToken token)
    {
        return token.Kind == SqlTokenKind.StringLiteral ? token.Lexeme.Length + 2 : token.Lexeme.Length;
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
