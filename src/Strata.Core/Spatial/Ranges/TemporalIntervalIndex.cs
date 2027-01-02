using System;
using System.Collections.Generic;

namespace Strata.Core.Spatial.Ranges;

public sealed record TemporalIntervalEntry<T>(long Id, long Start, long End, T Value)
{
    public long Duration => End - Start;

    public bool Contains(long instant) => instant >= Start && instant < End;

    public bool Overlaps(long start, long end) => Start < end && End > start;

    public bool IsContainedIn(long start, long end) => Start >= start && End <= end;
}

public sealed class TemporalIntervalIndex<T>
{
    private sealed class Node
    {
        public Node(TemporalIntervalEntry<T> entry)
        {
            Entry = entry;
            MaxEnd = entry.End;
            Height = 1;
        }

        public TemporalIntervalEntry<T> Entry { get; set; }
        public long MaxEnd { get; set; }
        public int Height { get; set; }
        public Node? Left { get; set; }
        public Node? Right { get; set; }
    }

    private readonly Dictionary<long, TemporalIntervalEntry<T>> _byId = new();
    private Node? _root;
    private long _nextId = 1;

    public int Count => _byId.Count;

    public long Insert(long start, long end, T value)
    {
        ValidateRange(start, end);
        long id = _nextId;
        while (_byId.ContainsKey(id))
        {
            id++;
        }

        _nextId = id + 1;
        Insert(id, start, end, value);
        return id;
    }

    public void Insert(long id, long start, long end, T value)
    {
        ValidateRange(start, end);
        if (_byId.ContainsKey(id))
        {
            throw new InvalidOperationException($"An interval with ID {id} already exists.");
        }

        var entry = new TemporalIntervalEntry<T>(id, start, end, value);
        _root = InsertNode(_root, entry);
        _byId[id] = entry;
        if (id >= _nextId)
        {
            _nextId = id + 1;
        }
    }

    public bool Remove(long id)
    {
        if (!_byId.TryGetValue(id, out TemporalIntervalEntry<T>? entry))
        {
            return false;
        }

        _root = RemoveNode(_root, entry);
        _byId.Remove(id);
        return true;
    }

    public TemporalIntervalEntry<T>? GetById(long id)
    {
        return _byId.TryGetValue(id, out TemporalIntervalEntry<T>? entry) ? entry : null;
    }

    public IReadOnlyList<TemporalIntervalEntry<T>> QueryInstant(long instant)
    {
        var results = new List<TemporalIntervalEntry<T>>();
        CollectInstant(_root, instant, results);
        results.Sort(CompareEntries);
        return results;
    }

    public IReadOnlyList<TemporalIntervalEntry<T>> QueryOverlap(long start, long end)
    {
        ValidateRange(start, end);
        var results = new List<TemporalIntervalEntry<T>>();
        CollectOverlap(_root, start, end, results);
        results.Sort(CompareEntries);
        return results;
    }

    public IReadOnlyList<TemporalIntervalEntry<T>> QueryContainedIn(long start, long end)
    {
        ValidateRange(start, end);
        var results = new List<TemporalIntervalEntry<T>>();
        CollectContained(_root, start, end, results);
        results.Sort(CompareEntries);
        return results;
    }

    public TemporalIntervalEntry<T>? FindNearest(long instant)
    {
        if (_root is null)
        {
            return null;
        }

        TemporalIntervalEntry<T>? best = null;
        long bestDistance = long.MaxValue;
        FindNearestNode(_root, instant, ref best, ref bestDistance);
        return best;
    }

    public (long MinStart, long MaxEnd)? GetSpan()
    {
        if (_root is null)
        {
            return null;
        }

        Node current = _root;
        while (current.Left is not null)
        {
            current = current.Left;
        }

        return (current.Entry.Start, _root.MaxEnd);
    }

    public void Clear()
    {
        _root = null;
        _byId.Clear();
        _nextId = 1;
    }

    private static void ValidateRange(long start, long end)
    {
        if (end <= start)
        {
            throw new ArgumentException($"Interval end ({end}) must be strictly greater than start ({start}).");
        }
    }

    private static int CompareEntries(TemporalIntervalEntry<T> a, TemporalIntervalEntry<T> b)
    {
        int startCmp = a.Start.CompareTo(b.Start);
        if (startCmp != 0)
        {
            return startCmp;
        }

        int endCmp = a.End.CompareTo(b.End);
        return endCmp != 0 ? endCmp : a.Id.CompareTo(b.Id);
    }

    private static Node InsertNode(Node? node, TemporalIntervalEntry<T> entry)
    {
        if (node is null)
        {
            return new Node(entry);
        }

        if (CompareEntries(entry, node.Entry) < 0)
        {
            node.Left = InsertNode(node.Left, entry);
        }
        else
        {
            node.Right = InsertNode(node.Right, entry);
        }

        return Rebalance(node);
    }

    private static Node? RemoveNode(Node? node, TemporalIntervalEntry<T> target)
    {
        if (node is null)
        {
            return null;
        }

        int cmp = CompareEntries(target, node.Entry);
        if (cmp < 0)
        {
            node.Left = RemoveNode(node.Left, target);
        }
        else if (cmp > 0)
        {
            node.Right = RemoveNode(node.Right, target);
        }
        else
        {
            if (node.Left is null)
            {
                return node.Right;
            }

            if (node.Right is null)
            {
                return node.Left;
            }

            Node successor = node.Right;
            while (successor.Left is not null)
            {
                successor = successor.Left;
            }

            node.Entry = successor.Entry;
            node.Right = RemoveNode(node.Right, successor.Entry);
        }

        return Rebalance(node);
    }

    private static void CollectInstant(Node? node, long instant, List<TemporalIntervalEntry<T>> results)
    {
        if (node is null || node.MaxEnd <= instant)
        {
            return;
        }

        CollectInstant(node.Left, instant, results);
        if (node.Entry.Contains(instant))
        {
            results.Add(node.Entry);
        }

        if (node.Entry.Start <= instant)
        {
            CollectInstant(node.Right, instant, results);
        }
    }

    private static void CollectOverlap(Node? node, long start, long end, List<TemporalIntervalEntry<T>> results)
    {
        if (node is null || node.MaxEnd <= start)
        {
            return;
        }

        CollectOverlap(node.Left, start, end, results);
        if (node.Entry.Overlaps(start, end))
        {
            results.Add(node.Entry);
        }

        if (node.Entry.Start < end)
        {
            CollectOverlap(node.Right, start, end, results);
        }
    }

    private static void CollectContained(Node? node, long start, long end, List<TemporalIntervalEntry<T>> results)
    {
        if (node is null || node.MaxEnd <= start)
        {
            return;
        }

        CollectContained(node.Left, start, end, results);
        if (node.Entry.IsContainedIn(start, end))
        {
            results.Add(node.Entry);
        }

        if (node.Entry.Start <= end)
        {
            CollectContained(node.Right, start, end, results);
        }
    }

    private static void FindNearestNode(
        Node? node,
        long instant,
        ref TemporalIntervalEntry<T>? best,
        ref long bestDistance)
    {
        if (node is null || bestDistance == 0)
        {
            return;
        }

        long distance = DistanceToInterval(node.Entry, instant);
        if (distance < bestDistance || (distance == bestDistance && (best is null || CompareEntries(node.Entry, best) < 0)))
        {
            bestDistance = distance;
            best = node.Entry;
        }

        if (node.Left is not null && node.Left.MaxEnd >= instant - bestDistance)
        {
            FindNearestNode(node.Left, instant, ref best, ref bestDistance);
        }

        if (node.Right is not null && node.Entry.Start <= instant + bestDistance)
        {
            FindNearestNode(node.Right, instant, ref best, ref bestDistance);
        }
    }

    private static long DistanceToInterval(TemporalIntervalEntry<T> entry, long instant)
    {
        if (entry.Contains(instant))
        {
            return 0;
        }

        if (instant < entry.Start)
        {
            return entry.Start - instant;
        }

        return instant - entry.End + 1;
    }

    private static int GetHeight(Node? node) => node?.Height ?? 0;

    private static void UpdateNode(Node node)
    {
        int leftHeight = GetHeight(node.Left);
        int rightHeight = GetHeight(node.Right);
        node.Height = (leftHeight > rightHeight ? leftHeight : rightHeight) + 1;

        long maxEnd = node.Entry.End;
        if (node.Left is not null && node.Left.MaxEnd > maxEnd)
        {
            maxEnd = node.Left.MaxEnd;
        }

        if (node.Right is not null && node.Right.MaxEnd > maxEnd)
        {
            maxEnd = node.Right.MaxEnd;
        }

        node.MaxEnd = maxEnd;
    }

    private static Node RotateRight(Node y)
    {
        Node x = y.Left!;
        Node? t2 = x.Right;
        x.Right = y;
        y.Left = t2;
        UpdateNode(y);
        UpdateNode(x);
        return x;
    }

    private static Node RotateLeft(Node x)
    {
        Node y = x.Right!;
        Node? t2 = y.Left;
        y.Left = x;
        x.Right = t2;
        UpdateNode(x);
        UpdateNode(y);
        return y;
    }

    private static Node Rebalance(Node node)
    {
        UpdateNode(node);
        int balance = GetHeight(node.Left) - GetHeight(node.Right);
        if (balance > 1)
        {
            if (GetHeight(node.Left!.Left) < GetHeight(node.Left.Right))
            {
                node.Left = RotateLeft(node.Left);
            }

            return RotateRight(node);
        }

        if (balance < -1)
        {
            if (GetHeight(node.Right!.Right) < GetHeight(node.Right.Left))
            {
                node.Right = RotateRight(node.Right);
            }

            return RotateLeft(node);
        }

        return node;
    }
}
