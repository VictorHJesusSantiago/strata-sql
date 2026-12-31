using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Index.Bitmap;

public enum BitmapMergeOperation
{
    And,
    Or,
    AndNot,
    Xor
}

public sealed record BitmapMergeStep(
    string Label,
    BitmapMergeOperation Operation,
    long InputCardinality,
    long OutputCardinality,
    double SelectivityRatio);

public sealed class BitmapMergePlan
{
    public BitmapMergePlan(
        RoaringBitmapLite result,
        IReadOnlyList<BitmapMergeStep> steps,
        long totalInputCardinality,
        bool earlyTerminated)
    {
        Result = result;
        Steps = steps;
        TotalInputCardinality = totalInputCardinality;
        EarlyTerminated = earlyTerminated;
    }

    public RoaringBitmapLite Result { get; }
    public IReadOnlyList<BitmapMergeStep> Steps { get; }
    public long TotalInputCardinality { get; }
    public bool EarlyTerminated { get; }
    public long FinalCardinality => Result.Cardinality;
}

public abstract class BitmapMergeNode
{
    public abstract string Label { get; }
}

public sealed class BitmapLeafNode : BitmapMergeNode
{
    public BitmapLeafNode(string label, RoaringBitmapLite bitmap)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        Label = string.IsNullOrWhiteSpace(label) ? "leaf" : label;
        Bitmap = bitmap;
    }

    public override string Label { get; }
    public RoaringBitmapLite Bitmap { get; }
}

public sealed class BitmapCompositeNode : BitmapMergeNode
{
    public BitmapCompositeNode(
        string label,
        BitmapMergeOperation operation,
        IReadOnlyList<BitmapMergeNode> children)
    {
        ArgumentNullException.ThrowIfNull(children);
        if (children.Count == 0)
        {
            throw new ArgumentException("Composite merge node must have at least one child.", nameof(children));
        }
        Label = string.IsNullOrWhiteSpace(label) ? operation.ToString() : label;
        Operation = operation;
        Children = children;
    }

    public override string Label { get; }
    public BitmapMergeOperation Operation { get; }
    public IReadOnlyList<BitmapMergeNode> Children { get; }
}

public sealed class MultiPredicateBitmapMerge
{
    public BitmapMergePlan IntersectOrdered(IReadOnlyList<(string Label, RoaringBitmapLite Bitmap)> operands)
    {
        ArgumentNullException.ThrowIfNull(operands);
        if (operands.Count == 0)
        {
            return new BitmapMergePlan(new RoaringBitmapLite(), Array.Empty<BitmapMergeStep>(), 0, false);
        }

        ValidateOperands(operands);
        List<(string Label, RoaringBitmapLite Bitmap, long Card)> ordered = operands
            .Select(o => (o.Label, o.Bitmap, Card: o.Bitmap.Cardinality))
            .OrderBy(o => o.Card)
            .ToList();

        long totalInput = ordered.Sum(o => o.Card);
        var steps = new List<BitmapMergeStep>(ordered.Count);

        RoaringBitmapLite current = ordered[0].Bitmap.Clone();
        steps.Add(new BitmapMergeStep(ordered[0].Label, BitmapMergeOperation.And, ordered[0].Card, current.Cardinality, 1.0));
        if (current.IsEmpty)
        {
            return new BitmapMergePlan(current, steps, totalInput, ordered.Count > 1);
        }

        bool earlyTerminated = false;
        for (int i = 1; i < ordered.Count; i++)
        {
            long prev = current.Cardinality;
            current = current.And(ordered[i].Bitmap);
            long next = current.Cardinality;
            double ratio = prev == 0 ? 0.0 : (double)next / prev;
            steps.Add(new BitmapMergeStep(ordered[i].Label, BitmapMergeOperation.And, ordered[i].Card, next, ratio));
            if (current.IsEmpty)
            {
                earlyTerminated = i < ordered.Count - 1;
                break;
            }
        }

        return new BitmapMergePlan(current, steps, totalInput, earlyTerminated);
    }

    public BitmapMergePlan UnionOrdered(IReadOnlyList<(string Label, RoaringBitmapLite Bitmap)> operands)
    {
        ArgumentNullException.ThrowIfNull(operands);
        if (operands.Count == 0)
        {
            return new BitmapMergePlan(new RoaringBitmapLite(), Array.Empty<BitmapMergeStep>(), 0, false);
        }

        ValidateOperands(operands);
        List<(string Label, RoaringBitmapLite Bitmap, long Card)> pool = operands
            .Select(o => (o.Label, o.Bitmap.Clone(), Card: o.Bitmap.Cardinality))
            .ToList();
        long totalInput = pool.Sum(o => o.Card);
        var steps = new List<BitmapMergeStep>();

        while (pool.Count > 1)
        {
            pool.Sort((a, b) => a.Card.CompareTo(b.Card));
            var left = pool[0];
            var right = pool[1];
            pool.RemoveRange(0, 2);

            RoaringBitmapLite merged = left.Bitmap.Or(right.Bitmap);
            long mergedCard = merged.Cardinality;
            long denom = left.Card + right.Card;
            double ratio = denom == 0 ? 0.0 : (double)mergedCard / denom;
            string combinedLabel = $"{left.Label} OR {right.Label}";
            steps.Add(new BitmapMergeStep(combinedLabel, BitmapMergeOperation.Or, denom, mergedCard, ratio));
            pool.Add((combinedLabel, merged, mergedCard));
        }

        return new BitmapMergePlan(pool[0].Bitmap, steps, totalInput, false);
    }

    public BitmapMergePlan SubtractAll(
        string baseLabel,
        RoaringBitmapLite baseBitmap,
        IReadOnlyList<(string Label, RoaringBitmapLite Bitmap)> exclusions)
    {
        ArgumentNullException.ThrowIfNull(baseBitmap);
        ArgumentNullException.ThrowIfNull(exclusions);
        ValidateOperands(exclusions);

        RoaringBitmapLite current = baseBitmap.Clone();
        long totalInput = current.Cardinality + exclusions.Sum(e => e.Bitmap.Cardinality);
        var steps = new List<BitmapMergeStep>
        {
            new BitmapMergeStep(baseLabel, BitmapMergeOperation.AndNot, current.Cardinality, current.Cardinality, 1.0)
        };

        if (current.IsEmpty)
        {
            return new BitmapMergePlan(current, steps, totalInput, exclusions.Count > 0);
        }

        List<(string Label, RoaringBitmapLite Bitmap, long Card)> ordered = exclusions
            .Select(e => (e.Label, e.Bitmap, Card: e.Bitmap.Cardinality))
            .OrderByDescending(e => e.Card)
            .ToList();

        bool earlyTerminated = false;
        for (int i = 0; i < ordered.Count; i++)
        {
            long prev = current.Cardinality;
            current = current.AndNot(ordered[i].Bitmap);
            long next = current.Cardinality;
            double ratio = prev == 0 ? 0.0 : (double)next / prev;
            steps.Add(new BitmapMergeStep(ordered[i].Label, BitmapMergeOperation.AndNot, ordered[i].Card, next, ratio));
            if (current.IsEmpty)
            {
                earlyTerminated = i < ordered.Count - 1;
                break;
            }
        }

        return new BitmapMergePlan(current, steps, totalInput, earlyTerminated);
    }

    public BitmapMergePlan ExclusiveOrAll(IReadOnlyList<(string Label, RoaringBitmapLite Bitmap)> operands)
    {
        ArgumentNullException.ThrowIfNull(operands);
        if (operands.Count == 0)
        {
            return new BitmapMergePlan(new RoaringBitmapLite(), Array.Empty<BitmapMergeStep>(), 0, false);
        }

        ValidateOperands(operands);
        long totalInput = operands.Sum(o => o.Bitmap.Cardinality);
        var steps = new List<BitmapMergeStep>();

        RoaringBitmapLite current = operands[0].Bitmap.Clone();
        steps.Add(new BitmapMergeStep(operands[0].Label, BitmapMergeOperation.Xor, current.Cardinality, current.Cardinality, 1.0));
        for (int i = 1; i < operands.Count; i++)
        {
            long prev = current.Cardinality;
            long inputCard = operands[i].Bitmap.Cardinality;
            current = current.Xor(operands[i].Bitmap);
            long next = current.Cardinality;
            double ratio = prev == 0 ? 1.0 : (double)next / prev;
            steps.Add(new BitmapMergeStep(operands[i].Label, BitmapMergeOperation.Xor, inputCard, next, ratio));
        }

        return new BitmapMergePlan(current, steps, totalInput, false);
    }

    public BitmapMergePlan ExecuteTree(BitmapMergeNode root)
    {
        ArgumentNullException.ThrowIfNull(root);
        var steps = new List<BitmapMergeStep>();
        long totalInput = 0;
        RoaringBitmapLite result = EvaluateNode(root, steps, ref totalInput);
        bool earlyTerminated = steps.Any(s => s.OutputCardinality == 0 && s.Operation == BitmapMergeOperation.And);
        return new BitmapMergePlan(result, steps, totalInput, earlyTerminated);
    }

    public static long EstimateIntersectionCardinality(
        IReadOnlyList<RoaringBitmapLite> operands,
        long universeSize)
    {
        ArgumentNullException.ThrowIfNull(operands);
        if (universeSize <= 0 || operands.Count == 0)
        {
            return 0;
        }

        double estimate = universeSize;
        long minCard = long.MaxValue;
        for (int i = 0; i < operands.Count; i++)
        {
            ArgumentNullException.ThrowIfNull(operands[i]);
            long card = operands[i].Cardinality;
            if (card == 0)
            {
                return 0;
            }
            if (card < minCard)
            {
                minCard = card;
            }
            estimate *= Math.Min(1.0, (double)card / universeSize);
        }

        long rounded = (long)Math.Round(estimate);
        return Math.Clamp(rounded, 0, Math.Min(minCard, universeSize));
    }

    public static long EstimateUnionCardinality(
        IReadOnlyList<RoaringBitmapLite> operands,
        long universeSize)
    {
        ArgumentNullException.ThrowIfNull(operands);
        if (universeSize <= 0 || operands.Count == 0)
        {
            return 0;
        }

        double emptyProbability = 1.0;
        long maxCard = 0;
        for (int i = 0; i < operands.Count; i++)
        {
            ArgumentNullException.ThrowIfNull(operands[i]);
            long card = operands[i].Cardinality;
            if (card > maxCard)
            {
                maxCard = card;
            }
            double selectivity = Math.Min(1.0, (double)card / universeSize);
            emptyProbability *= (1.0 - selectivity);
        }

        long estimated = (long)Math.Round(universeSize * (1.0 - emptyProbability));
        return Math.Clamp(estimated, Math.Min(maxCard, universeSize), universeSize);
    }

    private RoaringBitmapLite EvaluateNode(
        BitmapMergeNode node,
        List<BitmapMergeStep> steps,
        ref long totalInput)
    {
        if (node is BitmapLeafNode leaf)
        {
            totalInput += leaf.Bitmap.Cardinality;
            return leaf.Bitmap.Clone();
        }

        var composite = (BitmapCompositeNode)node;
        var evaluated = new List<(string Label, RoaringBitmapLite Bitmap)>(composite.Children.Count);
        for (int i = 0; i < composite.Children.Count; i++)
        {
            BitmapMergeNode child = composite.Children[i];
            evaluated.Add((child.Label, EvaluateNode(child, steps, ref totalInput)));
        }

        BitmapMergePlan subPlan = composite.Operation switch
        {
            BitmapMergeOperation.And => IntersectOrdered(evaluated),
            BitmapMergeOperation.Or => UnionOrdered(evaluated),
            BitmapMergeOperation.Xor => ExclusiveOrAll(evaluated),
            BitmapMergeOperation.AndNot => SubtractAll(evaluated[0].Label, evaluated[0].Bitmap, evaluated.Skip(1).ToList()),
            _ => throw new ArgumentOutOfRangeException(nameof(node), composite.Operation, "Unsupported merge operation.")
        };

        steps.AddRange(subPlan.Steps);
        return subPlan.Result;
    }

    private static void ValidateOperands(IReadOnlyList<(string Label, RoaringBitmapLite Bitmap)> operands)
    {
        for (int i = 0; i < operands.Count; i++)
        {
            if (operands[i].Bitmap is null)
            {
                throw new ArgumentException($"Operand bitmap at index {i} is null.", nameof(operands));
            }
        }
    }
}
