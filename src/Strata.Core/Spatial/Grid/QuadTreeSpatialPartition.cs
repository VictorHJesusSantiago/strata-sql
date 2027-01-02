using System;
using System.Collections.Generic;

namespace Strata.Core.Spatial.Grid;

public readonly record struct QuadBounds(double MinX, double MinY, double MaxX, double MaxY)
{
    public double Width => MaxX - MinX;
    public double Height => MaxY - MinY;
    public double CenterX => (MinX + MaxX) * 0.5;
    public double CenterY => (MinY + MaxY) * 0.5;

    public bool IsValid =>
        !double.IsNaN(MinX) && !double.IsNaN(MinY) &&
        !double.IsNaN(MaxX) && !double.IsNaN(MaxY) &&
        MinX <= MaxX && MinY <= MaxY;

    public bool ContainsPoint(double x, double y) =>
        x >= MinX && x <= MaxX && y >= MinY && y <= MaxY;

    public bool ContainsBounds(QuadBounds other) =>
        other.MinX >= MinX && other.MaxX <= MaxX &&
        other.MinY >= MinY && other.MaxY <= MaxY;

    public bool Intersects(QuadBounds other) =>
        MinX <= other.MaxX && MaxX >= other.MinX &&
        MinY <= other.MaxY && MaxY >= other.MinY;

    public double DistanceSquaredToPoint(double x, double y)
    {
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

        return dx * dx + dy * dy;
    }
}

public readonly record struct QuadItem<T>(long Id, QuadBounds Bounds, T Payload);

public readonly record struct QuadTreeStatistics(int ItemCount, int NodeCount, int LeafCount, int MaxDepthReached);

public sealed class QuadTreeSpatialPartition<T>
{
    private readonly QuadNode _root;
    private readonly int _maxItemsPerNode;
    private readonly int _maxDepth;
    private readonly Dictionary<long, QuadNode> _itemLocations = new();

    public QuadTreeSpatialPartition(QuadBounds worldBounds, int maxItemsPerNode = 8, int maxDepth = 12)
    {
        if (!worldBounds.IsValid || worldBounds.Width <= 0.0 || worldBounds.Height <= 0.0)
        {
            throw new ArgumentException("World bounds must be valid and have positive width and height.", nameof(worldBounds));
        }

        if (maxItemsPerNode < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxItemsPerNode), maxItemsPerNode, "Capacity must be at least 1.");
        }

        if (maxDepth < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxDepth), maxDepth, "Max depth must be at least 1.");
        }

        _maxItemsPerNode = maxItemsPerNode;
        _maxDepth = maxDepth;
        _root = new QuadNode(worldBounds, 0);
    }

    public int Count => _itemLocations.Count;
    public QuadBounds WorldBounds => _root.Bounds;

    public void Insert(long id, QuadBounds bounds, T payload)
    {
        if (!bounds.IsValid)
        {
            throw new ArgumentException("Item bounds must be valid.", nameof(bounds));
        }

        if (!_root.Bounds.Intersects(bounds))
        {
            throw new ArgumentOutOfRangeException(nameof(bounds), "Item bounds lie outside the quadtree world bounds.");
        }

        if (_itemLocations.ContainsKey(id))
        {
            throw new InvalidOperationException($"An item with id {id} already exists in the quadtree.");
        }

        var item = new QuadItem<T>(id, bounds, payload);
        QuadNode target = InsertIntoNode(_root, item);
        _itemLocations[id] = target;
    }

    public void InsertPoint(long id, double x, double y, T payload)
    {
        Insert(id, new QuadBounds(x, y, x, y), payload);
    }

    public bool Remove(long id)
    {
        if (!_itemLocations.TryGetValue(id, out QuadNode? node))
        {
            return false;
        }

        int index = node.Items.FindIndex(item => item.Id == id);
        if (index >= 0)
        {
            node.Items.RemoveAt(index);
        }

        _itemLocations.Remove(id);
        TryCollapseAncestors(node);
        return true;
    }

    public List<QuadItem<T>> QueryRange(QuadBounds range)
    {
        if (!range.IsValid)
        {
            throw new ArgumentException("Query range must be valid.", nameof(range));
        }

        var results = new List<QuadItem<T>>();
        QueryRangeRecursive(_root, range, results);
        return results;
    }

    public List<QuadItem<T>> QueryPoint(double x, double y)
    {
        return QueryRange(new QuadBounds(x, y, x, y));
    }

    public List<(QuadItem<T> Item, double DistanceSquared)> QueryKNearest(double x, double y, int k)
    {
        if (k <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(k), k, "k must be positive.");
        }

        if (Count == 0)
        {
            return new List<(QuadItem<T>, double)>();
        }

        var pq = new PriorityQueue<(QuadNode? Node, QuadItem<T> Item, bool IsNode), double>();
        pq.Enqueue((_root, default, true), _root.Bounds.DistanceSquaredToPoint(x, y));

        var results = new List<(QuadItem<T> Item, double DistanceSquared)>(Math.Min(k, Count));
        while (pq.Count > 0 && results.Count < k)
        {
            pq.TryDequeue(out var entry, out double distSq);
            if (!entry.IsNode)
            {
                results.Add((entry.Item, distSq));
                continue;
            }

            QuadNode node = entry.Node!;
            for (int i = 0; i < node.Items.Count; i++)
            {
                QuadItem<T> item = node.Items[i];
                double itemDist = item.Bounds.DistanceSquaredToPoint(x, y);
                pq.Enqueue((null, item, false), itemDist);
            }

            if (node.Children != null)
            {
                for (int i = 0; i < 4; i++)
                {
                    QuadNode child = node.Children[i];
                    double childDist = child.Bounds.DistanceSquaredToPoint(x, y);
                    pq.Enqueue((child, default, true), childDist);
                }
            }
        }

        return results;
    }

    public QuadTreeStatistics GetStatistics()
    {
        int nodeCount = 0;
        int leafCount = 0;
        int maxDepthReached = 0;
        CollectStats(_root, ref nodeCount, ref leafCount, ref maxDepthReached);
        return new QuadTreeStatistics(Count, nodeCount, leafCount, maxDepthReached);
    }

    public void Clear()
    {
        _root.Items.Clear();
        _root.Children = null;
        _itemLocations.Clear();
    }

    private QuadNode InsertIntoNode(QuadNode node, QuadItem<T> item)
    {
        if (node.Children != null)
        {
            int childIndex = GetFittingChildIndex(node, item.Bounds);
            if (childIndex >= 0)
            {
                return InsertIntoNode(node.Children[childIndex], item);
            }

            node.Items.Add(item);
            return node;
        }

        node.Items.Add(item);
        if (node.Items.Count > _maxItemsPerNode && node.Depth < _maxDepth)
        {
            Subdivide(node);
            RedistributeItems(node);
            return _itemLocations.TryGetValue(item.Id, out QuadNode? moved) ? moved : node;
        }

        return node;
    }

    private void Subdivide(QuadNode node)
    {
        double midX = node.Bounds.CenterX;
        double midY = node.Bounds.CenterY;
        int nextDepth = node.Depth + 1;

        node.Children = new[]
        {
            new QuadNode(new QuadBounds(node.Bounds.MinX, node.Bounds.MinY, midX, midY), nextDepth) { Parent = node },
            new QuadNode(new QuadBounds(midX, node.Bounds.MinY, node.Bounds.MaxX, midY), nextDepth) { Parent = node },
            new QuadNode(new QuadBounds(node.Bounds.MinX, midY, midX, node.Bounds.MaxY), nextDepth) { Parent = node },
            new QuadNode(new QuadBounds(midX, midY, node.Bounds.MaxX, node.Bounds.MaxY), nextDepth) { Parent = node }
        };
    }

    private void RedistributeItems(QuadNode node)
    {
        var remaining = new List<QuadItem<T>>(node.Items.Count);
        for (int i = 0; i < node.Items.Count; i++)
        {
            QuadItem<T> item = node.Items[i];
            int childIndex = GetFittingChildIndex(node, item.Bounds);
            if (childIndex >= 0)
            {
                QuadNode child = node.Children![childIndex];
                child.Items.Add(item);
                _itemLocations[item.Id] = child;
            }
            else
            {
                remaining.Add(item);
                _itemLocations[item.Id] = node;
            }
        }

        node.Items.Clear();
        node.Items.AddRange(remaining);
    }

    private static int GetFittingChildIndex(QuadNode node, QuadBounds bounds)
    {
        if (node.Children == null)
        {
            return -1;
        }

        for (int i = 0; i < 4; i++)
        {
            if (node.Children[i].Bounds.ContainsBounds(bounds))
            {
                return i;
            }
        }

        return -1;
    }

    private static void TryCollapseAncestors(QuadNode? node)
    {
        while (node != null)
        {
            if (node.Children != null && AreChildrenEmptyLeaves(node))
            {
                node.Children = null;
            }
            else if (node.Items.Count > 0 || node.Children != null)
            {
                break;
            }

            node = node.Parent;
        }
    }

    private static bool AreChildrenEmptyLeaves(QuadNode node)
    {
        if (node.Children == null)
        {
            return false;
        }

        for (int i = 0; i < 4; i++)
        {
            QuadNode child = node.Children[i];
            if (child.Children != null || child.Items.Count > 0)
            {
                return false;
            }
        }

        return true;
    }

    private static void QueryRangeRecursive(QuadNode node, QuadBounds range, List<QuadItem<T>> results)
    {
        if (!node.Bounds.Intersects(range))
        {
            return;
        }

        for (int i = 0; i < node.Items.Count; i++)
        {
            QuadItem<T> item = node.Items[i];
            if (item.Bounds.Intersects(range))
            {
                results.Add(item);
            }
        }

        if (node.Children != null)
        {
            for (int i = 0; i < 4; i++)
            {
                QueryRangeRecursive(node.Children[i], range, results);
            }
        }
    }

    private static void CollectStats(QuadNode node, ref int nodeCount, ref int leafCount, ref int maxDepth)
    {
        nodeCount++;
        if (node.Depth > maxDepth)
        {
            maxDepth = node.Depth;
        }

        if (node.Children == null)
        {
            leafCount++;
            return;
        }

        for (int i = 0; i < 4; i++)
        {
            CollectStats(node.Children[i], ref nodeCount, ref leafCount, ref maxDepth);
        }
    }

    private sealed class QuadNode
    {
        public QuadNode(QuadBounds bounds, int depth)
        {
            Bounds = bounds;
            Depth = depth;
        }

        public QuadBounds Bounds { get; }
        public int Depth { get; }
        public QuadNode? Parent { get; set; }
        public List<QuadItem<T>> Items { get; } = new();
        public QuadNode[]? Children { get; set; }
    }
}
