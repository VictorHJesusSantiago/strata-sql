using System;
using System.Collections.Generic;

namespace Strata.Core.Spatial.RTree
{
    public sealed record MbrScanReport(
        IReadOnlyList<RTreeEntry> Matches,
        int VisitedNodes,
        int PrunedNodes,
        int MaxDepthVisited,
        bool Truncated);

    public sealed class MbrOverlapScanner
    {
        public MbrScanReport ScanOverlapping(RTreeNodeAllocator allocator, RTreeMbr query)
        {
            ArgumentNullException.ThrowIfNull(allocator);
            query.Validate();
            return ExecuteScan(
                allocator,
                query,
                static (bounds, q) => bounds.Intersects(q),
                static (bounds, q) => bounds.Intersects(q),
                int.MaxValue);
        }

        public MbrScanReport ScanContained(RTreeNodeAllocator allocator, RTreeMbr query)
        {
            ArgumentNullException.ThrowIfNull(allocator);
            query.Validate();
            return ExecuteScan(
                allocator,
                query,
                static (bounds, q) => bounds.Intersects(q),
                static (bounds, q) => q.Contains(bounds),
                int.MaxValue);
        }

        public MbrScanReport ScanWithLimit(RTreeNodeAllocator allocator, RTreeMbr query, int maxResults)
        {
            ArgumentNullException.ThrowIfNull(allocator);
            query.Validate();
            if (maxResults < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(maxResults), "maxResults must be at least 1.");
            }
            return ExecuteScan(
                allocator,
                query,
                static (bounds, q) => bounds.Intersects(q),
                static (bounds, q) => bounds.Intersects(q),
                maxResults);
        }

        public MbrScanReport ScanContainingPoint(RTreeNodeAllocator allocator, double x, double y)
        {
            ArgumentNullException.ThrowIfNull(allocator);
            if (!double.IsFinite(x) || !double.IsFinite(y))
            {
                throw new ArgumentException("Query point coordinates must be finite numbers.");
            }
            RTreeMbr pointMbr = new(x, y, x, y);
            return ExecuteScan(
                allocator,
                pointMbr,
                static (bounds, p) => bounds.ContainsPoint(p.MinX, p.MinY),
                static (bounds, p) => bounds.ContainsPoint(p.MinX, p.MinY),
                int.MaxValue);
        }

        public double ComputeOverlapRatio(RTreeMbr a, RTreeMbr b)
        {
            a.Validate();
            b.Validate();
            double unionArea = a.Union(b).Area;
            if (unionArea <= 0.0)
            {
                return a.Intersects(b) ? 1.0 : 0.0;
            }
            return a.IntersectionArea(b) / unionArea;
        }

        public double ComputeTotalInternalOverlap(RTreeNodeAllocator allocator)
        {
            ArgumentNullException.ThrowIfNull(allocator);
            if (allocator.RootNodeId < 0)
            {
                return 0.0;
            }

            double totalOverlap = 0.0;
            Queue<int> queue = new();
            queue.Enqueue(allocator.RootNodeId);

            while (queue.Count > 0)
            {
                int currentId = queue.Dequeue();
                RTreeNode node = allocator.GetNode(currentId);
                IReadOnlyList<RTreeEntry> entries = node.Entries;

                for (int i = 0; i < entries.Count - 1; i++)
                {
                    for (int j = i + 1; j < entries.Count; j++)
                    {
                        totalOverlap += entries[i].Bounds.IntersectionArea(entries[j].Bounds);
                    }
                }

                if (!node.IsLeaf)
                {
                    for (int i = 0; i < entries.Count; i++)
                    {
                        queue.Enqueue(entries[i].ChildOrPayloadId);
                    }
                }
            }

            return totalOverlap;
        }

        private static MbrScanReport ExecuteScan(
            RTreeNodeAllocator allocator,
            RTreeMbr query,
            Func<RTreeMbr, RTreeMbr, bool> branchPredicate,
            Func<RTreeMbr, RTreeMbr, bool> leafPredicate,
            int maxResults)
        {
            List<RTreeEntry> matches = new();
            if (allocator.RootNodeId < 0)
            {
                return new MbrScanReport(matches, 0, 0, 0, false);
            }

            int visitedNodes = 0;
            int prunedNodes = 0;
            int maxDepthVisited = 0;
            bool truncated = false;

            Stack<(int NodeId, int Depth)> stack = new();
            stack.Push((allocator.RootNodeId, 0));

            while (stack.Count > 0)
            {
                (int nodeId, int depth) = stack.Pop();
                RTreeNode node = allocator.GetNode(nodeId);

                if (node.Count == 0 || !branchPredicate(node.Bounds, query))
                {
                    prunedNodes++;
                    continue;
                }

                visitedNodes++;
                if (depth > maxDepthVisited)
                {
                    maxDepthVisited = depth;
                }

                IReadOnlyList<RTreeEntry> entries = node.Entries;
                if (node.IsLeaf)
                {
                    for (int i = 0; i < entries.Count; i++)
                    {
                        RTreeEntry entry = entries[i];
                        if (leafPredicate(entry.Bounds, query))
                        {
                            matches.Add(entry);
                            if (matches.Count >= maxResults)
                            {
                                truncated = i < entries.Count - 1 || stack.Count > 0;
                                return new MbrScanReport(matches, visitedNodes, prunedNodes, maxDepthVisited, truncated);
                            }
                        }
                    }
                }
                else
                {
                    for (int i = entries.Count - 1; i >= 0; i--)
                    {
                        RTreeEntry entry = entries[i];
                        if (branchPredicate(entry.Bounds, query))
                        {
                            stack.Push((entry.ChildOrPayloadId, depth + 1));
                        }
                        else
                        {
                            prunedNodes++;
                        }
                    }
                }
            }

            return new MbrScanReport(matches, visitedNodes, prunedNodes, maxDepthVisited, truncated);
        }
    }
}
