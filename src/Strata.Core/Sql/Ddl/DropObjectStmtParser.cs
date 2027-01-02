using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Sql;

namespace Strata.Core.Sql.Ddl;

public enum DropObjectKind
{
    Table = 0,
    Index = 1,
    View = 2,
    MaterializedView = 3,
    Trigger = 4,
    Schema = 5,
    Sequence = 6,
    Type = 7,
    Domain = 8,
    Function = 9
}

public enum DropCascadeMode
{
    Unspecified = 0,
    Restrict = 1,
    Cascade = 2
}

public sealed record DropObjectTarget(
    string? SchemaName,
    string ObjectName,
    string? Signature = null);

public sealed record DropObjectStatement(
    DropObjectKind Kind,
    bool IfExists,
    bool Concurrently,
    IReadOnlyList<DropObjectTarget> Targets,
    DropCascadeMode CascadeMode,
    string? OnTableSchema = null,
    string? OnTableName = null);

public sealed class DropObjectStmtParser
{
    public DropObjectStatement Parse(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            throw new ArgumentException("DROP statement cannot be null or whitespace.", nameof(sql));
        }

        List<SqlToken> tokens = new SqlLexer(sql).TokenizeAll().ToList();
        int index = 0;

        ExpectKeyword(tokens, ref index, "DROP");
        DropObjectKind kind = ParseObjectKind(tokens, ref index);

        bool concurrently = MatchKeyword(tokens, ref index, "CONCURRENTLY");
        if (concurrently && kind != DropObjectKind.Index)
        {
            throw new FormatException($"CONCURRENTLY is only supported for DROP INDEX, not DROP {kind}.");
        }

        bool ifExists = false;
        if (MatchKeyword(tokens, ref index, "IF"))
        {
            ExpectKeyword(tokens, ref index, "EXISTS");
            ifExists = true;
        }

        List<DropObjectTarget> targets = ParseTargets(sql, tokens, ref index, kind);
        if (targets.Count == 0)
        {
            throw new FormatException($"DROP {kind} requires at least one target object.");
        }

        string? onTableSchema = null;
        string? onTableName = null;
        if (kind == DropObjectKind.Trigger)
        {
            if (targets.Count != 1)
            {
                throw new FormatException("DROP TRIGGER supports only a single trigger name.");
            }

            ExpectKeyword(tokens, ref index, "ON");
            (onTableSchema, onTableName) = ParseQualifiedName(tokens, ref index, "table name");
        }
        else if (IsKeyword(Current(tokens, index), "ON"))
        {
            throw new FormatException($"ON clause is not supported for DROP {kind}.");
        }

        DropCascadeMode cascadeMode = DropCascadeMode.Unspecified;
        if (MatchKeyword(tokens, ref index, "CASCADE"))
        {
            cascadeMode = DropCascadeMode.Cascade;
        }
        else if (MatchKeyword(tokens, ref index, "RESTRICT"))
        {
            cascadeMode = DropCascadeMode.Restrict;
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

        return new DropObjectStatement(kind, ifExists, concurrently, targets, cascadeMode, onTableSchema, onTableName);
    }

    private static DropObjectKind ParseObjectKind(List<SqlToken> tokens, ref int index)
    {
        if (MatchKeyword(tokens, ref index, "MATERIALIZED"))
        {
            ExpectKeyword(tokens, ref index, "VIEW");
            return DropObjectKind.MaterializedView;
        }

        SqlToken tok = ExpectIdentifierOrKeyword(tokens, ref index, "object type");
        return tok.Lexeme.ToUpperInvariant() switch
        {
            "TABLE" => DropObjectKind.Table,
            "INDEX" => DropObjectKind.Index,
            "VIEW" => DropObjectKind.View,
            "TRIGGER" => DropObjectKind.Trigger,
            "SCHEMA" => DropObjectKind.Schema,
            "SEQUENCE" => DropObjectKind.Sequence,
            "TYPE" => DropObjectKind.Type,
            "DOMAIN" => DropObjectKind.Domain,
            "FUNCTION" => DropObjectKind.Function,
            _ => throw new FormatException($"Unsupported DROP object type '{tok.Lexeme}' at position {tok.Position}.")
        };
    }

    private static List<DropObjectTarget> ParseTargets(
        string sql,
        List<SqlToken> tokens,
        ref int index,
        DropObjectKind kind)
    {
        List<DropObjectTarget> targets = new();
        while (true)
        {
            (string? schema, string name) = ParseQualifiedName(tokens, ref index, "object name");
            string? signature = null;

            if (Current(tokens, index).Kind == SqlTokenKind.LeftParen)
            {
                if (kind != DropObjectKind.Function)
                {
                    throw new FormatException($"Argument signature is only allowed for DROP FUNCTION, not DROP {kind}.");
                }

                signature = ReadBalancedParenthesized(sql, tokens, ref index);
            }

            targets.Add(new DropObjectTarget(schema, name, signature));
            if (Current(tokens, index).Kind == SqlTokenKind.Comma)
            {
                index++;
                continue;
            }

            break;
        }

        return targets;
    }

    private static string ReadBalancedParenthesized(string sql, List<SqlToken> tokens, ref int index)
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
                depth--;
                end = tok.Position + tok.Lexeme.Length;
                index++;
                if (depth == 0)
                {
                    return sql[start..Math.Min(end, sql.Length)].Trim();
                }
                continue;
            }

            end = tok.Position + tok.Lexeme.Length;
            index++;
        }

        throw new FormatException($"Unbalanced parentheses starting at position {start}.");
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
