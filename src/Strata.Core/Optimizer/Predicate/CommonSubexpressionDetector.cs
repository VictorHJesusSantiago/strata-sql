using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Optimizer.Predicate;

public enum ExprNodeKind
{
    Column,
    Literal,
    UnaryOp,
    BinaryOp,
    FunctionCall
}

public sealed record ExprNode(
    ExprNodeKind Kind,
    string Value,
    IReadOnlyList<ExprNode>? Children = null)
{
    public static ExprNode Column(string name) => new(ExprNodeKind.Column, name);

    public static ExprNode Literal(string literal) => new(ExprNodeKind.Literal, literal);

    public static ExprNode Unary(string op, ExprNode operand) =>
        new(ExprNodeKind.UnaryOp, op, new[] { operand });

    public static ExprNode Binary(string op, ExprNode left, ExprNode right) =>
        new(ExprNodeKind.BinaryOp, op, new[] { left, right });

    public static ExprNode Function(string name, params ExprNode[] arguments) =>
        new(ExprNodeKind.FunctionCall, name, arguments);
}

public sealed record CseCandidate(
    string CanonicalKey,
    ExprNode Representative,
    int OccurrenceCount,
    int NodeCost,
    int EstimatedSavings,
    IReadOnlyList<int> RootExpressionIndices);

public sealed record CseAnalysisResult(
    int TotalExpressionsAnalyzed,
    int TotalSubexpressionsVisited,
    IReadOnlyList<CseCandidate> Candidates);

public sealed class CommonSubexpressionDetector
{
    private static readonly HashSet<string> CommutativeOperators = new(StringComparer.OrdinalIgnoreCase)
    {
        "+", "*", "AND", "OR", "=", "<>"
    };

    public CseAnalysisResult Analyze(
        IReadOnlyList<ExprNode> expressions,
        int minOccurrences = 2,
        int minNodeCost = 2)
    {
        ArgumentNullException.ThrowIfNull(expressions);

        if (minOccurrences < 2)
        {
            throw new ArgumentOutOfRangeException(nameof(minOccurrences), "Minimum occurrences must be at least 2.");
        }

        if (minNodeCost < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(minNodeCost), "Minimum node cost must be at least 1.");
        }

        var entries = new Dictionary<string, CseAccumulator>(StringComparer.Ordinal);
        int visited = 0;

        for (int rootIndex = 0; rootIndex < expressions.Count; rootIndex++)
        {
            ExprNode expr = expressions[rootIndex]
                ?? throw new ArgumentException($"Expression at index {rootIndex} is null.", nameof(expressions));
            ExprNode canonical = Canonicalize(expr);
            Visit(canonical, rootIndex, entries, ref visited);
        }

        var candidates = new List<CseCandidate>();
        foreach (var (key, acc) in entries)
        {
            if (acc.OccurrenceCount >= minOccurrences && acc.NodeCost >= minNodeCost)
            {
                int savings = (acc.OccurrenceCount - 1) * acc.NodeCost;
                candidates.Add(new CseCandidate(
                    key,
                    acc.Representative,
                    acc.OccurrenceCount,
                    acc.NodeCost,
                    savings,
                    acc.RootIndices.ToArray()));
            }
        }

        candidates.Sort((a, b) =>
        {
            int bySavings = b.EstimatedSavings.CompareTo(a.EstimatedSavings);
            if (bySavings != 0)
            {
                return bySavings;
            }

            return string.Compare(a.CanonicalKey, b.CanonicalKey, StringComparison.Ordinal);
        });

        return new CseAnalysisResult(expressions.Count, visited, candidates);
    }

    public ExprNode Canonicalize(ExprNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentException.ThrowIfNullOrWhiteSpace(node.Value);

        var children = node.Children ?? Array.Empty<ExprNode>();

        return node.Kind switch
        {
            ExprNodeKind.Column => node with { Value = node.Value.Trim(), Children = Array.Empty<ExprNode>() },
            ExprNodeKind.Literal => node with { Children = Array.Empty<ExprNode>() },
            ExprNodeKind.UnaryOp => CanonicalizeUnary(node.Value, children),
            ExprNodeKind.BinaryOp => CanonicalizeBinary(node.Value, children),
            ExprNodeKind.FunctionCall => new ExprNode(
                ExprNodeKind.FunctionCall,
                node.Value.Trim().ToUpperInvariant(),
                children.Select(Canonicalize).ToArray()),
            _ => throw new InvalidOperationException($"Unsupported expression node kind: {node.Kind}.")
        };
    }

    public int ComputeNodeCost(ExprNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        var children = node.Children ?? Array.Empty<ExprNode>();

        int selfCost = node.Kind switch
        {
            ExprNodeKind.Column => 1,
            ExprNodeKind.Literal => 1,
            ExprNodeKind.UnaryOp => 1,
            ExprNodeKind.BinaryOp => 1,
            ExprNodeKind.FunctionCall => 3,
            _ => 1
        };

        int childrenCost = 0;
        foreach (var child in children)
        {
            childrenCost += ComputeNodeCost(child);
        }

        return selfCost + childrenCost;
    }

    public string FormatExpression(ExprNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        var children = node.Children ?? Array.Empty<ExprNode>();

        return node.Kind switch
        {
            ExprNodeKind.Column => node.Value,
            ExprNodeKind.Literal => node.Value,
            ExprNodeKind.UnaryOp when children.Count == 1 => $"({node.Value} {FormatExpression(children[0])})",
            ExprNodeKind.BinaryOp when children.Count == 2 =>
                $"({FormatExpression(children[0])} {node.Value} {FormatExpression(children[1])})",
            ExprNodeKind.FunctionCall =>
                $"{node.Value}({string.Join(", ", children.Select(FormatExpression))})",
            _ => node.Value
        };
    }

    private ExprNode CanonicalizeUnary(string op, IReadOnlyList<ExprNode> children)
    {
        if (children.Count != 1)
        {
            throw new ArgumentException($"Unary operator '{op}' must have exactly 1 child.", nameof(children));
        }

        return new ExprNode(
            ExprNodeKind.UnaryOp,
            op.Trim().ToUpperInvariant(),
            new[] { Canonicalize(children[0]) });
    }

    private ExprNode CanonicalizeBinary(string op, IReadOnlyList<ExprNode> children)
    {
        if (children.Count != 2)
        {
            throw new ArgumentException($"Binary operator '{op}' must have exactly 2 children.", nameof(children));
        }

        string normalizedOp = op.Trim().ToUpperInvariant();
        ExprNode left = Canonicalize(children[0]);
        ExprNode right = Canonicalize(children[1]);

        if (CommutativeOperators.Contains(normalizedOp))
        {
            string leftKey = BuildKey(left);
            string rightKey = BuildKey(right);
            if (string.Compare(leftKey, rightKey, StringComparison.Ordinal) > 0)
            {
                (left, right) = (right, left);
            }
        }

        return new ExprNode(ExprNodeKind.BinaryOp, normalizedOp, new[] { left, right });
    }

    private void Visit(
        ExprNode node,
        int rootIndex,
        Dictionary<string, CseAccumulator> entries,
        ref int visited)
    {
        visited++;
        string key = BuildKey(node);
        int cost = ComputeNodeCost(node);

        if (!entries.TryGetValue(key, out var acc))
        {
            acc = new CseAccumulator(node, cost);
            entries[key] = acc;
        }

        acc.OccurrenceCount++;
        acc.RootIndices.Add(rootIndex);

        if (node.Children is null)
        {
            return;
        }

        foreach (var child in node.Children)
        {
            Visit(child, rootIndex, entries, ref visited);
        }
    }

    private static string BuildKey(ExprNode node)
    {
        var children = node.Children ?? Array.Empty<ExprNode>();
        if (children.Count == 0)
        {
            return $"{(int)node.Kind}:{node.Value}";
        }

        string childKeys = string.Join(",", children.Select(BuildKey));
        return $"{(int)node.Kind}:{node.Value}({childKeys})";
    }

    private sealed class CseAccumulator
    {
        public CseAccumulator(ExprNode representative, int nodeCost)
        {
            Representative = representative;
            NodeCost = nodeCost;
        }

        public ExprNode Representative { get; }
        public int NodeCost { get; }
        public int OccurrenceCount { get; set; }
        public HashSet<int> RootIndices { get; } = new();
    }
}
