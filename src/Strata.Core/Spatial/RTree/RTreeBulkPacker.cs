using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Spatial.RTree
{
    public sealed record RTreePackingStats(
        int EntryCount,
        int NodeCount,
        int LeafCount,
        int Height,
        double AverageFillFactor,
        double TotalLeafArea,
        double TotalLeafOverlap,
        RTreeMbr RootBounds);

    public sealed class RTreeBulkPacker
    {
        public RTreePackingStats PackStr(RTreeNodeAllocator allocator, IReadOnlyList<RTreeEntry> entries)
        {
            ArgumentNullException.ThrowIfNull(allocator);
            ArgumentNullException.ThrowIfNull(entries);

            allocator.ResetAll();
            if (entries.Count == 0)
            {
                return new RTreePackingStats(0, 0, 0, 0, 0.0, 0.0, 0.0, RTreeMbr.Empty);
            }

            List<RTreeEntry> working = new(entries.Count);
            for (int i = 0; i < entries.Count; i++)
            {
                RTreeEntry entry = entries[i];
                if (!entry.IsLeafEntry)
                {
                    throw new ArgumentException("Bulk packing only accepts leaf entries.", nameof(entries));
                }
                entry.Bounds.Validate();
                working.Add(entry);
            }

            int maxEntries = allocator.MaxEntries;
            List<RTreeNode> currentLevel = PackLevel(allocator, working, maxEntries, isLeaf: true, level: 0);
            int leafCount = currentLevel.Count;
            int level = 1;

            while (currentLevel.Count > 1)
            {
                List<RTreeEntry> parentEntries = new(currentLevel.Count);
                for (int i = 0; i < currentLevel.Count; i++)
                {
                    RTreeNode child = currentLevel[i];
                    parentEntries.Add(RTreeEntry.ForChild(child.Bounds, child.NodeId));
                }
                currentLevel = PackLevel(allocator, parentEntries, maxEntries, isLeaf: false, level: level);
                level++;
            }

            RTreeNode root = currentLevel[0];
            allocator.SetRoot(root.NodeId);

            return ComputeStats(allocator, entries.Count, leafCount, level);
        }

        public bool ValidateTreeStructure(RTreeNodeAllocator allocator, out string? error)
        {
            ArgumentNullException.ThrowIfNull(allocator);
            error = null;

            if (allocator.RootNodeId < 0)
            {
                return true;
            }

            int expectedLeafDepth = -1;
            Stack<(int NodeId, int Depth)> stack = new();
            stack.Push((allocator.RootNodeId, 0));
            HashSet<int> visited = new();

            while (stack.Count > 0)
            {
                (int nodeId, int depth) = stack.Pop();
                if (!visited.Add(nodeId))
                {
                    error = $"Cycle or shared child detected at node {nodeId}.";
                    return false;
                }

                RTreeNode node = allocator.GetNode(nodeId);
                if (node.Count > allocator.MaxEntries)
                {
                    error = $"Node {nodeId} exceeds MaxEntries ({node.Count} > {allocator.MaxEntries}).";
                    return false;
                }

                RTreeMbr recomputed = RTreeMbr.ComputeBounds(node.Entries);
                if (recomputed != node.Bounds)
                {
                    error = $"Node {nodeId} stored MBR does not match recomputed child bounds.";
                    return false;
                }

                if (node.IsLeaf)
                {
                    if (expectedLeafDepth == -1)
                    {
                        expectedLeafDepth = depth;
                    }
                    else if (depth != expectedLeafDepth)
                    {
                        error = $"Unbalanced leaf depth at node {nodeId}: expected {expectedLeafDepth}, found {depth}.";
                        return false;
                    }
                    continue;
                }

                for (int i = 0; i < node.Entries.Count; i++)
                {
                    RTreeEntry entry = node.Entries[i];
                    if (entry.IsLeafEntry)
                    {
                        error = $"Internal node {nodeId} contains a leaf entry.";
                        return false;
                    }
                    RTreeNode child = allocator.GetNode(entry.ChildOrPayloadId);
                    if (!node.Bounds.Contains(child.Bounds))
                    {
                        error = $"Parent node {nodeId} bounds do not enclose child node {child.NodeId}.";
                        return false;
                    }
                    stack.Push((child.NodeId, depth + 1));
                }
            }

            return true;
        }

        private static List<RTreeNode> PackLevel(
            RTreeNodeAllocator allocator,
            List<RTreeEntry> items,
            int maxEntries,
            bool isLeaf,
            int level)
        {
            items.Sort(static (a, b) =>
            {
                int cmp = a.Bounds.CenterX.CompareTo(b.Bounds.CenterX);
                return cmp != 0 ? cmp : a.Bounds.CenterY.CompareTo(b.Bounds.CenterY);
            });

            int leafPages = (int)Math.Ceiling(items.Count / (double)maxEntries);
            int sliceCount = Math.Max(1, (int)Math.Ceiling(Math.Sqrt(leafPages)));
            int sliceSize = sliceCount * maxEntries;

            List<RTreeNode> nodes = new(leafPages);

            for (int start = 0; start < items.Count; start += sliceSize)
            {
                int count = Math.Min(sliceSize, items.Count - start);
                List<RTreeEntry> slice = items.GetRange(start, count);
                slice.Sort(static (a, b) =>
                {
                    int cmp = a.Bounds.CenterY.CompareTo(b.Bounds.CenterY);
                    return cmp != 0 ? cmp : a.Bounds.CenterX.CompareTo(b.Bounds.CenterX);
                });

                for (int offset = 0; offset < slice.Count; offset += maxEntries)
                {
                    int batchCount = Math.Min(maxEntries, slice.Count - offset);
                    RTreeNode node = allocator.AllocateNode(isLeaf, level);
                    for (int j = 0; j < batchCount; j++)
                    {
                        allocator.AddEntry(node.NodeId, slice[offset + j]);
                    }
                    nodes.Add(node);
                }
            }

            RebalanceLastNodeIfNeeded(allocator, nodes);
            return nodes;
        }

        private static void RebalanceLastNodeIfNeeded(RTreeNodeAllocator allocator, List<RTreeNode> nodes)
        {
            if (nodes.Count < 2)
            {
                return;
            }
            RTreeNode last = nodes[^1];
            RTreeNode previous = nodes[^2];
            if (last.Count >= allocator.MinEntries || previous.Count <= allocator.MinEntries)
            {
                return;
            }

            List<RTreeEntry> combined = previous.Entries.Concat(last.Entries).ToList();
            int splitPoint = combined.Count / 2;
            allocator.ReplaceEntries(previous.NodeId, combined.GetRange(0, splitPoint));
            allocator.ReplaceEntries(last.NodeId, combined.GetRange(splitPoint, combined.Count - splitPoint));
        }

        private static RTreePackingStats ComputeStats(
            RTreeNodeAllocator allocator,
            int entryCount,
            int leafCount,
            int height)
        {
            List<RTreeNode> active = allocator.EnumerateActiveNodes().ToList();
            double totalFill = 0.0;
            double totalLeafArea = 0.0;
            List<RTreeMbr> leafBounds = new(leafCount);

            for (int i = 0; i < active.Count; i++)
            {
                RTreeNode node = active[i];
                totalFill += node.Count / (double)allocator.MaxEntries;
                if (node.IsLeaf)
                {
                    totalLeafArea += node.Bounds.Area;
                    leafBounds.Add(node.Bounds);
                }
            }

            double totalOverlap = 0.0;
            for (int i = 0; i < leafBounds.Count - 1; i++)
            {
                for (int j = i + 1; j < leafBounds.Count; j++)
                {
                    totalOverlap += leafBounds[i].IntersectionArea(leafBounds[j]);
                }
            }

            RTreeMbr rootBounds = allocator.GetNode(allocator.RootNodeId).Bounds;
            double avgFill = active.Count == 0 ? 0.0 : totalFill / active.Count;
            return new RTreePackingStats(
                entryCount,
                active.Count,
                leafCount,
                height,
                avgFill,
                totalLeafArea,
                totalOverlap,
                rootBounds);
        }
    }
}
