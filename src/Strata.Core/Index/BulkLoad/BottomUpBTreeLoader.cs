using System;
using System.Collections.Generic;

namespace Strata.Core.Index.BulkLoad;

public sealed class BulkBTreeNode<TKey, TValue>
{
    public BulkBTreeNode(bool isLeaf)
    {
        IsLeaf = isLeaf;
    }

    public bool IsLeaf { get; }
    public List<TKey> Keys { get; } = new();
    public List<TValue> Values { get; } = new();
    public List<BulkBTreeNode<TKey, TValue>> Children { get; } = new();
    public BulkBTreeNode<TKey, TValue>? Previous { get; internal set; }
    public BulkBTreeNode<TKey, TValue>? Next { get; internal set; }

    public TKey SubtreeMinKey()
    {
        BulkBTreeNode<TKey, TValue> node = this;
        while (!node.IsLeaf)
        {
            node = node.Children[0];
        }

        return node.Keys[0];
    }
}

public sealed class BulkBTree<TKey, TValue>
{
    private readonly IComparer<TKey> _comparer;

    public BulkBTree(
        BulkBTreeNode<TKey, TValue> root,
        int order,
        int height,
        int leafCount,
        int internalNodeCount,
        int entryCount,
        BulkBTreeNode<TKey, TValue> firstLeaf,
        BulkBTreeNode<TKey, TValue> lastLeaf,
        IComparer<TKey> comparer)
    {
        Root = root;
        Order = order;
        Height = height;
        LeafCount = leafCount;
        InternalNodeCount = internalNodeCount;
        EntryCount = entryCount;
        FirstLeaf = firstLeaf;
        LastLeaf = lastLeaf;
        _comparer = comparer;
    }

    public BulkBTreeNode<TKey, TValue> Root { get; }
    public int Order { get; }
    public int Height { get; }
    public int LeafCount { get; }
    public int InternalNodeCount { get; }
    public int EntryCount { get; }
    public BulkBTreeNode<TKey, TValue> FirstLeaf { get; }
    public BulkBTreeNode<TKey, TValue> LastLeaf { get; }

    public bool TryFind(TKey key, out TValue? value, out int levelsTraversed)
    {
        levelsTraversed = 0;
        BulkBTreeNode<TKey, TValue> current = Root;
        while (!current.IsLeaf)
        {
            levelsTraversed += 1;
            int idx = UpperBound(current.Keys, key);
            current = current.Children[idx];
        }

        levelsTraversed += 1;
        int pos = LowerBound(current.Keys, key);
        if (pos < current.Keys.Count && _comparer.Compare(current.Keys[pos], key) == 0)
        {
            value = current.Values[pos];
            return true;
        }

        value = default;
        return false;
    }

    public IReadOnlyList<KeyValuePair<TKey, TValue>> RangeScan(TKey startInclusive, TKey endInclusive)
    {
        List<KeyValuePair<TKey, TValue>> results = new();
        if (_comparer.Compare(startInclusive, endInclusive) > 0)
        {
            return results;
        }

        BulkBTreeNode<TKey, TValue>? current = LocateLeaf(startInclusive);
        while (current is not null)
        {
            for (int i = 0; i < current.Keys.Count; i++)
            {
                TKey key = current.Keys[i];
                if (_comparer.Compare(key, startInclusive) < 0)
                {
                    continue;
                }

                if (_comparer.Compare(key, endInclusive) > 0)
                {
                    return results;
                }

                results.Add(new KeyValuePair<TKey, TValue>(key, current.Values[i]));
            }

            current = current.Next;
        }

        return results;
    }

    public bool VerifyInvariants(out string? error)
    {
        int expectedLeafDepth = -1;
        int seenEntries = 0;
        if (!VerifyNode(Root, 1, ref expectedLeafDepth, ref seenEntries, out error))
        {
            return false;
        }

        if (seenEntries != EntryCount)
        {
            error = $"Entry count mismatch: expected {EntryCount}, counted {seenEntries}.";
            return false;
        }

        BulkBTreeNode<TKey, TValue>? leaf = FirstLeaf;
        BulkBTreeNode<TKey, TValue>? prev = null;
        int walkedLeaves = 0;
        while (leaf is not null)
        {
            if (leaf.Previous != prev)
            {
                error = "Broken backward leaf link detected.";
                return false;
            }

            prev = leaf;
            leaf = leaf.Next;
            walkedLeaves += 1;
        }

        if (walkedLeaves != LeafCount || prev != LastLeaf)
        {
            error = "Leaf chain count or tail pointer does not match tree metadata.";
            return false;
        }

        error = null;
        return true;
    }

    private BulkBTreeNode<TKey, TValue> LocateLeaf(TKey key)
    {
        BulkBTreeNode<TKey, TValue> current = Root;
        while (!current.IsLeaf)
        {
            int idx = UpperBound(current.Keys, key);
            current = current.Children[idx];
        }

        return current;
    }

    private bool VerifyNode(
        BulkBTreeNode<TKey, TValue> node,
        int depth,
        ref int expectedLeafDepth,
        ref int seenEntries,
        out string? error)
    {
        for (int i = 1; i < node.Keys.Count; i++)
        {
            if (_comparer.Compare(node.Keys[i - 1], node.Keys[i]) > 0)
            {
                error = $"Unsorted keys inside node at depth {depth}.";
                return false;
            }
        }

        if (node.IsLeaf)
        {
            if (node.Keys.Count != node.Values.Count)
            {
                error = "Leaf key and value counts differ.";
                return false;
            }

            if (expectedLeafDepth == -1)
            {
                expectedLeafDepth = depth;
            }
            else if (depth != expectedLeafDepth)
            {
                error = $"Unbalanced leaf depth: expected {expectedLeafDepth}, found {depth}.";
                return false;
            }

            seenEntries += node.Keys.Count;
            error = null;
            return true;
        }

        if (node.Children.Count != node.Keys.Count + 1)
        {
            error = $"Internal node invariant violated: {node.Children.Count} children for {node.Keys.Count} keys.";
            return false;
        }

        for (int i = 0; i < node.Children.Count; i++)
        {
            if (i > 0 && _comparer.Compare(node.Keys[i - 1], node.Children[i].SubtreeMinKey()) > 0)
            {
                error = "Internal separator key exceeds right child minimum key.";
                return false;
            }

            if (!VerifyNode(node.Children[i], depth + 1, ref expectedLeafDepth, ref seenEntries, out error))
            {
                return false;
            }
        }

        error = null;
        return true;
    }

    private int LowerBound(List<TKey> keys, TKey target)
    {
        int lo = 0;
        int hi = keys.Count;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) / 2);
            if (_comparer.Compare(keys[mid], target) < 0)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        return lo;
    }

    private int UpperBound(List<TKey> keys, TKey target)
    {
        int lo = 0;
        int hi = keys.Count;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) / 2);
            if (_comparer.Compare(keys[mid], target) <= 0)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        return lo;
    }
}

public sealed class BottomUpBTreeLoader<TKey, TValue>
{
    private readonly int _order;
    private readonly double _fillFactor;
    private readonly int _leafCapacity;
    private readonly int _internalChildCapacity;
    private readonly int _minLeafEntries;
    private readonly int _minInternalChildren;
    private readonly IComparer<TKey> _comparer;
    private readonly PresortedRunValidator<TKey> _validator;

    public BottomUpBTreeLoader(
        int order = 32,
        double fillFactor = 0.85,
        IComparer<TKey>? comparer = null,
        bool allowDuplicates = true)
    {
        if (order < 4)
        {
            throw new ArgumentOutOfRangeException(nameof(order), "B+-tree order must be at least 4.");
        }

        if (fillFactor < 0.5 || fillFactor > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(fillFactor), "Fill factor must be within [0.5, 1.0].");
        }

        _order = order;
        _fillFactor = fillFactor;
        _comparer = comparer ?? Comparer<TKey>.Default;
        _leafCapacity = Math.Max(2, (int)Math.Floor((order - 1) * fillFactor));
        _internalChildCapacity = Math.Max(3, (int)Math.Floor(order * fillFactor));
        _minLeafEntries = Math.Max(1, _leafCapacity / 2);
        _minInternalChildren = Math.Max(2, (int)Math.Ceiling(_internalChildCapacity / 2.0));
        _validator = new PresortedRunValidator<TKey>(
            _comparer,
            allowDuplicates ? DuplicatePolicy.Allow : DuplicatePolicy.Reject);
    }

    public int Order => _order;
    public double FillFactor => _fillFactor;
    public int TargetLeafCapacity => _leafCapacity;
    public int TargetInternalFanout => _internalChildCapacity;

    public BulkBTree<TKey, TValue> Load(IEnumerable<KeyValuePair<TKey, TValue>> presortedEntries)
    {
        ArgumentNullException.ThrowIfNull(presortedEntries);

        List<BulkBTreeNode<TKey, TValue>> leaves = BuildLeaves(presortedEntries, out int entryCount);
        if (leaves.Count == 0)
        {
            BulkBTreeNode<TKey, TValue> emptyLeaf = new(isLeaf: true);
            return new BulkBTree<TKey, TValue>(
                emptyLeaf, _order, 1, 1, 0, 0, emptyLeaf, emptyLeaf, _comparer);
        }

        List<BulkBTreeNode<TKey, TValue>> currentLevel = leaves;
        int height = 1;
        int internalNodeCount = 0;

        while (currentLevel.Count > 1)
        {
            currentLevel = BuildInternalLevel(currentLevel);
            internalNodeCount += currentLevel.Count;
            height += 1;
        }

        return new BulkBTree<TKey, TValue>(
            currentLevel[0],
            _order,
            height,
            leaves.Count,
            internalNodeCount,
            entryCount,
            leaves[0],
            leaves[^1],
            _comparer);
    }

    private List<BulkBTreeNode<TKey, TValue>> BuildLeaves(
        IEnumerable<KeyValuePair<TKey, TValue>> presortedEntries,
        out int entryCount)
    {
        List<BulkBTreeNode<TKey, TValue>> leaves = new();
        BulkBTreeNode<TKey, TValue>? current = null;
        bool hasPrevious = false;
        TKey? previousKey = default;
        entryCount = 0;

        foreach (KeyValuePair<TKey, TValue> pair in presortedEntries)
        {
            if (hasPrevious && !_validator.ValidatePairwise(previousKey!, pair.Key, entryCount, out RunViolation? violation))
            {
                throw new InvalidOperationException(
                    $"Bottom-up load rejected entry at index {violation!.Value.Index}: {violation.Value.Reason}");
            }

            if (current is null || current.Keys.Count >= _leafCapacity)
            {
                BulkBTreeNode<TKey, TValue> nextLeaf = new(isLeaf: true);
                if (current is not null)
                {
                    current.Next = nextLeaf;
                    nextLeaf.Previous = current;
                }

                current = nextLeaf;
                leaves.Add(nextLeaf);
            }

            current.Keys.Add(pair.Key);
            current.Values.Add(pair.Value);
            previousKey = pair.Key;
            hasPrevious = true;
            entryCount += 1;
        }

        if (leaves.Count >= 2)
        {
            RebalanceRightmostLeaf(leaves[^2], leaves[^1]);
        }

        return leaves;
    }

    private List<BulkBTreeNode<TKey, TValue>> BuildInternalLevel(List<BulkBTreeNode<TKey, TValue>> children)
    {
        List<BulkBTreeNode<TKey, TValue>> parents = new();
        BulkBTreeNode<TKey, TValue>? current = null;

        for (int i = 0; i < children.Count; i++)
        {
            if (current is null || current.Children.Count >= _internalChildCapacity)
            {
                current = new BulkBTreeNode<TKey, TValue>(isLeaf: false);
                parents.Add(current);
            }

            BulkBTreeNode<TKey, TValue> child = children[i];
            if (current.Children.Count > 0)
            {
                current.Keys.Add(child.SubtreeMinKey());
            }

            current.Children.Add(child);
        }

        if (parents.Count >= 2)
        {
            RebalanceRightmostInternal(parents[^2], parents[^1]);
        }

        return parents;
    }

    private void RebalanceRightmostLeaf(BulkBTreeNode<TKey, TValue> left, BulkBTreeNode<TKey, TValue> right)
    {
        while (right.Keys.Count < _minLeafEntries && left.Keys.Count > _minLeafEntries)
        {
            int lastIdx = left.Keys.Count - 1;
            right.Keys.Insert(0, left.Keys[lastIdx]);
            right.Values.Insert(0, left.Values[lastIdx]);
            left.Keys.RemoveAt(lastIdx);
            left.Values.RemoveAt(lastIdx);
        }
    }

    private void RebalanceRightmostInternal(BulkBTreeNode<TKey, TValue> left, BulkBTreeNode<TKey, TValue> right)
    {
        while (right.Children.Count < _minInternalChildren && left.Children.Count > _minInternalChildren)
        {
            int lastChildIdx = left.Children.Count - 1;
            BulkBTreeNode<TKey, TValue> moved = left.Children[lastChildIdx];
            left.Children.RemoveAt(lastChildIdx);
            left.Keys.RemoveAt(left.Keys.Count - 1);

            right.Keys.Insert(0, right.Children[0].SubtreeMinKey());
            right.Children.Insert(0, moved);
        }
    }
}
