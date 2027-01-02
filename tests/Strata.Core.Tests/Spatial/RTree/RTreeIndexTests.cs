using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Spatial.RTree;
using Xunit;

namespace Strata.Core.Tests.Spatial.RTree
{
    public sealed class RTreeIndexTests
    {
        [Fact]
        public void NodeAllocator_ReusesFreedSlotsAndDetectsStaleGeneration()
        {
            RTreeNodeAllocator allocator = new(maxEntries: 4);
            RTreeNode first = allocator.AllocateNode(isLeaf: true);
            long staleGen = first.Generation;
            int id = first.NodeId;

            allocator.AddEntry(id, RTreeEntry.ForLeaf(new RTreeMbr(0, 0, 10, 10), 101));
            Assert.Equal(1, allocator.ActiveCount);
            allocator.FreeNode(id);

            Assert.Equal(0, allocator.ActiveCount);
            Assert.Equal(1, allocator.FreeCount);
            Assert.Throws<InvalidOperationException>(() => allocator.GetNode(id));

            RTreeNode reused = allocator.AllocateNode(isLeaf: true);
            Assert.Equal(id, reused.NodeId);
            Assert.True(reused.Generation > staleGen);
            Assert.Throws<InvalidOperationException>(() => allocator.GetNodeVerified(id, staleGen));
        }

        [Fact]
        public void NodeAllocator_ValidatesArgumentsAndEntryKinds()
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new RTreeNodeAllocator(maxEntries: 1));
            Assert.Throws<ArgumentOutOfRangeException>(() => new RTreeNodeAllocator(maxEntries: 6, minEntries: 4));

            RTreeNodeAllocator allocator = new(maxEntries: 4);
            RTreeNode leaf = allocator.AllocateNode(isLeaf: true);
            RTreeNode internalNode = allocator.AllocateNode(isLeaf: false, level: 1);

            Assert.Throws<ArgumentException>(() => allocator.AllocateNode(isLeaf: true, level: 1));
            Assert.Throws<InvalidOperationException>(() =>
                allocator.AddEntry(leaf.NodeId, RTreeEntry.ForChild(new RTreeMbr(0, 0, 1, 1), internalNode.NodeId)));
            Assert.Throws<InvalidOperationException>(() =>
                allocator.AddEntry(internalNode.NodeId, RTreeEntry.ForLeaf(new RTreeMbr(0, 0, 1, 1), 42)));
            Assert.Throws<ArgumentException>(() => new RTreeMbr(5, 0, 1, 5).Validate());
        }

        [Fact]
        public void QuadraticSplitSelector_SeparatesFarClustersWithMinFill()
        {
            QuadraticSplitSelector selector = new();
            List<RTreeEntry> entries = new()
            {
                RTreeEntry.ForLeaf(new RTreeMbr(0, 0, 2, 2), 1),
                RTreeEntry.ForLeaf(new RTreeMbr(1, 1, 3, 3), 2),
                RTreeEntry.ForLeaf(new RTreeMbr(0, 1, 2, 3), 3),
                RTreeEntry.ForLeaf(new RTreeMbr(100, 100, 102, 102), 4),
                RTreeEntry.ForLeaf(new RTreeMbr(101, 101, 103, 103), 5),
                RTreeEntry.ForLeaf(new RTreeMbr(100, 101, 102, 103), 6)
            };

            QuadraticSplitResult result = selector.Split(entries, minEntries: 2);
            Assert.Equal(6, result.GroupA.Count + result.GroupB.Count);
            Assert.Equal(3, result.GroupA.Count);
            Assert.Equal(3, result.GroupB.Count);
            Assert.Equal(0.0, result.OverlapArea);
            Assert.True(selector.ComputeSplitWaste(entries[0].Bounds, entries[3].Bounds) > 1000.0);
        }

        [Fact]
        public void QuadraticSplitSelector_RejectsInvalidInputsAndAppliesToAllocator()
        {
            QuadraticSplitSelector selector = new();
            RTreeEntry single = RTreeEntry.ForLeaf(new RTreeMbr(0, 0, 1, 1), 1);
            Assert.Throws<ArgumentException>(() => selector.Split(new[] { single }, 1));
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                selector.Split(new[] { single, RTreeEntry.ForLeaf(new RTreeMbr(2, 2, 3, 3), 2) }, 2));

            RTreeNodeAllocator allocator = new(maxEntries: 4);
            RTreeNode node = allocator.AllocateNode(isLeaf: true);
            for (int i = 0; i < 5; i++)
            {
                allocator.AddEntry(node.NodeId, RTreeEntry.ForLeaf(new RTreeMbr(i * 10, 0, i * 10 + 2, 2), i));
            }
            RTreeNode sibling = selector.ApplySplitToAllocator(allocator, node.NodeId);
            Assert.Equal(5, node.Count + sibling.Count);
            Assert.True(node.Count >= allocator.MinEntries);
            Assert.True(sibling.Count >= allocator.MinEntries);
        }

        [Fact]
        public void MbrOverlapScanner_FindsOverlapsContainedAndPoints()
        {
            RTreeNodeAllocator allocator = new(maxEntries: 4);
            RTreeBulkPacker packer = new();
            List<RTreeEntry> grid = CreateGridEntries(cols: 6, rows: 6, cellSize: 10.0);
            packer.PackStr(allocator, grid);

            MbrOverlapScanner scanner = new();
            MbrScanReport overlap = scanner.ScanOverlapping(allocator, new RTreeMbr(15, 15, 25, 25));
            Assert.Equal(4, overlap.Matches.Count);
            Assert.True(overlap.PrunedNodes > 0);

            MbrScanReport contained = scanner.ScanContained(allocator, new RTreeMbr(10, 10, 30, 30));
            Assert.Equal(4, contained.Matches.Count);

            MbrScanReport point = scanner.ScanContainingPoint(allocator, 25, 25);
            Assert.Single(point.Matches);

            MbrScanReport limited = scanner.ScanWithLimit(allocator, new RTreeMbr(0, 0, 60, 60), 5);
            Assert.Equal(5, limited.Matches.Count);
            Assert.True(limited.Truncated);
            Assert.Throws<ArgumentOutOfRangeException>(() => scanner.ScanWithLimit(allocator, new RTreeMbr(0, 0, 5, 5), 0));
        }

        [Fact]
        public void MbrOverlapScanner_HandlesEmptyTreeAndOverlapRatio()
        {
            RTreeNodeAllocator empty = new(maxEntries: 4);
            MbrOverlapScanner scanner = new();
            MbrScanReport report = scanner.ScanOverlapping(empty, new RTreeMbr(0, 0, 10, 10));
            Assert.Empty(report.Matches);
            Assert.Equal(0, report.VisitedNodes);
            Assert.Equal(0.0, scanner.ComputeTotalInternalOverlap(empty));

            double ratio = scanner.ComputeOverlapRatio(new RTreeMbr(0, 0, 10, 10), new RTreeMbr(5, 0, 15, 10));
            Assert.Equal(50.0 / 150.0, ratio, precision: 6);
        }

        [Fact]
        public void NearestNeighborHeap_OrdersKnnAndWithinDistanceAccurately()
        {
            RTreeNodeAllocator allocator = new(maxEntries: 4);
            RTreeBulkPacker packer = new();
            List<RTreeEntry> grid = CreateGridEntries(cols: 5, rows: 5, cellSize: 10.0);
            packer.PackStr(allocator, grid);

            NearestNeighborHeap heap = new();
            IReadOnlyList<NearestNeighborItem> knn = heap.FindKNearest(allocator, 0.5, 0.5, 4);
            Assert.Equal(4, knn.Count);
            for (int i = 1; i < knn.Count; i++)
            {
                Assert.True(knn[i].DistanceSquared >= knn[i - 1].DistanceSquared);
            }

            NearestNeighborItem? closest = heap.FindNearest(allocator, 25, 25);
            Assert.NotNull(closest);
            Assert.Equal(0.0, closest.Value.DistanceSquared);

            IReadOnlyList<NearestNeighborItem> radius = heap.FindWithinDistance(allocator, 25, 25, 12.0);
            Assert.True(radius.Count >= 5);
            Assert.All(radius, item => Assert.True(item.Distance <= 12.0 + 1e-9));

            double minMax = NearestNeighborHeap.ComputeMinMaxDistanceSquared(new RTreeMbr(10, 10, 20, 20), 0, 0);
            Assert.Equal(500.0, minMax, precision: 6);
        }

        [Fact]
        public void NearestNeighborHeap_ValidatesEmptyPopAndBadArguments()
        {
            NearestNeighborHeap heap = new();
            Assert.Throws<InvalidOperationException>(() => heap.Pop());
            Assert.Throws<InvalidOperationException>(() => heap.Peek());
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                heap.Push(new NearestNeighborItem(-1.0, true, 1, new RTreeMbr(0, 0, 1, 1))));

            RTreeNodeAllocator allocator = new(maxEntries: 4);
            Assert.Throws<ArgumentOutOfRangeException>(() => heap.FindKNearest(allocator, 0, 0, 0));
            Assert.Throws<ArgumentException>(() => heap.FindKNearest(allocator, double.NaN, 0, 1));
            Assert.Throws<ArgumentOutOfRangeException>(() => heap.FindWithinDistance(allocator, 0, 0, -5));
            Assert.Null(heap.FindNearest(allocator, 0, 0));
        }

        [Fact]
        public void RTreeBulkPacker_PacksLargeGridAndPassesStructuralValidation()
        {
            RTreeNodeAllocator allocator = new(maxEntries: 4);
            RTreeBulkPacker packer = new();
            List<RTreeEntry> grid = CreateGridEntries(cols: 8, rows: 8, cellSize: 5.0);

            RTreePackingStats stats = packer.PackStr(allocator, grid);
            Assert.Equal(64, stats.EntryCount);
            Assert.True(stats.Height >= 3);
            Assert.True(stats.AverageFillFactor >= 0.75);
            Assert.True(packer.ValidateTreeStructure(allocator, out string? error), error);
            Assert.Equal(new RTreeMbr(0, 0, 40, 40), stats.RootBounds);
        }

        [Fact]
        public void RTreeBulkPacker_HandlesEmptyAndRejectsNonLeafEntries()
        {
            RTreeNodeAllocator allocator = new(maxEntries: 4);
            RTreeBulkPacker packer = new();

            RTreePackingStats emptyStats = packer.PackStr(allocator, Array.Empty<RTreeEntry>());
            Assert.Equal(0, emptyStats.EntryCount);
            Assert.Equal(-1, allocator.RootNodeId);
            Assert.True(packer.ValidateTreeStructure(allocator, out _));

            Assert.Throws<ArgumentException>(() =>
                packer.PackStr(allocator, new[] { RTreeEntry.ForChild(new RTreeMbr(0, 0, 1, 1), 0) }));
        }

        private static List<RTreeEntry> CreateGridEntries(int cols, int rows, double cellSize)
        {
            List<RTreeEntry> entries = new(cols * rows);
            int id = 1;
            for (int r = 0; r < rows; r++)
            {
                for (int c = 0; c < cols; c++)
                {
                    double x = c * cellSize;
                    double y = r * cellSize;
                    entries.Add(RTreeEntry.ForLeaf(new RTreeMbr(x, y, x + cellSize, y + cellSize), id++));
                }
            }
            return entries;
        }
    }
}
