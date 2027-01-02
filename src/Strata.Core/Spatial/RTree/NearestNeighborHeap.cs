using System;
using System.Collections.Generic;

namespace Strata.Core.Spatial.RTree
{
    public readonly record struct NearestNeighborItem(
        double DistanceSquared,
        bool IsLeafEntry,
        int NodeOrPayloadId,
        RTreeMbr Bounds)
    {
        public double Distance => Math.Sqrt(Math.Max(0.0, DistanceSquared));
    }

    public sealed class NearestNeighborHeap
    {
        private readonly List<NearestNeighborItem> _heap = new();

        public int Count => _heap.Count;
        public bool IsEmpty => _heap.Count == 0;

        public void Clear()
        {
            _heap.Clear();
        }

        public void Push(NearestNeighborItem item)
        {
            if (double.IsNaN(item.DistanceSquared) || item.DistanceSquared < 0.0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(item),
                    "DistanceSquared must be a non-negative number.");
            }
            _heap.Add(item);
            SiftUp(_heap.Count - 1);
        }

        public NearestNeighborItem Peek()
        {
            if (_heap.Count == 0)
            {
                throw new InvalidOperationException("NearestNeighborHeap is empty.");
            }
            return _heap[0];
        }

        public NearestNeighborItem Pop()
        {
            if (_heap.Count == 0)
            {
                throw new InvalidOperationException("NearestNeighborHeap is empty.");
            }
            NearestNeighborItem min = _heap[0];
            int lastIndex = _heap.Count - 1;
            if (lastIndex == 0)
            {
                _heap.RemoveAt(0);
                return min;
            }
            _heap[0] = _heap[lastIndex];
            _heap.RemoveAt(lastIndex);
            SiftDown(0);
            return min;
        }

        public IReadOnlyList<NearestNeighborItem> FindKNearest(
            RTreeNodeAllocator allocator,
            double queryX,
            double queryY,
            int k)
        {
            ArgumentNullException.ThrowIfNull(allocator);
            ValidateQueryPoint(queryX, queryY);
            if (k < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(k), "k must be at least 1.");
            }

            List<NearestNeighborItem> results = new(Math.Min(k, 16));
            if (allocator.RootNodeId < 0)
            {
                return results;
            }

            Clear();
            RTreeNode root = allocator.GetNode(allocator.RootNodeId);
            if (root.Count == 0)
            {
                return results;
            }

            Push(new NearestNeighborItem(
                root.Bounds.MinDistanceSquared(queryX, queryY),
                false,
                root.NodeId,
                root.Bounds));

            while (!IsEmpty && results.Count < k)
            {
                NearestNeighborItem current = Pop();
                if (current.IsLeafEntry)
                {
                    results.Add(current);
                    continue;
                }

                RTreeNode node = allocator.GetNode(current.NodeOrPayloadId);
                IReadOnlyList<RTreeEntry> entries = node.Entries;
                for (int i = 0; i < entries.Count; i++)
                {
                    RTreeEntry entry = entries[i];
                    double distSq = entry.Bounds.MinDistanceSquared(queryX, queryY);
                    Push(new NearestNeighborItem(distSq, entry.IsLeafEntry, entry.ChildOrPayloadId, entry.Bounds));
                }
            }

            return results;
        }

        public NearestNeighborItem? FindNearest(RTreeNodeAllocator allocator, double queryX, double queryY)
        {
            IReadOnlyList<NearestNeighborItem> nearest = FindKNearest(allocator, queryX, queryY, 1);
            return nearest.Count == 0 ? null : nearest[0];
        }

        public IReadOnlyList<NearestNeighborItem> FindWithinDistance(
            RTreeNodeAllocator allocator,
            double queryX,
            double queryY,
            double maxDistance)
        {
            ArgumentNullException.ThrowIfNull(allocator);
            ValidateQueryPoint(queryX, queryY);
            if (!double.IsFinite(maxDistance) || maxDistance < 0.0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxDistance), "maxDistance must be finite and non-negative.");
            }

            double maxDistSq = maxDistance * maxDistance;
            List<NearestNeighborItem> results = new();
            if (allocator.RootNodeId < 0)
            {
                return results;
            }

            Clear();
            RTreeNode root = allocator.GetNode(allocator.RootNodeId);
            if (root.Count == 0)
            {
                return results;
            }

            double rootDistSq = root.Bounds.MinDistanceSquared(queryX, queryY);
            if (rootDistSq > maxDistSq)
            {
                return results;
            }

            Push(new NearestNeighborItem(rootDistSq, false, root.NodeId, root.Bounds));

            while (!IsEmpty)
            {
                NearestNeighborItem current = Pop();
                if (current.DistanceSquared > maxDistSq)
                {
                    break;
                }
                if (current.IsLeafEntry)
                {
                    results.Add(current);
                    continue;
                }

                RTreeNode node = allocator.GetNode(current.NodeOrPayloadId);
                IReadOnlyList<RTreeEntry> entries = node.Entries;
                for (int i = 0; i < entries.Count; i++)
                {
                    RTreeEntry entry = entries[i];
                    double distSq = entry.Bounds.MinDistanceSquared(queryX, queryY);
                    if (distSq <= maxDistSq)
                    {
                        Push(new NearestNeighborItem(distSq, entry.IsLeafEntry, entry.ChildOrPayloadId, entry.Bounds));
                    }
                }
            }

            return results;
        }

        public static double ComputeMinMaxDistanceSquared(RTreeMbr bounds, double queryX, double queryY)
        {
            bounds.Validate();
            ValidateQueryPoint(queryX, queryY);

            double rx = queryX <= bounds.CenterX ? bounds.MinX : bounds.MaxX;
            double ry = queryY <= bounds.CenterY ? bounds.MinY : bounds.MaxY;
            double fx = queryX >= bounds.CenterX ? bounds.MinX : bounds.MaxX;
            double fy = queryY >= bounds.CenterY ? bounds.MinY : bounds.MaxY;

            double dxR = queryX - rx;
            double dyR = queryY - ry;
            double dxF = queryX - fx;
            double dyF = queryY - fy;

            double candX = (dxR * dxR) + (dyF * dyF);
            double candY = (dxF * dxF) + (dyR * dyR);
            return Math.Min(candX, candY);
        }

        private void SiftUp(int index)
        {
            while (index > 0)
            {
                int parent = (index - 1) / 2;
                if (Compare(_heap[index], _heap[parent]) >= 0)
                {
                    break;
                }
                Swap(index, parent);
                index = parent;
            }
        }

        private void SiftDown(int index)
        {
            int count = _heap.Count;
            while (true)
            {
                int left = (2 * index) + 1;
                int right = left + 1;
                int smallest = index;

                if (left < count && Compare(_heap[left], _heap[smallest]) < 0)
                {
                    smallest = left;
                }
                if (right < count && Compare(_heap[right], _heap[smallest]) < 0)
                {
                    smallest = right;
                }
                if (smallest == index)
                {
                    break;
                }
                Swap(index, smallest);
                index = smallest;
            }
        }

        private void Swap(int i, int j)
        {
            (_heap[i], _heap[j]) = (_heap[j], _heap[i]);
        }

        private static int Compare(NearestNeighborItem a, NearestNeighborItem b)
        {
            int distCmp = a.DistanceSquared.CompareTo(b.DistanceSquared);
            if (distCmp != 0)
            {
                return distCmp;
            }
            int leafCmp = b.IsLeafEntry.CompareTo(a.IsLeafEntry);
            if (leafCmp != 0)
            {
                return leafCmp;
            }
            return a.NodeOrPayloadId.CompareTo(b.NodeOrPayloadId);
        }

        private static void ValidateQueryPoint(double x, double y)
        {
            if (!double.IsFinite(x) || !double.IsFinite(y))
            {
                throw new ArgumentException("Query coordinates must be finite numbers.");
            }
        }
    }
}
