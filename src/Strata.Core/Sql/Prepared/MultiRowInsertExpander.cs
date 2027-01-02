using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Strata.Core.Sql.Prepared;

public sealed record ParsedMultiRowInsert(
    string TableName,
    IReadOnlyList<string> Columns,
    IReadOnlyList<IReadOnlyList<string>> Rows,
    string? ConflictClause,
    string? ReturningClause,
    bool HasExplicitColumns);

public sealed record ExpandedInsertBatch(
    IReadOnlyList<string> Statements,
    int RowCount,
    int BatchCount,
    int BatchSize);

public sealed class MultiRowInsertExpander
{
    public ParsedMultiRowInsert Parse(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            throw new ArgumentException("SQL text cannot be null or empty.", nameof(sql));
        }

        string trimmed = sql.Trim().TrimEnd(';').Trim();
        int pos = 0;

        ExpectKeyword(trimmed, ref pos, "INSERT");
        ExpectKeyword(trimmed, ref pos, "INTO");

        string tableName = ReadTableName(trimmed, ref pos);
        if (string.IsNullOrWhiteSpace(tableName))
        {
            throw new FormatException("INSERT statement is missing target table name.");
        }

        SkipWhitespace(trimmed, ref pos);
        List<string> columns = new();
        bool hasExplicitColumns = false;
        if (pos < trimmed.Length && trimmed[pos] == '(')
        {
            hasExplicitColumns = true;
            string columnTuple = ReadBalancedTuple(trimmed, ref pos);
            columns = SplitTopLevelCommaItems(columnTuple)
                .Select(c => c.Trim())
                .Where(c => c.Length > 0)
                .ToList();

            if (columns.Count == 0)
            {
                throw new FormatException("INSERT column list cannot be empty.");
            }
        }

        ExpectKeyword(trimmed, ref pos, "VALUES");

        List<IReadOnlyList<string>> rows = new();
        while (true)
        {
            SkipWhitespace(trimmed, ref pos);
            if (pos >= trimmed.Length || trimmed[pos] != '(')
            {
                break;
            }

            string tupleBody = ReadBalancedTuple(trimmed, ref pos);
            List<string> values = SplitTopLevelCommaItems(tupleBody).Select(v => v.Trim()).ToList();
            if (values.Count == 0)
            {
                throw new FormatException("VALUES tuple cannot be empty.");
            }

            rows.Add(values);
            SkipWhitespace(trimmed, ref pos);
            if (pos < trimmed.Length && trimmed[pos] == ',')
            {
                pos++;
                continue;
            }

            break;
        }

        if (rows.Count == 0)
        {
            throw new FormatException("INSERT statement must contain at least one VALUES row.");
        }

        int expectedWidth = hasExplicitColumns ? columns.Count : rows[0].Count;
        for (int i = 0; i < rows.Count; i++)
        {
            if (rows[i].Count != expectedWidth)
            {
                throw new FormatException(
                    $"Row {i + 1} has {rows[i].Count} value(s), expected {expectedWidth}.");
            }
        }

        SkipWhitespace(trimmed, ref pos);
        string remainder = pos < trimmed.Length ? trimmed[pos..].Trim() : string.Empty;
        string? conflictClause = null;
        string? returningClause = null;

        if (remainder.Length > 0)
        {
            int returningIdx = IndexOfKeywordOutsideQuotes(remainder, "RETURNING");
            if (remainder.StartsWith("ON CONFLICT", StringComparison.OrdinalIgnoreCase))
            {
                if (returningIdx >= 0)
                {
                    conflictClause = remainder[..returningIdx].Trim();
                    returningClause = remainder[returningIdx..].Trim();
                }
                else
                {
                    conflictClause = remainder;
                }
            }
            else if (remainder.StartsWith("RETURNING", StringComparison.OrdinalIgnoreCase))
            {
                returningClause = remainder;
            }
            else
            {
                throw new FormatException($"Unexpected trailing clause in INSERT statement: '{remainder}'.");
            }
        }

        return new ParsedMultiRowInsert(
            tableName,
            columns,
            rows,
            conflictClause,
            returningClause,
            hasExplicitColumns);
    }

    public IReadOnlyList<string> ExpandToSingleRowInserts(string sql)
    {
        ParsedMultiRowInsert parsed = Parse(sql);
        List<string> statements = new(parsed.Rows.Count);
        foreach (IReadOnlyList<string> row in parsed.Rows)
        {
            statements.Add(BuildMultiRowInsert(
                parsed.TableName,
                parsed.Columns,
                new[] { row },
                parsed.ConflictClause,
                parsed.ReturningClause));
        }

        return statements;
    }

    public ExpandedInsertBatch ExpandToBatches(string sql, int maxRowsPerBatch)
    {
        if (maxRowsPerBatch <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxRowsPerBatch), "Batch size must be positive.");
        }

        ParsedMultiRowInsert parsed = Parse(sql);
        List<string> statements = new();
        for (int i = 0; i < parsed.Rows.Count; i += maxRowsPerBatch)
        {
            int count = Math.Min(maxRowsPerBatch, parsed.Rows.Count - i);
            List<IReadOnlyList<string>> slice = new(count);
            for (int j = 0; j < count; j++)
            {
                slice.Add(parsed.Rows[i + j]);
            }

            statements.Add(BuildMultiRowInsert(
                parsed.TableName,
                parsed.Columns,
                slice,
                parsed.ConflictClause,
                parsed.ReturningClause));
        }

        return new ExpandedInsertBatch(statements, parsed.Rows.Count, statements.Count, maxRowsPerBatch);
    }

    public string BuildMultiRowInsert(
        string tableName,
        IReadOnlyList<string> columns,
        IReadOnlyList<IReadOnlyList<string>> rows,
        string? conflictClause = null,
        string? returningClause = null)
    {
        if (string.IsNullOrWhiteSpace(tableName))
        {
            throw new ArgumentException("Table name cannot be null or empty.", nameof(tableName));
        }

        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(rows);
        if (rows.Count == 0)
        {
            throw new ArgumentException("At least one row is required.", nameof(rows));
        }

        StringBuilder sb = new();
        sb.Append("INSERT INTO ").Append(tableName.Trim());
        if (columns.Count > 0)
        {
            sb.Append(" (").Append(string.Join(", ", columns)).Append(')');
        }

        sb.Append(" VALUES ");
        int expectedWidth = columns.Count > 0 ? columns.Count : rows[0].Count;
        for (int i = 0; i < rows.Count; i++)
        {
            if (rows[i].Count != expectedWidth)
            {
                throw new ArgumentException($"Row {i + 1} has {rows[i].Count} value(s), expected {expectedWidth}.", nameof(rows));
            }

            if (i > 0)
            {
                sb.Append(", ");
            }

            sb.Append('(').Append(string.Join(", ", rows[i])).Append(')');
        }

        if (!string.IsNullOrWhiteSpace(conflictClause))
        {
            sb.Append(' ').Append(conflictClause.Trim());
        }

        if (!string.IsNullOrWhiteSpace(returningClause))
        {
            sb.Append(' ').Append(returningClause.Trim());
        }

        return sb.ToString();
    }

    public string BuildParameterizedInsert(
        string tableName,
        IReadOnlyList<string> columns,
        int rowCount,
        bool useNumberedPlaceholders = false)
    {
        if (columns is null || columns.Count == 0)
        {
            throw new ArgumentException("At least one column is required.", nameof(columns));
        }

        if (rowCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(rowCount), "Row count must be positive.");
        }

        List<IReadOnlyList<string>> rows = new(rowCount);
        int index = 1;
        for (int r = 0; r < rowCount; r++)
        {
            List<string> row = new(columns.Count);
            for (int c = 0; c < columns.Count; c++)
            {
                row.Add(useNumberedPlaceholders ? $"${index++}" : "?");
            }
            rows.Add(row);
        }

        return BuildMultiRowInsert(tableName, columns, rows);
    }

    private static void ExpectKeyword(string sql, ref int pos, string keyword)
    {
        SkipWhitespace(sql, ref pos);
        if (pos + keyword.Length > sql.Length ||
            !string.Equals(sql.Substring(pos, keyword.Length), keyword, StringComparison.OrdinalIgnoreCase))
        {
            throw new FormatException($"Expected keyword '{keyword}' at position {pos}.");
        }

        int after = pos + keyword.Length;
        if (after < sql.Length && (char.IsLetterOrDigit(sql[after]) || sql[after] == '_'))
        {
            throw new FormatException($"Expected keyword '{keyword}' at position {pos}.");
        }

        pos = after;
    }

    private static string ReadTableName(string sql, ref int pos)
    {
        SkipWhitespace(sql, ref pos);
        int start = pos;
        bool inDouble = false;
        bool inTick = false;

        while (pos < sql.Length)
        {
            char c = sql[pos];
            if (c == '"' && !inTick)
            {
                inDouble = !inDouble;
            }
            else if (c == '`' && !inDouble)
            {
                inTick = !inTick;
            }
            else if (!inDouble && !inTick && (char.IsWhiteSpace(c) || c == '('))
            {
                break;
            }

            pos++;
        }

        return sql[start..pos].Trim();
    }

    private static string ReadBalancedTuple(string sql, ref int pos)
    {
        if (pos >= sql.Length || sql[pos] != '(')
        {
            throw new FormatException($"Expected '(' at position {pos}.");
        }

        int start = ++pos;
        int depth = 1;
        bool inSingle = false;
        bool inDouble = false;

        while (pos < sql.Length && depth > 0)
        {
            char c = sql[pos];
            char next = pos + 1 < sql.Length ? sql[pos + 1] : '\0';

            if (c == '\'' && !inDouble)
            {
                if (inSingle && next == '\'')
                {
                    pos += 2;
                    continue;
                }
                inSingle = !inSingle;
            }
            else if (c == '"' && !inSingle)
            {
                if (inDouble && next == '"')
                {
                    pos += 2;
                    continue;
                }
                inDouble = !inDouble;
            }
            else if (!inSingle && !inDouble)
            {
                if (c == '(')
                {
                    depth++;
                }
                else if (c == ')')
                {
                    depth--;
                }
            }

            pos++;
        }

        if (depth != 0)
        {
            throw new FormatException("Unbalanced parentheses in INSERT statement.");
        }

        return sql[start..(pos - 1)];
    }

    private static List<string> SplitTopLevelCommaItems(string input)
    {
        List<string> items = new();
        int depth = 0;
        int start = 0;
        bool inSingle = false;
        bool inDouble = false;

        for (int i = 0; i < input.Length; i++)
        {
            char c = input[i];
            char next = i + 1 < input.Length ? input[i + 1] : '\0';

            if (c == '\'' && !inDouble)
            {
                if (inSingle && next == '\'')
                {
                    i++;
                    continue;
                }
                inSingle = !inSingle;
            }
            else if (c == '"' && !inSingle)
            {
                if (inDouble && next == '"')
                {
                    i++;
                    continue;
                }
                inDouble = !inDouble;
            }
            else if (!inSingle && !inDouble)
            {
                if (c == '(')
                {
                    depth++;
                }
                else if (c == ')')
                {
                    depth--;
                }
                else if (c == ',' && depth == 0)
                {
                    items.Add(input[start..i]);
                    start = i + 1;
                }
            }
        }

        items.Add(input[start..]);
        return items;
    }

    private static int IndexOfKeywordOutsideQuotes(string text, string keyword)
    {
        bool inSingle = false;
        for (int i = 0; i <= text.Length - keyword.Length; i++)
        {
            char c = text[i];
            if (c == '\'')
            {
                inSingle = !inSingle;
                continue;
            }

            if (!inSingle &&
                string.Equals(text.Substring(i, keyword.Length), keyword, StringComparison.OrdinalIgnoreCase) &&
                (i == 0 || char.IsWhiteSpace(text[i - 1])) &&
                (i + keyword.Length == text.Length || char.IsWhiteSpace(text[i + keyword.Length])))
            {
                return i;
            }
        }

        return -1;
    }

    private static void SkipWhitespace(string sql, ref int pos)
    {
        while (pos < sql.Length && char.IsWhiteSpace(sql[pos]))
        {
            pos++;
        }
    }
}
