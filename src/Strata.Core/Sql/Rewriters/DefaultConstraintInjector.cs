using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Catalog;

namespace Strata.Core.Sql.Rewriters;

public sealed record DefaultInjectionResult(
    InsertStmt Statement,
    IReadOnlyList<string> InjectedColumns,
    IReadOnlyList<string> ReplacedNullColumns);

/// <summary>
/// Injects registered column DEFAULT expressions into INSERT statements and
/// validates non-nullable column coverage against a schema catalog when provided.
/// </summary>
public sealed class DefaultConstraintInjector
{
    private readonly Dictionary<string, Dictionary<string, SqlExpr>> _defaults =
        new(StringComparer.OrdinalIgnoreCase);

    public bool ReplaceExplicitNulls { get; }

    public DefaultConstraintInjector(bool replaceExplicitNulls = false)
    {
        ReplaceExplicitNulls = replaceExplicitNulls;
    }

    public void RegisterDefault(string tableName, string columnName, SqlExpr defaultExpression)
    {
        if (string.IsNullOrWhiteSpace(tableName))
        {
            throw new ArgumentException("Table name cannot be null or empty.", nameof(tableName));
        }

        if (string.IsNullOrWhiteSpace(columnName))
        {
            throw new ArgumentException("Column name cannot be null or empty.", nameof(columnName));
        }

        ArgumentNullException.ThrowIfNull(defaultExpression);

        if (!_defaults.TryGetValue(tableName, out Dictionary<string, SqlExpr>? columns))
        {
            columns = new Dictionary<string, SqlExpr>(StringComparer.OrdinalIgnoreCase);
            _defaults[tableName] = columns;
        }

        columns[columnName] = defaultExpression;
    }

    public void RegisterDefaults(string tableName, IReadOnlyDictionary<string, SqlExpr> defaults)
    {
        ArgumentNullException.ThrowIfNull(defaults);
        foreach (KeyValuePair<string, SqlExpr> entry in defaults)
        {
            RegisterDefault(tableName, entry.Key, entry.Value);
        }
    }

    public bool RemoveDefault(string tableName, string columnName)
    {
        if (string.IsNullOrWhiteSpace(tableName) || string.IsNullOrWhiteSpace(columnName))
        {
            return false;
        }

        if (!_defaults.TryGetValue(tableName, out Dictionary<string, SqlExpr>? columns))
        {
            return false;
        }

        bool removed = columns.Remove(columnName);
        if (columns.Count == 0)
        {
            _defaults.Remove(tableName);
        }

        return removed;
    }

    public bool TryGetDefault(string tableName, string columnName, out SqlExpr? expression)
    {
        if (!string.IsNullOrWhiteSpace(tableName) &&
            !string.IsNullOrWhiteSpace(columnName) &&
            _defaults.TryGetValue(tableName, out Dictionary<string, SqlExpr>? columns) &&
            columns.TryGetValue(columnName, out expression))
        {
            return true;
        }

        expression = null;
        return false;
    }

    public IReadOnlyDictionary<string, SqlExpr> GetTableDefaults(string tableName)
    {
        if (string.IsNullOrWhiteSpace(tableName) ||
            !_defaults.TryGetValue(tableName, out Dictionary<string, SqlExpr>? columns))
        {
            return new Dictionary<string, SqlExpr>(StringComparer.OrdinalIgnoreCase);
        }

        return new Dictionary<string, SqlExpr>(columns, StringComparer.OrdinalIgnoreCase);
    }

    public DefaultInjectionResult Inject(InsertStmt insert, SchemaCatalog? catalog = null)
    {
        ArgumentNullException.ThrowIfNull(insert);

        TableSchema? schema = null;
        if (catalog is not null && !catalog.TryGetTable(insert.TableName, out schema))
        {
            throw new InvalidOperationException(
                $"Table '{insert.TableName}' does not exist in schema catalog.");
        }

        List<string> columns = ResolveInsertColumns(insert, schema);
        EnsureNoDuplicateColumns(insert.TableName, columns);

        if (columns.Count != insert.Values.Count)
        {
            throw new InvalidOperationException(
                $"INSERT into '{insert.TableName}' specifies {columns.Count} column(s) but provides {insert.Values.Count} value(s).");
        }

        List<SqlExpr> values = new(insert.Values);
        List<string> injected = new();
        List<string> replacedNulls = new();

        if (_defaults.TryGetValue(insert.TableName, out Dictionary<string, SqlExpr>? tableDefaults))
        {
            if (ReplaceExplicitNulls)
            {
                for (int i = 0; i < columns.Count; i++)
                {
                    if (values[i] is LiteralExpr { Value: null } &&
                        tableDefaults.TryGetValue(columns[i], out SqlExpr? defaultExpr))
                    {
                        values[i] = defaultExpr;
                        replacedNulls.Add(columns[i]);
                    }
                }
            }

            HashSet<string> present = new(columns, StringComparer.OrdinalIgnoreCase);
            IEnumerable<KeyValuePair<string, SqlExpr>> orderedDefaults = schema is not null
                ? OrderDefaultsBySchema(schema, tableDefaults)
                : tableDefaults;

            foreach (KeyValuePair<string, SqlExpr> entry in orderedDefaults)
            {
                if (present.Contains(entry.Key))
                {
                    continue;
                }

                columns.Add(entry.Key);
                values.Add(entry.Value);
                present.Add(entry.Key);
                injected.Add(entry.Key);
            }
        }

        if (schema is not null)
        {
            List<string> missingRequired = FindMissingRequiredColumns(schema, columns);
            if (missingRequired.Count > 0)
            {
                throw new InvalidOperationException(
                    $"INSERT into '{insert.TableName}' is missing required NOT NULL column(s) without defaults: {string.Join(", ", missingRequired)}.");
            }
        }

        InsertStmt rewritten = new(insert.TableName, columns, values);
        return new DefaultInjectionResult(rewritten, injected, replacedNulls);
    }

    public IReadOnlyList<string> FindMissingRequiredColumns(InsertStmt insert, SchemaCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(insert);
        ArgumentNullException.ThrowIfNull(catalog);

        if (!catalog.TryGetTable(insert.TableName, out TableSchema? schema) || schema is null)
        {
            throw new InvalidOperationException(
                $"Table '{insert.TableName}' does not exist in schema catalog.");
        }

        List<string> columns = ResolveInsertColumns(insert, schema);
        HashSet<string> covered = new(columns, StringComparer.OrdinalIgnoreCase);

        if (_defaults.TryGetValue(insert.TableName, out Dictionary<string, SqlExpr>? tableDefaults))
        {
            foreach (string col in tableDefaults.Keys)
            {
                covered.Add(col);
            }
        }

        return FindMissingRequiredColumns(schema, covered);
    }

    private static List<string> ResolveInsertColumns(InsertStmt insert, TableSchema? schema)
    {
        if (insert.Columns is not null)
        {
            return new List<string>(insert.Columns);
        }

        if (schema is not null)
        {
            return schema.Columns.Select(c => c.Name).ToList();
        }

        throw new InvalidOperationException(
            $"INSERT into '{insert.TableName}' omits column list and no schema catalog was provided.");
    }

    private static void EnsureNoDuplicateColumns(string tableName, IReadOnlyList<string> columns)
    {
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        foreach (string column in columns)
        {
            if (string.IsNullOrWhiteSpace(column))
            {
                throw new InvalidOperationException(
                    $"INSERT into '{tableName}' contains an empty column name.");
            }

            if (!seen.Add(column))
            {
                throw new InvalidOperationException(
                    $"INSERT into '{tableName}' specifies duplicate column '{column}'.");
            }
        }
    }

    private static IEnumerable<KeyValuePair<string, SqlExpr>> OrderDefaultsBySchema(
        TableSchema schema,
        IReadOnlyDictionary<string, SqlExpr> tableDefaults)
    {
        HashSet<string> yielded = new(StringComparer.OrdinalIgnoreCase);
        foreach (ColumnDefinition col in schema.Columns)
        {
            if (tableDefaults.TryGetValue(col.Name, out SqlExpr? expr))
            {
                yielded.Add(col.Name);
                yield return new KeyValuePair<string, SqlExpr>(col.Name, expr);
            }
        }

        foreach (KeyValuePair<string, SqlExpr> entry in tableDefaults)
        {
            if (!yielded.Contains(entry.Key))
            {
                yield return entry;
            }
        }
    }

    private static List<string> FindMissingRequiredColumns(TableSchema schema, IEnumerable<string> coveredColumns)
    {
        HashSet<string> covered = new(coveredColumns, StringComparer.OrdinalIgnoreCase);
        List<string> missing = new();
        foreach (ColumnDefinition col in schema.Columns)
        {
            if ((!col.IsNullable || col.IsPrimaryKey) && !covered.Contains(col.Name))
            {
                missing.Add(col.Name);
            }
        }

        return missing;
    }
}
