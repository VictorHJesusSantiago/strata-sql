using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Index.Maintenance
{
    public enum BorrowDirection
    {
        None = 0,
        BorrowFromLeft = 1,
        BorrowFromRight = 2
    }

    public sealed record RedistributionPlan(
        bool CanRedistribute,
        BorrowDirection Direction,
        int EntriesToMove,
        int LeftCountAfter,
        int RightCountAfter,
        string Reason);

    public sealed record RedistributionOutcome(
        MergeNodeSnapshot UpdatedLeft,
        MergeNodeSnapshot UpdatedRight,
        long NewSeparatorKey,
        int MovedCount,
        BorrowDirection Direction);

    public sealed class LeafRedistributionHelper
    {
        private readonly int _minKeysPerNode;
        private readonly int _maxKeysPerNode;

        public LeafRedistributionHelper(int minKeysPerNode, int maxKeysPerNode)
        {
            if (minKeysPerNode < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(minKeysPerNode), "Minimum keys per node must be at least 1.");
            }

            if (maxKeysPerNode < minKeysPerNode * 2)
            {
                throw new ArgumentOutOfRangeException(nameof(maxKeysPerNode), "Maximum keys per node must be at least twice the minimum.");
            }

            _minKeysPerNode = minKeysPerNode;
            _maxKeysPerNode = maxKeysPerNode;
        }

        public bool CanLend(MergeNodeSnapshot node)
        {
            ArgumentNullException.ThrowIfNull(node);
            return node.Keys.Count > _minKeysPerNode;
        }

        public BorrowDirection ChooseBestDonor(MergeNodeSnapshot? leftSibling, MergeNodeSnapshot? rightSibling)
        {
            int leftSurplus = leftSibling is not null ? Math.Max(0, leftSibling.Keys.Count - _minKeysPerNode) : 0;
            int rightSurplus = rightSibling is not null ? Math.Max(0, rightSibling.Keys.Count - _minKeysPerNode) : 0;

            if (leftSurplus == 0 && rightSurplus == 0)
            {
                return BorrowDirection.None;
            }

            if (leftSurplus >= rightSurplus)
            {
                return BorrowDirection.BorrowFromLeft;
            }

            return BorrowDirection.BorrowFromRight;
        }

        public RedistributionPlan PlanRedistribution(MergeNodeSnapshot left, MergeNodeSnapshot right, bool equalize = true)
        {
            ArgumentNullException.ThrowIfNull(left);
            ArgumentNullException.ThrowIfNull(right);

            if (left.IsLeaf != right.IsLeaf)
            {
                return new RedistributionPlan(false, BorrowDirection.None, 0, left.Keys.Count, right.Keys.Count, "Siblings must both be leaves or both be internal nodes.");
            }

            int total = left.Keys.Count + right.Keys.Count;
            if (total < _minKeysPerNode * 2)
            {
                return new RedistributionPlan(false, BorrowDirection.None, 0, left.Keys.Count, right.Keys.Count, "Combined key count is too low to satisfy minimum occupancy on both nodes.");
            }

            if (left.Keys.Count >= _minKeysPerNode && right.Keys.Count >= _minKeysPerNode)
            {
                return new RedistributionPlan(false, BorrowDirection.None, 0, left.Keys.Count, right.Keys.Count, "Neither sibling is underflowing.");
            }

            int targetLeft = equalize ? total / 2 : _minKeysPerNode;
            if (left.Keys.Count < _minKeysPerNode)
            {
                int desired = equalize ? Math.Max(_minKeysPerNode, targetLeft) : _minKeysPerNode;
                int moveCount = Math.Min(desired - left.Keys.Count, right.Keys.Count - _minKeysPerNode);
                if (moveCount <= 0 || left.Keys.Count + moveCount > _maxKeysPerNode)
                {
                    return new RedistributionPlan(false, BorrowDirection.None, 0, left.Keys.Count, right.Keys.Count, "Right sibling cannot lend enough keys.");
                }

                return new RedistributionPlan(true, BorrowDirection.BorrowFromRight, moveCount, left.Keys.Count + moveCount, right.Keys.Count - moveCount, "Borrowing from right sibling.");
            }

            int desiredRight = equalize ? Math.Max(_minKeysPerNode, total - targetLeft) : _minKeysPerNode;
            int moveFromLeft = Math.Min(desiredRight - right.Keys.Count, left.Keys.Count - _minKeysPerNode);
            if (moveFromLeft <= 0 || right.Keys.Count + moveFromLeft > _maxKeysPerNode)
            {
                return new RedistributionPlan(false, BorrowDirection.None, 0, left.Keys.Count, right.Keys.Count, "Left sibling cannot lend enough keys.");
            }

            return new RedistributionPlan(true, BorrowDirection.BorrowFromLeft, moveFromLeft, left.Keys.Count - moveFromLeft, right.Keys.Count + moveFromLeft, "Borrowing from left sibling.");
        }

        public RedistributionOutcome RedistributeLeaves(MergeNodeSnapshot left, MergeNodeSnapshot right, bool equalize = true)
        {
            ArgumentNullException.ThrowIfNull(left);
            ArgumentNullException.ThrowIfNull(right);

            if (!left.IsLeaf || !right.IsLeaf)
            {
                throw new InvalidOperationException("Leaf redistribution requires two leaf nodes.");
            }

            if (left.Keys.Count != left.Values.Count || right.Keys.Count != right.Values.Count)
            {
                throw new InvalidOperationException("Leaf key and value counts must match.");
            }

            RedistributionPlan plan = PlanRedistribution(left, right, equalize);
            if (!plan.CanRedistribute)
            {
                throw new InvalidOperationException($"Cannot redistribute leaf nodes {left.NodeId} and {right.NodeId}: {plan.Reason}");
            }

            List<long> leftKeys = left.Keys.ToList();
            List<long> leftValues = left.Values.ToList();
            List<long> rightKeys = right.Keys.ToList();
            List<long> rightValues = right.Values.ToList();

            if (plan.Direction == BorrowDirection.BorrowFromRight)
            {
                leftKeys.AddRange(rightKeys.Take(plan.EntriesToMove));
                leftValues.AddRange(rightValues.Take(plan.EntriesToMove));
                rightKeys.RemoveRange(0, plan.EntriesToMove);
                rightValues.RemoveRange(0, plan.EntriesToMove);
            }
            else
            {
                int startIndex = leftKeys.Count - plan.EntriesToMove;
                rightKeys.InsertRange(0, leftKeys.Skip(startIndex));
                rightValues.InsertRange(0, leftValues.Skip(startIndex));
                leftKeys.RemoveRange(startIndex, plan.EntriesToMove);
                leftValues.RemoveRange(startIndex, plan.EntriesToMove);
            }

            long newSeparator = rightKeys[0];
            MergeNodeSnapshot updatedLeft = new MergeNodeSnapshot(left.NodeId, true, leftKeys, leftValues, Array.Empty<int>(), left.NextLeafId);
            MergeNodeSnapshot updatedRight = new MergeNodeSnapshot(right.NodeId, true, rightKeys, rightValues, Array.Empty<int>(), right.NextLeafId);

            return new RedistributionOutcome(updatedLeft, updatedRight, newSeparator, plan.EntriesToMove, plan.Direction);
        }

        public RedistributionOutcome RedistributeInternalNodes(MergeNodeSnapshot left, MergeNodeSnapshot right, long parentSeparatorKey)
        {
            ArgumentNullException.ThrowIfNull(left);
            ArgumentNullException.ThrowIfNull(right);

            if (left.IsLeaf || right.IsLeaf)
            {
                throw new InvalidOperationException("Internal redistribution requires two internal nodes.");
            }

            if (left.ChildIds.Count != left.Keys.Count + 1 || right.ChildIds.Count != right.Keys.Count + 1)
            {
                throw new InvalidOperationException("Internal nodes must have exactly keys + 1 children.");
            }

            RedistributionPlan plan = PlanRedistribution(left, right, equalize: false);
            if (!plan.CanRedistribute)
            {
                throw new InvalidOperationException($"Cannot redistribute internal nodes {left.NodeId} and {right.NodeId}: {plan.Reason}");
            }

            List<long> leftKeys = left.Keys.ToList();
            List<int> leftChildren = left.ChildIds.ToList();
            List<long> rightKeys = right.Keys.ToList();
            List<int> rightChildren = right.ChildIds.ToList();
            long separator = parentSeparatorKey;

            if (plan.Direction == BorrowDirection.BorrowFromRight)
            {
                for (int i = 0; i < plan.EntriesToMove; i++)
                {
                    leftKeys.Add(separator);
                    separator = rightKeys[0];
                    rightKeys.RemoveAt(0);
                    leftChildren.Add(rightChildren[0]);
                    rightChildren.RemoveAt(0);
                }
            }
            else
            {
                for (int i = 0; i < plan.EntriesToMove; i++)
                {
                    rightKeys.Insert(0, separator);
                    separator = leftKeys[^1];
                    leftKeys.RemoveAt(leftKeys.Count - 1);
                    rightChildren.Insert(0, leftChildren[^1]);
                    leftChildren.RemoveAt(leftChildren.Count - 1);
                }
            }

            MergeNodeSnapshot updatedLeft = new MergeNodeSnapshot(left.NodeId, false, leftKeys, Array.Empty<long>(), leftChildren, null);
            MergeNodeSnapshot updatedRight = new MergeNodeSnapshot(right.NodeId, false, rightKeys, Array.Empty<long>(), rightChildren, null);

            return new RedistributionOutcome(updatedLeft, updatedRight, separator, plan.EntriesToMove, plan.Direction);
        }

        public double EstimateBalanceScore(int leftCount, int rightCount)
        {
            if (leftCount < 0 || rightCount < 0)
            {
                throw new ArgumentOutOfRangeException(leftCount < 0 ? nameof(leftCount) : nameof(rightCount), "Counts cannot be negative.");
            }

            int maxCount = Math.Max(leftCount, rightCount);
            if (maxCount == 0)
            {
                return 1.0;
            }

            return (double)Math.Min(leftCount, rightCount) / maxCount;
        }
    }
}
