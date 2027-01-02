using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Execution.Vectorized;
using Xunit;

namespace Strata.Core.Tests.Execution.Vectorized
{
    public sealed class VectorizedExecTests
    {
        [Fact]
        public void BatchBuffer_TypedReadWriteNullsAndCompaction()
        {
            var batch = new VectorizedBatchBuffer(8);
            VectorColumn idCol = batch.AddColumn("id", VectorColumnType.Int64);
            VectorColumn scoreCol = batch.AddColumn("score", VectorColumnType.Float64);
            VectorColumn tagCol = batch.AddColumn("tag", VectorColumnType.String);
            VectorColumn activeCol = batch.AddColumn("active", VectorColumnType.Boolean);

            for (int i = 0; i < 4; i++)
            {
                int row = batch.AllocateRow();
                idCol.SetInt64(row, (i + 1) * 10L);
                scoreCol.SetFloat64(row, i * 1.5);
                tagCol.SetString(row, i == 2 ? null : $"row-{i}");
                activeCol.SetBoolean(row, i % 2 == 0);
            }

            Assert.Equal(4, batch.RowCount);
            Assert.True(tagCol.IsNull(2));
            Assert.Null(tagCol.GetString(2));
            Assert.True(batch.EstimateMemoryBytes() > 0);

            batch.ApplySelection(new[] { 1, 3 });
            Assert.True(batch.HasSelection);
            Assert.Equal(2, batch.ActiveRowCount);

            int compacted = batch.Compact();
            Assert.Equal(2, compacted);
            Assert.False(batch.HasSelection);
            Assert.Equal(20L, idCol.GetInt64(0));
            Assert.Equal(40L, idCol.GetInt64(1));
            Assert.Equal("row-1", tagCol.GetString(0));
            Assert.Equal("row-3", tagCol.GetString(1));
        }

        [Fact]
        public void BatchBuffer_ValidationAndErrorPaths()
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new VectorizedBatchBuffer(0));
            var batch = new VectorizedBatchBuffer(2);
            VectorColumn col = batch.AddColumn("x", VectorColumnType.Int64);

            Assert.Throws<ArgumentException>(() => batch.AddColumn("X", VectorColumnType.Int64));
            Assert.Throws<KeyNotFoundException>(() => batch.GetColumn("missing"));
            Assert.Throws<InvalidOperationException>(() => col.GetFloat64(0));
            Assert.Throws<ArgumentOutOfRangeException>(() => col.SetInt64(2, 99));

            batch.AllocateRow();
            batch.AllocateRow();
            Assert.Throws<InvalidOperationException>(() => batch.AllocateRow());
        }

        [Fact]
        public void SimdEvaluator_Int64Float64RangeAndTailExecution()
        {
            const int length = 35;
            long[] intValues = new long[length];
            bool[] nulls = new bool[length];
            double[] dblValues = new double[length];
            int[] outIdx = new int[length];

            for (int i = 0; i < length; i++)
            {
                intValues[i] = i;
                dblValues[i] = i == 5 ? double.NaN : i * 0.5;
                nulls[i] = i == 10;
            }

            var evaluator = new SimdFilterBatchEvaluator();
            int gtCount = evaluator.EvaluateInt64(intValues, nulls, ComparisonOp.GreaterOrEqual, 30L, outIdx);
            Assert.Equal(5, gtCount);
            Assert.Equal(new[] { 30, 31, 32, 33, 34 }, outIdx.Take(gtCount).ToArray());

            int rangeCount = evaluator.EvaluateRangeInt64(intValues, nulls, 8L, 12L, outIdx);
            Assert.Equal(4, rangeCount);
            Assert.Equal(new[] { 8, 9, 11, 12 }, outIdx.Take(rangeCount).ToArray());

            int dblCount = evaluator.EvaluateFloat64(dblValues, nulls, ComparisonOp.LessThan, 2.0, outIdx);
            Assert.Equal(4, dblCount);
            Assert.Equal(new[] { 0, 1, 2, 3 }, outIdx.Take(dblCount).ToArray());

            int nanNeqCount = evaluator.EvaluateFloat64(dblValues, nulls, ComparisonOp.NotEqual, 1.0, outIdx);
            Assert.Contains(5, outIdx.Take(nanNeqCount));
            Assert.DoesNotContain(2, outIdx.Take(nanNeqCount));
            Assert.DoesNotContain(10, outIdx.Take(nanNeqCount));
        }

        [Fact]
        public void SimdEvaluator_EvaluateBatchStringAndIntersection()
        {
            var batch = new VectorizedBatchBuffer(6);
            VectorColumn age = batch.AddColumn("age", VectorColumnType.Int64);
            VectorColumn region = batch.AddColumn("region", VectorColumnType.String);
            for (int i = 0; i < 6; i++)
            {
                int row = batch.AllocateRow();
                age.SetInt64(row, 20 + i * 5);
                region.SetString(row, i % 2 == 0 ? "us" : "eu");
            }

            var evaluator = new SimdFilterBatchEvaluator();
            var predicates = new[]
            {
                FilterPredicate.ForInt64("age", ComparisonOp.GreaterOrEqual, 30L),
                FilterPredicate.ForString("region", ComparisonOp.Equal, "us")
            };

            int matched = evaluator.EvaluateBatch(batch, predicates);
            Assert.Equal(2, matched);
            Assert.Equal(new[] { 2, 4 }, batch.GetSelectionSpan().ToArray());

            int[] dst = new int[4];
            int inter = evaluator.IntersectSortedIndices(new[] { 1, 3, 4, 8 }, new[] { 3, 4, 5, 9 }, dst);
            Assert.Equal(2, inter);
            Assert.Equal(new[] { 3, 4 }, dst.Take(inter).ToArray());
        }

        [Fact]
        public void LateMaterialization_DefersPayloadColumnsAndGathersMatches()
        {
            var source = new VectorizedBatchBuffer(10);
            VectorColumn key = source.AddColumn("key", VectorColumnType.Int64);
            VectorColumn payload = source.AddColumn("payload", VectorColumnType.String);
            for (int i = 0; i < 10; i++)
            {
                int row = source.AllocateRow();
                key.SetInt64(row, i);
                payload.SetString(row, $"payload-value-{i}");
            }

            var scanner = new LateMaterializationScanner();
            var selectivities = new Dictionary<string, double> { ["key"] = 0.2, ["payload"] = 0.9 };
            IReadOnlyList<FilterPredicate> planned = scanner.PlanPredicateOrder(
                new[] { FilterPredicate.ForString("payload", ComparisonOp.NotEqual, "x"), FilterPredicate.ForInt64("key", ComparisonOp.GreaterOrEqual, 8L) },
                selectivities);
            Assert.Equal("key", planned[0].ColumnName);

            LateMaterializationResult result = scanner.Scan(
                source,
                new[] { FilterPredicate.ForInt64("key", ComparisonOp.GreaterOrEqual, 8L) },
                new[] { "key", "payload" });

            Assert.Equal(10, result.RowsScanned);
            Assert.Equal(2, result.RowsMatched);
            Assert.Equal(1, result.ColumnsDeferred);
            Assert.True(result.BytesAvoidedEstimate > 0);
            Assert.Equal(0.2, result.Selectivity, 3);
            Assert.Equal("payload-value-8", result.MaterializedBatch.GetColumn("payload").GetString(0));
            Assert.Equal("payload-value-9", result.MaterializedBatch.GetColumn("payload").GetString(1));
        }

        [Fact]
        public void ParallelWorkStealer_LifoOwnerFifoStealAndFullExecution()
        {
            var stealer = new ParallelScanWorkStealer(totalRows: 100, morselSize: 20, workerCount: 2);
            Assert.Equal(5, stealer.TotalMorsels);
            Assert.Equal(3, stealer.GetQueueDepth(0));
            Assert.Equal(2, stealer.GetQueueDepth(1));

            Assert.True(stealer.TryDequeue(0, out ScanMorsel m1, out bool stolen1));
            Assert.False(stolen1);
            Assert.Equal(4, m1.MorselId);

            Assert.True(stealer.TryDequeue(0, out _, out _));
            Assert.True(stealer.TryDequeue(0, out _, out _));
            Assert.True(stealer.TryDequeue(0, out ScanMorsel stolenMorsel, out bool stolen2));
            Assert.True(stolen2);
            Assert.Equal(1, stolenMorsel.MorselId);

            var parallelStealer = new ParallelScanWorkStealer(totalRows: 250, morselSize: 25, workerCount: 4);
            int[] counts = parallelStealer.ExecuteAll((morsel, _) => morsel.RowCount);
            Assert.Equal(250, counts.Sum());
            Assert.Equal(0, parallelStealer.RemainingMorsels);
            Assert.Equal(250, parallelStealer.GetSnapshotStats().Sum(s => s.RowsProcessed));
        }

        [Fact]
        public void SpillController_WatermarkHysteresisSpillReloadAndRelease()
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new PipelineBreakerSpillCtrl(0));
            Assert.Throws<ArgumentOutOfRangeException>(() => new PipelineBreakerSpillCtrl(100, 0.5, 0.8));

            var ctrl = new PipelineBreakerSpillCtrl(memoryBudgetBytes: 100, highWatermarkRatio: 0.80, lowWatermarkRatio: 0.50);
            ctrl.RegisterPartition(0);
            ctrl.RegisterPartition(1);
            ctrl.RecordAllocation(0, 30);
            ctrl.RecordAllocation(1, 45);
            Assert.False(ctrl.EvaluateSpillNeed().ShouldSpill);

            ctrl.RecordAllocation(1, 10);
            SpillDecision decision = ctrl.EvaluateSpillNeed();
            Assert.True(decision.ShouldSpill);
            Assert.Equal(1, decision.TargetPartitionId);
            Assert.Equal(35, decision.BytesToEvict);

            byte[] chunk1 = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 };
            byte[] chunk2 = new byte[] { 11, 12, 13, 14, 15, 16, 17, 18, 19, 20 };
            ctrl.SpillPartition(1, chunk1);
            ctrl.SpillPartition(1, chunk2);
            Assert.Equal(SpillState.Spilling, ctrl.State);
            Assert.Equal(2, ctrl.SpillCount);

            Assert.True(ctrl.TryReloadPartition(1, out byte[]? reloaded1));
            Assert.Equal(chunk1, reloaded1);
            Assert.True(ctrl.TryReloadPartition(1, out byte[]? reloaded2));
            Assert.Equal(chunk2, reloaded2);
            Assert.False(ctrl.TryReloadPartition(1, out _));
            Assert.Equal(2, ctrl.ReloadCount);

            ctrl.ReleasePartition(0);
            ctrl.ReleasePartition(1);
            Assert.Equal(0, ctrl.CurrentMemoryBytes);
            Assert.Equal(0, ctrl.ActiveSpilledBytes);
            Assert.True(ctrl.PeakMemoryBytes >= 85);
        }
    }
}
