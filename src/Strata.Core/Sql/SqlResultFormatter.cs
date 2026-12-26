using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;

namespace Strata.Core.Sql;

/// <summary>
/// Formatador tabular Unicode, CSV e JSON para resultados de consultas SQL no console PT-BR.
/// </summary>
public static class SqlResultFormatter
{
    public static string ToAlignedTable(QueryResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (result.ExplainPlan is not null)
        {
            return result.ExplainPlan;
        }
        if (result.Columns.Count == 0)
        {
            return result.Message;
        }

        int colCount = result.Columns.Count;
        int[] widths = new int[colCount];
        for (int c = 0; c < colCount; c++)
        {
            widths[c] = result.Columns[c].Length;
        }

        List<string[]> formattedRows = new(result.Rows.Count);
        foreach (var row in result.Rows)
        {
            string[] cells = new string[colCount];
            for (int c = 0; c < colCount; c++)
            {
                string val = c < row.Length ? row[c].FormatDisplay() : "NULL";
                cells[c] = val;
                if (val.Length > widths[c])
                {
                    widths[c] = val.Length;
                }
            }
            formattedRows.Add(cells);
        }

        StringBuilder sb = new();
        AppendRow(sb, result.Columns, widths);
        AppendSeparator(sb, widths);
        foreach (string[] r in formattedRows)
        {
            AppendRow(sb, r, widths);
        }
        sb.Append(result.Message);
        return sb.ToString();
    }

    public static string ToCsv(QueryResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        StringBuilder sb = new();
        sb.AppendLine(string.Join(",", EscapeCsvRow(result.Columns)));
        foreach (var row in result.Rows)
        {
            string[] vals = new string[row.Length];
            for (int i = 0; i < row.Length; i++)
            {
                vals[i] = row[i].FormatDisplay();
            }
            sb.AppendLine(string.Join(",", EscapeCsvRow(vals)));
        }
        return sb.ToString().TrimEnd();
    }

    public static string ToJson(QueryResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        List<Dictionary<string, object?>> objects = new(result.Rows.Count);
        foreach (var row in result.Rows)
        {
            Dictionary<string, object?> obj = new(StringComparer.Ordinal);
            for (int i = 0; i < result.Columns.Count && i < row.Length; i++)
            {
                var cell = row[i];
                obj[result.Columns[i]] = cell.IsNull ? null : cell.Type switch
                {
                    Catalog.ColumnType.Int => cell.IntValue,
                    Catalog.ColumnType.Real => cell.RealValue,
                    Catalog.ColumnType.Bool => cell.BoolValue,
                    _ => cell.TextValue
                };
            }
            objects.Add(obj);
        }
        return JsonSerializer.Serialize(objects, new JsonSerializerOptions { WriteIndented = true });
    }

    private static void AppendRow(StringBuilder sb, IReadOnlyList<string> cells, int[] widths)
    {
        sb.Append("| ");
        for (int i = 0; i < widths.Length; i++)
        {
            string text = i < cells.Count ? cells[i] : string.Empty;
            sb.Append(text.PadRight(widths[i]));
            sb.Append(" | ");
        }
        sb.AppendLine();
    }

    private static void AppendSeparator(StringBuilder sb, int[] widths)
    {
        sb.Append("+-");
        for (int i = 0; i < widths.Length; i++)
        {
            sb.Append(new string('-', widths[i]));
            sb.Append("-+-");
        }
        sb.AppendLine();
    }

    private static string[] EscapeCsvRow(IReadOnlyList<string> values)
    {
        string[] escaped = new string[values.Count];
        for (int i = 0; i < values.Count; i++)
        {
            string v = values[i];
            escaped[i] = v.Contains(',') || v.Contains('"') || v.Contains('\n')
                ? $"\"{v.Replace("\"", "\"\"", StringComparison.Ordinal)}\""
                : v;
        }
        return escaped;
    }
}
