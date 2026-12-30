using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Strata.Cli.BulkIo;

public enum SqlDumpDialect
{
    Ansi,
    Postgres,
    MySql,
    Sqlite
}

public sealed record SqlDumpColumn(
    string Name,
    string SqlType,
    bool IsNullable = true,
    bool IsPrimaryKey = false);

public sealed record SqlDumpTable(
    string Name,
    IReadOnlyList<SqlDumpColumn> Columns,
    IReadOnlyList<object?[]> Rows);

public sealed record SqlDumpOptions
{
    public SqlDumpDialect Dialect { get; init; } = SqlDumpDialect.Ansi;
    public bool IncludeDropTable { get; init; }
    public bool IncludeCreateTable { get; init; } = true;
    public bool IncludeTransaction { get; init; } = true;
    public int BatchInsertSize { get; init; } = 100;
    public string? SchemaName { get; init; }
    public bool IncludeHeaderComments { get; init; } = true;
}

public sealed class SqlDumpScriptExporter
{
    public string ExportTable(SqlDumpTable table, SqlDumpOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(table);
        return ExportDatabase([table], options);
    }

    public string ExportDatabase(IReadOnlyList<SqlDumpTable> tables, SqlDumpOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(tables);
        SqlDumpOptions cfg = options ?? new SqlDumpOptions();
        ArgumentOutOfRangeException.ThrowIfLessThan(cfg.BatchInsertSize, 1);

        var sb = new StringBuilder();
        if (cfg.IncludeHeaderComments)
        {
            sb.AppendLine($"-- Strata SQL Dump ({cfg.Dialect})");
            sb.AppendLine($"-- Tables: {tables.Count}");
            sb.AppendLine();
        }

        if (cfg.IncludeTransaction)
        {
            sb.AppendLine(cfg.Dialect == SqlDumpDialect.MySql ? "START TRANSACTION;" : "BEGIN;");
            sb.AppendLine();
        }

        foreach (SqlDumpTable table in tables)
        {
            ValidateTable(table);
            string qualifiedName = FormatTableName(table.Name, cfg);

            if (cfg.IncludeHeaderComments)
            {
                sb.AppendLine($"-- Table: {qualifiedName} ({table.Rows.Count} rows)");
            }

            if (cfg.IncludeDropTable)
            {
                sb.AppendLine($"DROP TABLE IF EXISTS {qualifiedName};");
            }

            if (cfg.IncludeCreateTable)
            {
                AppendCreateTable(sb, qualifiedName, table, cfg.Dialect);
            }

            if (table.Rows.Count > 0)
            {
                AppendInsertBatches(sb, qualifiedName, table, cfg);
            }

            sb.AppendLine();
        }

        if (cfg.IncludeTransaction)
        {
            sb.AppendLine("COMMIT;");
        }

        return sb.ToString();
    }

    public string FormatLiteral(object? value, SqlDumpDialect dialect)
    {
        if (value is null || value is DBNull)
        {
            return "NULL";
        }

        return value switch
        {
            bool b => dialect == SqlDumpDialect.Sqlite ? (b ? "1" : "0") : (b ? "TRUE" : "FALSE"),
            byte or sbyte or short or ushort or int or uint or long or ulong =>
                Convert.ToString(value, CultureInfo.InvariantCulture) ?? "0",
            decimal m => m.ToString(CultureInfo.InvariantCulture),
            float f => FormatFloatingPoint(f),
            double d => FormatFloatingPoint(d),
            DateTime dt => FormatString(dt.ToString("O", CultureInfo.InvariantCulture), dialect),
            DateTimeOffset dto => FormatString(dto.ToString("O", CultureInfo.InvariantCulture), dialect),
            Guid g => FormatString(g.ToString("D"), dialect),
            byte[] bytes => FormatBinary(bytes, dialect),
            string s => FormatString(s, dialect),
            _ => FormatString(Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty, dialect)
        };
    }

    public string QuoteIdentifier(string identifier, SqlDumpDialect dialect)
    {
        if (string.IsNullOrWhiteSpace(identifier))
        {
            throw new ArgumentException("Identifier cannot be null or whitespace.", nameof(identifier));
        }

        if (dialect == SqlDumpDialect.MySql)
        {
            return $"`{identifier.Replace("`", "``", StringComparison.Ordinal)}`";
        }

        return $"\"{identifier.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
    }

    private void AppendCreateTable(
        StringBuilder sb,
        string qualifiedName,
        SqlDumpTable table,
        SqlDumpDialect dialect)
    {
        sb.AppendLine($"CREATE TABLE {qualifiedName} (");
        var primaryKeys = table.Columns.Where(c => c.IsPrimaryKey).Select(c => QuoteIdentifier(c.Name, dialect)).ToList();

        for (int i = 0; i < table.Columns.Count; i++)
        {
            SqlDumpColumn col = table.Columns[i];
            string nullability = col.IsNullable && !col.IsPrimaryKey ? string.Empty : " NOT NULL";
            string comma = i < table.Columns.Count - 1 || primaryKeys.Count > 0 ? "," : string.Empty;
            sb.AppendLine($"    {QuoteIdentifier(col.Name, dialect)} {col.SqlType}{nullability}{comma}");
        }

        if (primaryKeys.Count > 0)
        {
            sb.AppendLine($"    PRIMARY KEY ({string.Join(", ", primaryKeys)})");
        }

        sb.AppendLine(");");
    }

    private void AppendInsertBatches(
        StringBuilder sb,
        string qualifiedName,
        SqlDumpTable table,
        SqlDumpOptions cfg)
    {
        string colList = string.Join(", ", table.Columns.Select(c => QuoteIdentifier(c.Name, cfg.Dialect)));
        int colCount = table.Columns.Count;

        for (int offset = 0; offset < table.Rows.Count; offset += cfg.BatchInsertSize)
        {
            int count = Math.Min(cfg.BatchInsertSize, table.Rows.Count - offset);
            sb.Append($"INSERT INTO {qualifiedName} ({colList}) VALUES");

            if (count == 1)
            {
                sb.Append(' ');
                AppendRowTuple(sb, table.Rows[offset], colCount, cfg.Dialect);
                sb.AppendLine(";");
                continue;
            }

            sb.AppendLine();
            for (int i = 0; i < count; i++)
            {
                sb.Append("    ");
                AppendRowTuple(sb, table.Rows[offset + i], colCount, cfg.Dialect);
                sb.AppendLine(i < count - 1 ? "," : ";");
            }
        }
    }

    private void AppendRowTuple(StringBuilder sb, object?[] row, int expectedColumns, SqlDumpDialect dialect)
    {
        if (row.Length != expectedColumns)
        {
            throw new ArgumentException(
                $"Row length ({row.Length}) does not match column count ({expectedColumns}).",
                nameof(row));
        }

        sb.Append('(');
        for (int i = 0; i < expectedColumns; i++)
        {
            if (i > 0)
            {
                sb.Append(", ");
            }

            sb.Append(FormatLiteral(row[i], dialect));
        }

        sb.Append(')');
    }

    private string FormatTableName(string tableName, SqlDumpOptions cfg)
    {
        string quotedTable = QuoteIdentifier(tableName, cfg.Dialect);
        if (string.IsNullOrWhiteSpace(cfg.SchemaName))
        {
            return quotedTable;
        }

        return $"{QuoteIdentifier(cfg.SchemaName, cfg.Dialect)}.{quotedTable}";
    }

    private static string FormatFloatingPoint(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            return "NULL";
        }

        return value.ToString("G17", CultureInfo.InvariantCulture);
    }

    private static string FormatString(string value, SqlDumpDialect dialect)
    {
        string escaped = dialect == SqlDumpDialect.MySql
            ? value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "\\'", StringComparison.Ordinal)
            : value.Replace("'", "''", StringComparison.Ordinal);
        return $"'{escaped}'";
    }

    private static string FormatBinary(byte[] bytes, SqlDumpDialect dialect)
    {
        string hex = Convert.ToHexString(bytes);
        return dialect == SqlDumpDialect.Postgres ? $"'\\x{hex}'::bytea" : $"X'{hex}'";
    }

    private static void ValidateTable(SqlDumpTable table)
    {
        if (string.IsNullOrWhiteSpace(table.Name))
        {
            throw new ArgumentException("Table name cannot be null or whitespace.", nameof(table));
        }

        if (table.Columns.Count == 0)
        {
            throw new ArgumentException($"Table '{table.Name}' must define at least one column.", nameof(table));
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (SqlDumpColumn col in table.Columns)
        {
            if (string.IsNullOrWhiteSpace(col.Name))
            {
                throw new ArgumentException($"Table '{table.Name}' contains a column with an empty name.", nameof(table));
            }

            if (string.IsNullOrWhiteSpace(col.SqlType))
            {
                throw new ArgumentException($"Column '{col.Name}' in table '{table.Name}' must specify a SQL type.", nameof(table));
            }

            if (!seen.Add(col.Name))
            {
                throw new ArgumentException($"Duplicate column '{col.Name}' in table '{table.Name}'.", nameof(table));
            }
        }
    }
}
