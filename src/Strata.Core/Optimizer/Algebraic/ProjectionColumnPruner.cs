using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Optimizer.Algebraic;

public enum LogicalPlanOpKind
{
    Scan,
    Filter,
    Project,
    Join,
    Aggregate,
    Sort,
    Limit,
    Distinct
}

public sealed record PrunableOperator(
    string NodeId,
    LogicalPlanOpKind Kind,
    IReadOnlyList<string> OutputColumns,
    IReadOnlyList<string> ReferencedColumns,
    IReadOnlyList<PrunableOperator> Children);

public sealed record PruneColumnStats(
    string NodeId,
    LogicalPlanOpKind Kind,
    int OriginalColumnCount,
    int RetainedColumnCount,
    int EliminatedColumnCount);

public sealed record PrunedPlanResult(
    PrunableOperator Root,
    IReadOnlyList<PruneColumnStats> Stats,
    int TotalColumnsEliminated,
    double EliminationRatio);

public sealed class ProjectionColumnPruner
{
    public PrunedPlanResult Prune(PrunableOperator root, IReadOnlyList<string> requiredOutputColumns)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(requiredOutputColumns);

        var stats = new List<PruneColumnStats>();
        var initialRequired = new HashSet<string>(requiredOutputColumns, StringComparer.OrdinalIgnoreCase);

        if (initialRequired.Count == 0 && root.OutputColumns.Count > 0)
        {
            initialRequired.Add(root.OutputColumns[0]);
        }

        PrunableOperator prunedRoot = PruneNode(root, initialRequired, stats);

        int originalTotal = stats.Sum(s => s.OriginalColumnCount);
        int eliminatedTotal = stats.Sum(s => s.EliminatedColumnCount);
        double ratio = originalTotal == 0 ? 0.0 : (double)eliminatedTotal / originalTotal;

        return new PrunedPlanResult(prunedRoot, stats, eliminatedTotal, ratio);
    }

    public IReadOnlyList<string> FindUnusedScanColumns(PrunableOperator root, IReadOnlyList<string> requiredOutputColumns)
    {
        PrunedPlanResult result = Prune(root, requiredOutputColumns);
        var originalScanCols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var retainedScanCols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        CollectScanColumns(root, originalScanCols);
        CollectScanColumns(result.Root, retainedScanCols);

        return originalScanCols
            .Where(col => !retainedScanCols.Contains(col))
            .OrderBy(col => col, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static PrunableOperator PruneNode(
        PrunableOperator node,
        HashSet<string> requiredFromParent,
        List<PruneColumnStats> stats)
    {
        ValidateOperator(node);

        var outputSet = new HashSet<string>(node.OutputColumns, StringComparer.OrdinalIgnoreCase);
        var retainedColumns = new List<string>();

        if (node.Kind == LogicalPlanOpKind.Distinct)
        {
            foreach (string col in node.OutputColumns)
            {
                retainedColumns.Add(col);
            }
        }
        else
        {
            foreach (string col in node.OutputColumns)
            {
                if (requiredFromParent.Contains(col))
                {
                    retainedColumns.Add(col);
                }
            }
        }

        if (retainedColumns.Count == 0 && node.OutputColumns.Count > 0)
        {
            retainedColumns.Add(node.OutputColumns[0]);
        }

        var childRequired = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (node.Kind == LogicalPlanOpKind.Project)
        {
            foreach (string refCol in node.ReferencedColumns)
            {
                childRequired.Add(refCol);
            }

            foreach (string retained in retainedColumns)
            {
                childRequired.Add(retained);
            }
        }
        else
        {
            foreach (string retained in retainedColumns)
            {
                childRequired.Add(retained);
            }

            foreach (string refCol in node.ReferencedColumns)
            {
                childRequired.Add(refCol);
            }
        }

        if (node.Kind == LogicalPlanOpKind.Join && node.Children.Count != 2)
        {
            throw new InvalidOperationException($"Join operator '{node.NodeId}' must have exactly 2 children.");
        }

        var prunedChildren = new List<PrunableOperator>(node.Children.Count);
        foreach (PrunableOperator child in node.Children)
        {
            var scopedReq = ScopeRequiredColumnsToChild(child, childRequired);
            prunedChildren.Add(PruneNode(child, scopedReq, stats));
        }

        int eliminated = Math.Max(0, outputSet.Count - retainedColumns.Count);
        stats.Add(new PruneColumnStats(
            node.NodeId,
            node.Kind,
            outputSet.Count,
            retainedColumns.Count,
            eliminated));

        return node with
        {
            OutputColumns = retainedColumns,
            Children = prunedChildren
        };
    }

    private static HashSet<string> ScopeRequiredColumnsToChild(
        PrunableOperator child,
        HashSet<string> parentRequired)
    {
        var scoped = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var childOutputs = new HashSet<string>(child.OutputColumns, StringComparer.OrdinalIgnoreCase);

        foreach (string col in parentRequired)
        {
            if (childOutputs.Contains(col))
            {
                scoped.Add(col);
            }
        }

        if (scoped.Count == 0 && child.OutputColumns.Count > 0)
        {
            scoped.Add(child.OutputColumns[0]);
        }

        return scoped;
    }

    private static void CollectScanColumns(PrunableOperator node, HashSet<string> accumulator)
    {
        if (node.Kind == LogicalPlanOpKind.Scan)
        {
            foreach (string col in node.OutputColumns)
            {
                accumulator.Add(col);
            }
        }

        foreach (PrunableOperator child in node.Children)
        {
            CollectScanColumns(child, accumulator);
        }
    }

    private static void ValidateOperator(PrunableOperator node)
    {
        if (string.IsNullOrWhiteSpace(node.NodeId))
        {
            throw new ArgumentException("Operator NodeId cannot be null or whitespace.", nameof(node));
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string col in node.OutputColumns)
        {
            if (string.IsNullOrWhiteSpace(col))
            {
                throw new ArgumentException($"Operator '{node.NodeId}' contains a blank output column name.", nameof(node));
            }

            if (!seen.Add(col))
            {
                throw new ArgumentException($"Operator '{node.NodeId}' contains duplicate output column '{col}'.", nameof(node));
            }
        }
    }
}
