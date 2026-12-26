using System;
using System.Collections.Generic;
using System.Text;
using Strata.Core.Engine;
using Strata.Core.Storage;

namespace Strata.Core.Sql;

public sealed record BatchStatementExecution(
    int Index,
    string SqlText,
    bool Success,
    QueryResult? Result,
    string? ErrorCode,
    string? ErrorMessage);

public sealed record SqlBatchReport(
    int ExecutedCount,
    int SucceededCount,
    int FailedCount,
    IReadOnlyList<BatchStatementExecution> Entries);

/// <summary>
/// Executor de scripts multi-instruções SQL que separa corretamente ponto-e-vírgula
/// respeitando literais entre aspas simples e comentários '--'.
/// </summary>
public static class SqlBatchScriptRunner
{
    public static IReadOnlyList<string> SplitStatements(string scriptText)
    {
        if (string.IsNullOrWhiteSpace(scriptText))
        {
            return Array.Empty<string>();
        }

        List<string> statements = new();
        StringBuilder current = new();
        bool inString = false;
        bool inLineComment = false;

        for (int i = 0; i < scriptText.Length; i++)
        {
            char ch = scriptText[i];
            char next = i + 1 < scriptText.Length ? scriptText[i + 1] : '\0';

            if (inLineComment)
            {
                if (ch == '\n')
                {
                    inLineComment = false;
                    current.Append(ch);
                }
                continue;
            }

            if (inString)
            {
                current.Append(ch);
                if (ch == '\'' && next == '\'')
                {
                    current.Append(next);
                    i += 1;
                    continue;
                }
                if (ch == '\'')
                {
                    inString = false;
                }
                continue;
            }

            if (ch == '-' && next == '-')
            {
                inLineComment = true;
                i += 1;
                continue;
            }

            if (ch == '\'')
            {
                inString = true;
                current.Append(ch);
                continue;
            }

            if (ch == ';')
            {
                string trimmed = current.ToString().Trim();
                if (trimmed.Length > 0)
                {
                    statements.Add(trimmed + ";");
                }
                current.Clear();
                continue;
            }

            current.Append(ch);
        }

        string tail = current.ToString().Trim();
        if (tail.Length > 0)
        {
            statements.Add(tail);
        }
        return statements;
    }

    public static SqlBatchReport ExecuteScript(
        StrataDatabase db,
        string scriptText,
        bool stopOnError = true)
    {
        ArgumentNullException.ThrowIfNull(db);
        SqlExecutor executor = new(db);
        IReadOnlyList<string> stmts = SplitStatements(scriptText);
        List<BatchStatementExecution> entries = new(stmts.Count);
        int ok = 0;
        int fail = 0;

        for (int i = 0; i < stmts.Count; i++)
        {
            string sql = stmts[i];
            try
            {
                QueryResult res = executor.ExecuteSql(sql);
                ok += 1;
                entries.Add(new BatchStatementExecution(i + 1, sql, true, res, null, null));
            }
            catch (StrataStorageException ex)
            {
                fail += 1;
                entries.Add(new BatchStatementExecution(i + 1, sql, false, null, ex.Code, ex.Message));
                if (stopOnError)
                {
                    break;
                }
            }
        }

        return new SqlBatchReport(entries.Count, ok, fail, entries);
    }
}
