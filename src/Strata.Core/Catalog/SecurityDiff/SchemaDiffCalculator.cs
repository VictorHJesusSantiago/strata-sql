using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Strata.Core.Catalog;

namespace Strata.Core.Catalog.SecurityDiff;

public enum DiffChangeKind
{
    TableAdded = 1,
    TableDropped = 2,
    ColumnAdded = 3,
    ColumnDropped = 4,
    ColumnModified = 5,
    OwnershipChanged = 6,
    PrivilegeGranted = 7,
    PrivilegeRevoked = 8,
    ComputedColumnChanged = 9,
    CollationChanged = 10
}

public enum DiffSeverity
{
    Safe = 1,
    Warning = 2,
    Breaking = 3
}

public sealed record SchemaDiffOperation(
    DiffChangeKind Kind,
    DiffSeverity Severity,
    string TargetObject,
    string Description,
    string MigrationSql);

public sealed record CatalogSnapshotDescriptor(
    SchemaCatalog Catalog,
    IReadOnlyDictionary<string, string>? ColumnCollations = null,
    TableOwnershipTracker? Ownership = null,
    ColumnPrivilegeMatrix? Privileges = null,
    ComputedColumnEvaluator? ComputedColumns = null,
    string SchemaName = "public");

public sealed record SchemaDiffResult(
    IReadOnlyList<SchemaDiffOperation> Operations,
    bool HasBreakingChanges,
    int SafeCount,
    int WarningCount,
    int BreakingCount)
{
    public string FormatMigrationScript()
    {
        if (Operations.Count == 0)
        {
            return "-- Nenhuma divergência estrutural ou de segurança detectada.";
        }
        StringBuilder sb = new();
        foreach (SchemaDiffOperation op in Operations)
        {
            sb.AppendLine($"-- [{op.Severity}] {op.Kind}: {op.Description}");
            sb.AppendLine(op.MigrationSql);
        }
        return sb.ToString().TrimEnd();
    }
}

/// <summary>
/// Calcula diferenças estruturais, de collation, colunas computadas, propriedade e privilégios
/// entre dois snapshots do catálogo, classificando riscos e gerando script ordenado de migração.
/// </summary>
public sealed class SchemaDiffCalculator
{
    private readonly CollationRegistry _collations;

    public SchemaDiffCalculator(CollationRegistry? collations = null)
    {
        _collations = collations ?? new CollationRegistry();
    }

    public SchemaDiffResult ComputeDiff(SchemaCatalog baseline, SchemaCatalog target)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(target);
        return ComputeDiff(new CatalogSnapshotDescriptor(baseline), new CatalogSnapshotDescriptor(target));
    }

    public SchemaDiffResult ComputeDiff(CatalogSnapshotDescriptor baseline, CatalogSnapshotDescriptor target)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(baseline.Catalog);
        ArgumentNullException.ThrowIfNull(target.Catalog);

        List<SchemaDiffOperation> ops = new();
        Dictionary<string, TableSchema> baseTables = baseline.Catalog.Tables
            .ToDictionary(t => t.Name, StringComparer.OrdinalIgnoreCase);
        Dictionary<string, TableSchema> targetTables = target.Catalog.Tables
            .ToDictionary(t => t.Name, StringComparer.OrdinalIgnoreCase);

        foreach (string tableName in baseTables.Keys.OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
        {
            if (!targetTables.ContainsKey(tableName))
            {
                ops.Add(new SchemaDiffOperation(
                    DiffChangeKind.TableDropped,
                    DiffSeverity.Breaking,
                    tableName,
                    $"Tabela '{tableName}' removida no catálogo alvo.",
                    $"DROP TABLE {tableName};"));
            }
        }

        foreach (string tableName in targetTables.Keys.OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
        {
            TableSchema targetTable = targetTables[tableName];
            if (!baseTables.TryGetValue(tableName, out TableSchema? baseTable))
            {
                ops.Add(new SchemaDiffOperation(
                    DiffChangeKind.TableAdded,
                    DiffSeverity.Safe,
                    tableName,
                    $"Tabela '{tableName}' adicionada com {targetTable.Columns.Count} coluna(s).",
                    BuildCreateTableDdl(targetTable, target)));
                CompareOwnership(tableName, baseline, target, isNewTable: true, ops);
                continue;
            }

            CompareTableColumns(baseTable, targetTable, baseline, target, ops);
            CompareComputedColumns(tableName, baseline, target, ops);
            CompareOwnership(tableName, baseline, target, isNewTable: false, ops);
        }

        ComparePrivileges(baseline.Privileges, target.Privileges, ops);

        List<SchemaDiffOperation> ordered = ops
            .OrderBy(o => GetExecutionPhase(o.Kind))
            .ThenBy(o => o.TargetObject, StringComparer.OrdinalIgnoreCase)
            .ThenBy(o => o.Kind)
            .ToList();

        int safe = ordered.Count(o => o.Severity == DiffSeverity.Safe);
        int warning = ordered.Count(o => o.Severity == DiffSeverity.Warning);
        int breaking = ordered.Count(o => o.Severity == DiffSeverity.Breaking);
        return new SchemaDiffResult(ordered, breaking > 0, safe, warning, breaking);
    }

    public static string FormatReport(SchemaDiffResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        StringBuilder sb = new();
        sb.AppendLine("=== Relatório de Diff do Catálogo e Segurança ===");
        sb.AppendLine($"Operações : {result.Operations.Count} (Safe={result.SafeCount}, Warning={result.WarningCount}, Breaking={result.BreakingCount})");
        sb.AppendLine($"Risco     : {(result.HasBreakingChanges ? "Contém alterações destrutivas (BREAKING)" : "Compatível / sem quebras destrutivas")}");
        foreach (SchemaDiffOperation op in result.Operations)
        {
            sb.AppendLine($"- [{op.Severity}] {op.TargetObject}: {op.Description}");
        }
        return sb.ToString().TrimEnd();
    }

    private void CompareTableColumns(
        TableSchema baselineTable,
        TableSchema targetTable,
        CatalogSnapshotDescriptor baseline,
        CatalogSnapshotDescriptor target,
        List<SchemaDiffOperation> ops)
    {
        Dictionary<string, ColumnDefinition> baseCols = baselineTable.Columns
            .ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);
        Dictionary<string, ColumnDefinition> targetCols = targetTable.Columns
            .ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);

        foreach (ColumnDefinition oldCol in baselineTable.Columns)
        {
            if (!targetCols.ContainsKey(oldCol.Name))
            {
                string fq = $"{baselineTable.Name}.{oldCol.Name}";
                ops.Add(new SchemaDiffOperation(
                    DiffChangeKind.ColumnDropped,
                    DiffSeverity.Breaking,
                    fq,
                    $"Coluna '{fq}' removida.",
                    $"ALTER TABLE {baselineTable.Name} DROP COLUMN {oldCol.Name};"));
            }
        }

        foreach (ColumnDefinition newCol in targetTable.Columns)
        {
            string fq = $"{targetTable.Name}.{newCol.Name}";
            if (!baseCols.TryGetValue(newCol.Name, out ColumnDefinition? oldCol))
            {
                bool hasComputed = target.ComputedColumns?.TryGetSpec(targetTable.Name, newCol.Name, out _) == true;
                DiffSeverity sev = newCol.IsNullable || hasComputed ? DiffSeverity.Safe : DiffSeverity.Warning;
                ops.Add(new SchemaDiffOperation(
                    DiffChangeKind.ColumnAdded,
                    sev,
                    fq,
                    $"Coluna '{fq}' adicionada ({FormatColumnType(newCol.Type)}{(newCol.IsNullable ? string.Empty : " NOT NULL")}).",
                    $"ALTER TABLE {targetTable.Name} ADD COLUMN {FormatColumnDdl(newCol, targetTable.Name, target)};"));
                continue;
            }

            if (oldCol.Type != newCol.Type)
            {
                bool lossless = oldCol.Type == ColumnType.Int && newCol.Type == ColumnType.Real;
                ops.Add(new SchemaDiffOperation(
                    DiffChangeKind.ColumnModified,
                    lossless ? DiffSeverity.Warning : DiffSeverity.Breaking,
                    fq,
                    $"Tipo da coluna '{fq}' alterado de {oldCol.Type} para {newCol.Type}.",
                    $"ALTER TABLE {targetTable.Name} ALTER COLUMN {newCol.Name} TYPE {FormatColumnType(newCol.Type)};"));
            }

            if (oldCol.IsNullable != newCol.IsNullable)
            {
                DiffSeverity nullSeverity = !newCol.IsNullable ? DiffSeverity.Warning : DiffSeverity.Safe;
                string nullAction = newCol.IsNullable ? "DROP NOT NULL" : "SET NOT NULL";
                ops.Add(new SchemaDiffOperation(
                    DiffChangeKind.ColumnModified,
                    nullSeverity,
                    fq,
                    $"Nulabilidade de '{fq}' alterada ({oldCol.IsNullable} -> {newCol.IsNullable}).",
                    $"ALTER TABLE {targetTable.Name} ALTER COLUMN {newCol.Name} {nullAction};"));
            }

            if (oldCol.IsPrimaryKey != newCol.IsPrimaryKey)
            {
                ops.Add(new SchemaDiffOperation(
                    DiffChangeKind.ColumnModified,
                    DiffSeverity.Breaking,
                    fq,
                    $"Marcação PRIMARY KEY em '{fq}' alterada ({oldCol.IsPrimaryKey} -> {newCol.IsPrimaryKey}).",
                    $"-- Reconstrução de chave primária necessária em {targetTable.Name} ({newCol.Name})."));
            }

            CompareColumnCollation(targetTable.Name, newCol.Name, baseline.ColumnCollations, target.ColumnCollations, ops);
        }
    }

    private void CompareColumnCollation(
        string tableName,
        string columnName,
        IReadOnlyDictionary<string, string>? baseCollations,
        IReadOnlyDictionary<string, string>? targetCollations,
        List<SchemaDiffOperation> ops)
    {
        string fq = $"{tableName}.{columnName}";
        string oldCollation = LookupCollation(baseCollations, fq);
        string newCollation = LookupCollation(targetCollations, fq);
        if (string.Equals(oldCollation, newCollation, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        bool compatible = _collations.TryGet(oldCollation, out _)
            && _collations.TryGet(newCollation, out _)
            && _collations.AreCompatible(oldCollation, newCollation);
        ops.Add(new SchemaDiffOperation(
            DiffChangeKind.CollationChanged,
            compatible ? DiffSeverity.Safe : DiffSeverity.Warning,
            fq,
            $"Collation de '{fq}' alterada de '{oldCollation}' para '{newCollation}'.",
            $"ALTER TABLE {tableName} ALTER COLUMN {columnName} COLLATE {newCollation};"));
    }

    private static void CompareComputedColumns(
        string tableName,
        CatalogSnapshotDescriptor baseline,
        CatalogSnapshotDescriptor target,
        List<SchemaDiffOperation> ops)
    {
        IReadOnlyList<ComputedColumnSpec> baseSpecs =
            baseline.ComputedColumns?.GetSpecsForTable(tableName) ?? Array.Empty<ComputedColumnSpec>();
        IReadOnlyList<ComputedColumnSpec> targetSpecs =
            target.ComputedColumns?.GetSpecsForTable(tableName) ?? Array.Empty<ComputedColumnSpec>();

        Dictionary<string, ComputedColumnSpec> baseMap = baseSpecs.ToDictionary(s => s.ColumnName, StringComparer.OrdinalIgnoreCase);
        Dictionary<string, ComputedColumnSpec> targetMap = targetSpecs.ToDictionary(s => s.ColumnName, StringComparer.OrdinalIgnoreCase);

        foreach (ComputedColumnSpec oldSpec in baseSpecs)
        {
            if (!targetMap.ContainsKey(oldSpec.ColumnName))
            {
                string fq = $"{tableName}.{oldSpec.ColumnName}";
                ops.Add(new SchemaDiffOperation(
                    DiffChangeKind.ComputedColumnChanged,
                    DiffSeverity.Breaking,
                    fq,
                    $"Definição computada removida de '{fq}'.",
                    $"ALTER TABLE {tableName} ALTER COLUMN {oldSpec.ColumnName} DROP EXPRESSION;"));
            }
        }

        foreach (ComputedColumnSpec newSpec in targetSpecs)
        {
            string fq = $"{tableName}.{newSpec.ColumnName}";
            if (!baseMap.TryGetValue(newSpec.ColumnName, out ComputedColumnSpec? oldSpec))
            {
                ops.Add(new SchemaDiffOperation(
                    DiffChangeKind.ComputedColumnChanged,
                    DiffSeverity.Safe,
                    fq,
                    $"Coluna computada '{fq}' definida ({newSpec.StorageMode}).",
                    $"-- GENERATED ALWAYS AS ({newSpec.Expression}) {newSpec.StorageMode.ToString().ToUpperInvariant()} em {fq};"));
            }
            else if (!string.Equals(oldSpec.Expression, newSpec.Expression, StringComparison.Ordinal) ||
                     oldSpec.StorageMode != newSpec.StorageMode ||
                     oldSpec.ResultType != newSpec.ResultType)
            {
                DiffSeverity sev = oldSpec.ResultType == newSpec.ResultType ? DiffSeverity.Warning : DiffSeverity.Breaking;
                ops.Add(new SchemaDiffOperation(
                    DiffChangeKind.ComputedColumnChanged,
                    sev,
                    fq,
                    $"Expressão ou armazenamento computado alterado em '{fq}'.",
                    $"-- Atualizar coluna computada {fq}: AS ({newSpec.Expression}) {newSpec.StorageMode.ToString().ToUpperInvariant()};"));
            }
        }
    }

    private static void CompareOwnership(
        string tableName,
        CatalogSnapshotDescriptor baseline,
        CatalogSnapshotDescriptor target,
        bool isNewTable,
        List<SchemaDiffOperation> ops)
    {
        if (target.Ownership is null)
        {
            return;
        }
        if (!target.Ownership.TryGetOwner(target.SchemaName, tableName, out OwnershipRecord? newOwner) || newOwner is null)
        {
            return;
        }
        OwnershipRecord? oldOwner = null;
        if (!isNewTable && baseline.Ownership is not null)
        {
            baseline.Ownership.TryGetOwner(baseline.SchemaName, tableName, out oldOwner);
        }

        if (oldOwner is null)
        {
            ops.Add(new SchemaDiffOperation(
                DiffChangeKind.OwnershipChanged,
                DiffSeverity.Safe,
                tableName,
                $"Proprietário inicial '{newOwner.Owner}' definido para '{tableName}'.",
                $"ALTER TABLE {tableName} OWNER TO {newOwner.Owner};"));
        }
        else if (!string.Equals(oldOwner.Owner, newOwner.Owner, StringComparison.OrdinalIgnoreCase))
        {
            ops.Add(new SchemaDiffOperation(
                DiffChangeKind.OwnershipChanged,
                DiffSeverity.Warning,
                tableName,
                $"Proprietário de '{tableName}' alterado de '{oldOwner.Owner}' para '{newOwner.Owner}'.",
                $"ALTER TABLE {tableName} OWNER TO {newOwner.Owner};"));
        }
    }

    private static void ComparePrivileges(
        ColumnPrivilegeMatrix? baseline,
        ColumnPrivilegeMatrix? target,
        List<SchemaDiffOperation> ops)
    {
        if (baseline is null && target is null)
        {
            return;
        }

        Dictionary<PrivilegeEntryKey, PrivilegeGrantEntry> baseEntries = BuildPrivilegeLookup(baseline);
        Dictionary<PrivilegeEntryKey, PrivilegeGrantEntry> targetEntries = BuildPrivilegeLookup(target);

        HashSet<PrivilegeEntryKey> allKeys = new(baseEntries.Keys, PrivilegeEntryKeyComparer.Instance);
        foreach (PrivilegeEntryKey k in targetEntries.Keys)
        {
            allKeys.Add(k);
        }

        foreach (PrivilegeEntryKey key in allKeys
            .OrderBy(k => k.Table, StringComparer.OrdinalIgnoreCase)
            .ThenBy(k => k.Column, StringComparer.OrdinalIgnoreCase)
            .ThenBy(k => k.Principal, StringComparer.OrdinalIgnoreCase))
        {
            baseEntries.TryGetValue(key, out PrivilegeGrantEntry? oldEntry);
            targetEntries.TryGetValue(key, out PrivilegeGrantEntry? newEntry);

            ColumnPrivilegeFlags oldFlags = oldEntry?.Privileges ?? ColumnPrivilegeFlags.None;
            ColumnPrivilegeFlags newFlags = newEntry?.Privileges ?? ColumnPrivilegeFlags.None;
            ColumnPrivilegeFlags added = newFlags & ~oldFlags;
            ColumnPrivilegeFlags removed = oldFlags & ~newFlags;
            string fq = $"{key.Table}.{key.Column}";

            if (added != ColumnPrivilegeFlags.None)
            {
                string verb = key.IsDenied ? "DENY" : "GRANT";
                string suffix = !key.IsDenied && (newEntry?.WithGrantOption ?? false) ? " WITH GRANT OPTION" : string.Empty;
                ops.Add(new SchemaDiffOperation(
                    key.IsDenied ? DiffChangeKind.PrivilegeRevoked : DiffChangeKind.PrivilegeGranted,
                    key.IsDenied ? DiffSeverity.Warning : DiffSeverity.Safe,
                    fq,
                    $"{verb} {FormatPrivilegeFlags(added)} em '{fq}' para '{key.Principal}'.",
                    $"{verb} {FormatPrivilegeFlags(added)} ({key.Column}) ON {key.Table} TO {key.Principal}{suffix};"));
            }

            if (removed != ColumnPrivilegeFlags.None)
            {
                string label = key.IsDenied ? "Remoção de DENY" : "Revogação";
                ops.Add(new SchemaDiffOperation(
                    key.IsDenied ? DiffChangeKind.PrivilegeGranted : DiffChangeKind.PrivilegeRevoked,
                    key.IsDenied ? DiffSeverity.Safe : DiffSeverity.Warning,
                    fq,
                    $"{label} de {FormatPrivilegeFlags(removed)} em '{fq}' para '{key.Principal}'.",
                    $"REVOKE {FormatPrivilegeFlags(removed)} ({key.Column}) ON {key.Table} FROM {key.Principal};"));
            }
        }
    }

    private static Dictionary<PrivilegeEntryKey, PrivilegeGrantEntry> BuildPrivilegeLookup(
        ColumnPrivilegeMatrix? matrix)
    {
        Dictionary<PrivilegeEntryKey, PrivilegeGrantEntry> map = new(PrivilegeEntryKeyComparer.Instance);
        if (matrix is null)
        {
            return map;
        }
        foreach (PrivilegeGrantEntry entry in matrix.ExportEntries())
        {
            map[new PrivilegeEntryKey(entry.Principal, entry.TableName, entry.ColumnName, entry.IsDenied)] = entry;
        }
        return map;
    }

    private static string LookupCollation(IReadOnlyDictionary<string, string>? collations, string qualifiedColumn)
    {
        if (collations is null)
        {
            return CollationRegistry.DefaultCollationName;
        }
        foreach (KeyValuePair<string, string> pair in collations)
        {
            if (string.Equals(pair.Key, qualifiedColumn, StringComparison.OrdinalIgnoreCase))
            {
                return pair.Value;
            }
        }
        return CollationRegistry.DefaultCollationName;
    }

    private static string BuildCreateTableDdl(TableSchema table, CatalogSnapshotDescriptor snapshot)
    {
        List<string> defs = new(table.Columns.Count);
        foreach (ColumnDefinition col in table.Columns)
        {
            defs.Add(FormatColumnDdl(col, table.Name, snapshot));
        }
        return $"CREATE TABLE {table.Name} ({string.Join(", ", defs)});";
    }

    private static string FormatColumnDdl(ColumnDefinition col, string tableName, CatalogSnapshotDescriptor snapshot)
    {
        StringBuilder sb = new();
        sb.Append($"{col.Name} {FormatColumnType(col.Type)}");
        string fq = $"{tableName}.{col.Name}";
        string collation = LookupCollation(snapshot.ColumnCollations, fq);
        if (!string.Equals(collation, CollationRegistry.DefaultCollationName, StringComparison.OrdinalIgnoreCase))
        {
            sb.Append($" COLLATE {collation}");
        }
        if (snapshot.ComputedColumns is not null &&
            snapshot.ComputedColumns.TryGetSpec(tableName, col.Name, out ComputedColumnSpec? spec) &&
            spec is not null)
        {
            sb.Append($" GENERATED ALWAYS AS ({spec.Expression}) {spec.StorageMode.ToString().ToUpperInvariant()}");
        }
        if (col.IsPrimaryKey)
        {
            sb.Append(" PRIMARY KEY");
        }
        else if (!col.IsNullable)
        {
            sb.Append(" NOT NULL");
        }
        return sb.ToString();
    }

    private static string FormatColumnType(ColumnType type) => type switch
    {
        ColumnType.Int => "INT",
        ColumnType.Text => "TEXT",
        ColumnType.Real => "REAL",
        ColumnType.Bool => "BOOL",
        _ => "TEXT"
    };

    private static string FormatPrivilegeFlags(ColumnPrivilegeFlags flags)
    {
        if ((flags & ColumnPrivilegeFlags.All) == ColumnPrivilegeFlags.All)
        {
            return "ALL";
        }
        List<string> parts = new();
        if (flags.HasFlag(ColumnPrivilegeFlags.Select)) parts.Add("SELECT");
        if (flags.HasFlag(ColumnPrivilegeFlags.Insert)) parts.Add("INSERT");
        if (flags.HasFlag(ColumnPrivilegeFlags.Update)) parts.Add("UPDATE");
        if (flags.HasFlag(ColumnPrivilegeFlags.References)) parts.Add("REFERENCES");
        return parts.Count == 0 ? "NONE" : string.Join(", ", parts);
    }

    private static int GetExecutionPhase(DiffChangeKind kind) => kind switch
    {
        DiffChangeKind.TableAdded => 1,
        DiffChangeKind.ColumnAdded => 2,
        DiffChangeKind.ColumnModified => 3,
        DiffChangeKind.CollationChanged => 4,
        DiffChangeKind.ComputedColumnChanged => 5,
        DiffChangeKind.OwnershipChanged => 6,
        DiffChangeKind.PrivilegeGranted => 7,
        DiffChangeKind.PrivilegeRevoked => 8,
        DiffChangeKind.ColumnDropped => 9,
        DiffChangeKind.TableDropped => 10,
        _ => 99
    };

    private readonly record struct PrivilegeEntryKey(
        string Principal,
        string Table,
        string Column,
        bool IsDenied);

    private sealed class PrivilegeEntryKeyComparer : IEqualityComparer<PrivilegeEntryKey>
    {
        public static readonly PrivilegeEntryKeyComparer Instance = new();

        public bool Equals(PrivilegeEntryKey x, PrivilegeEntryKey y)
        {
            return x.IsDenied == y.IsDenied
                && string.Equals(x.Principal, y.Principal, StringComparison.OrdinalIgnoreCase)
                && string.Equals(x.Table, y.Table, StringComparison.OrdinalIgnoreCase)
                && string.Equals(x.Column, y.Column, StringComparison.OrdinalIgnoreCase);
        }

        public int GetHashCode(PrivilegeEntryKey obj)
        {
            return HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Principal),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Table),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Column),
                obj.IsDenied);
        }
    }
}
