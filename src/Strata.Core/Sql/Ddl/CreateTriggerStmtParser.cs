using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Sql;

namespace Strata.Core.Sql.Ddl;

public enum TriggerTimingKind
{
    Before = 0,
    After = 1,
    InsteadOf = 2
}

public enum TriggerEventKind
{
    Insert = 0,
    Update = 1,
    Delete = 2,
    Truncate = 3
}

public enum TriggerForEachKind
{
    Row = 0,
    Statement = 1
}

public sealed record TriggerEventSpec(
    TriggerEventKind Event,
    IReadOnlyList<string> UpdateColumns);

public sealed record CreateTriggerStatement(
    string TriggerName,
    bool OrReplace,
    bool IsConstraint,
    string? TableSchema,
    string TableName,
    TriggerTimingKind Timing,
    IReadOnlyList<TriggerEventSpec> Events,
    TriggerForEachKind ForEach,
    string? WhenPredicate,
    string BodySql);

public sealed class CreateTriggerStmtParser
{
    public CreateTriggerStatement Parse(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            throw new ArgumentException("CREATE TRIGGER statement cannot be null or whitespace.", nameof(sql));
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

        bool isConstraint = MatchKeyword(tokens, ref index, "CONSTRAINT");
        ExpectKeyword(tokens, ref index, "TRIGGER");

        string triggerName = ExpectIdentifierOrKeyword(tokens, ref index, "trigger name").Lexeme;
        TriggerTimingKind timing = ParseTiming(tokens, ref index);
        List<TriggerEventSpec> events = ParseEvents(tokens, ref index);

        ExpectKeyword(tokens, ref index, "ON");
        (string? tableSchema, string tableName) = ParseQualifiedName(tokens, ref index, "table name");

        TriggerForEachKind forEach = TriggerForEachKind.Statement;
        if (MatchKeyword(tokens, ref index, "FOR"))
        {
            MatchKeyword(tokens, ref index, "EACH");
            if (MatchKeyword(tokens, ref index, "ROW"))
            {
                forEach = TriggerForEachKind.Row;
            }
            else if (MatchKeyword(tokens, ref index, "STATEMENT"))
            {
                forEach = TriggerForEachKind.Statement;
            }
            else
            {
                SqlToken bad = Current(tokens, index);
                throw new FormatException($"Expected ROW or STATEMENT after FOR at position {bad.Position}.");
            }
        }

        string? whenPredicate = null;
        if (MatchKeyword(tokens, ref index, "WHEN"))
        {
            string wrapped = ReadBalancedParenthesized(sql, tokens, ref index);
            whenPredicate = wrapped.Length >= 2 ? wrapped[1..^1].Trim() : string.Empty;
            if (whenPredicate.Length == 0)
            {
                throw new FormatException("WHEN predicate in CREATE TRIGGER cannot be empty.");
            }
        }

        string bodySql = ParseTriggerBody(sql, tokens, ref index);

        if (Current(tokens, index).Kind == SqlTokenKind.Semicolon)
        {
            index++;
        }

        if (Current(tokens, index).Kind != SqlTokenKind.Eof)
        {
            SqlToken unexpected = Current(tokens, index);
            throw new FormatException($"Unexpected token '{unexpected.Lexeme}' at position {unexpected.Position}.");
        }

        return new CreateTriggerStatement(
            triggerName,
            orReplace,
            isConstraint,
            tableSchema,
            tableName,
            timing,
            events,
            forEach,
            whenPredicate,
            bodySql);
    }

    private static TriggerTimingKind ParseTiming(List<SqlToken> tokens, ref int index)
    {
        if (MatchKeyword(tokens, ref index, "BEFORE"))
        {
            return TriggerTimingKind.Before;
        }

        if (MatchKeyword(tokens, ref index, "AFTER"))
        {
            return TriggerTimingKind.After;
        }

        if (MatchKeyword(tokens, ref index, "INSTEAD"))
        {
            ExpectKeyword(tokens, ref index, "OF");
            return TriggerTimingKind.InsteadOf;
        }

        SqlToken bad = Current(tokens, index);
        throw new FormatException($"Expected BEFORE, AFTER, or INSTEAD OF, found '{bad.Lexeme}' at position {bad.Position}.");
    }

    private static List<TriggerEventSpec> ParseEvents(List<SqlToken> tokens, ref int index)
    {
        List<TriggerEventSpec> events = new();
        HashSet<TriggerEventKind> seen = new();

        while (true)
        {
            TriggerEventKind eventKind;
            List<string> updateColumns = new();

            if (MatchKeyword(tokens, ref index, "INSERT"))
            {
                eventKind = TriggerEventKind.Insert;
            }
            else if (MatchKeyword(tokens, ref index, "UPDATE"))
            {
                eventKind = TriggerEventKind.Update;
                if (MatchKeyword(tokens, ref index, "OF"))
                {
                    while (true)
                    {
                        updateColumns.Add(ExpectIdentifierOrKeyword(tokens, ref index, "column name").Lexeme);
                        if (Current(tokens, index).Kind == SqlTokenKind.Comma)
                        {
                            index++;
                            continue;
                        }
                        break;
                    }
                }
            }
            else if (MatchKeyword(tokens, ref index, "DELETE"))
            {
                eventKind = TriggerEventKind.Delete;
            }
            else if (MatchKeyword(tokens, ref index, "TRUNCATE"))
            {
                eventKind = TriggerEventKind.Truncate;
            }
            else
            {
                SqlToken bad = Current(tokens, index);
                throw new FormatException($"Expected trigger event (INSERT, UPDATE, DELETE, TRUNCATE), found '{bad.Lexeme}'.");
            }

            if (!seen.Add(eventKind))
            {
                throw new FormatException($"Duplicate trigger event '{eventKind}' in CREATE TRIGGER.");
            }

            events.Add(new TriggerEventSpec(eventKind, updateColumns));
            if (MatchKeyword(tokens, ref index, "OR"))
            {
                continue;
            }

            break;
        }

        return events;
    }

    private static string ParseTriggerBody(string sql, List<SqlToken> tokens, ref int index)
    {
        SqlToken startTok = Current(tokens, index);
        if (IsKeyword(startTok, "BEGIN"))
        {
            int bodyStart = startTok.Position;
            int depth = 0;

            while (Current(tokens, index).Kind != SqlTokenKind.Eof)
            {
                SqlToken tok = Current(tokens, index);
                if (IsKeyword(tok, "BEGIN"))
                {
                    depth++;
                }
                else if (IsKeyword(tok, "END"))
                {
                    depth--;
                    int endPos = tok.Position + tok.Lexeme.Length;
                    index++;
                    if (depth == 0)
                    {
                        return sql[bodyStart..Math.Min(endPos, sql.Length)].Trim();
                    }
                    continue;
                }

                index++;
            }

            throw new FormatException("Unterminated BEGIN...END block in CREATE TRIGGER.");
        }

        if (MatchKeyword(tokens, ref index, "EXECUTE"))
        {
            int execStart = startTok.Position;
            if (!MatchKeyword(tokens, ref index, "FUNCTION") && !MatchKeyword(tokens, ref index, "PROCEDURE"))
            {
                SqlToken bad = Current(tokens, index);
                throw new FormatException($"Expected FUNCTION or PROCEDURE after EXECUTE at position {bad.Position}.");
            }

            ParseQualifiedName(tokens, ref index, "trigger function name");
            if (Current(tokens, index).Kind == SqlTokenKind.LeftParen)
            {
                ReadBalancedParenthesized(sql, tokens, ref index);
            }

            int execEnd = index > 0
                ? tokens[index - 1].Position + tokens[index - 1].Lexeme.Length
                : execStart;
            return sql[execStart..Math.Min(execEnd, sql.Length)].Trim();
        }

        throw new FormatException($"Expected BEGIN...END or EXECUTE FUNCTION/PROCEDURE, found '{startTok.Lexeme}'.");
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

            end = tok.Position + (tok.Kind == SqlTokenKind.StringLiteral ? tok.Lexeme.Length + 2 : tok.Lexeme.Length);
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
