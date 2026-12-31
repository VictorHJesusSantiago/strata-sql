using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Index.Maintenance
{
    public enum DeletionAction
    {
        KeyNotFound = 0,
        DeletedDirectly = 1,
        DeletedWithBorrowFromLeft = 2,
        DeletedWithBorrowFromRight = 3,
        DeletedWithMergeLeft = 4,
        DeletedWithMergeRight = 5,
        DeletedWithRootCollapse = 6
    }

    public sealed record DeletionResult(
        long Key,
        bool Deleted,
        long? RemovedValue,
        DeletionAction Action,
        int HeightBefore,
        int HeightAfter,
        int RemainingCount);

    public sealed class BPlusTreeDeletionEngine
    {
        private sealed class TreeNode
        {
            public TreeNode(int nodeId, bool isLeaf)
            {
                NodeId = nodeId;
                IsLeaf = isLeaf;
            }

            public int NodeId { get; }
            public bool IsLeaf { get; }
            public List<long> Keys { get; } = new List<long>();
            public List<long> Values { get; } = new List<long>();
            public List<TreeNode> Children { get; } = new List<TreeNode>();
            public TreeNode? NextLeaf { get; set; }
        }

        private readonly int _maxKeysPerNode;
        private readonly int _minKeysPerNode;
        private readonly BPlusTreeUnderflowMerger _merger;
        private readonly LeafRedistributionHelper _redistributor;
        private TreeNode _root;
        private int _nextNodeId = 1;
        private int _count;

        public BPlusTreeDeletionEngine(int maxKeysPerNode = 4)
        {
            if (maxKeysPerNode < 2 || maxKeysPerNode % 2 != 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxKeysPerNode), "Maximum keys per node must be an even integer >= 2.");
            }

            _maxKeysPerNode = maxKeysPerNode;
            _minKeysPerNode = maxKeysPerNode / 2;
            _merger = new BPlusTreeUnderflowMerger(_minKeysPerNode, _maxKeysPerNode);
            _redistributor = new LeafRedistributionHelper(_minKeysPerNode, _maxKeysPerNode);
            _root = new TreeNode(_nextNodeId++, true);
        }

        public int Count => _count;
        public int MaxKeysPerNode => _maxKeysPerNode;
        public int MinKeysPerNode => _minKeysPerNode;
        public BPlusTreeUnderflowMerger Merger => _merger;

        public int Height
        {
            get
            {
                int depth = 1;
                TreeNode current = _root;
                while (!current.IsLeaf)
                {
                    current = current.Children[0];
                    depth++;
                }

                return depth;
            }
        }

        public void Insert(long key, long value)
        {
            (long promotedKey, TreeNode? newRight) = InsertRecursive(_root, key, value);
            if (newRight is not null)
            {
                TreeNode newRoot = new TreeNode(_nextNodeId++, false);
                newRoot.Keys.Add(promotedKey);
                newRoot.Children.Add(_root);
                newRoot.Children.Add(newRight);
                _root = newRoot;
            }
        }

        public bool TryGetValue(long key, out long value)
        {
            TreeNode leaf = FindLeaf(_root, key);
            int idx = leaf.Keys.BinarySearch(key);
            if (idx >= 0)
            {
                value = leaf.Values[idx];
                return true;
            }

            value = 0;
            return false;
        }

        public List<KeyValuePair<long, long>> RangeScan(long minKey, long maxKey)
        {
            List<KeyValuePair<long, long>> results = new List<KeyValuePair<long, long>>();
            if (minKey > maxKey)
            {
                return results;
            }

            TreeNode? leaf = FindLeaf(_root, minKey);
            while (leaf is not null)
            {
                for (int i = 0; i < leaf.Keys.Count; i++)
                {
                    long k = leaf.Keys[i];
                    if (k > maxKey)
                    {
                        return results;
                    }

                    if (k >= minKey)
                    {
                        results.Add(new KeyValuePair<long, long>(k, leaf.Values[i]));
                    }
                }

                leaf = leaf.NextLeaf;
            }

            return results;
        }

        public DeletionResult Delete(long key)
        {
            int heightBefore = Height;
            Stack<(TreeNode Parent, int ChildIndex)> path = new Stack<(TreeNode, int)>();
            TreeNode current = _root;

            while (!current.IsLeaf)
            {
                int childIdx = FindChildIndex(current, key);
                path.Push((current, childIdx));
                current = current.Children[childIdx];
            }

            int keyIndex = current.Keys.BinarySearch(key);
            if (keyIndex < 0)
            {
                return new DeletionResult(key, false, null, DeletionAction.KeyNotFound, heightBefore, heightBefore, _count);
            }

            long removedValue = current.Values[keyIndex];
            current.Keys.RemoveAt(keyIndex);
            current.Values.RemoveAt(keyIndex);
            _count--;

            DeletionAction action = DeletionAction.DeletedDirectly;
            TreeNode node = current;

            while (path.Count > 0 && node.Keys.Count < _minKeysPerNode)
            {
                (TreeNode parent, int childIdx) = path.Pop();
                action = RebalanceChild(parent, childIdx, action);
                node = parent;
            }

            if (!_root.IsLeaf && _root.Keys.Count == 0 && _root.Children.Count == 1)
            {
                _root = _root.Children[0];
                action = DeletionAction.DeletedWithRootCollapse;
            }

            return new DeletionResult(key, true, removedValue, action, heightBefore, Height, _count);
        }

        public (int RootId, Dictionary<int, TreeNodeView> Nodes) ExportView()
        {
            Dictionary<int, TreeNodeView> map = new Dictionary<int, TreeNodeView>();
            CollectNodes(_root, map);
            return (_root.NodeId, map);
        }

        private DeletionAction RebalanceChild(TreeNode parent, int childIdx, DeletionAction priorAction)
        {
            TreeNode child = parent.Children[childIdx];
            TreeNode? leftSibling = childIdx > 0 ? parent.Children[childIdx - 1] : null;
            TreeNode? rightSibling = childIdx < parent.Children.Count - 1 ? parent.Children[childIdx + 1] : null;

            BorrowDirection donor = _redistributor.ChooseBestDonor(
                leftSibling is not null ? ToSnapshot(leftSibling) : null,
                rightSibling is not null ? ToSnapshot(rightSibling) : null);

            if (donor == BorrowDirection.BorrowFromLeft && leftSibling is not null)
            {
                if (child.IsLeaf)
                {
                    RedistributionOutcome outcome = _redistributor.RedistributeLeaves(ToSnapshot(leftSibling), ToSnapshot(child), equalize: false);
                    ApplySnapshot(leftSibling, outcome.UpdatedLeft);
                    ApplySnapshot(child, outcome.UpdatedRight);
                    parent.Keys[childIdx - 1] = outcome.NewSeparatorKey;
                }
                else
                {
                    long sep = parent.Keys[childIdx - 1];
                    RedistributionOutcome outcome = _redistributor.RedistributeInternalNodes(ToSnapshot(leftSibling), ToSnapshot(child), sep);
                    ApplyInternalRotationFromLeft(leftSibling, child, parent, childIdx - 1, outcome.MovedCount);
                }

                return DeletionAction.DeletedWithBorrowFromLeft;
            }

            if (donor == BorrowDirection.BorrowFromRight && rightSibling is not null)
            {
                if (child.IsLeaf)
                {
                    RedistributionOutcome outcome = _redistributor.RedistributeLeaves(ToSnapshot(child), ToSnapshot(rightSibling), equalize: false);
                    ApplySnapshot(child, outcome.UpdatedLeft);
                    ApplySnapshot(rightSibling, outcome.UpdatedRight);
                    parent.Keys[childIdx] = outcome.NewSeparatorKey;
                }
                else
                {
                    long sep = parent.Keys[childIdx];
                    RedistributionOutcome outcome = _redistributor.RedistributeInternalNodes(ToSnapshot(child), ToSnapshot(rightSibling), sep);
                    ApplyInternalRotationFromRight(child, rightSibling, parent, childIdx, outcome.MovedCount);
                }

                return DeletionAction.DeletedWithBorrowFromRight;
            }

            if (leftSibling is not null)
            {
                if (child.IsLeaf)
                {
                    MergeExecutionResult res = _merger.MergeLeaves(ToSnapshot(leftSibling), ToSnapshot(child), MergeDirection.MergeIntoLeft);
                    ApplySnapshot(leftSibling, res.MergedNode);
                    leftSibling.NextLeaf = child.NextLeaf;
                }
                else
                {
                    long sep = parent.Keys[childIdx - 1];
                    _merger.EvaluateInternalMerge(ToSnapshot(leftSibling), ToSnapshot(child), sep);
                    leftSibling.Keys.Add(sep);
                    leftSibling.Keys.AddRange(child.Keys);
                    leftSibling.Children.AddRange(child.Children);
                }

                parent.Keys.RemoveAt(childIdx - 1);
                parent.Children.RemoveAt(childIdx);
                return DeletionAction.DeletedWithMergeLeft;
            }

            if (rightSibling is not null)
            {
                if (child.IsLeaf)
                {
                    MergeExecutionResult res = _merger.MergeLeaves(ToSnapshot(child), ToSnapshot(rightSibling), MergeDirection.MergeIntoLeft);
                    ApplySnapshot(child, res.MergedNode);
                    child.NextLeaf = rightSibling.NextLeaf;
                }
                else
                {
                    long sep = parent.Keys[childIdx];
                    _merger.EvaluateInternalMerge(ToSnapshot(child), ToSnapshot(rightSibling), sep);
                    child.Keys.Add(sep);
                    child.Keys.AddRange(rightSibling.Keys);
                    child.Children.AddRange(rightSibling.Children);
                }

                parent.Keys.RemoveAt(childIdx);
                parent.Children.RemoveAt(childIdx + 1);
                return DeletionAction.DeletedWithMergeRight;
            }

            return priorAction;
        }

        private (long PromotedKey, TreeNode? NewRight) InsertRecursive(TreeNode node, long key, long value)
        {
            if (node.IsLeaf)
            {
                int idx = node.Keys.BinarySearch(key);
                if (idx >= 0)
                {
                    node.Values[idx] = value;
                    return (0, null);
                }

                int insertAt = ~idx;
                node.Keys.Insert(insertAt, key);
                node.Values.Insert(insertAt, value);
                _count++;

                if (node.Keys.Count <= _maxKeysPerNode)
                {
                    return (0, null);
                }

                int mid = node.Keys.Count / 2;
                TreeNode right = new TreeNode(_nextNodeId++, true);
                right.Keys.AddRange(node.Keys.Skip(mid));
                right.Values.AddRange(node.Values.Skip(mid));
                node.Keys.RemoveRange(mid, node.Keys.Count - mid);
                node.Values.RemoveRange(mid, node.Values.Count - mid);
                right.NextLeaf = node.NextLeaf;
                node.NextLeaf = right;
                return (right.Keys[0], right);
            }

            int childIdx = FindChildIndex(node, key);
            (long promoted, TreeNode? childRight) = InsertRecursive(node.Children[childIdx], key, value);
            if (childRight is null)
            {
                return (0, null);
            }

            node.Keys.Insert(childIdx, promoted);
            node.Children.Insert(childIdx + 1, childRight);

            if (node.Keys.Count <= _maxKeysPerNode)
            {
                return (0, null);
            }

            int split = node.Keys.Count / 2;
            long pushUp = node.Keys[split];
            TreeNode rightInternal = new TreeNode(_nextNodeId++, false);
            rightInternal.Keys.AddRange(node.Keys.Skip(split + 1));
            rightInternal.Children.AddRange(node.Children.Skip(split + 1));
            node.Keys.RemoveRange(split, node.Keys.Count - split);
            node.Children.RemoveRange(split + 1, node.Children.Count - (split + 1));
            return (pushUp, rightInternal);
        }

        private static void ApplyInternalRotationFromLeft(TreeNode left, TreeNode right, TreeNode parent, int sepIdx, int count)
        {
            for (int i = 0; i < count; i++)
            {
                right.Keys.Insert(0, parent.Keys[sepIdx]);
                parent.Keys[sepIdx] = left.Keys[^1];
                left.Keys.RemoveAt(left.Keys.Count - 1);
                right.Children.Insert(0, left.Children[^1]);
                left.Children.RemoveAt(left.Children.Count - 1);
            }
        }

        private static void ApplyInternalRotationFromRight(TreeNode left, TreeNode right, TreeNode parent, int sepIdx, int count)
        {
            for (int i = 0; i < count; i++)
            {
                left.Keys.Add(parent.Keys[sepIdx]);
                parent.Keys[sepIdx] = right.Keys[0];
                right.Keys.RemoveAt(0);
                left.Children.Add(right.Children[0]);
                right.Children.RemoveAt(0);
            }
        }

        private static TreeNode FindLeaf(TreeNode node, long key)
        {
            TreeNode current = node;
            while (!current.IsLeaf)
            {
                current = current.Children[FindChildIndex(current, key)];
            }

            return current;
        }

        private static int FindChildIndex(TreeNode node, long key)
        {
            int idx = node.Keys.BinarySearch(key);
            return idx >= 0 ? idx + 1 : ~idx;
        }

        private static MergeNodeSnapshot ToSnapshot(TreeNode node)
        {
            return new MergeNodeSnapshot(
                node.NodeId,
                node.IsLeaf,
                node.Keys.ToList(),
                node.Values.ToList(),
                node.Children.Select(c => c.NodeId).ToList(),
                node.NextLeaf?.NodeId);
        }

        private static void ApplySnapshot(TreeNode node, MergeNodeSnapshot snapshot)
        {
            node.Keys.Clear();
            node.Keys.AddRange(snapshot.Keys);
            node.Values.Clear();
            node.Values.AddRange(snapshot.Values);
        }

        private static void CollectNodes(TreeNode node, Dictionary<int, TreeNodeView> map)
        {
            map[node.NodeId] = new TreeNodeView(
                node.NodeId,
                node.IsLeaf,
                node.Keys.ToList(),
                node.Children.Select(c => c.NodeId).ToList(),
                node.NextLeaf?.NodeId);

            foreach (TreeNode child in node.Children)
            {
                CollectNodes(child, map);
            }
        }
    }
}
