using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Strata.Core.Index.Hash;
using Xunit;

namespace Strata.Core.Tests.Index.Hash
{
    public sealed class DynamicHashTests
    {
        private static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);

        [Fact]
        public void HashBucketPageCodec_RoundTripsEntriesAndValidatesChecksum()
        {
            var entries = new[]
            {
                new BucketEntry(101UL, Bytes("user:1"), Bytes("rid:10")),
                new BucketEntry(202UL, Bytes("user:2"), Bytes("rid:20")),
                new BucketEntry(303UL, Bytes("user:3"), Bytes("rid:30"))
            };
            var page = new BucketPageData(7, 3, 42L, HashBucketPageCodec.FlagOverflowPage, entries);

            byte[] encoded = HashBucketPageCodec.Encode(page);
            Assert.Equal(HashBucketPageCodec.EstimateEncodedSize(page), encoded.Length);
            Assert.True(HashBucketPageCodec.ValidateChecksum(encoded));

            var decoded = HashBucketPageCodec.Decode(encoded);
            Assert.Equal(7, decoded.BucketId);
            Assert.Equal(3, decoded.LocalDepth);
            Assert.Equal(42L, decoded.OverflowPageId);
            Assert.Equal(HashBucketPageCodec.FlagOverflowPage, decoded.Flags);
            Assert.Equal(3, decoded.Entries.Count);
            Assert.Equal(101UL, decoded.Entries[0].HashCode);
            Assert.Equal(Bytes("user:2"), decoded.Entries[1].Key);
            Assert.Equal(Bytes("rid:30"), decoded.Entries[2].Value);
        }

        [Fact]
        public void HashBucketPageCodec_RejectsCorruptedTruncatedAndBadMagicBuffers()
        {
            var page = new BucketPageData(1, 1, -1, 0, new[] { new BucketEntry(99UL, Bytes("k"), Bytes("v")) });
            byte[] encoded = HashBucketPageCodec.Encode(page);

            Assert.False(HashBucketPageCodec.TryDecode(encoded.AsSpan(0, 10), out _, out var truncErr));
            Assert.NotNull(truncErr);

            byte[] badChecksum = (byte[])encoded.Clone();
            badChecksum[badChecksum.Length - 1] ^= 0xFF;
            Assert.False(HashBucketPageCodec.TryDecode(badChecksum, out _, out var crcErr));
            Assert.NotNull(crcErr);
            Assert.Contains("checksum", crcErr, StringComparison.OrdinalIgnoreCase);

            byte[] badMagic = (byte[])encoded.Clone();
            badMagic[0] = 0x00;
            Assert.Throws<InvalidDataException>(() => HashBucketPageCodec.Decode(badMagic));
        }

        [Fact]
        public void BucketSplitCoordinator_EnforcesLifecycleConcurrencyAndHistory()
        {
            var coordinator = new BucketSplitCoordinator(maxConcurrentSplits: 1, maxHistoryEntries: 2, mergeThresholdRatio: 0.4, overflowSplitTrigger: 1);

            Assert.True(coordinator.ShouldSplit(5, 4, 0));
            Assert.True(coordinator.ShouldSplit(2, 4, 1));
            Assert.False(coordinator.ShouldSplit(4, 4, 0));
            Assert.True(coordinator.ShouldMerge(1, 0, 4));
            Assert.False(coordinator.ShouldMerge(2, 1, 4));

            Assert.True(coordinator.TryBeginSplit(3, 2, 2, 8, out var plan));
            Assert.NotNull(plan);
            Assert.True(plan!.RequiresDirectoryDoubling);
            Assert.True(coordinator.IsSplitting(3));
            Assert.Equal(SplitPhase.Latching, coordinator.GetPhase(plan.SplitId));
            Assert.False(coordinator.TryBeginSplit(3, 2, 2, 8, out _));
            Assert.False(coordinator.TryBeginSplit(4, 2, 2, 8, out _));

            coordinator.AdvancePhase(plan.SplitId, SplitPhase.Allocating);
            Assert.Throws<InvalidOperationException>(() => coordinator.AdvancePhase(plan.SplitId, SplitPhase.Latching));
            coordinator.AdvancePhase(plan.SplitId, SplitPhase.UpdatingDirectory);
            coordinator.AdvancePhase(plan.SplitId, SplitPhase.Rehashing);

            var done = coordinator.CompleteSplit(plan.SplitId, 9, 2, 3);
            Assert.Equal(SplitPhase.Completed, done.FinalPhase);
            Assert.Equal(1, coordinator.TotalCompletedSplits);
            Assert.Equal(0, coordinator.ActiveSplitCount);

            Assert.True(coordinator.TryBeginSplit(4, 1, 2, 8, out var abortedPlan));
            var aborted = coordinator.AbortSplit(abortedPlan!.SplitId, "latch timeout");
            Assert.Equal(SplitPhase.Aborted, aborted.FinalPhase);
            Assert.Equal("latch timeout", aborted.AbortReason);
            Assert.Equal(1, coordinator.TotalAbortedSplits);
            Assert.Equal(2, coordinator.GetRecentHistory(10).Count);
        }

        [Fact]
        public void ExtendibleHashIndex_SplitsDoublesUpsertsAndMergesCleanly()
        {
            var coordinator = new BucketSplitCoordinator(maxConcurrentSplits: 4);
            var index = new ExtendibleHashIndex(bucketCapacity: 2, initialGlobalDepth: 1, maxGlobalDepth: 10, coordinator: coordinator);

            for (int i = 0; i < 40; i++)
            {
                index.Insert(Bytes($"key:{i}"), i * 10L);
            }

            Assert.Equal(40, index.Count);
            Assert.True(index.SplitCount > 0);
            Assert.True(index.DirectoryDoublingCount > 0);
            Assert.Equal(index.SplitCount, coordinator.TotalCompletedSplits);

            Assert.Throws<InvalidOperationException>(() => index.Insert(Bytes("key:0"), 999L));
            Assert.False(index.Upsert(Bytes("key:0"), 777L));
            Assert.True(index.TryGet(Bytes("key:0"), out long updated));
            Assert.Equal(777L, updated);

            for (int i = 1; i < 40; i++)
            {
                Assert.True(index.TryGet(Bytes($"key:{i}"), out long rid));
                Assert.Equal(i * 10L, rid);
            }

            for (int i = 0; i < 36; i++)
            {
                Assert.True(index.Remove(Bytes($"key:{i}")));
            }
            Assert.Equal(4, index.Count);
            Assert.True(index.MergeCount > 0);
            Assert.False(index.Remove(Bytes("missing")));
        }

        [Fact]
        public void ExtendibleHashIndex_HandlesFullHashCollisionsWithoutInfiniteLoop()
        {
            var index = new ExtendibleHashIndex(bucketCapacity: 2, initialGlobalDepth: 1, maxGlobalDepth: 4, hasher: _ => 42UL);

            for (int i = 0; i < 8; i++)
            {
                index.Insert(Bytes($"collide:{i}"), i);
            }

            Assert.Equal(8, index.Count);
            Assert.Equal(4, index.GlobalDepth);
            for (int i = 0; i < 8; i++)
            {
                Assert.True(index.TryGet(Bytes($"collide:{i}"), out long rid));
                Assert.Equal(i, rid);
            }
        }

        [Fact]
        public void LinearHashingDirectory_SplitsWrapsPointerAndMergesOnDelete()
        {
            var dir = new LinearHashingDirectory(initialBucketCount: 2, bucketCapacity: 2, highLoadThreshold: 0.75, lowLoadThreshold: 0.35);

            for (int i = 0; i < 30; i++)
            {
                dir.Insert(Bytes($"lin:{i}"), i + 100L);
            }

            Assert.Equal(30, dir.Count);
            Assert.True(dir.Level >= 1);
            Assert.True(dir.SplitCount > 0);
            Assert.True(dir.BucketCount > 2);

            Assert.Throws<InvalidOperationException>(() => dir.Insert(Bytes("lin:1"), 1L));
            Assert.False(dir.Upsert(Bytes("lin:1"), 555L));
            Assert.True(dir.TryGet(Bytes("lin:1"), out long updated));
            Assert.Equal(555L, updated);

            for (int i = 0; i < 28; i++)
            {
                Assert.True(dir.Remove(Bytes($"lin:{i}")));
            }
            Assert.Equal(2, dir.Count);
            Assert.True(dir.MergeCount > 0);
            Assert.Equal(2, dir.BucketCount);
            Assert.True(dir.ContainsKey(Bytes("lin:29")));
            Assert.Throws<ArgumentOutOfRangeException>(() => dir.GetOverflowChainLength(99));
        }

        [Fact]
        public void HashIndexStatsInspector_ReportsHealthyAndSkewedMetrics()
        {
            var inspector = new HashIndexStatsInspector();

            var healthyExt = new ExtendibleHashIndex(bucketCapacity: 4, initialGlobalDepth: 2);
            for (int i = 0; i < 32; i++)
            {
                healthyExt.Insert(Bytes($"h:{i}"), i);
            }
            var extReport = inspector.InspectExtendible(healthyExt);
            Assert.Equal("Extendible", extReport.IndexType);
            Assert.Equal(32, extReport.TotalEntries);
            Assert.True(extReport.DepthHistogram.Count >= 1);
            Assert.NotEmpty(extReport.Recommendations);

            var skewedExt = new ExtendibleHashIndex(bucketCapacity: 2, initialGlobalDepth: 1, maxGlobalDepth: 3, hasher: _ => 1UL);
            for (int i = 0; i < 12; i++)
            {
                skewedExt.Insert(Bytes($"s:{i}"), i);
            }
            var skewReport = inspector.InspectExtendible(skewedExt);
            Assert.Equal(HealthStatus.Critical, skewReport.Status);
            Assert.True(skewReport.MaxOverflowChainLength >= 3);

            var lin = new LinearHashingDirectory(initialBucketCount: 4, bucketCapacity: 4);
            for (int i = 0; i < 20; i++)
            {
                lin.Insert(Bytes($"l:{i}"), i);
            }
            var linReport = inspector.InspectLinear(lin);
            Assert.Equal("Linear", linReport.IndexType);
            Assert.Equal(20, linReport.TotalEntries);
            Assert.Equal(1.0, linReport.DirectoryEfficiency);

            var page = new BucketPageData(0, 1, -1, 0, new[] { new BucketEntry(1UL, Bytes("a"), Bytes("b")) });
            var pageReport = inspector.InspectBucketPage(page, 256);
            Assert.True(pageReport.FillRatio > 0.0 && pageReport.FillRatio < 1.0);
            Assert.False(pageReport.HasOverflow);
        }
    }
}
