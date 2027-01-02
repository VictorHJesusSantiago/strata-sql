using System;
using System.Collections.Generic;

namespace Strata.Core.Spatial.RTree
{
    public readonly record struct RTreeMbr(double MinX, double MinY, double MaxX, double MaxY)
    {
        public double Width => MaxX - MinX;
        public double Height => MaxY - MinY;
        public double Area => Math.Max(0.0, Width) * Math.Max(0.0, Height);
        public double Margin => 2.0 * (Math.Max(0.0, Width) + Math.Max(0.0, Height));
        public double CenterX => MinX + (Width * 0.5);
        public double CenterY => MinY + (Height * 0.5);

        public static RTreeMbr Empty => new(
            double.PositiveInfinity,
            double.PositiveInfinity,
            double.NegativeInfinity,
            double.NegativeInfinity);

        public bool IsEmpty => MinX > MaxX || MinY > MaxY;

        public void Validate()
        {
            if (!double.IsFinite(MinX) || !double.IsFinite(MinY) ||
                !double.IsFinite(MaxX) || !double.IsFinite(MaxY))
            {
                throw new ArgumentException("MBR coordinates must be finite numbers.");
            }
            if (MinX > MaxX || MinY > MaxY)
            {
                throw new ArgumentException("MBR minimum coordinates cannot exceed maximum coordinates.");
            }
        }

        public RTreeMbr Union(RTreeMbr other)
        {
            if (IsEmpty)
            {
                return other;
            }
            if (other.IsEmpty)
            {
                return this;
            }
            return new RTreeMbr(
                Math.Min(MinX, other.MinX),
                Math.Min(MinY, other.MinY),
                Math.Max(MaxX, other.MaxX),
                Math.Max(MaxY, other.MaxY));
        }

        public bool Intersects(RTreeMbr other)
        {
            if (IsEmpty || other.IsEmpty)
            {
                return false;
            }
            return MinX <= other.MaxX && MaxX >= other.MinX &&
                   MinY <= other.MaxY && MaxY >= other.MinY;
        }

        public bool Contains(RTreeMbr other)
        {
            if (IsEmpty || other.IsEmpty)
            {
                return false;
            }
            return MinX <= other.MinX && MaxX >= other.MaxX &&
                   MinY <= other.MinY && MaxY >= other.MaxY;
        }

        public bool ContainsPoint(double x, double y)
        {
            if (IsEmpty)
            {
                return false;
            }
            return x >= MinX && x <= MaxX && y >= MinY && y <= MaxY;
        }

        public double IntersectionArea(RTreeMbr other)
        {
            if (!Intersects(other))
            {
                return 0.0;
            }
            double ix = Math.Min(MaxX, other.MaxX) - Math.Max(MinX, other.MinX);
            double iy = Math.Min(MaxY, other.MaxY) - Math.Max(MinY, other.MinY);
            return Math.Max(0.0, ix) * Math.Max(0.0, iy);
        }

        public double EnlargementNeeded(RTreeMbr other)
        {
            if (IsEmpty)
            {
                return other.Area;
            }
            return Union(other).Area - Area;
        }

        public double MinDistanceSquared(double x, double y)
        {
            if (IsEmpty)
            {
                return double.PositiveInfinity;
            }
            double dx = 0.0;
            if (x < MinX)
            {
                dx = MinX - x;
            }
            else if (x > MaxX)
            {
                dx = x - MaxX;
            }
            double dy = 0.0;
            if (y < MinY)
            {
                dy = MinY - y;
            }
            else if (y > MaxY)
            {
                dy = y - MaxY;
            }
            return (dx * dx) + (dy * dy);
        }

        public static RTreeMbr ComputeBounds(IReadOnlyList<RTreeEntry> entries)
        {
            ArgumentNullException.ThrowIfNull(entries);
            RTreeMbr bounds = Empty;
            for (int i = 0; i < entries.Count; i++)
            {
                bounds = bounds.Union(entries[i].Bounds);
            }
            return bounds;
        }
    }

    public readonly record struct RTreeEntry(RTreeMbr Bounds, int ChildOrPayloadId, bool IsLeafEntry)
    {
        public static RTreeEntry ForLeaf(RTreeMbr bounds, int payloadId)
        {
            bounds.Validate();
            return new RTreeEntry(bounds, payloadId, true);
        }

        public static RTreeEntry ForChild(RTreeMbr bounds, int childNodeId)
        {
            bounds.Validate();
            if (childNodeId < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(childNodeId), "Child node ID must be non-negative.");
            }
            return new RTreeEntry(bounds, childNodeId, false);
        }
    }

    public sealed class RTreeNode
    {
        private readonly List<RTreeEntry> _entries;

        internal RTreeNode(int nodeId, bool isLeaf, int level, int maxEntries, long generation)
        {
            NodeId = nodeId;
            IsLeaf = isLeaf;
            Level = level;
            Generation = generation;
            IsAllocated = true;
            _entries = new List<RTreeEntry>(maxEntries + 1);
            Bounds = RTreeMbr.Empty;
        }

        public int NodeId { get; }
        public bool IsLeaf { get; private set; }
        public int Level { get; private set; }
        public long Generation { get; private set; }
        public bool IsAllocated { get; private set; }
        public RTreeMbr Bounds { get; private set; }
        public IReadOnlyList<RTreeEntry> Entries => _entries;
        public int Count => _entries.Count;

        internal void Reset(bool isLeaf, int level, long generation)
        {
            IsLeaf = isLeaf;
            Level = level;
            Generation = generation;
            IsAllocated = true;
            _entries.Clear();
            Bounds = RTreeMbr.Empty;
        }

        internal void MarkFreed()
        {
            IsAllocated = false;
            _entries.Clear();
            Bounds = RTreeMbr.Empty;
        }

        internal void AddEntryInternal(RTreeEntry entry)
        {
            _entries.Add(entry);
            Bounds = Bounds.Union(entry.Bounds);
        }

        internal bool RemoveEntryAtInternal(int index)
        {
            if (index < 0 || index >= _entries.Count)
            {
                return false;
            }
            _entries.RemoveAt(index);
            RecomputeBounds();
            return true;
        }

        internal void ReplaceEntriesInternal(IReadOnlyList<RTreeEntry> entries)
        {
            _entries.Clear();
            for (int i = 0; i < entries.Count; i++)
            {
                _entries.Add(entries[i]);
            }
            RecomputeBounds();
        }

        public void RecomputeBounds()
        {
            Bounds = RTreeMbr.ComputeBounds(_entries);
        }
    }

    public sealed class RTreeNodeAllocator
    {
        private readonly List<RTreeNode> _slots = new();
        private readonly Stack<int> _freeList = new();
        private long _nextGeneration = 1;

        public RTreeNodeAllocator(int maxEntries = 8, int minEntries = -1)
        {
            if (maxEntries < 2)
            {
                throw new ArgumentOutOfRangeException(nameof(maxEntries), "Maximum entries per node must be at least 2.");
            }
            int resolvedMin = minEntries < 0 ? Math.Max(1, maxEntries / 2) : minEntries;
            if (resolvedMin < 1 || resolvedMin > maxEntries / 2)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(minEntries),
                    "Minimum entries must be between 1 and maxEntries / 2.");
            }
            MaxEntries = maxEntries;
            MinEntries = resolvedMin;
            RootNodeId = -1;
        }

        public int MaxEntries { get; }
        public int MinEntries { get; }
        public int RootNodeId { get; private set; }
        public int AllocatedSlots => _slots.Count;
        public int FreeCount => _freeList.Count;
        public int ActiveCount => _slots.Count - _freeList.Count;
        public long TotalAllocations { get; private set; }
        public long TotalFrees { get; private set; }

        public RTreeNode AllocateNode(bool isLeaf, int level = 0)
        {
            if (level < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(level), "Node level must be non-negative.");
            }
            if (isLeaf && level != 0)
            {
                throw new ArgumentException("Leaf nodes must reside at level 0.", nameof(level));
            }

            long generation = _nextGeneration++;
            TotalAllocations++;

            if (_freeList.Count > 0)
            {
                int recycledId = _freeList.Pop();
                RTreeNode recycled = _slots[recycledId];
                recycled.Reset(isLeaf, level, generation);
                return recycled;
            }

            int newId = _slots.Count;
            RTreeNode node = new(newId, isLeaf, level, MaxEntries, generation);
            _slots.Add(node);
            return node;
        }

        public RTreeNode GetNode(int nodeId)
        {
            if (nodeId < 0 || nodeId >= _slots.Count)
            {
                throw new ArgumentOutOfRangeException(nameof(nodeId), $"Node ID {nodeId} is out of range.");
            }
            RTreeNode node = _slots[nodeId];
            if (!node.IsAllocated)
            {
                throw new InvalidOperationException($"Node ID {nodeId} has been freed.");
            }
            return node;
        }

        public RTreeNode GetNodeVerified(int nodeId, long expectedGeneration)
        {
            RTreeNode node = GetNode(nodeId);
            if (node.Generation != expectedGeneration)
            {
                throw new InvalidOperationException(
                    $"Stale handle for node {nodeId}: expected generation {expectedGeneration}, actual {node.Generation}.");
            }
            return node;
        }

        public void FreeNode(int nodeId)
        {
            RTreeNode node = GetNode(nodeId);
            node.MarkFreed();
            _freeList.Push(nodeId);
            TotalFrees++;
            if (RootNodeId == nodeId)
            {
                RootNodeId = -1;
            }
        }

        public void SetRoot(int nodeId)
        {
            if (nodeId == -1)
            {
                RootNodeId = -1;
                return;
            }
            _ = GetNode(nodeId);
            RootNodeId = nodeId;
        }

        public void AddEntry(int nodeId, RTreeEntry entry)
        {
            entry.Bounds.Validate();
            RTreeNode node = GetNode(nodeId);
            if (node.IsLeaf != entry.IsLeafEntry)
            {
                throw new InvalidOperationException(
                    node.IsLeaf
                        ? "Cannot insert child pointer entry into a leaf node."
                        : "Cannot insert leaf payload entry into an internal node.");
            }
            if (!entry.IsLeafEntry)
            {
                RTreeNode child = GetNode(entry.ChildOrPayloadId);
                if (child.Level != node.Level - 1)
                {
                    throw new InvalidOperationException(
                        $"Child level {child.Level} does not match expected level {node.Level - 1}.");
                }
            }
            node.AddEntryInternal(entry);
        }

        public bool RemoveEntryAt(int nodeId, int index)
        {
            RTreeNode node = GetNode(nodeId);
            return node.RemoveEntryAtInternal(index);
        }

        public void ReplaceEntries(int nodeId, IReadOnlyList<RTreeEntry> entries)
        {
            ArgumentNullException.ThrowIfNull(entries);
            RTreeNode node = GetNode(nodeId);
            for (int i = 0; i < entries.Count; i++)
            {
                entries[i].Bounds.Validate();
                if (node.IsLeaf != entries[i].IsLeafEntry)
                {
                    throw new InvalidOperationException("Entry kind does not match node kind.");
                }
            }
            node.ReplaceEntriesInternal(entries);
        }

        public void ResetAll()
        {
            _slots.Clear();
            _freeList.Clear();
            RootNodeId = -1;
            _nextGeneration = 1;
            TotalAllocations = 0;
            TotalFrees = 0;
        }

        public IEnumerable<RTreeNode> EnumerateActiveNodes()
        {
            for (int i = 0; i < _slots.Count; i++)
            {
                if (_slots[i].IsAllocated)
                {
                    yield return _slots[i];
                }
            }
        }
    }
}
