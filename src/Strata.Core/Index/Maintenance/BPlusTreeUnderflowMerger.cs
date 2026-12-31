using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Index.Maintenance
{
    public enum MergeDirection
    {
        NotPossible = 0,
        MergeIntoLeft = 1,
        MergeIntoRight = 2
    }

    public sealed record MergeNodeSnapshot(
        int NodeId,
        bool IsLeaf,
        IReadOnlyList<long> Keys,
        IReadOnlyList<long> Values,
        IReadOnlyList<int> ChildIds,
        int? NextLeafId);

    public sealed record MergeCandidateResult(
        bool CanMerge,
        MergeDirection Direction,
        string Reason,
        int CombinedKeyCount,
        long? PulledSeparatorKey);

    public sealed record MergeExecutionResult(
        MergeNodeSnapshot MergedNode,
        int AbsorbedNodeId,
        long? RemovedSeparatorKey,
        MergeDirection Direction,
        int TotalKeysAfterMerge);

    public sealed record MergeStatistics(
        int TotalEvaluations,
        int TotalMergesPerformed,
        int LeafMerges,
        int InternalMerges,
        int RejectedDueToCapacity,
        int RejectedDueToInvalidStructure);

    public sealed class BPlusTreeUnderflowMerger
    {
        private readonly int _minKeysPerNode;
        private readonly int _maxKeysPerNode;
        private int _totalEvaluations;
        private int _totalMergesPerformed;
        private int _leafMerges;
        private int _internalMerges;
        private int _rejectedDueToCapacity;
        private int _rejectedDueToInvalidStructure;

        public BPlusTreeUnderflowMerger(int minKeysPerNode, int maxKeysPerNode)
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

        public int MinKeysPerNode => _minKeysPerNode;
        public int MaxKeysPerNode => _maxKeysPerNode;

        public MergeCandidateResult EvaluateLeafMerge(
            MergeNodeSnapshot left,
            MergeNodeSnapshot right,
            MergeDirection preferredDirection = MergeDirection.MergeIntoLeft)
        {
            ArgumentNullException.ThrowIfNull(left);
            ArgumentNullException.ThrowIfNull(right);
            _totalEvaluations++;

            if (!left.IsLeaf || !right.IsLeaf)
            {
                _rejectedDueToInvalidStructure++;
                return new MergeCandidateResult(false, MergeDirection.NotPossible, "Both nodes must be leaves for a leaf merge.", 0, null);
            }

            if (left.NodeId == right.NodeId)
            {
                _rejectedDueToInvalidStructure++;
                return new MergeCandidateResult(false, MergeDirection.NotPossible, "Cannot merge a leaf node with itself.", 0, null);
            }

            if (left.Keys.Count != left.Values.Count || right.Keys.Count != right.Values.Count)
            {
                _rejectedDueToInvalidStructure++;
                return new MergeCandidateResult(false, MergeDirection.NotPossible, "Leaf key and value counts must match.", 0, null);
            }

            int combined = left.Keys.Count + right.Keys.Count;
            if (combined > _maxKeysPerNode)
            {
                _rejectedDueToCapacity++;
                return new MergeCandidateResult(false, MergeDirection.NotPossible, "Combined key count exceeds maximum node capacity.", combined, null);
            }

            if (left.Keys.Count > 0 && right.Keys.Count > 0 && left.Keys[^1] >= right.Keys[0])
            {
                _rejectedDueToInvalidStructure++;
                return new MergeCandidateResult(false, MergeDirection.NotPossible, "Leaf keys are not strictly ordered across siblings.", combined, null);
            }

            MergeDirection resolved = ResolveDirection(preferredDirection);
            return new MergeCandidateResult(true, resolved, "Leaf siblings can be safely merged.", combined, null);
        }

        public MergeCandidateResult EvaluateInternalMerge(
            MergeNodeSnapshot left,
            MergeNodeSnapshot right,
            long parentSeparatorKey,
            MergeDirection preferredDirection = MergeDirection.MergeIntoLeft)
        {
            ArgumentNullException.ThrowIfNull(left);
            ArgumentNullException.ThrowIfNull(right);
            _totalEvaluations++;

            if (left.IsLeaf || right.IsLeaf)
            {
                _rejectedDueToInvalidStructure++;
                return new MergeCandidateResult(false, MergeDirection.NotPossible, "Both nodes must be internal nodes for an internal merge.", 0, parentSeparatorKey);
            }

            if (left.NodeId == right.NodeId)
            {
                _rejectedDueToInvalidStructure++;
                return new MergeCandidateResult(false, MergeDirection.NotPossible, "Cannot merge an internal node with itself.", 0, parentSeparatorKey);
            }

            if (left.ChildIds.Count != left.Keys.Count + 1 || right.ChildIds.Count != right.Keys.Count + 1)
            {
                _rejectedDueToInvalidStructure++;
                return new MergeCandidateResult(false, MergeDirection.NotPossible, "Internal nodes must have exactly keys + 1 children.", 0, parentSeparatorKey);
            }

            int combined = left.Keys.Count + 1 + right.Keys.Count;
            if (combined > _maxKeysPerNode)
            {
                _rejectedDueToCapacity++;
                return new MergeCandidateResult(false, MergeDirection.NotPossible, "Combined internal key count with separator exceeds capacity.", combined, parentSeparatorKey);
            }

            if (left.Keys.Count > 0 && left.Keys[^1] >= parentSeparatorKey)
            {
                _rejectedDueToInvalidStructure++;
                return new MergeCandidateResult(false, MergeDirection.NotPossible, "Left internal keys must be strictly less than the separator key.", combined, parentSeparatorKey);
            }

            if (right.Keys.Count > 0 && parentSeparatorKey >= right.Keys[0])
            {
                _rejectedDueToInvalidStructure++;
                return new MergeCandidateResult(false, MergeDirection.NotPossible, "Right internal keys must be strictly greater than the separator key.", combined, parentSeparatorKey);
            }

            MergeDirection resolved = ResolveDirection(preferredDirection);
            return new MergeCandidateResult(true, resolved, "Internal siblings can be safely merged.", combined, parentSeparatorKey);
        }

        public MergeExecutionResult MergeLeaves(
            MergeNodeSnapshot left,
            MergeNodeSnapshot right,
            MergeDirection preferredDirection = MergeDirection.MergeIntoLeft)
        {
            MergeCandidateResult evaluation = EvaluateLeafMerge(left, right, preferredDirection);
            if (!evaluation.CanMerge)
            {
                throw new InvalidOperationException($"Cannot merge leaf nodes {left.NodeId} and {right.NodeId}: {evaluation.Reason}");
            }

            List<long> mergedKeys = new List<long>(left.Keys.Count + right.Keys.Count);
            mergedKeys.AddRange(left.Keys);
            mergedKeys.AddRange(right.Keys);

            List<long> mergedValues = new List<long>(left.Values.Count + right.Values.Count);
            mergedValues.AddRange(left.Values);
            mergedValues.AddRange(right.Values);

            int targetNodeId = evaluation.Direction == MergeDirection.MergeIntoLeft ? left.NodeId : right.NodeId;
            int absorbedNodeId = evaluation.Direction == MergeDirection.MergeIntoLeft ? right.NodeId : left.NodeId;
            long? removedSeparator = right.Keys.Count > 0 ? right.Keys[0] : null;

            MergeNodeSnapshot merged = new MergeNodeSnapshot(
                targetNodeId,
                true,
                mergedKeys,
                mergedValues,
                Array.Empty<int>(),
                right.NextLeafId);

            _totalMergesPerformed++;
            _leafMerges++;

            return new MergeExecutionResult(merged, absorbedNodeId, removedSeparator, evaluation.Direction, mergedKeys.Count);
        }

        public MergeExecutionResult MergeInternalNodes(
            MergeNodeSnapshot left,
            MergeNodeSnapshot right,
            long parentSeparatorKey,
            MergeDirection preferredDirection = MergeDirection.MergeIntoLeft)
        {
            MergeCandidateResult evaluation = EvaluateInternalMerge(left, right, parentSeparatorKey, preferredDirection);
            if (!evaluation.CanMerge)
            {
                throw new InvalidOperationException($"Cannot merge internal nodes {left.NodeId} and {right.NodeId}: {evaluation.Reason}");
            }

            List<long> mergedKeys = new List<long>(left.Keys.Count + 1 + right.Keys.Count);
            mergedKeys.AddRange(left.Keys);
            mergedKeys.Add(parentSeparatorKey);
            mergedKeys.AddRange(right.Keys);

            List<int> mergedChildren = new List<int>(left.ChildIds.Count + right.ChildIds.Count);
            mergedChildren.AddRange(left.ChildIds);
            mergedChildren.AddRange(right.ChildIds);

            int targetNodeId = evaluation.Direction == MergeDirection.MergeIntoLeft ? left.NodeId : right.NodeId;
            int absorbedNodeId = evaluation.Direction == MergeDirection.MergeIntoLeft ? right.NodeId : left.NodeId;

            MergeNodeSnapshot merged = new MergeNodeSnapshot(
                targetNodeId,
                false,
                mergedKeys,
                Array.Empty<long>(),
                mergedChildren,
                null);

            _totalMergesPerformed++;
            _internalMerges++;

            return new MergeExecutionResult(merged, absorbedNodeId, parentSeparatorKey, evaluation.Direction, mergedKeys.Count);
        }

        public MergeStatistics GetStatistics()
        {
            return new MergeStatistics(
                _totalEvaluations,
                _totalMergesPerformed,
                _leafMerges,
                _internalMerges,
                _rejectedDueToCapacity,
                _rejectedDueToInvalidStructure);
        }

        public void ResetStatistics()
        {
            _totalEvaluations = 0;
            _totalMergesPerformed = 0;
            _leafMerges = 0;
            _internalMerges = 0;
            _rejectedDueToCapacity = 0;
            _rejectedDueToInvalidStructure = 0;
        }

        private static MergeDirection ResolveDirection(MergeDirection preferred)
        {
            return preferred == MergeDirection.MergeIntoRight
                ? MergeDirection.MergeIntoRight
                : MergeDirection.MergeIntoLeft;
        }
    }
}
