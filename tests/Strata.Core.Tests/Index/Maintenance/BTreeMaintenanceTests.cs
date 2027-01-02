using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Index.Maintenance;
using Xunit;

namespace Strata.Core.Tests.Index.Maintenance
{
    public sealed class BTreeMaintenanceTests
    {
        [Fact]
        public void UnderflowMerger_MergesLeavesAndTracksStatistics()
        {
            BPlusTreeUnderflowMerger merger = new BPlusTreeUnderflowMerger(minKeysPerNode: 2, maxKeysPerNode: 4);
            MergeNodeSnapshot left = new MergeNodeSnapshot(1, true, new long[] { 10, 20 }, new long[] { 100, 200 }, Array.Empty<int>(), 2);
            MergeNodeSnapshot right = new MergeNodeSnapshot(2, true, new long[] { 30 }, new long[] { 300 }, Array.Empty<int>(), 3);

            MergeExecutionResult result = merger.MergeLeaves(left, right, MergeDirection.MergeIntoLeft);

            Assert.Equal(1, result.MergedNode.NodeId);
            Assert.Equal(2, result.AbsorbedNodeId);
            Assert.Equal(new long[] { 10, 20, 30 }, result.MergedNode.Keys);
            Assert.Equal(new long[] { 100, 200, 300 }, result.MergedNode.Values);
            Assert.Equal(3, result.MergedNode.NextLeafId);
            Assert.Equal(1, merger.GetStatistics().LeafMerges);
        }

        [Fact]
        public void UnderflowMerger_RejectsOverflowAndInternalMismatch()
        {
            BPlusTreeUnderflowMerger merger = new BPlusTreeUnderflowMerger(minKeysPerNode: 2, maxKeysPerNode: 4);
            MergeNodeSnapshot fullLeft = new MergeNodeSnapshot(1, true, new long[] { 1, 2, 3 }, new long[] { 1, 2, 3 }, Array.Empty<int>(), 2);
            MergeNodeSnapshot fullRight = new MergeNodeSnapshot(2, true, new long[] { 4, 5 }, new long[] { 4, 5 }, Array.Empty<int>(), null);

            MergeCandidateResult capacityReject = merger.EvaluateLeafMerge(fullLeft, fullRight);
            Assert.False(capacityReject.CanMerge);
            Assert.Throws<InvalidOperationException>(() => merger.MergeLeaves(fullLeft, fullRight));

            MergeNodeSnapshot internalNode = new MergeNodeSnapshot(3, false, new long[] { 10 }, Array.Empty<long>(), new int[] { 1, 2 }, null);
            Assert.Throws<InvalidOperationException>(() => merger.MergeInternalNodes(internalNode, fullRight, 20));
            Assert.Equal(2, merger.GetStatistics().RejectedDueToCapacity);
            Assert.Equal(1, merger.GetStatistics().RejectedDueToInvalidStructure);
        }

        [Fact]
        public void UnderflowMerger_MergesInternalNodesWithSeparator()
        {
            BPlusTreeUnderflowMerger merger = new BPlusTreeUnderflowMerger(minKeysPerNode: 2, maxKeysPerNode: 4);
            MergeNodeSnapshot left = new MergeNodeSnapshot(10, false, new long[] { 5 }, Array.Empty<long>(), new int[] { 1, 2 }, null);
            MergeNodeSnapshot right = new MergeNodeSnapshot(11, false, new long[] { 25, 35 }, Array.Empty<long>(), new int[] { 3, 4, 5 }, null);

            MergeExecutionResult result = merger.MergeInternalNodes(left, right, parentSeparatorKey: 15, MergeDirection.MergeIntoRight);

            Assert.Equal(11, result.MergedNode.NodeId);
            Assert.Equal(10, result.AbsorbedNodeId);
            Assert.Equal(new long[] { 5, 15, 25, 35 }, result.MergedNode.Keys);
            Assert.Equal(new int[] { 1, 2, 3, 4, 5 }, result.MergedNode.ChildIds);
            Assert.Equal(1, merger.GetStatistics().InternalMerges);
        }

        [Fact]
        public void LeafRedistributionHelper_BorrowsAndRotatesCorrectly()
        {
            LeafRedistributionHelper helper = new LeafRedistributionHelper(minKeysPerNode: 2, maxKeysPerNode: 4);
            MergeNodeSnapshot left = new MergeNodeSnapshot(1, true, new long[] { 10 }, new long[] { 1 }, Array.Empty<int>(), 2);
            MergeNodeSnapshot right = new MergeNodeSnapshot(2, true, new long[] { 20, 30, 40 }, new long[] { 2, 3, 4 }, Array.Empty<int>(), null);

            RedistributionOutcome outcome = helper.RedistributeLeaves(left, right, equalize: true);

            Assert.Equal(BorrowDirection.BorrowFromRight, outcome.Direction);
            Assert.Equal(new long[] { 10, 20 }, outcome.UpdatedLeft.Keys);
            Assert.Equal(new long[] { 30, 40 }, outcome.UpdatedRight.Keys);
            Assert.Equal(30, outcome.NewSeparatorKey);
            Assert.Equal(1.0, helper.EstimateBalanceScore(outcome.UpdatedLeft.Keys.Count, outcome.UpdatedRight.Keys.Count));
        }

        [Fact]
        public void LeafRedistributionHelper_RotatesInternalNodes()
        {
            LeafRedistributionHelper helper = new LeafRedistributionHelper(minKeysPerNode: 2, maxKeysPerNode: 4);
            MergeNodeSnapshot left = new MergeNodeSnapshot(1, false, new long[] { 10, 20, 30 }, Array.Empty<long>(), new int[] { 1, 2, 3, 4 }, null);
            MergeNodeSnapshot right = new MergeNodeSnapshot(2, false, new long[] { 50 }, Array.Empty<long>(), new int[] { 5, 6 }, null);

            RedistributionOutcome outcome = helper.RedistributeInternalNodes(left, right, parentSeparatorKey: 40);

            Assert.Equal(BorrowDirection.BorrowFromLeft, outcome.Direction);
            Assert.Equal(30, outcome.NewSeparatorKey);
            Assert.Equal(new long[] { 10, 20 }, outcome.UpdatedLeft.Keys);
            Assert.Equal(new long[] { 40, 50 }, outcome.UpdatedRight.Keys);
            Assert.Equal(new int[] { 4, 5, 6 }, outcome.UpdatedRight.ChildIds);
        }

        [Fact]
        public void DeletionEngine_MaintainsValidBalancedTreeAcrossInsertAndDelete()
        {
            BPlusTreeDeletionEngine engine = new BPlusTreeDeletionEngine(maxKeysPerNode: 4);
            HeightBalancerValidator validator = new HeightBalancerValidator(minKeysPerNonRoot: 2, maxKeysPerNode: 4);

            for (long k = 1; k <= 40; k++)
            {
                engine.Insert(k * 10, k * 100);
            }

            Assert.Equal(40, engine.Count);
            Assert.True(engine.Height >= 2);

            DeletionResult missing = engine.Delete(9999);
            Assert.False(missing.Deleted);
            Assert.Equal(DeletionAction.KeyNotFound, missing.Action);

            for (long k = 1; k <= 30; k++)
            {
                long target = k * 10;
                DeletionResult res = engine.Delete(target);
                Assert.True(res.Deleted);
                Assert.Equal(k * 100, res.RemovedValue);
                Assert.False(engine.TryGetValue(target, out _));

                (int rootId, Dictionary<int, TreeNodeView> view) = engine.ExportView();
                TreeBalanceReport report = validator.Validate(rootId, view);
                Assert.True(report.IsValid, string.Join("; ", report.Violations.Select(v => v.Message)));
            }

            List<KeyValuePair<long, long>> scan = engine.RangeScan(300, 400);
            Assert.Equal(10, scan.Count);
            Assert.Equal(310, scan[0].Key);
            Assert.Equal(400, scan[^1].Key);
        }

        [Fact]
        public void DeadKeyTombstoneSweeper_SweepsByWatermarkAndReportsBloat()
        {
            DeadKeyTombstoneSweeper sweeper = new DeadKeyTombstoneSweeper(estimatedBytesPerEntry: 64, compactionBloatThreshold: 0.30, maxBatchSize: 3);
            sweeper.RecordLiveCount(1, 2);
            sweeper.RecordLiveCount(2, 10);

            sweeper.RegisterTombstone(1, 100, deletedAtTxId: 5);
            sweeper.RegisterTombstone(1, 101, deletedAtTxId: 8);
            sweeper.RegisterTombstone(1, 102, deletedAtTxId: 20);
            sweeper.RegisterTombstone(2, 200, deletedAtTxId: 3);

            IReadOnlyList<PageBloatReport> candidates = sweeper.GetCompactionCandidates(lowWatermarkTxId: 10);
            Assert.Single(candidates);
            Assert.Equal(1, candidates[0].PageId);
            Assert.True(candidates[0].NeedsCompaction);

            SweepBatchResult sweep = sweeper.SweepAll(lowWatermarkTxId: 10);
            Assert.Equal(3, sweep.TombstonesPurged);
            Assert.Equal(1, sweep.TombstonesRetained);
            Assert.Equal(192, sweep.FreedBytesEstimate);
            Assert.True(sweeper.HasTombstone(1, 102));
            Assert.False(sweeper.HasTombstone(1, 100));
            Assert.True(sweeper.ClearTombstone(1, 102));
            Assert.Equal(0, sweeper.TotalTombstones);
        }

        [Fact]
        public void HeightBalancerValidator_DetectsCorruptedTreeInvariants()
        {
            HeightBalancerValidator validator = new HeightBalancerValidator(minKeysPerNonRoot: 2, maxKeysPerNode: 4);
            Dictionary<int, TreeNodeView> broken = new Dictionary<int, TreeNodeView>
            {
                [1] = new TreeNodeView(1, false, new long[] { 20 }, new int[] { 2, 3 }, null),
                [2] = new TreeNodeView(2, true, new long[] { 10, 25 }, Array.Empty<int>(), 99),
                [3] = new TreeNodeView(3, true, new long[] { 30 }, Array.Empty<int>(), null),
                [4] = new TreeNodeView(4, true, new long[] { 50, 60 }, Array.Empty<int>(), null)
            };

            TreeBalanceReport report = validator.Validate(1, broken);
            Assert.False(report.IsValid);
            Assert.Contains(report.Violations, v => v.Code == InvariantViolationCode.SeparatorMismatch);
            Assert.Contains(report.Violations, v => v.Code == InvariantViolationCode.UnderflowNode);
            Assert.Contains(report.Violations, v => v.Code == InvariantViolationCode.BrokenLeafChain);
            Assert.Contains(report.Violations, v => v.Code == InvariantViolationCode.OrphanNode);
        }
    }
}
