using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Strata.Core.Execution.Spill;
using Xunit;

namespace Strata.Core.Tests.Execution.Spill
{
    public sealed class SpillOperatorsTests : IDisposable
    {
        private readonly string _tempRoot;

        public SpillOperatorsTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"strata_spill_tests_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_tempRoot);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_tempRoot))
                {
                    Directory.Delete(_tempRoot, recursive: true);
                }
            }
            catch (IOException)
            {
                // Best-effort cleanup.
            }
        }

        private string CreateSubDir(string name)
        {
            string path = Path.Combine(_tempRoot, name);
            Directory.CreateDirectory(path);
            return path;
        }

        [Fact]
        public void SpillTempDirectoryPool_AllocatesAcrossHealthyDirs_AndFailsOverWhenUnhealthy()
        {
            string dirA = CreateSubDir("disk_a");
            string dirB = CreateSubDir("disk_b");
            using var pool = new SpillTempDirectoryPool(new[] { dirA, dirB }, maxBytesPerDirectory: 1024);

            SpillFileHandle h1 = pool.AllocateSpillFile("hash_join", ".sp", 200);
            SpillFileHandle h2 = pool.AllocateSpillFile("hash_join", ".sp", 200);
            Assert.NotEqual(h1.RootDirectory, h2.RootDirectory);

            pool.MarkDirectoryUnhealthy(dirA, "disk full");
            SpillFileHandle h3 = pool.AllocateSpillFile("sort", ".sp", 100);
            Assert.Equal(Path.GetFullPath(dirB), h3.RootDirectory);

            pool.RecordBytesWritten(h3, 50);
            File.WriteAllText(h3.FilePath, "payload");
            Assert.True(pool.ReleaseFile(h3, deleteFile: true));
            Assert.False(File.Exists(h3.FilePath));
            Assert.False(pool.ReleaseFile(h3));

            pool.MarkDirectoryHealthy(dirA);
            var stats = pool.GetDirectoryStats();
            Assert.Equal(2, stats.Count);
            Assert.All(stats, s => Assert.True(s.IsHealthy));
        }

        [Fact]
        public void SpillTempDirectoryPool_CleanupOrphanedFiles_PreservesActiveAndUnrelatedFiles()
        {
            string dir = CreateSubDir("orphan_test");
            using var pool = new SpillTempDirectoryPool(new[] { dir });
            string orphan = Path.Combine(dir, "op1_old.spill");
            string unrelated = Path.Combine(dir, "keep_me.txt");
            File.WriteAllText(orphan, "stale");
            File.WriteAllText(unrelated, "keep");

            SpillFileHandle active = pool.AllocateSpillFile("op1", ".spill");
            File.WriteAllText(active.FilePath, "live");

            int removed = pool.CleanupOrphanedFiles("op1_");
            Assert.Equal(1, removed);
            Assert.False(File.Exists(orphan));
            Assert.True(File.Exists(active.FilePath));
            Assert.True(File.Exists(unrelated));
        }

        [Fact]
        public void MemoryBudgetSpillTrigger_AppliesHysteresis_AndSelectsLargestVictims()
        {
            var trigger = new MemoryBudgetSpillTrigger(1000, highWatermarkRatio: 0.80, lowWatermarkRatio: 0.50);
            trigger.RegisterOperator("op_small", isSpillable: true, priority: 1);
            trigger.RegisterOperator("op_large", isSpillable: true, priority: 2);
            trigger.RegisterOperator("op_pinned", isSpillable: false, priority: 0);

            Assert.True(trigger.TryReserve("op_small", 200));
            Assert.True(trigger.TryReserve("op_pinned", 250));
            SpillTriggerDecision decision = trigger.ReserveOrTrigger("op_large", 400);

            Assert.True(decision.ShouldSpill);
            Assert.Equal(SpillPressureLevel.SpillRecommended, decision.PressureLevel);
            Assert.Contains("op_large", decision.VictimOperatorIds);
            Assert.DoesNotContain("op_pinned", decision.VictimOperatorIds);

            trigger.Release("op_large", 200);
            Assert.Equal(SpillPressureLevel.SpillRecommended, trigger.GetSnapshot().PressureLevel);

            trigger.Release("op_large", 200);
            Assert.Equal(SpillPressureLevel.Normal, trigger.GetSnapshot().PressureLevel);
        }

        private sealed class FakeReclaimableOperator : ReclaimableOperatorBase
        {
            public bool ThrowOnSpill { get; set; }
            public long BufferedBytes { get; private set; }
            public List<ReclaimableOperatorState> Transitions { get; } = new List<ReclaimableOperatorState>();

            public FakeReclaimableOperator(string id, MemoryBudgetSpillTrigger trigger)
                : base(id, trigger)
            {
            }

            public void Buffer(long bytes, string? artifactPath = null)
            {
                MarkRunning();
                ReserveMemory(bytes);
                BufferedBytes += bytes;
                if (artifactPath != null)
                {
                    File.WriteAllText(artifactPath, "spill");
                    RegisterSpillArtifact(artifactPath, 5);
                }
            }

            protected override long SpillCore(long targetBytesToReclaim)
            {
                if (ThrowOnSpill)
                {
                    throw new IOException("simulated spill IO error");
                }

                long freed = Math.Min(BufferedBytes, targetBytesToReclaim);
                BufferedBytes -= freed;
                return freed;
            }

            protected override long EstimateReclaimableBytes() => BufferedBytes;

            protected override void OnSpillStateChanged(ReclaimableOperatorState previous, ReclaimableOperatorState current)
            {
                Transitions.Add(current);
            }
        }

        [Fact]
        public void ReclaimableOperatorBase_TracksMetrics_RecoversFromSpillError_AndCleansArtifacts()
        {
            string artifact = Path.Combine(_tempRoot, "op_artifact.spill");
            var trigger = new MemoryBudgetSpillTrigger(1000);
            var op = new FakeReclaimableOperator("join_1", trigger);
            op.Buffer(600, artifact);

            long freed = op.TryReclaimMemory(250);
            Assert.Equal(250, freed);
            Assert.Equal(ReclaimableOperatorState.Spilled, op.State);
            Assert.Equal(350, op.ReclaimableBytes);
            Assert.Equal(1, op.GetMetrics().SpillCount);

            op.ThrowOnSpill = true;
            Assert.Throws<IOException>(() => op.TryReclaimMemory(100));
            Assert.Equal(ReclaimableOperatorState.Spilled, op.State);

            op.Dispose();
            Assert.Equal(ReclaimableOperatorState.Disposed, op.State);
            Assert.False(File.Exists(artifact));
            Assert.Equal(0, trigger.GetSnapshot().CurrentUsedBytes);
        }

        [Fact]
        public void ExternalHashSpillPartitioner_RoundTripsSpilledAndBufferedRecords_AndDetectsCorruption()
        {
            string dir = CreateSubDir("hash_part");
            using var pool = new SpillTempDirectoryPool(new[] { dir });
            using var partitioner = new ExternalHashSpillPartitioner(pool, partitionCount: 4, bufferLimitPerPartitionBytes: 64, seed: 42);

            var expected = new Dictionary<string, string>();
            for (int i = 0; i < 40; i++)
            {
                string k = $"key_{i:D3}";
                string v = $"payload_value_{i:D3}";
                expected[k] = v;
                partitioner.AddRecord(Encoding.UTF8.GetBytes(k), Encoding.UTF8.GetBytes(v));
            }

            long freed = partitioner.SpillLargestPartition();
            Assert.True(freed >= 0);

            var actual = new Dictionary<string, string>();
            for (int p = 0; p < partitioner.PartitionCount; p++)
            {
                foreach (var rec in partitioner.ReadPartitionRecords(p))
                {
                    actual[Encoding.UTF8.GetString(rec.Key)] = Encoding.UTF8.GetString(rec.Payload);
                }
            }

            Assert.Equal(expected.Count, actual.Count);
            foreach (var kv in expected)
            {
                Assert.Equal(kv.Value, actual[kv.Key]);
            }

            var spilledInfo = partitioner.GetPartitionInfos().First(i => i.IsSpilled && i.FilePath != null);
            using (var fs = new FileStream(spilledInfo.FilePath!, FileMode.Open, FileAccess.Write))
            {
                fs.SetLength(Math.Max(1, fs.Length - 3));
            }

            Assert.Throws<InvalidDataException>(() => partitioner.ReadPartitionRecords(spilledInfo.PartitionIndex));
        }

        [Fact]
        public void SortRunSpillWriter_MergesMultipleRunsInSortedOrder_AndValidatesChecksum()
        {
            string dir = CreateSubDir("sort_runs");
            using var pool = new SpillTempDirectoryPool(new[] { dir });
            using var writer = new SortRunSpillWriter(pool, memoryBudgetBytes: 90);

            var keys = new[] { "delta", "alpha", "echo", "charlie", "bravo", "hotel", "foxtrot", "golf", "india" };
            foreach (string key in keys)
            {
                writer.Add(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes($"val:{key}"));
            }

            Assert.True(writer.SpilledRunCount >= 1);
            var merged = writer.MergeAll().Select(r => Encoding.UTF8.GetString(r.Key)).ToList();
            Assert.Equal(keys.OrderBy(k => k, StringComparer.Ordinal).ToList(), merged);

            SortRunInfo firstRun = writer.GetRunInfos()[0];
            byte[] content = File.ReadAllBytes(firstRun.FilePath);
            content[0] ^= 0xFF;
            File.WriteAllBytes(firstRun.FilePath, content);

            Assert.Throws<InvalidDataException>(() => writer.MergeAll().ToList());
        }
    }
}
