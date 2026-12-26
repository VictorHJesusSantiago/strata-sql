using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Strata.Core.Catalog;
using Strata.Core.Engine;
using Strata.Core.Optimizer;
using Strata.Core.Sql;

namespace Strata.Core.Catalog.Partitioning;

public sealed record PartitionPruningResult(
    string TableName,
    PartitionStrategy Strategy,
    IReadOnlyList<PartitionDefinition> SelectedPartitions,
    IReadOnlyList<string> PrunedPartitionNames,
    bool IsFullScanFallback,
    bool IsEmptyElimination,
    string Explanation);

/// <summary>
/// Analisador de poda de partições (Partition Pruning) em tempo de planejamento sobre
/// predicados SQL AST, suportando álgebra AND/OR, detecção de contradições e Range/Hash/List.
/// </summary>
public sealed class PartitionPruningAnalyzer
{
    private sealed record RangeBounds(
        DbValue? MinKey,
        bool MinInclusive,
        DbValue? MaxKey,
        bool MaxInclusive,
        bool IsEmpty);

    private sealed record PruningEval(
        bool IsUnconstrained,
        bool IsContradiction,
        HashSet<string>? CandidateNames,
        RangeBounds? Bounds)
    {
        public static readonly PruningEval Unconstrained = new(true, false, null, null);
        public static readonly PruningEval Contradiction = new(false, true, null, null);
    }

    private readonly PartitionMetadataStore _store;
    private readonly RangePartitionRouter _rangeRouter;
    private readonly HashPartitionRouter _hashRouter;
    private readonly ListPartitionRouter _listRouter;

    public PartitionPruningAnalyzer(PartitionMetadataStore store)
        : this(store, new RangePartitionRouter(store), new HashPartitionRouter(store), new ListPartitionRouter(store))
    {
    }

    public PartitionPruningAnalyzer(
        PartitionMetadataStore store,
        RangePartitionRouter rangeRouter,
        HashPartitionRouter hashRouter,
        ListPartitionRouter listRouter)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _rangeRouter = rangeRouter ?? throw new ArgumentNullException(nameof(rangeRouter));
        _hashRouter = hashRouter ?? throw new ArgumentNullException(nameof(hashRouter));
        _listRouter = listRouter ?? throw new ArgumentNullException(nameof(listRouter));
    }

    public PartitionPruningResult Analyze(string tableName, SqlExpr? whereClause, string? tableAlias = null)
    {
        PartitionedTableMetadata meta = _store.GetTableOrThrow(tableName);
        IReadOnlyList<PartitionDefinition> readable = _store.GetReadablePartitions(meta.TableName);

        if (whereClause is null)
        {
            return new PartitionPruningResult(
                meta.TableName,
                meta.Strategy,
                readable,
                Array.Empty<string>(),
                IsFullScanFallback: true,
                IsEmptyElimination: false,
                "Sem cláusula WHERE; todas as partições legíveis selecionadas.");
        }

        SqlExpr folded = LogicalOptimizerPasses.FoldExpression(whereClause);
        PruningEval eval = EvaluateExpr(meta, readable, folded, tableAlias);

        if (eval.IsContradiction)
        {
            string[] allPruned = ExtractNames(readable);
            return new PartitionPruningResult(
                meta.TableName,
                meta.Strategy,
                Array.Empty<PartitionDefinition>(),
                allPruned,
                IsFullScanFallback: false,
                IsEmptyElimination: true,
                "Predicado contraditório ou sem correspondência; todas as partições eliminadas.");
        }

        if (eval.IsUnconstrained || eval.CandidateNames is null)
        {
            return new PartitionPruningResult(
                meta.TableName,
                meta.Strategy,
                readable,
                Array.Empty<string>(),
                IsFullScanFallback: true,
                IsEmptyElimination: false,
                "Predicado não restringe a chave de particionamento; varredura completa necessária.");
        }

        List<PartitionDefinition> selected = new();
        List<string> pruned = new();
        foreach (PartitionDefinition part in readable)
        {
            if (eval.CandidateNames.Contains(part.PartitionName))
            {
                selected.Add(part);
            }
            else
            {
                pruned.Add(part.PartitionName);
            }
        }

        bool empty = selected.Count == 0;
        string reason = empty
            ? "Nenhuma partição legível atende ao filtro informado."
            : $"Selecionadas {selected.Count} de {readable.Count} partições legíveis ({pruned.Count} podadas).";
        return new PartitionPruningResult(meta.TableName, meta.Strategy, selected, pruned, IsFullScanFallback: false, empty, reason);
    }

    public double EstimatePrunedRowReductionPercent(PartitionPruningResult result, string tableName)
    {
        ArgumentNullException.ThrowIfNull(result);
        IReadOnlyList<PartitionDefinition> readable = _store.GetReadablePartitions(tableName);
        long totalRows = 0;
        foreach (PartitionDefinition part in readable)
        {
            totalRows += part.EstimatedRowCount;
        }
        if (totalRows <= 0)
        {
            return 0.0;
        }
        long selectedRows = 0;
        foreach (PartitionDefinition part in result.SelectedPartitions)
        {
            selectedRows += part.EstimatedRowCount;
        }
        return Math.Clamp(((totalRows - selectedRows) * 100.0) / totalRows, 0.0, 100.0);
    }

    public string FormatPruningReport(PartitionPruningResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        StringBuilder sb = new();
        sb.AppendLine($"Tabela       : {result.TableName} ({result.Strategy})");
        sb.AppendLine($"Modo         : {(result.IsEmptyElimination ? "Eliminação Total" : result.IsFullScanFallback ? "Full Scan" : "Poda Seletiva")}");
        sb.AppendLine($"Selecionadas : {string.Join(", ", ExtractNames(result.SelectedPartitions))}");
        sb.AppendLine($"Podadas      : {(result.PrunedPartitionNames.Count == 0 ? "(nenhuma)" : string.Join(", ", result.PrunedPartitionNames))}");
        sb.Append($"Detalhe      : {result.Explanation}");
        return sb.ToString();
    }

    private PruningEval EvaluateExpr(
        PartitionedTableMetadata meta,
        IReadOnlyList<PartitionDefinition> readable,
        SqlExpr expr,
        string? tableAlias)
    {
        if (expr is LiteralExpr { Type: ColumnType.Bool, Value: bool boolVal })
        {
            return boolVal ? PruningEval.Unconstrained : PruningEval.Contradiction;
        }
        if (expr is not BinaryExpr bin)
        {
            return PruningEval.Unconstrained;
        }
        if (bin.Operator == "AND")
        {
            PruningEval left = EvaluateExpr(meta, readable, bin.Left, tableAlias);
            PruningEval right = EvaluateExpr(meta, readable, bin.Right, tableAlias);
            return CombineAnd(meta, left, right);
        }
        if (bin.Operator == "OR")
        {
            PruningEval left = EvaluateExpr(meta, readable, bin.Left, tableAlias);
            PruningEval right = EvaluateExpr(meta, readable, bin.Right, tableAlias);
            return CombineOr(left, right);
        }

        if (!TryExtractColumnComparison(bin, meta, tableAlias, out string op, out DbValue? literalValue) || literalValue is null)
        {
            return PruningEval.Unconstrained;
        }

        return meta.Strategy switch
        {
            PartitionStrategy.Range => EvaluateRangeComparison(meta.TableName, op, literalValue),
            PartitionStrategy.Hash => EvaluateHashComparison(meta.TableName, op, literalValue),
            PartitionStrategy.List => EvaluateListComparison(meta.TableName, readable, op, literalValue),
            _ => PruningEval.Unconstrained
        };
    }

    private PruningEval EvaluateRangeComparison(string tableName, string op, DbValue value)
    {
        RangeBounds? bounds = op switch
        {
            "=" => new RangeBounds(value, true, value, true, false),
            ">" => new RangeBounds(value, false, null, false, false),
            ">=" => new RangeBounds(value, true, null, false, false),
            "<" => new RangeBounds(null, false, value, false, false),
            "<=" => new RangeBounds(null, false, value, true, false),
            _ => null
        };
        if (bounds is null)
        {
            return PruningEval.Unconstrained;
        }
        IReadOnlyList<PartitionDefinition> matched = _rangeRouter.FindPartitionsForRange(
            tableName, bounds.MinKey, bounds.MinInclusive, bounds.MaxKey, bounds.MaxInclusive);
        return matched.Count == 0
            ? PruningEval.Contradiction
            : new PruningEval(false, false, ToNameSet(matched), bounds);
    }

    private PruningEval EvaluateHashComparison(string tableName, string op, DbValue value)
    {
        if (op != "=")
        {
            return PruningEval.Unconstrained;
        }
        PartitionedTableMetadata meta = _store.GetTableOrThrow(tableName);
        int bucket = _hashRouter.ComputeBucketIndex(value, meta.BucketCount);
        foreach (PartitionDefinition part in meta.Partitions)
        {
            if (part.Ordinal == bucket)
            {
                return part.Status == PartitionStatus.Detached
                    ? PruningEval.Contradiction
                    : new PruningEval(false, false, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { part.PartitionName }, null);
            }
        }
        return PruningEval.Contradiction;
    }

    private PruningEval EvaluateListComparison(
        string tableName,
        IReadOnlyList<PartitionDefinition> readable,
        string op,
        DbValue value)
    {
        if (op == "=")
        {
            IReadOnlyList<PartitionDefinition> matched = _listRouter.ResolveInList(tableName, new[] { value });
            return matched.Count == 0 ? PruningEval.Contradiction : new PruningEval(false, false, ToNameSet(matched), null);
        }
        if (op is "!=" or "<>")
        {
            HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
            foreach (PartitionDefinition part in readable)
            {
                bool isSingletonExcluded = !part.IsDefaultPartition && part.ExplicitValues is not null &&
                    part.ExplicitValues.Count == 1 && PartitionMetadataStore.AreKeyValuesEqual(part.ExplicitValues[0], value);
                if (!isSingletonExcluded)
                {
                    names.Add(part.PartitionName);
                }
            }
            return names.Count == 0 ? PruningEval.Contradiction : new PruningEval(false, false, names, null);
        }
        return PruningEval.Unconstrained;
    }

    private PruningEval CombineAnd(PartitionedTableMetadata meta, PruningEval left, PruningEval right)
    {
        if (left.IsContradiction || right.IsContradiction) return PruningEval.Contradiction;
        if (left.IsUnconstrained) return right;
        if (right.IsUnconstrained) return left;

        if (meta.Strategy == PartitionStrategy.Range && left.Bounds is not null && right.Bounds is not null)
        {
            RangeBounds merged = IntersectBounds(left.Bounds, right.Bounds);
            if (merged.IsEmpty) return PruningEval.Contradiction;
            IReadOnlyList<PartitionDefinition> matched = _rangeRouter.FindPartitionsForRange(
                meta.TableName, merged.MinKey, merged.MinInclusive, merged.MaxKey, merged.MaxInclusive);
            return matched.Count == 0 ? PruningEval.Contradiction : new PruningEval(false, false, ToNameSet(matched), merged);
        }

        if (left.CandidateNames is null || right.CandidateNames is null)
        {
            return PruningEval.Unconstrained;
        }
        HashSet<string> intersection = new(left.CandidateNames, StringComparer.OrdinalIgnoreCase);
        intersection.IntersectWith(right.CandidateNames);
        return intersection.Count == 0 ? PruningEval.Contradiction : new PruningEval(false, false, intersection, null);
    }

    private static PruningEval CombineOr(PruningEval left, PruningEval right)
    {
        if (left.IsUnconstrained || right.IsUnconstrained) return PruningEval.Unconstrained;
        if (left.IsContradiction) return right;
        if (right.IsContradiction) return left;
        if (left.CandidateNames is null || right.CandidateNames is null) return PruningEval.Unconstrained;

        HashSet<string> union = new(left.CandidateNames, StringComparer.OrdinalIgnoreCase);
        union.UnionWith(right.CandidateNames);
        return new PruningEval(false, false, union, null);
    }

    private static RangeBounds IntersectBounds(RangeBounds a, RangeBounds b)
    {
        (DbValue? minKey, bool minInc) = PickTighterMin(a.MinKey, a.MinInclusive, b.MinKey, b.MinInclusive);
        (DbValue? maxKey, bool maxInc) = PickTighterMax(a.MaxKey, a.MaxInclusive, b.MaxKey, b.MaxInclusive);
        bool isEmpty = false;
        if (minKey is not null && maxKey is not null)
        {
            int cmp = PartitionMetadataStore.CompareKeyValues(minKey, maxKey);
            isEmpty = cmp > 0 || (cmp == 0 && (!minInc || !maxInc));
        }
        return new RangeBounds(minKey, minInc, maxKey, maxInc, isEmpty);
    }

    private static (DbValue? Bound, bool Inclusive) PickTighterMin(DbValue? a, bool aInc, DbValue? b, bool bInc)
    {
        if (a is null) return (b, bInc);
        if (b is null) return (a, aInc);
        int cmp = PartitionMetadataStore.CompareKeyValues(a, b);
        if (cmp > 0) return (a, aInc);
        if (cmp < 0) return (b, bInc);
        return (a, aInc && bInc);
    }

    private static (DbValue? Bound, bool Inclusive) PickTighterMax(DbValue? a, bool aInc, DbValue? b, bool bInc)
    {
        if (a is null) return (b, bInc);
        if (b is null) return (a, aInc);
        int cmp = PartitionMetadataStore.CompareKeyValues(a, b);
        if (cmp < 0) return (a, aInc);
        if (cmp > 0) return (b, bInc);
        return (a, aInc && bInc);
    }

    private static bool TryExtractColumnComparison(
        BinaryExpr bin,
        PartitionedTableMetadata meta,
        string? tableAlias,
        out string normalizedOp,
        out DbValue? value)
    {
        normalizedOp = string.Empty;
        value = null;

        ColumnRefExpr? col;
        LiteralExpr? lit;
        if (bin.Left is ColumnRefExpr c1 && bin.Right is LiteralExpr l1)
        {
            col = c1;
            lit = l1;
            normalizedOp = bin.Operator;
        }
        else if (bin.Left is LiteralExpr l2 && bin.Right is ColumnRefExpr c2)
        {
            col = c2;
            lit = l2;
            normalizedOp = bin.Operator switch
            {
                "<" => ">",
                "<=" => ">=",
                ">" => "<",
                ">=" => "<=",
                _ => bin.Operator
            };
        }
        else
        {
            return false;
        }

        if (!string.Equals(col.ColumnName, meta.PartitionKeyColumn, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (col.TableAlias is not null &&
            !string.Equals(col.TableAlias, meta.TableName, StringComparison.OrdinalIgnoreCase) &&
            (tableAlias is null || !string.Equals(col.TableAlias, tableAlias, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }
        return TryConvertLiteral(lit, meta.KeyType, out value);
    }

    private static bool TryConvertLiteral(LiteralExpr lit, ColumnType keyType, out DbValue? value)
    {
        value = null;
        if (lit.Value is null) return false;
        switch (keyType)
        {
            case ColumnType.Int when lit.Value is sbyte or byte or short or ushort or int or uint or long:
                value = DbValue.FromInt(Convert.ToInt64(lit.Value, CultureInfo.InvariantCulture));
                return true;
            case ColumnType.Real when lit.Value is double or float or decimal or int or long:
                value = DbValue.FromReal(Convert.ToDouble(lit.Value, CultureInfo.InvariantCulture));
                return true;
            case ColumnType.Text when lit.Value is string s:
                value = DbValue.FromText(s);
                return true;
            case ColumnType.Bool when lit.Value is bool b:
                value = DbValue.FromBool(b);
                return true;
            default:
                return false;
        }
    }

    private static HashSet<string> ToNameSet(IReadOnlyList<PartitionDefinition> partitions)
    {
        HashSet<string> set = new(StringComparer.OrdinalIgnoreCase);
        foreach (PartitionDefinition p in partitions)
        {
            set.Add(p.PartitionName);
        }
        return set;
    }

    private static string[] ExtractNames(IReadOnlyList<PartitionDefinition> partitions)
    {
        string[] names = new string[partitions.Count];
        for (int i = 0; i < partitions.Count; i++)
        {
            names[i] = partitions[i].PartitionName;
        }
        return names;
    }
}
