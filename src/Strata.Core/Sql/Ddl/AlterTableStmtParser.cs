using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Sql;

namespace Strata.Core.Sql.Ddl;

public enum AlterTableActionKind
{
    AddColumn = 0,
    DropColumn = 1,
    RenameColumn = 2,
    AlterColumnType = 3,
    AlterColumnSetDefault = 4,
    AlterColumnDropDefault = 5,
    AlterColumnSetNotNull = 6,
    AlterColumnDropNotNull = 7,
    AddConstraint = 8,
    DropConstraint = 9,
    RenameTable = 10,
    RenameConstraint = 11
}

public enum AlterDropBehavior
{
    Unspecified = 0,
    Restrict = 1,
    Cascade = 2
}

public sealed record AlterTableAction(
    AlterTableActionKind Kind,
    string TargetName,
    string? NewName = null,
    string? DataType = null,
    bool? IsNullable = null,
    string? DefaultExpression = null,
    string? ConstraintKind = null,
    string? ConstraintBody = null,
    bool IfExists = false,
    bool IfNotExists = false,
    AlterDropBehavior DropBehavior = AlterDropBehavior.Unspecified);

public sealed record AlterTableStatement(
    string? SchemaName,
    string TableName,
    bool IfExists,
    IReadOnlyList<AlterTableAction> Actions);

public sealed class AlterTableStmtParser
{
    public AlterTableStatement Parse(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            throw new ArgumentException("ALTER TABLE statement cannot be null or whitespace.", nameof(sql));
        }

        List<SqlToken> tokens = new SqlLexer(sql).TokenizeAll().ToList();
        int index = 0;

        ExpectKeyword(tokens, ref index, "ALTER");
        ExpectKeyword(tokens, ref index, "TABLE");
        bool tableIfExists = MatchIfExists(tokens, ref index);
        (string? schemaName, string tableName) = ParseQualifiedName(tokens, ref index, "table name");

        List<AlterTableAction> actions = new();
        while (true)
        {
            AlterTableAction action = ParseAction(sql, tokens, ref index);
            actions.Add(action);

            if (Current(tokens, index).Kind == SqlTokenKind.Comma)
            {
                index++;
                continue;
            }

            break;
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

        return new AlterTableStatement(schemaName, tableName, tableIfExists, actions);
    }

    private static AlterTableAction ParseAction(string sql, List<SqlToken> tokens, ref int index)
    {
        if (MatchKeyword(tokens, ref index, "ADD"))
        {
            return ParseAddAction(sql, tokens, ref index);
        }

        if (MatchKeyword(tokens, ref index, "DROP"))
        {
            return ParseDropAction(tokens, ref index);
        }

        if (MatchKeyword(tokens, ref index, "RENAME"))
        {
            return ParseRenameAction(tokens, ref index);
        }

        if (MatchKeyword(tokens, ref index, "ALTER"))
        {
            return ParseAlterColumnAction(sql, tokens, ref index);
        }

        SqlToken bad = Current(tokens, index);
        throw new FormatException($"Unsupported ALTER TABLE action '{bad.Lexeme}' at position {bad.Position}.");
    }

    private static AlterTableAction ParseAddAction(string sql, List<SqlToken> tokens, ref int index)
    {
        if (MatchKeyword(tokens, ref index, "CONSTRAINT"))
        {
            string constraintName = ExpectIdentifierOrKeyword(tokens, ref index, "constraint name").Lexeme;
            string constraintKind = ParseConstraintKind(tokens, ref index);
            string body = ReadActionTail(sql, tokens, ref index);
            if (body.Length == 0)
            {
                throw new FormatException($"Constraint '{constraintName}' requires a definition.");
            }

            return new AlterTableAction(
                AlterTableActionKind.AddConstraint,
                constraintName,
                ConstraintKind: constraintKind,
                ConstraintBody: body);
        }

        MatchKeyword(tokens, ref index, "COLUMN");
        bool ifNotExists = MatchIfNotExists(tokens, ref index);
        string colName = ExpectIdentifierOrKeyword(tokens, ref index, "column name").Lexeme;
        string dataType = ParseDataType(sql, tokens, ref index);

        bool? isNullable = null;
        string? defaultExpr = null;

        while (Current(tokens, index).Kind != SqlTokenKind.Eof &&
               Current(tokens, index).Kind != SqlTokenKind.Comma &&
               Current(tokens, index).Kind != SqlTokenKind.Semicolon)
        {
            if (MatchKeyword(tokens, ref index, "NOT"))
            {
                ExpectKeyword(tokens, ref index, "NULL");
                isNullable = false;
            }
            else if (MatchKeyword(tokens, ref index, "NULL"))
            {
                isNullable = true;
            }
            else if (MatchKeyword(tokens, ref index, "DEFAULT"))
            {
                defaultExpr = ReadDefaultExpression(sql, tokens, ref index);
            }
            else if (MatchKeyword(tokens, ref index, "UNIQUE"))
            {
                continue;
            }
            else if (MatchKeyword(tokens, ref index, "PRIMARY"))
            {
                ExpectKeyword(tokens, ref index, "KEY");
                isNullable = false;
            }
            else
            {
                SqlToken bad = Current(tokens, index);
                throw new FormatException($"Unexpected column modifier '{bad.Lexeme}' at position {bad.Position}.");
            }
        }

        return new AlterTableAction(
            AlterTableActionKind.AddColumn,
            colName,
            DataType: dataType,
            IsNullable: isNullable,
            DefaultExpression: defaultExpr,
            IfNotExists: ifNotExists);
    }

    private static AlterTableAction ParseDropAction(List<SqlToken> tokens, ref int index)
    {
        if (MatchKeyword(tokens, ref index, "CONSTRAINT"))
        {
            bool ifExists = MatchIfExists(tokens, ref index);
            string constraintName = ExpectIdentifierOrKeyword(tokens, ref index, "constraint name").Lexeme;
            AlterDropBehavior behavior = ParseDropBehavior(tokens, ref index);
            return new AlterTableAction(
                AlterTableActionKind.DropConstraint,
                constraintName,
                IfExists: ifExists,
                DropBehavior: behavior);
        }

        MatchKeyword(tokens, ref index, "COLUMN");
        bool colIfExists = MatchIfExists(tokens, ref index);
        string colName = ExpectIdentifierOrKeyword(tokens, ref index, "column name").Lexeme;
        AlterDropBehavior colBehavior = ParseDropBehavior(tokens, ref index);
        return new AlterTableAction(
            AlterTableActionKind.DropColumn,
            colName,
            IfExists: colIfExists,
            DropBehavior: colBehavior);
    }

    private static AlterTableAction ParseRenameAction(List<SqlToken> tokens, ref int index)
    {
        if (MatchKeyword(tokens, ref index, "TO"))
        {
            string newTableName = ExpectIdentifierOrKeyword(tokens, ref index, "new table name").Lexeme;
            return new AlterTableAction(AlterTableActionKind.RenameTable, newTableName, NewName: newTableName);
        }

        if (MatchKeyword(tokens, ref index, "CONSTRAINT"))
        {
            string oldConstraint = ExpectIdentifierOrKeyword(tokens, ref index, "constraint name").Lexeme;
            ExpectKeyword(tokens, ref index, "TO");
            string newConstraint = ExpectIdentifierOrKeyword(tokens, ref index, "new constraint name").Lexeme;
            return new AlterTableAction(AlterTableActionKind.RenameConstraint, oldConstraint, NewName: newConstraint);
        }

        MatchKeyword(tokens, ref index, "COLUMN");
        string oldCol = ExpectIdentifierOrKeyword(tokens, ref index, "column name").Lexeme;
        ExpectKeyword(tokens, ref index, "TO");
        string newCol = ExpectIdentifierOrKeyword(tokens, ref index, "new column name").Lexeme;
        return new AlterTableAction(AlterTableActionKind.RenameColumn, oldCol, NewName: newCol);
    }

    private static AlterTableAction ParseAlterColumnAction(string sql, List<SqlToken> tokens, ref int index)
    {
        MatchKeyword(tokens, ref index, "COLUMN");
        string colName = ExpectIdentifierOrKeyword(tokens, ref index, "column name").Lexeme;

        if (MatchKeyword(tokens, ref index, "SET"))
        {
            if (MatchKeyword(tokens, ref index, "NOT"))
            {
                ExpectKeyword(tokens, ref index, "NULL");
                return new AlterTableAction(AlterTableActionKind.AlterColumnSetNotNull, colName, IsNullable: false);
            }

            if (MatchKeyword(tokens, ref index, "DEFAULT"))
            {
                string defaultExpr = ReadDefaultExpression(sql, tokens, ref index);
                return new AlterTableAction(AlterTableActionKind.AlterColumnSetDefault, colName, DefaultExpression: defaultExpr);
            }

            if (MatchKeyword(tokens, ref index, "DATA"))
            {
                ExpectKeyword(tokens, ref index, "TYPE");
                string dataType = ParseDataType(sql, tokens, ref index);
                return new AlterTableAction(AlterTableActionKind.AlterColumnType, colName, DataType: dataType);
            }
        }
        else if (MatchKeyword(tokens, ref index, "DROP"))
        {
            if (MatchKeyword(tokens, ref index, "NOT"))
            {
                ExpectKeyword(tokens, ref index, "NULL");
                return new AlterTableAction(AlterTableActionKind.AlterColumnDropNotNull, colName, IsNullable: true);
            }

            if (MatchKeyword(tokens, ref index, "DEFAULT"))
            {
                return new AlterTableAction(AlterTableActionKind.AlterColumnDropDefault, colName);
            }
        }
        else if (MatchKeyword(tokens, ref index, "TYPE"))
        {
            string dataType = ParseDataType(sql, tokens, ref index);
            return new AlterTableAction(AlterTableActionKind.AlterColumnType, colName, DataType: dataType);
        }

        SqlToken bad = Current(tokens, index);
        throw new FormatException($"Unsupported ALTER COLUMN operation near '{bad.Lexeme}' at position {bad.Position}.");
    }

    private static string ParseConstraintKind(List<SqlToken> tokens, ref int index)
    {
        if (MatchKeyword(tokens, ref index, "PRIMARY"))
        {
            ExpectKeyword(tokens, ref index, "KEY");
            return "PRIMARY KEY";
        }

        if (MatchKeyword(tokens, ref index, "FOREIGN"))
        {
            ExpectKeyword(tokens, ref index, "KEY");
            return "FOREIGN KEY";
        }

        if (MatchKeyword(tokens, ref index, "UNIQUE"))
        {
            return "UNIQUE";
        }

        if (MatchKeyword(tokens, ref index, "CHECK"))
        {
            return "CHECK";
        }

        SqlToken bad = Current(tokens, index);
        throw new FormatException($"Unsupported constraint kind '{bad.Lexeme}' at position {bad.Position}.");
    }

    private static string ParseDataType(string sql, List<SqlToken> tokens, ref int index)
    {
        SqlToken typeTok = ExpectIdentifierOrKeyword(tokens, ref index, "data type");
        int start = typeTok.Position;
        int end = start + typeTok.Lexeme.Length;

        if (Current(tokens, index).Kind == SqlTokenKind.LeftParen)
        {
            int depth = 0;
            while (Current(tokens, index).Kind != SqlTokenKind.Eof)
            {
                SqlToken tok = Current(tokens, index);
                if (tok.Kind == SqlTokenKind.LeftParen)
                {
                    depth++;
                }
                else if (tok.Kind == SqlTokenKind.RightParen)
                {
                    depth--;
                    end = tok.Position + tok.Lexeme.Length;
                    index++;
                    if (depth == 0)
                    {
                        break;
                    }
                    continue;
                }

                end = tok.Position + tok.Lexeme.Length;
                index++;
            }

            if (depth != 0)
            {
                throw new FormatException("Unbalanced parentheses in column data type.");
            }
        }

        return sql[start..Math.Min(end, sql.Length)].Trim();
    }

    private static string ReadDefaultExpression(string sql, List<SqlToken> tokens, ref int index)
    {
        int start = Current(tokens, index).Position;
        int end = start;
        int depth = 0;

        while (Current(tokens, index).Kind != SqlTokenKind.Eof)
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
            else if (depth == 0 && (tok.Kind == SqlTokenKind.Comma || tok.Kind == SqlTokenKind.Semicolon ||
                                    IsKeyword(tok, "NOT") || IsKeyword(tok, "NULL") ||
                                    IsKeyword(tok, "PRIMARY") || IsKeyword(tok, "UNIQUE")))
            {
                break;
            }

            end = tok.Position + (tok.Kind == SqlTokenKind.StringLiteral ? tok.Lexeme.Length + 2 : tok.Lexeme.Length);
            index++;
        }

        string expr = sql[start..Math.Min(end, sql.Length)].Trim();
        if (expr.Length == 0)
        {
            throw new FormatException($"Empty DEFAULT expression at position {start}.");
        }

        return expr;
    }

    private static string ReadActionTail(string sql, List<SqlToken> tokens, ref int index)
    {
        int start = Current(tokens, index).Position;
        int end = start;
        int depth = 0;

        while (Current(tokens, index).Kind != SqlTokenKind.Eof)
        {
            SqlToken tok = Current(tokens, index);
            if (tok.Kind == SqlTokenKind.LeftParen)
            {
                depth++;
            }
            else if (tok.Kind == SqlTokenKind.RightParen)
            {
                if (depth == 0)
                {
                    break;
                }
                depth--;
            }
            else if (depth == 0 && (tok.Kind == SqlTokenKind.Comma || tok.Kind == SqlTokenKind.Semicolon))
            {
                break;
            }

            end = tok.Position + (tok.Kind == SqlTokenKind.StringLiteral ? tok.Lexeme.Length + 2 : tok.Lexeme.Length);
            index++;
        }

        return sql[start..Math.Min(end, sql.Length)].Trim();
    }

    private static AlterDropBehavior ParseDropBehavior(List<SqlToken> tokens, ref int index)
    {
        if (MatchKeyword(tokens, ref index, "CASCADE"))
        {
            return AlterDropBehavior.Cascade;
        }

        if (MatchKeyword(tokens, ref index, "RESTRICT"))
        {
            return AlterDropBehavior.Restrict;
        }

        return AlterDropBehavior.Unspecified;
    }

    private static bool MatchIfExists(List<SqlToken> tokens, ref int index)
    {
        if (MatchKeyword(tokens, ref index, "IF"))
        {
            ExpectKeyword(tokens, ref index, "EXISTS");
            return true;
        }

        return false;
    }

    private static bool MatchIfNotExists(List<SqlToken> tokens, ref int index)
    {
        if (MatchKeyword(tokens, ref index, "IF"))
        {
            ExpectKeyword(tokens, ref index, "NOT");
            ExpectKeyword(tokens, ref index, "EXISTS");
            return true;
        }

        return false;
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
