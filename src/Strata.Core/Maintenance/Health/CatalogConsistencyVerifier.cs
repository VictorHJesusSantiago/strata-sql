using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Maintenance.Health;

public enum CatalogIssueSeverity
{
    Warning = 0,
    Error = 1
}

public sealed record CatalogTable(int TableId, string Name, bool IsSystemTable = false);

public sealed record CatalogColumn(
    int TableId,
    int Ordinal,
    string Name,
    string DataType,
    bool IsNullable,
    bool IsPrimaryKey);

public sealed record CatalogIndex(
    int IndexId,
    int TableId,
    string Name,
    IReadOnlyList<string> ColumnNames,
    bool IsUnique);

public sealed record CatalogForeignKey(
    string Name,
    int SourceTableId,
    IReadOnlyList<string> SourceColumns,
    int TargetTableId,
    IReadOnlyList<string> TargetColumns);

public sealed record CatalogSnapshot(
    IReadOnlyList<CatalogTable> Tables,
    IReadOnlyList<CatalogColumn> Columns,
    IReadOnlyList<CatalogIndex> Indexes,
    IReadOnlyList<CatalogForeignKey> ForeignKeys);

public sealed record CatalogIssue(
    string Code,
    CatalogIssueSeverity Severity,
    string ObjectName,
    string Message);

public sealed record CatalogVerificationResult(
    bool IsConsistent,
    int ErrorCount,
    int WarningCount,
    IReadOnlyList<CatalogIssue> Issues);

public sealed class CatalogConsistencyVerifier
{
    public CatalogVerificationResult Verify(CatalogSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var issues = new List<CatalogIssue>();
        Dictionary<int, CatalogTable> tablesById = ValidateTables(snapshot.Tables, issues);
        Dictionary<int, Dictionary<string, CatalogColumn>> columnsByTable =
            ValidateColumns(snapshot.Columns, tablesById, issues);

        ValidateIndexes(snapshot.Indexes, tablesById, columnsByTable, issues);
        ValidateForeignKeys(snapshot.ForeignKeys, tablesById, columnsByTable, issues);
        DetectForeignKeyCycles(snapshot.ForeignKeys, tablesById, issues);

        int errorCount = issues.Count(static issue => issue.Severity == CatalogIssueSeverity.Error);
        int warningCount = issues.Count - errorCount;

        return new CatalogVerificationResult(errorCount == 0, errorCount, warningCount, issues);
    }

    private static Dictionary<int, CatalogTable> ValidateTables(
        IReadOnlyList<CatalogTable> tables,
        List<CatalogIssue> issues)
    {
        var byId = new Dictionary<int, CatalogTable>();
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (CatalogTable table in tables)
        {
            if (string.IsNullOrWhiteSpace(table.Name))
            {
                issues.Add(new CatalogIssue(
                    "CAT001",
                    CatalogIssueSeverity.Error,
                    $"Table#{table.TableId}",
                    "Table name cannot be empty or whitespace."));
            }
            else if (!seenNames.Add(table.Name))
            {
                issues.Add(new CatalogIssue(
                    "CAT002",
                    CatalogIssueSeverity.Error,
                    table.Name,
                    $"Duplicate table name '{table.Name}'."));
            }

            if (!byId.TryAdd(table.TableId, table))
            {
                issues.Add(new CatalogIssue(
                    "CAT003",
                    CatalogIssueSeverity.Error,
                    table.Name,
                    $"Duplicate table ID {table.TableId}."));
            }
        }

        return byId;
    }

    private static Dictionary<int, Dictionary<string, CatalogColumn>> ValidateColumns(
        IReadOnlyList<CatalogColumn> columns,
        Dictionary<int, CatalogTable> tablesById,
        List<CatalogIssue> issues)
    {
        var columnsByTable = new Dictionary<int, Dictionary<string, CatalogColumn>>();
        var ordinalsByTable = new Dictionary<int, HashSet<int>>();

        foreach (CatalogColumn column in columns)
        {
            if (!tablesById.TryGetValue(column.TableId, out CatalogTable? table))
            {
                issues.Add(new CatalogIssue(
                    "CAT010",
                    CatalogIssueSeverity.Error,
                    $"{column.Name}",
                    $"Column '{column.Name}' references missing table ID {column.TableId}."));
                continue;
            }

            if (!columnsByTable.TryGetValue(column.TableId, out Dictionary<string, CatalogColumn>? tableColumns))
            {
                tableColumns = new Dictionary<string, CatalogColumn>(StringComparer.OrdinalIgnoreCase);
                columnsByTable[column.TableId] = tableColumns;
                ordinalsByTable[column.TableId] = new HashSet<int>();
            }

            if (string.IsNullOrWhiteSpace(column.Name))
            {
                issues.Add(new CatalogIssue(
                    "CAT011",
                    CatalogIssueSeverity.Error,
                    table.Name,
                    $"Table '{table.Name}' has a column with an empty name at ordinal {column.Ordinal}."));
                continue;
            }

            if (!tableColumns.TryAdd(column.Name, column))
            {
                issues.Add(new CatalogIssue(
                    "CAT012",
                    CatalogIssueSeverity.Error,
                    $"{table.Name}.{column.Name}",
                    $"Duplicate column name '{column.Name}' in table '{table.Name}'."));
            }

            if (!ordinalsByTable[column.TableId].Add(column.Ordinal))
            {
                issues.Add(new CatalogIssue(
                    "CAT013",
                    CatalogIssueSeverity.Error,
                    $"{table.Name}.{column.Name}",
                    $"Duplicate column ordinal {column.Ordinal} in table '{table.Name}'."));
            }

            if (string.IsNullOrWhiteSpace(column.DataType))
            {
                issues.Add(new CatalogIssue(
                    "CAT014",
                    CatalogIssueSeverity.Error,
                    $"{table.Name}.{column.Name}",
                    $"Column '{table.Name}.{column.Name}' has an empty data type."));
            }

            if (column.IsPrimaryKey && column.IsNullable)
            {
                issues.Add(new CatalogIssue(
                    "CAT015",
                    CatalogIssueSeverity.Error,
                    $"{table.Name}.{column.Name}",
                    $"Primary key column '{table.Name}.{column.Name}' cannot be nullable."));
            }
        }

        return columnsByTable;
    }

    private static void ValidateIndexes(
        IReadOnlyList<CatalogIndex> indexes,
        Dictionary<int, CatalogTable> tablesById,
        Dictionary<int, Dictionary<string, CatalogColumn>> columnsByTable,
        List<CatalogIssue> issues)
    {
        var seenIndexNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (CatalogIndex index in indexes)
        {
            if (!seenIndexNames.Add(index.Name))
            {
                issues.Add(new CatalogIssue(
                    "CAT020",
                    CatalogIssueSeverity.Error,
                    index.Name,
                    $"Duplicate index name '{index.Name}'."));
            }

            if (!tablesById.TryGetValue(index.TableId, out CatalogTable? table))
            {
                issues.Add(new CatalogIssue(
                    "CAT021",
                    CatalogIssueSeverity.Error,
                    index.Name,
                    $"Index '{index.Name}' references missing table ID {index.TableId}."));
                continue;
            }

            if (index.ColumnNames.Count == 0)
            {
                issues.Add(new CatalogIssue(
                    "CAT022",
                    CatalogIssueSeverity.Error,
                    index.Name,
                    $"Index '{index.Name}' on table '{table.Name}' defines no columns."));
                continue;
            }

            columnsByTable.TryGetValue(index.TableId, out Dictionary<string, CatalogColumn>? tableColumns);
            var seenCols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string colName in index.ColumnNames)
            {
                if (!seenCols.Add(colName))
                {
                    issues.Add(new CatalogIssue(
                        "CAT023",
                        CatalogIssueSeverity.Warning,
                        index.Name,
                        $"Index '{index.Name}' lists column '{colName}' more than once."));
                }

                if (tableColumns is null || !tableColumns.ContainsKey(colName))
                {
                    issues.Add(new CatalogIssue(
                        "CAT024",
                        CatalogIssueSeverity.Error,
                        index.Name,
                        $"Index '{index.Name}' references missing column '{table.Name}.{colName}'."));
                }
            }
        }
    }

    private static void ValidateForeignKeys(
        IReadOnlyList<CatalogForeignKey> foreignKeys,
        Dictionary<int, CatalogTable> tablesById,
        Dictionary<int, Dictionary<string, CatalogColumn>> columnsByTable,
        List<CatalogIssue> issues)
    {
        foreach (CatalogForeignKey fk in foreignKeys)
        {
            bool sourceExists = tablesById.TryGetValue(fk.SourceTableId, out CatalogTable? sourceTable);
            bool targetExists = tablesById.TryGetValue(fk.TargetTableId, out CatalogTable? targetTable);

            if (!sourceExists || !targetExists)
            {
                issues.Add(new CatalogIssue(
                    "CAT030",
                    CatalogIssueSeverity.Error,
                    fk.Name,
                    $"Foreign key '{fk.Name}' references missing table (source={fk.SourceTableId}, target={fk.TargetTableId})."));
                continue;
            }

            if (fk.SourceColumns.Count == 0 || fk.SourceColumns.Count != fk.TargetColumns.Count)
            {
                issues.Add(new CatalogIssue(
                    "CAT031",
                    CatalogIssueSeverity.Error,
                    fk.Name,
                    $"Foreign key '{fk.Name}' column count mismatch ({fk.SourceColumns.Count} -> {fk.TargetColumns.Count})."));
                continue;
            }

            columnsByTable.TryGetValue(fk.SourceTableId, out Dictionary<string, CatalogColumn>? srcCols);
            columnsByTable.TryGetValue(fk.TargetTableId, out Dictionary<string, CatalogColumn>? tgtCols);

            for (int i = 0; i < fk.SourceColumns.Count; i++)
            {
                string srcName = fk.SourceColumns[i];
                string tgtName = fk.TargetColumns[i];

                CatalogColumn? srcCol = srcCols is not null && srcCols.TryGetValue(srcName, out CatalogColumn? sc) ? sc : null;
                CatalogColumn? tgtCol = tgtCols is not null && tgtCols.TryGetValue(tgtName, out CatalogColumn? tc) ? tc : null;

                if (srcCol is null || tgtCol is null)
                {
                    issues.Add(new CatalogIssue(
                        "CAT032",
                        CatalogIssueSeverity.Error,
                        fk.Name,
                        $"Foreign key '{fk.Name}' references missing column mapping '{sourceTable!.Name}.{srcName}' -> '{targetTable!.Name}.{tgtName}'."));
                    continue;
                }

                if (!string.Equals(srcCol.DataType, tgtCol.DataType, StringComparison.OrdinalIgnoreCase))
                {
                    issues.Add(new CatalogIssue(
                        "CAT033",
                        CatalogIssueSeverity.Error,
                        fk.Name,
                        $"Foreign key '{fk.Name}' type mismatch: {srcCol.DataType} vs {tgtCol.DataType}."));
                }
            }
        }
    }

    private static void DetectForeignKeyCycles(
        IReadOnlyList<CatalogForeignKey> foreignKeys,
        Dictionary<int, CatalogTable> tablesById,
        List<CatalogIssue> issues)
    {
        var graph = new Dictionary<int, List<int>>();
        foreach (CatalogForeignKey fk in foreignKeys)
        {
            if (!tablesById.ContainsKey(fk.SourceTableId) || !tablesById.ContainsKey(fk.TargetTableId))
            {
                continue;
            }

            if (!graph.TryGetValue(fk.SourceTableId, out List<int>? targets))
            {
                targets = new List<int>();
                graph[fk.SourceTableId] = targets;
            }

            targets.Add(fk.TargetTableId);
        }

        var state = new Dictionary<int, int>();
        var reportedCycles = new HashSet<int>();

        foreach (int node in graph.Keys)
        {
            if (state.GetValueOrDefault(node) == 0)
            {
                Visit(node, graph, state, tablesById, reportedCycles, issues);
            }
        }
    }

    private static void Visit(
        int node,
        Dictionary<int, List<int>> graph,
        Dictionary<int, int> state,
        Dictionary<int, CatalogTable> tablesById,
        HashSet<int> reportedCycles,
        List<CatalogIssue> issues)
    {
        state[node] = 1;
        if (graph.TryGetValue(node, out List<int>? neighbors))
        {
            foreach (int next in neighbors)
            {
                int nextState = state.GetValueOrDefault(next);
                if (nextState == 1 && reportedCycles.Add(next))
                {
                    string tableName = tablesById[next].Name;
                    issues.Add(new CatalogIssue(
                        "CAT034",
                        CatalogIssueSeverity.Warning,
                        tableName,
                        $"Circular foreign key dependency involves table '{tableName}'."));
                }
                else if (nextState == 0)
                {
                    Visit(next, graph, state, tablesById, reportedCycles, issues);
                }
            }
        }

        state[node] = 2;
    }
}
