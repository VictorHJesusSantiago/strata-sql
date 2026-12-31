using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Strata.Core.Migrations.Compare;

public enum SqlDialect
{
    PostgreSql,
    SqlServer,
    Sqlite
}

public sealed record IndexDiffItem(
    string Action,
    string TableName,
    string IndexName,
    string UpSql,
    string DownSql);

public sealed record IndexDiffPlan(
    SqlDialect Dialect,
    IReadOnlyList<IndexDiffItem> Operations)
{
    public bool HasChanges => Operations.Count > 0;

    public string BuildUpScript()
    {
        return string.Join(Environment.NewLine, Operations.Select(op => op.UpSql));
    }

    public string BuildDownScript()
    {
        return string.Join(Environment.NewLine, Operations.Reverse().Select(op => op.DownSql));
    }
}

public sealed class IndexDiffScriptGenerator
{
    public IndexDiffPlan GeneratePlan(
        CatalogSnapshot baseline,
        CatalogSnapshot target,
        SqlDialect dialect,
        bool useConcurrentWhenSupported = false,
        bool includeDroppedTables = false)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(target);

        List<IndexDiffItem> operations = new();
        Dictionary<string, TableSnapshot> baselineTables = baseline.Tables.ToDictionary(t => t.FullName, StringComparer.OrdinalIgnoreCase);
        Dictionary<string, TableSnapshot> targetTables = target.Tables.ToDictionary(t => t.FullName, StringComparer.OrdinalIgnoreCase);

        foreach ((string tableName, TableSnapshot oldTable) in baselineTables.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (!targetTables.TryGetValue(tableName, out TableSnapshot? newTable))
            {
                if (!includeDroppedTables)
                {
                    continue;
                }

                foreach (IndexSnapshot oldIndex in oldTable.Indexes.OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase))
                {
                    operations.Add(new IndexDiffItem(
                        "DROP",
                        oldTable.FullName,
                        oldIndex.Name,
                        BuildDropIndexSql(oldTable, oldIndex, dialect, useConcurrentWhenSupported),
                        BuildCreateIndexSql(oldTable, oldIndex, dialect, useConcurrentWhenSupported)));
                }

                continue;
            }

            DiffTableIndexes(oldTable, newTable, dialect, useConcurrentWhenSupported, operations);
        }

        foreach ((string tableName, TableSnapshot newTable) in targetTables.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (baselineTables.ContainsKey(tableName))
            {
                continue;
            }

            foreach (IndexSnapshot newIndex in newTable.Indexes.OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase))
            {
                operations.Add(new IndexDiffItem(
                    "CREATE",
                    newTable.FullName,
                    newIndex.Name,
                    BuildCreateIndexSql(newTable, newIndex, dialect, useConcurrentWhenSupported),
                    BuildDropIndexSql(newTable, newIndex, dialect, useConcurrentWhenSupported)));
            }
        }

        return new IndexDiffPlan(dialect, operations);
    }

    private static void DiffTableIndexes(
        TableSnapshot oldTable,
        TableSnapshot newTable,
        SqlDialect dialect,
        bool concurrent,
        List<IndexDiffItem> operations)
    {
        Dictionary<string, IndexSnapshot> oldMap = oldTable.Indexes.ToDictionary(i => i.Name, StringComparer.OrdinalIgnoreCase);
        Dictionary<string, IndexSnapshot> newMap = newTable.Indexes.ToDictionary(i => i.Name, StringComparer.OrdinalIgnoreCase);

        foreach (IndexSnapshot oldIndex in oldTable.Indexes.OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (!newMap.TryGetValue(oldIndex.Name, out IndexSnapshot? newIndex))
            {
                operations.Add(new IndexDiffItem(
                    "DROP",
                    oldTable.FullName,
                    oldIndex.Name,
                    BuildDropIndexSql(oldTable, oldIndex, dialect, concurrent),
                    BuildCreateIndexSql(oldTable, oldIndex, dialect, concurrent)));
                continue;
            }

            if (!AreIndexesEquivalent(oldIndex, newIndex))
            {
                string upSql = BuildDropIndexSql(oldTable, oldIndex, dialect, concurrent)
                    + Environment.NewLine
                    + BuildCreateIndexSql(newTable, newIndex, dialect, concurrent);
                string downSql = BuildDropIndexSql(newTable, newIndex, dialect, concurrent)
                    + Environment.NewLine
                    + BuildCreateIndexSql(oldTable, oldIndex, dialect, concurrent);
                operations.Add(new IndexDiffItem("RECREATE", newTable.FullName, newIndex.Name, upSql, downSql));
            }
        }

        foreach (IndexSnapshot newIndex in newTable.Indexes.OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (!oldMap.ContainsKey(newIndex.Name))
            {
                operations.Add(new IndexDiffItem(
                    "CREATE",
                    newTable.FullName,
                    newIndex.Name,
                    BuildCreateIndexSql(newTable, newIndex, dialect, concurrent),
                    BuildDropIndexSql(newTable, newIndex, dialect, concurrent)));
            }
        }
    }

    private static bool AreIndexesEquivalent(IndexSnapshot left, IndexSnapshot right)
    {
        if (left.IsUnique != right.IsUnique || left.IsClustered != right.IsClustered)
        {
            return false;
        }

        string leftFilter = string.IsNullOrWhiteSpace(left.FilterExpression) ? string.Empty : left.FilterExpression.Trim();
        string rightFilter = string.IsNullOrWhiteSpace(right.FilterExpression) ? string.Empty : right.FilterExpression.Trim();
        if (!string.Equals(leftFilter, rightFilter, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (left.Columns.Count != right.Columns.Count)
        {
            return false;
        }

        for (int i = 0; i < left.Columns.Count; i++)
        {
            if (!string.Equals(left.Columns[i].Trim(), right.Columns[i].Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    public static string BuildCreateIndexSql(TableSnapshot table, IndexSnapshot index, SqlDialect dialect, bool concurrent)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(index);

        StringBuilder sb = new();
        sb.Append("CREATE ");
        if (index.IsUnique)
        {
            sb.Append("UNIQUE ");
        }

        if (dialect == SqlDialect.SqlServer && index.IsClustered)
        {
            sb.Append("CLUSTERED ");
        }

        sb.Append("INDEX ");
        if (dialect == SqlDialect.PostgreSql && concurrent)
        {
            sb.Append("CONCURRENTLY ");
        }

        sb.Append(QuoteIdentifier(index.Name, dialect));
        sb.Append(" ON ");
        sb.Append(FormatTableName(table, dialect));
        sb.Append(" (");
        sb.Append(string.Join(", ", index.Columns.Select(c => QuoteIdentifier(c, dialect))));
        sb.Append(')');

        if (!string.IsNullOrWhiteSpace(index.FilterExpression))
        {
            sb.Append(" WHERE ");
            sb.Append(index.FilterExpression.Trim());
        }

        sb.Append(';');
        return sb.ToString();
    }

    public static string BuildDropIndexSql(TableSnapshot table, IndexSnapshot index, SqlDialect dialect, bool concurrent)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(index);

        return dialect switch
        {
            SqlDialect.SqlServer => $"DROP INDEX IF EXISTS {QuoteIdentifier(index.Name, dialect)} ON {FormatTableName(table, dialect)};",
            SqlDialect.PostgreSql => BuildPostgresDropIndex(table, index, concurrent),
            SqlDialect.Sqlite => $"DROP INDEX IF EXISTS {FormatSchemaQualifiedName(table.Schema, index.Name, dialect)};",
            _ => throw new ArgumentOutOfRangeException(nameof(dialect), dialect, "Unsupported SQL dialect.")
        };
    }

    private static string BuildPostgresDropIndex(TableSnapshot table, IndexSnapshot index, bool concurrent)
    {
        string concurrently = concurrent ? "CONCURRENTLY " : string.Empty;
        return $"DROP INDEX {concurrently}IF EXISTS {FormatSchemaQualifiedName(table.Schema, index.Name, SqlDialect.PostgreSql)};";
    }

    private static string FormatTableName(TableSnapshot table, SqlDialect dialect)
    {
        return FormatSchemaQualifiedName(table.Schema, table.Name, dialect);
    }

    private static string FormatSchemaQualifiedName(string schema, string name, SqlDialect dialect)
    {
        if (string.IsNullOrWhiteSpace(schema))
        {
            return QuoteIdentifier(name, dialect);
        }

        return $"{QuoteIdentifier(schema, dialect)}.{QuoteIdentifier(name, dialect)}";
    }

    public static string QuoteIdentifier(string identifier, SqlDialect dialect)
    {
        if (string.IsNullOrWhiteSpace(identifier))
        {
            throw new ArgumentException("Identifier must not be empty.", nameof(identifier));
        }

        string trimmed = identifier.Trim();
        return dialect switch
        {
            SqlDialect.SqlServer => $"[{trimmed.Replace("]", "]]", StringComparison.Ordinal)}]",
            SqlDialect.PostgreSql or SqlDialect.Sqlite => $"\"{trimmed.Replace("\"", "\"\"", StringComparison.Ordinal)}\"",
            _ => throw new ArgumentOutOfRangeException(nameof(dialect), dialect, "Unsupported SQL dialect.")
        };
    }
}
