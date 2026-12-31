using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;

namespace Strata.Cli.Scripting;

public sealed record ParsedSqlStatement(int Index, int StartLine, string Text);

public sealed record StatementExecutionOutcome(
    bool Succeeded,
    int RowsAffected = 0,
    string? ErrorMessage = null);

public enum StatementExecutionStatus
{
    Succeeded,
    Failed,
    Skipped
}

public sealed record StatementExecutionEntry(
    int Index,
    int StartLine,
    string Sql,
    StatementExecutionStatus Status,
    TimeSpan Elapsed,
    int RowsAffected,
    string? ErrorMessage);

public sealed record BatchExecutionOptions(
    bool StopOnError = true,
    bool SupportGoSeparator = true,
    bool IgnoreEmptyStatements = true,
    int MaxStatements = 10_000);

public sealed record BatchExecutionReport(
    IReadOnlyList<StatementExecutionEntry> Entries,
    TimeSpan TotalElapsed,
    int SucceededCount,
    int FailedCount,
    int SkippedCount)
{
    public bool AllSucceeded => FailedCount == 0;
    public int TotalCount => Entries.Count;
}

public sealed class BatchSqlFileExecutor
{
    private readonly BatchExecutionOptions _options;

    public BatchSqlFileExecutor(BatchExecutionOptions? options = null)
    {
        _options = options ?? new BatchExecutionOptions();
        if (_options.MaxStatements <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                "MaxStatements must be greater than zero.");
        }
    }

    public IReadOnlyList<ParsedSqlStatement> SplitStatements(string sql)
    {
        ArgumentNullException.ThrowIfNull(sql);

        List<ParsedSqlStatement> statements = new List<ParsedSqlStatement>();
        StringBuilder current = new StringBuilder();
        int line = 1;
        int statementStartLine = 1;
        bool hasStartLine = false;
        bool inSingleQuote = false;
        bool inDoubleQuote = false;
        bool inLineComment = false;
        int blockCommentDepth = 0;

        for (int i = 0; i < sql.Length; i++)
        {
            char c = sql[i];
            char next = i + 1 < sql.Length ? sql[i + 1] : '\0';

            if (inLineComment)
            {
                current.Append(c);
                if (c == '\n')
                {
                    inLineComment = false;
                    line++;
                }
                continue;
            }

            if (blockCommentDepth > 0)
            {
                current.Append(c);
                if (c == '/' && next == '*')
                {
                    blockCommentDepth++;
                    current.Append(next);
                    i++;
                }
                else if (c == '*' && next == '/')
                {
                    blockCommentDepth--;
                    current.Append(next);
                    i++;
                }
                else if (c == '\n')
                {
                    line++;
                }
                continue;
            }

            if (inSingleQuote)
            {
                current.Append(c);
                if (c == '\'' && next == '\'')
                {
                    current.Append(next);
                    i++;
                }
                else if (c == '\'')
                {
                    inSingleQuote = false;
                }
                else if (c == '\n')
                {
                    line++;
                }
                continue;
            }

            if (inDoubleQuote)
            {
                current.Append(c);
                if (c == '"' && next == '"')
                {
                    current.Append(next);
                    i++;
                }
                else if (c == '"')
                {
                    inDoubleQuote = false;
                }
                else if (c == '\n')
                {
                    line++;
                }
                continue;
            }

            if (c == '-' && next == '-')
            {
                inLineComment = true;
                current.Append(c).Append(next);
                i++;
                continue;
            }

            if (c == '/' && next == '*')
            {
                blockCommentDepth = 1;
                current.Append(c).Append(next);
                i++;
                continue;
            }

            if (c == '\'')
            {
                if (!hasStartLine)
                {
                    statementStartLine = line;
                    hasStartLine = true;
                }
                inSingleQuote = true;
                current.Append(c);
                continue;
            }

            if (c == '"')
            {
                if (!hasStartLine)
                {
                    statementStartLine = line;
                    hasStartLine = true;
                }
                inDoubleQuote = true;
                current.Append(c);
                continue;
            }

            if (c == ';')
            {
                FlushStatement(statements, current, statementStartLine);
                hasStartLine = false;
                continue;
            }

            if (_options.SupportGoSeparator && IsGoBatchLine(sql, i, out int goEndIndex))
            {
                FlushStatement(statements, current, statementStartLine);
                hasStartLine = false;
                i = goEndIndex;
                if (i < sql.Length && sql[i] == '\n')
                {
                    line++;
                }
                continue;
            }

            if (!hasStartLine && !char.IsWhiteSpace(c))
            {
                statementStartLine = line;
                hasStartLine = true;
            }

            current.Append(c);
            if (c == '\n')
            {
                line++;
            }
        }

        FlushStatement(statements, current, statementStartLine);
        if (statements.Count > _options.MaxStatements)
        {
            throw new InvalidOperationException(
                $"Script contains {statements.Count} statements, exceeding MaxStatements ({_options.MaxStatements}).");
        }

        return statements;
    }

    public BatchExecutionReport ExecuteScript(
        string sql,
        Func<string, int, StatementExecutionOutcome> executor,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sql);
        ArgumentNullException.ThrowIfNull(executor);

        IReadOnlyList<ParsedSqlStatement> statements = SplitStatements(sql);
        List<StatementExecutionEntry> entries = new List<StatementExecutionEntry>(statements.Count);
        Stopwatch totalWatch = Stopwatch.StartNew();
        int succeeded = 0;
        int failed = 0;
        int skipped = 0;
        bool halted = false;

        foreach (ParsedSqlStatement statement in statements)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (halted)
            {
                entries.Add(new StatementExecutionEntry(
                    statement.Index,
                    statement.StartLine,
                    statement.Text,
                    StatementExecutionStatus.Skipped,
                    TimeSpan.Zero,
                    0,
                    "Skipped due to prior failure."));
                skipped++;
                continue;
            }

            Stopwatch stmtWatch = Stopwatch.StartNew();
            StatementExecutionOutcome outcome;
            try
            {
                outcome = executor(statement.Text, statement.Index);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                outcome = new StatementExecutionOutcome(false, 0, ex.Message);
            }
            stmtWatch.Stop();

            if (outcome.Succeeded)
            {
                entries.Add(new StatementExecutionEntry(
                    statement.Index,
                    statement.StartLine,
                    statement.Text,
                    StatementExecutionStatus.Succeeded,
                    stmtWatch.Elapsed,
                    outcome.RowsAffected,
                    null));
                succeeded++;
            }
            else
            {
                entries.Add(new StatementExecutionEntry(
                    statement.Index,
                    statement.StartLine,
                    statement.Text,
                    StatementExecutionStatus.Failed,
                    stmtWatch.Elapsed,
                    outcome.RowsAffected,
                    outcome.ErrorMessage ?? "Statement execution failed."));
                failed++;
                if (_options.StopOnError)
                {
                    halted = true;
                }
            }
        }

        totalWatch.Stop();
        return new BatchExecutionReport(entries, totalWatch.Elapsed, succeeded, failed, skipped);
    }

    public BatchExecutionReport ExecuteFile(
        string filePath,
        Func<string, int, StatementExecutionOutcome> executor,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("File path cannot be empty.", nameof(filePath));
        }

        if (!File.Exists(filePath))
        {
            throw new FileNotFoundException($"SQL script file not found: {filePath}", filePath);
        }

        string sql = File.ReadAllText(filePath, Encoding.UTF8);
        return ExecuteScript(sql, executor, cancellationToken);
    }

    private void FlushStatement(
        List<ParsedSqlStatement> target,
        StringBuilder buffer,
        int startLine)
    {
        string text = buffer.ToString().Trim();
        buffer.Clear();

        if (_options.IgnoreEmptyStatements && text.Length == 0)
        {
            return;
        }

        target.Add(new ParsedSqlStatement(target.Count + 1, startLine, text));
    }

    private static bool IsGoBatchLine(string sql, int index, out int endIndex)
    {
        endIndex = index;
        if (index > 0 && sql[index - 1] != '\n' && sql[index - 1] != '\r')
        {
            return false;
        }

        int cursor = index;
        while (cursor < sql.Length && (sql[cursor] == ' ' || sql[cursor] == '\t'))
        {
            cursor++;
        }

        if (cursor + 1 >= sql.Length)
        {
            return false;
        }

        if (char.ToUpperInvariant(sql[cursor]) != 'G' ||
            char.ToUpperInvariant(sql[cursor + 1]) != 'O')
        {
            return false;
        }

        cursor += 2;
        while (cursor < sql.Length && (sql[cursor] == ' ' || sql[cursor] == '\t'))
        {
            cursor++;
        }

        if (cursor < sql.Length && sql[cursor] == '\r')
        {
            cursor++;
        }

        if (cursor < sql.Length && sql[cursor] != '\n')
        {
            return false;
        }

        endIndex = cursor;
        return true;
    }
}
