using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Strata.Core.Migrations.Archive;

public enum PortableSqlDialect
{
    AnsiSql,
    Postgres,
    Sqlite,
    SqlServer
}

public sealed record PortableColumnSpec(
    string Name,
    string LogicalType,
    bool Nullable = true,
    bool IsPrimaryKey = false,
    string? DefaultExpression = null,
    int? MaxLength = null,
    int? Precision = null,
    int? Scale = null);

public sealed record PortableForeignKeySpec(
    string Name,
    IReadOnlyList<string> LocalColumns,
    string TargetTable,
    IReadOnlyList<string> TargetColumns,
    string? OnDelete = null,
    string? OnUpdate = null);

public sealed record PortableIndexSpec(
    string Name,
    IReadOnlyList<string> Columns,
    bool IsUnique = false,
    string? FilterExpression = null);

public sealed record PortableTableSpec(
    string Schema,
    string Name,
    IReadOnlyList<PortableColumnSpec> Columns,
    IReadOnlyList<PortableForeignKeySpec>? ForeignKeys = null,
    IReadOnlyList<PortableIndexSpec>? Indexes = null);

public sealed class PortableDdlEmitter
{
    public string EmitTable(PortableTableSpec table, PortableSqlDialect dialect)
    {
        ArgumentNullException.ThrowIfNull(table);
        ValidateTable(table);

        var sb = new StringBuilder();
        AppendCreateTable(sb, table, dialect, includeForeignKeysInline: true);
        AppendIndexes(sb, table, dialect);
        return sb.ToString().TrimEnd();
    }

    public string EmitBundle(IReadOnlyList<PortableTableSpec> tables, PortableSqlDialect dialect)
    {
        ArgumentNullException.ThrowIfNull(tables);
        if (tables.Count == 0)
        {
            return string.Empty;
        }

        foreach (var table in tables)
        {
            ValidateTable(table);
        }

        var inlineFks = dialect == PortableSqlDialect.Sqlite;
        var sb = new StringBuilder();
        sb.Append("-- Dialect: ").Append(dialect).AppendLine();

        foreach (var table in tables)
        {
            AppendCreateTable(sb, table, dialect, inlineFks);
            sb.AppendLine();
        }

        if (!inlineFks)
        {
            foreach (var table in tables)
            {
                if (table.ForeignKeys is null || table.ForeignKeys.Count == 0)
                {
                    continue;
                }

                var tableRef = FormatTableName(table.Schema, table.Name, dialect);
                foreach (var fk in table.ForeignKeys)
                {
                    sb.Append("ALTER TABLE ")
                        .Append(tableRef)
                        .Append(" ADD CONSTRAINT ")
                        .Append(QuoteIdentifier(fk.Name, dialect))
                        .Append(' ')
                        .Append(FormatForeignKeyBody(fk, table.Schema, dialect))
                        .AppendLine(";");
                }
            }
        }

        foreach (var table in tables)
        {
            AppendIndexes(sb, table, dialect);
        }

        return sb.ToString().TrimEnd();
    }

    public string EmitDropTable(string schema, string name, PortableSqlDialect dialect)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Table name cannot be null or whitespace.", nameof(name));
        }

        var tableRef = FormatTableName(schema, name, dialect);
        if (dialect == PortableSqlDialect.SqlServer)
        {
            return $"IF OBJECT_ID(N'{EscapeSingleQuotes(tableRef)}', N'U') IS NOT NULL DROP TABLE {tableRef};";
        }

        return $"DROP TABLE IF EXISTS {tableRef};";
    }

    public string MapType(PortableColumnSpec column, PortableSqlDialect dialect)
    {
        ArgumentNullException.ThrowIfNull(column);
        var logical = column.LogicalType.Trim().ToLowerInvariant();
        return logical switch
        {
            "int" or "integer" => dialect == PortableSqlDialect.SqlServer ? "INT" : "INTEGER",
            "bigint" => "BIGINT",
            "bool" or "boolean" => dialect switch
            {
                PortableSqlDialect.SqlServer => "BIT",
                PortableSqlDialect.Sqlite => "INTEGER",
                _ => "BOOLEAN"
            },
            "text" => dialect == PortableSqlDialect.SqlServer ? "NVARCHAR(MAX)" : "TEXT",
            "varchar" => FormatVarchar(column.MaxLength, dialect),
            "decimal" or "numeric" => FormatDecimal(column.Precision, column.Scale),
            "timestamp" => dialect switch
            {
                PortableSqlDialect.Postgres => "TIMESTAMPTZ",
                PortableSqlDialect.SqlServer => "DATETIME2",
                PortableSqlDialect.Sqlite => "TEXT",
                _ => "TIMESTAMP"
            },
            "uuid" => dialect switch
            {
                PortableSqlDialect.Postgres => "UUID",
                PortableSqlDialect.SqlServer => "UNIQUEIDENTIFIER",
                _ => "VARCHAR(36)"
            },
            "blob" or "bytes" => dialect switch
            {
                PortableSqlDialect.Postgres => "BYTEA",
                PortableSqlDialect.SqlServer => "VARBINARY(MAX)",
                _ => "BLOB"
            },
            "json" => dialect switch
            {
                PortableSqlDialect.Postgres => "JSONB",
                PortableSqlDialect.SqlServer => "NVARCHAR(MAX)",
                _ => "TEXT"
            },
            _ => throw new NotSupportedException($"Unsupported logical column type '{column.LogicalType}'.")
        };
    }

    public string QuoteIdentifier(string identifier, PortableSqlDialect dialect)
    {
        if (string.IsNullOrWhiteSpace(identifier))
        {
            throw new ArgumentException("Identifier cannot be null or whitespace.", nameof(identifier));
        }

        if (dialect == PortableSqlDialect.SqlServer)
        {
            return $"[{identifier.Replace("]", "]]", StringComparison.Ordinal)}]";
        }

        return $"\"{identifier.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
    }

    private void AppendCreateTable(
        StringBuilder sb,
        PortableTableSpec table,
        PortableSqlDialect dialect,
        bool includeForeignKeysInline)
    {
        var tableRef = FormatTableName(table.Schema, table.Name, dialect);
        sb.Append("CREATE TABLE ").Append(tableRef).AppendLine(" (");

        var definitions = new List<string>();
        foreach (var col in table.Columns)
        {
            var colSql = new StringBuilder();
            colSql.Append("    ")
                .Append(QuoteIdentifier(col.Name, dialect))
                .Append(' ')
                .Append(MapType(col, dialect));
            if (!col.Nullable || col.IsPrimaryKey)
            {
                colSql.Append(" NOT NULL");
            }

            if (!string.IsNullOrWhiteSpace(col.DefaultExpression))
            {
                colSql.Append(" DEFAULT ").Append(col.DefaultExpression.Trim());
            }

            definitions.Add(colSql.ToString());
        }

        var pkCols = table.Columns.Where(c => c.IsPrimaryKey).Select(c => QuoteIdentifier(c.Name, dialect)).ToList();
        if (pkCols.Count > 0)
        {
            definitions.Add($"    CONSTRAINT {QuoteIdentifier($"pk_{table.Name}", dialect)} PRIMARY KEY ({string.Join(", ", pkCols)})");
        }

        if (includeForeignKeysInline && table.ForeignKeys is not null)
        {
            foreach (var fk in table.ForeignKeys)
            {
                definitions.Add($"    CONSTRAINT {QuoteIdentifier(fk.Name, dialect)} {FormatForeignKeyBody(fk, table.Schema, dialect)}");
            }
        }

        sb.AppendJoin($",{Environment.NewLine}", definitions);
        sb.AppendLine();
        sb.AppendLine(");");
    }

    private void AppendIndexes(StringBuilder sb, PortableTableSpec table, PortableSqlDialect dialect)
    {
        if (table.Indexes is null || table.Indexes.Count == 0)
        {
            return;
        }

        var tableRef = FormatTableName(table.Schema, table.Name, dialect);
        foreach (var idx in table.Indexes)
        {
            var unique = idx.IsUnique ? "UNIQUE " : string.Empty;
            var cols = string.Join(", ", idx.Columns.Select(c => QuoteIdentifier(c, dialect)));
            sb.Append($"CREATE {unique}INDEX {QuoteIdentifier(idx.Name, dialect)} ON {tableRef} ({cols})");
            if (!string.IsNullOrWhiteSpace(idx.FilterExpression))
            {
                sb.Append(" WHERE ").Append(idx.FilterExpression.Trim());
            }

            sb.AppendLine(";");
        }
    }

    private string FormatForeignKeyBody(PortableForeignKeySpec fk, string defaultSchema, PortableSqlDialect dialect)
    {
        var local = string.Join(", ", fk.LocalColumns.Select(c => QuoteIdentifier(c, dialect)));
        var targetCols = string.Join(", ", fk.TargetColumns.Select(c => QuoteIdentifier(c, dialect)));
        var targetRef = FormatTableName(defaultSchema, fk.TargetTable, dialect);
        var sb = new StringBuilder();
        sb.Append($"FOREIGN KEY ({local}) REFERENCES {targetRef} ({targetCols})");
        if (!string.IsNullOrWhiteSpace(fk.OnDelete))
        {
            sb.Append(" ON DELETE ").Append(fk.OnDelete.Trim().ToUpperInvariant());
        }

        if (!string.IsNullOrWhiteSpace(fk.OnUpdate))
        {
            sb.Append(" ON UPDATE ").Append(fk.OnUpdate.Trim().ToUpperInvariant());
        }

        return sb.ToString();
    }

    private string FormatTableName(string schema, string name, PortableSqlDialect dialect)
    {
        if (string.IsNullOrWhiteSpace(schema) || dialect == PortableSqlDialect.Sqlite)
        {
            return QuoteIdentifier(name, dialect);
        }

        return $"{QuoteIdentifier(schema, dialect)}.{QuoteIdentifier(name, dialect)}";
    }

    private static string FormatVarchar(int? maxLength, PortableSqlDialect dialect)
    {
        if (maxLength is null)
        {
            return dialect == PortableSqlDialect.SqlServer ? "NVARCHAR(255)" : "VARCHAR(255)";
        }

        if (maxLength <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxLength), "MaxLength must be greater than zero.");
        }

        return dialect == PortableSqlDialect.SqlServer ? $"NVARCHAR({maxLength})" : $"VARCHAR({maxLength})";
    }

    private static string FormatDecimal(int? precision, int? scale)
    {
        var p = precision ?? 18;
        var s = scale ?? 2;
        if (p <= 0 || s < 0 || s > p)
        {
            throw new ArgumentException($"Invalid decimal precision/scale ({p}, {s}).");
        }

        return $"DECIMAL({p}, {s})";
    }

    private static string EscapeSingleQuotes(string value)
    {
        return value.Replace("'", "''", StringComparison.Ordinal);
    }

    private static void ValidateTable(PortableTableSpec table)
    {
        if (string.IsNullOrWhiteSpace(table.Name))
        {
            throw new ArgumentException("Table name cannot be null or whitespace.", nameof(table));
        }

        if (table.Columns is null || table.Columns.Count == 0)
        {
            throw new ArgumentException($"Table '{table.Name}' must define at least one column.", nameof(table));
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var col in table.Columns)
        {
            if (string.IsNullOrWhiteSpace(col.Name))
            {
                throw new ArgumentException($"Table '{table.Name}' contains a column with an empty name.", nameof(table));
            }

            if (!seen.Add(col.Name))
            {
                throw new InvalidOperationException($"Duplicate column '{col.Name}' in table '{table.Name}'.");
            }
        }

        if (table.ForeignKeys is not null)
        {
            foreach (var fk in table.ForeignKeys)
            {
                if (fk.LocalColumns.Count == 0 || fk.LocalColumns.Count != fk.TargetColumns.Count)
                {
                    throw new InvalidOperationException($"Foreign key '{fk.Name}' has mismatched local and target columns.");
                }

                foreach (var localCol in fk.LocalColumns)
                {
                    if (!seen.Contains(localCol))
                    {
                        throw new InvalidOperationException($"Foreign key '{fk.Name}' references missing column '{localCol}'.");
                    }
                }
            }
        }
    }
}
