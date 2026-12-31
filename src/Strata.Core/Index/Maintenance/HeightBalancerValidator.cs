using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Index.Maintenance
{
    public enum InvariantViolationCode
    {
        MissingRoot = 0,
        CycleDetected = 1,
        InvalidChildCount = 2,
        UnderflowNode = 3,
        OverflowNode = 4,
        UnsortedKeys = 5,
        DuplicateKeys = 6,
        NonUniformLeafDepth = 7,
        SeparatorMismatch = 8,
        BrokenLeafChain = 9,
        OrphanNode = 10,
        InvalidRootOccupancy = 11,
        LeafHasChildren = 12
    }

    public sealed record InvariantViolation(
        InvariantViolationCode Code,
        int NodeId,
        int Depth,
        string Message);

    public sealed record TreeNodeView(
        int NodeId,
        bool IsLeaf,
        IReadOnlyList<long> Keys,
        IReadOnlyList<int> ChildIds,
        int? NextLeafId);

    public sealed record TreeBalanceReport(
        bool IsValid,
        bool IsBalanced,
        int RootId,
        int Height,
        int TotalNodes,
        int LeafNodes,
        int InternalNodes,
        int TotalKeys,
        int MinLeafDepth,
        int MaxLeafDepth,
        double AverageFillFactor,
        IReadOnlyList<InvariantViolation> Violations);

    public sealed class HeightBalancerValidator
    {
        private readonly int _minKeysPerNonRoot;
        private readonly int _maxKeysPerNode;

        public HeightBalancerValidator(int minKeysPerNonRoot, int maxKeysPerNode)
        {
            if (minKeysPerNonRoot < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(minKeysPerNonRoot), "Minimum keys per non-root node must be at least 1.");
            }

            if (maxKeysPerNode < minKeysPerNonRoot)
            {
                throw new ArgumentOutOfRangeException(nameof(maxKeysPerNode), "Maximum keys per node must be >= minimum keys.");
            }

            _minKeysPerNonRoot = minKeysPerNonRoot;
            _maxKeysPerNode = maxKeysPerNode;
        }

        public TreeBalanceReport Validate(int rootId, IReadOnlyDictionary<int, TreeNodeView> nodes)
        {
            ArgumentNullException.ThrowIfNull(nodes);

            List<InvariantViolation> violations = new List<InvariantViolation>();
            if (!nodes.TryGetValue(rootId, out _))
            {
                violations.Add(new InvariantViolation(InvariantViolationCode.MissingRoot, rootId, 0, $"Root node {rootId} does not exist."));
                return new TreeBalanceReport(false, false, rootId, 0, 0, 0, 0, 0, 0, 0, 0.0, violations);
            }

            HashSet<int> visited = new HashSet<int>();
            HashSet<int> onStack = new HashSet<int>();
            List<TreeNodeView> orderedLeaves = new List<TreeNodeView>();
            List<int> leafDepths = new List<int>();
            int internalCount = 0;
            int totalKeys = 0;
            double totalOccupancyRatio = 0.0;

            Visit(
                rootId,
                depth: 1,
                isRoot: true,
                minBound: null,
                maxBound: null,
                nodes,
                visited,
                onStack,
                orderedLeaves,
                leafDepths,
                ref internalCount,
                ref totalKeys,
                ref totalOccupancyRatio,
                violations);

            ValidateLeafChain(orderedLeaves, violations);

            foreach (int nodeId in nodes.Keys.OrderBy(id => id))
            {
                if (!visited.Contains(nodeId))
                {
                    violations.Add(new InvariantViolation(InvariantViolationCode.OrphanNode, nodeId, -1, $"Node {nodeId} is unreachable from root {rootId}."));
                }
            }

            int minLeafDepth = leafDepths.Count > 0 ? leafDepths.Min() : 0;
            int maxLeafDepth = leafDepths.Count > 0 ? leafDepths.Max() : 0;
            bool isBalanced = minLeafDepth == maxLeafDepth;

            if (!isBalanced)
            {
                violations.Add(new InvariantViolation(
                    InvariantViolationCode.NonUniformLeafDepth,
                    rootId,
                    maxLeafDepth,
                    $"Leaf depths vary between {minLeafDepth} and {maxLeafDepth}."));
            }

            int totalVisited = visited.Count;
            double avgFill = totalVisited == 0 ? 0.0 : totalOccupancyRatio / totalVisited;

            return new TreeBalanceReport(
                violations.Count == 0,
                isBalanced,
                rootId,
                maxLeafDepth,
                totalVisited,
                orderedLeaves.Count,
                internalCount,
                totalKeys,
                minLeafDepth,
                maxLeafDepth,
                avgFill,
                violations);
        }

        public bool ValidateSubtreeHeight(int rootId, IReadOnlyDictionary<int, TreeNodeView> nodes, out int height)
        {
            TreeBalanceReport report = Validate(rootId, nodes);
            height = report.Height;
            return report.IsBalanced;
        }

        private void Visit(
            int nodeId,
            int depth,
            bool isRoot,
            long? minBound,
            long? maxBound,
            IReadOnlyDictionary<int, TreeNodeView> nodes,
            HashSet<int> visited,
            HashSet<int> onStack,
            List<TreeNodeView> orderedLeaves,
            List<int> leafDepths,
            ref int internalCount,
            ref int totalKeys,
            ref double totalOccupancyRatio,
            List<InvariantViolation> violations)
        {
            if (onStack.Contains(nodeId))
            {
                violations.Add(new InvariantViolation(InvariantViolationCode.CycleDetected, nodeId, depth, $"Cycle detected referencing node {nodeId}."));
                return;
            }

            if (!nodes.TryGetValue(nodeId, out TreeNodeView? node))
            {
                violations.Add(new InvariantViolation(InvariantViolationCode.InvalidChildCount, nodeId, depth, $"Referenced child node {nodeId} is missing."));
                return;
            }

            if (!visited.Add(nodeId))
            {
                violations.Add(new InvariantViolation(InvariantViolationCode.CycleDetected, nodeId, depth, $"Node {nodeId} is referenced by multiple parents."));
                return;
            }

            onStack.Add(nodeId);
            totalOccupancyRatio += (double)node.Keys.Count / _maxKeysPerNode;
            CheckKeyOrderingAndBounds(node, depth, minBound, maxBound, violations);

            if (node.Keys.Count > _maxKeysPerNode)
            {
                violations.Add(new InvariantViolation(InvariantViolationCode.OverflowNode, nodeId, depth, $"Node {nodeId} has {node.Keys.Count} keys, exceeding max {_maxKeysPerNode}."));
            }

            if (isRoot)
            {
                if (!node.IsLeaf && node.Keys.Count < 1)
                {
                    violations.Add(new InvariantViolation(InvariantViolationCode.InvalidRootOccupancy, nodeId, depth, "Internal root must contain at least 1 key."));
                }
            }
            else if (node.Keys.Count < _minKeysPerNonRoot)
            {
                violations.Add(new InvariantViolation(InvariantViolationCode.UnderflowNode, nodeId, depth, $"Non-root node {nodeId} has {node.Keys.Count} keys, below min {_minKeysPerNonRoot}."));
            }

            if (node.IsLeaf)
            {
                if (node.ChildIds.Count > 0)
                {
                    violations.Add(new InvariantViolation(InvariantViolationCode.LeafHasChildren, nodeId, depth, $"Leaf node {nodeId} unexpectedly has {node.ChildIds.Count} children."));
                }

                orderedLeaves.Add(node);
                leafDepths.Add(depth);
                totalKeys += node.Keys.Count;
            }
            else
            {
                internalCount++;
                if (node.ChildIds.Count != node.Keys.Count + 1)
                {
                    violations.Add(new InvariantViolation(InvariantViolationCode.InvalidChildCount, nodeId, depth, $"Internal node {nodeId} has {node.ChildIds.Count} children for {node.Keys.Count} keys."));
                }

                for (int i = 0; i < node.ChildIds.Count; i++)
                {
                    long? childMin = i > 0 && i - 1 < node.Keys.Count ? node.Keys[i - 1] : minBound;
                    long? childMax = i < node.Keys.Count ? node.Keys[i] : maxBound;
                    Visit(
                        node.ChildIds[i],
                        depth + 1,
                        false,
                        childMin,
                        childMax,
                        nodes,
                        visited,
                        onStack,
                        orderedLeaves,
                        leafDepths,
                        ref internalCount,
                        ref totalKeys,
                        ref totalOccupancyRatio,
                        violations);
                }
            }

            onStack.Remove(nodeId);
        }

        private static void CheckKeyOrderingAndBounds(
            TreeNodeView node,
            int depth,
            long? minBound,
            long? maxBound,
            List<InvariantViolation> violations)
        {
            for (int i = 0; i < node.Keys.Count; i++)
            {
                long key = node.Keys[i];
                if (i > 0)
                {
                    if (key == node.Keys[i - 1])
                    {
                        violations.Add(new InvariantViolation(InvariantViolationCode.DuplicateKeys, node.NodeId, depth, $"Duplicate key {key} in node {node.NodeId}."));
                    }
                    else if (key < node.Keys[i - 1])
                    {
                        violations.Add(new InvariantViolation(InvariantViolationCode.UnsortedKeys, node.NodeId, depth, $"Unsorted keys {node.Keys[i - 1]} > {key} in node {node.NodeId}."));
                    }
                }

                if (minBound.HasValue && key < minBound.Value)
                {
                    violations.Add(new InvariantViolation(InvariantViolationCode.SeparatorMismatch, node.NodeId, depth, $"Key {key} is below lower separator bound {minBound.Value}."));
                }

                if (maxBound.HasValue && (node.IsLeaf ? key >= maxBound.Value : key > maxBound.Value))
                {
                    violations.Add(new InvariantViolation(InvariantViolationCode.SeparatorMismatch, node.NodeId, depth, $"Key {key} exceeds upper separator bound {maxBound.Value}."));
                }
            }
        }

        private static void ValidateLeafChain(List<TreeNodeView> orderedLeaves, List<InvariantViolation> violations)
        {
            for (int i = 0; i < orderedLeaves.Count; i++)
            {
                int? expectedNext = i < orderedLeaves.Count - 1 ? orderedLeaves[i + 1].NodeId : null;
                if (orderedLeaves[i].NextLeafId != expectedNext)
                {
                    violations.Add(new InvariantViolation(
                        InvariantViolationCode.BrokenLeafChain,
                        orderedLeaves[i].NodeId,
                        -1,
                        $"Leaf {orderedLeaves[i].NodeId} links to {orderedLeaves[i].NextLeafId?.ToString() ?? "null"}, expected {expectedNext?.ToString() ?? "null"}."));
                }
            }
        }
    }
}
