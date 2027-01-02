using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Programmability.Triggers;
using Xunit;

namespace Strata.Core.Tests.Programmability.Triggers;

public sealed class TriggerRuntimeTests
{
    [Fact]
    public void RowTransitionBuffer_RecordsInsertUpdateDelete_AndClonesMutableBytes()
    {
        var buffer = new RowTransitionBuffer("orders", columnCount: 3, maxBufferedRows: 10);
        byte[] payload = [1, 2, 3];

        RowTransitionEntry ins = buffer.RecordInsert([1, "open", payload]);
        payload[0] = 99;

        Assert.Equal(TriggerDmlOperation.Insert, ins.Operation);
        Assert.Null(ins.OldRow);
        Assert.NotNull(ins.NewRow);
        Assert.Equal(new byte[] { 1, 2, 3 }, (byte[]?)ins.NewRow![2]);
        Assert.Equal(new[] { 0, 1, 2 }, ins.ChangedColumnIndexes);

        byte[] samePayload = [1, 2, 3];
        RowTransitionEntry upd = buffer.RecordUpdate([1, "open", new byte[] { 1, 2, 3 }], [1, "paid", samePayload]);
        Assert.Equal(new[] { 1 }, upd.ChangedColumnIndexes);

        RowTransitionEntry del = buffer.RecordDelete([1, "paid", samePayload]);
        Assert.Null(del.NewRow);
        Assert.NotNull(del.OldRow);

        TransitionBufferSummary summary = buffer.BuildSummary();
        Assert.Equal("orders", summary.TableName);
        Assert.Equal(3, summary.TotalEntries);
        Assert.Equal(1, summary.InsertCount);
        Assert.Equal(1, summary.UpdateCount);
        Assert.Equal(1, summary.DeleteCount);
        Assert.Single(buffer.GetEntriesByOperation(TriggerDmlOperation.Update));
        Assert.Equal(2, buffer.GetOldRows().Count);
        Assert.Equal(2, buffer.GetNewRows().Count);
    }

    [Fact]
    public void RowTransitionBuffer_EnforcesFreezeCapacityAndSchemaErrors()
    {
        Assert.Throws<ArgumentException>(() => new RowTransitionBuffer(" ", 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RowTransitionBuffer("t", 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RowTransitionBuffer("t", 2, maxBufferedRows: 0));

        var buffer = new RowTransitionBuffer("items", columnCount: 2, maxBufferedRows: 1);
        Assert.Throws<ArgumentException>(() => buffer.RecordInsert([1]));

        buffer.RecordInsert([1, "a"]);
        Assert.Throws<InvalidOperationException>(() => buffer.RecordInsert([2, "b"]));

        buffer.Freeze();
        Assert.True(buffer.IsFrozen);
        Assert.Throws<InvalidOperationException>(() => buffer.RecordDelete([1, "a"]));

        buffer.Clear();
        Assert.False(buffer.IsFrozen);
        Assert.Equal(0, buffer.Count);
    }

    [Fact]
    public void StatementTriggerBatcher_CoalescesOrdersAndSupportsSavepoints()
    {
        var batcher = new StatementTriggerBatcher(maxBatchSize: 20);
        batcher.BeginStatement("stmt-1");
        batcher.Enqueue("trg_after_low", "orders", TriggerDmlOperation.Insert, TriggerTiming.After, priority: 10, affectedRowCount: 2);
        batcher.Enqueue("trg_after_low", "orders", TriggerDmlOperation.Insert, TriggerTiming.After, priority: 5, affectedRowCount: 3);
        batcher.Enqueue("trg_before", "orders", TriggerDmlOperation.Insert, TriggerTiming.Before, priority: 1, affectedRowCount: 1);
        batcher.Enqueue("trg_instead", "orders_view", TriggerDmlOperation.Insert, TriggerTiming.InsteadOf, priority: 2, affectedRowCount: 1);

        Assert.Equal(3, batcher.PendingCount);
        Assert.Equal(4, batcher.TotalEnqueuedCount);

        batcher.PushSavepoint("sp1");
        Assert.Equal("sp1", batcher.ActiveSavepoint);
        batcher.Enqueue("trg_sp_only", "orders", TriggerDmlOperation.Update, TriggerTiming.After, priority: 1, affectedRowCount: 4);
        int rolledBack = batcher.RollbackToSavepoint("sp1");
        Assert.Equal(1, rolledBack);
        Assert.Equal(3, batcher.PendingCount);
        batcher.ReleaseSavepoint("sp1");
        Assert.Null(batcher.ActiveSavepoint);

        IReadOnlyList<TriggerBatchItem> beforeOnly = batcher.Flush(TriggerTiming.Before);
        Assert.Single(beforeOnly);
        Assert.Equal("trg_before", beforeOnly[0].TriggerName);

        IReadOnlyList<TriggerBatchItem> remaining = batcher.Flush();
        Assert.Equal(2, remaining.Count);
        Assert.Equal("trg_instead", remaining[0].TriggerName);
        Assert.Equal("trg_after_low", remaining[1].TriggerName);
        Assert.Equal(5, remaining[1].AffectedRowCount);
        Assert.Equal(5, remaining[1].Priority);
        Assert.Equal(3, batcher.TotalFlushedCount);

        batcher.EndStatement();
        Assert.Null(batcher.ActiveStatementId);
    }

    [Fact]
    public void StatementTriggerBatcher_ValidatesErrorPaths()
    {
        var batcher = new StatementTriggerBatcher(maxBatchSize: 1);
        Assert.Throws<ArgumentOutOfRangeException>(() => new StatementTriggerBatcher(0));
        Assert.Throws<InvalidOperationException>(() => batcher.EndStatement());
        Assert.Throws<InvalidOperationException>(() => batcher.RollbackToSavepoint("missing"));
        Assert.Throws<InvalidOperationException>(() => batcher.ReleaseSavepoint("missing"));
        Assert.Throws<ArgumentOutOfRangeException>(() => batcher.Enqueue("t", "tbl", TriggerDmlOperation.Insert, TriggerTiming.After, affectedRowCount: -1));

        batcher.Enqueue("t1", "tbl", TriggerDmlOperation.Insert, TriggerTiming.After);
        Assert.Throws<InvalidOperationException>(() => batcher.Enqueue("t2", "tbl", TriggerDmlOperation.Insert, TriggerTiming.After));

        batcher.PushSavepoint("sp1");
        Assert.Throws<InvalidOperationException>(() => batcher.PushSavepoint("SP1"));
        Assert.Single(batcher.PeekPending("TBL"));
        batcher.Clear();
        Assert.Equal(0, batcher.PendingCount);
    }

    [Fact]
    public void RecursiveTriggerDepthGuard_EnforcesDepthSelfAndIndirectCycles()
    {
        var guard = new RecursiveTriggerDepthGuard(maxDepth: 2, allowSelfRecursion: false, allowIndirectCycles: false);
        using (IDisposable first = guard.Enter("trg_a", "tbl_a", TriggerDmlOperation.Insert))
        {
            Assert.Equal(1, guard.CurrentDepth);
            Assert.True(guard.IsTriggerActive("TRG_A", "TBL_A"));
            Assert.False(guard.CanEnter("trg_a", "tbl_a", out string? selfReason));
            Assert.NotNull(selfReason);

            TriggerRecursionException selfEx = Assert.Throws<TriggerRecursionException>(
                () => guard.Enter("trg_a", "tbl_a", TriggerDmlOperation.Update));
            Assert.Contains("tbl_a.trg_a -> tbl_a.trg_a", selfEx.CyclePath);

            using (IDisposable second = guard.Enter("trg_b", "tbl_b", TriggerDmlOperation.Update))
            {
                Assert.Equal(2, guard.CurrentDepth);
                Assert.Equal(2, guard.PeakDepth);
                Assert.Equal("tbl_a.trg_a -> tbl_b.trg_b", guard.FormatCallPath());

                TriggerRecursionException depthEx = Assert.Throws<TriggerRecursionException>(
                    () => guard.Enter("trg_c", "tbl_c", TriggerDmlOperation.Delete));
                Assert.Equal(2, depthEx.MaxDepth);
            }

            Assert.Equal(1, guard.CurrentDepth);
        }

        Assert.Equal(0, guard.CurrentDepth);
        Assert.Equal(2, guard.TotalEntries);
        Assert.Equal(2, guard.RejectedEntries);
        Assert.Equal(string.Empty, guard.FormatCallPath());

        var indirectGuard = new RecursiveTriggerDepthGuard(maxDepth: 5, allowSelfRecursion: true, allowIndirectCycles: false);
        using (indirectGuard.Enter("trg_a", "tbl_a", TriggerDmlOperation.Insert))
        using (indirectGuard.Enter("trg_b", "tbl_b", TriggerDmlOperation.Insert))
        {
            Assert.Throws<TriggerRecursionException>(() => indirectGuard.Enter("trg_a", "tbl_a", TriggerDmlOperation.Insert));
        }
    }

    [Fact]
    public void RecursiveTriggerDepthGuard_HandlesOutOfOrderDisposeAndReset()
    {
        var guard = new RecursiveTriggerDepthGuard(maxDepth: 4);
        IDisposable outer = guard.Enter("outer", "t", TriggerDmlOperation.Insert);
        IDisposable inner = guard.Enter("inner", "t", TriggerDmlOperation.Update);

        Assert.Throws<InvalidOperationException>(() => outer.Dispose());
        Assert.Throws<InvalidOperationException>(() => guard.Reset(force: false));

        inner.Dispose();
        inner.Dispose();
        Assert.Equal(1, guard.CurrentDepth);

        guard.Reset(force: true);
        Assert.Equal(0, guard.CurrentDepth);
    }

    [Fact]
    public void TransitionTableAdapter_ProjectsFiltersIndexesAndDetectsChangedColumns()
    {
        var buffer = new RowTransitionBuffer("accounts", columnCount: 3);
        buffer.RecordInsert([1, "checking", 100m]);
        buffer.RecordUpdate([2, "savings", 200m], [2, "savings", 250m]);
        buffer.RecordUpdate([3, "checking", 300m], [3, "gold", 300m]);
        buffer.RecordDelete([4, "closed", 0m]);

        var oldAdapter = new TransitionTableAdapter(buffer, ["id", "tier", "balance"], TransitionTableKind.OldTable);
        var newAdapter = new TransitionTableAdapter(buffer, ["id", "tier", "balance"], TransitionTableKind.NewTable);

        Assert.Equal(3, oldAdapter.RowCount);
        Assert.Equal(3, newAdapter.RowCount);
        Assert.True(newAdapter.HasColumn("BALANCE"));
        Assert.Equal(2, newAdapter.GetColumnOrdinal("balance"));

        IReadOnlyList<TransitionTableRow> balanceChanged = newAdapter.FindChangedRows("balance");
        Assert.Single(balanceChanged);
        Assert.Equal(2, balanceChanged[0].GetTyped<int>("id"));
        Assert.Equal(250m, balanceChanged[0].GetTyped<decimal>("balance"));

        IReadOnlyList<IReadOnlyDictionary<string, object?>> projected = newAdapter.Project("id", "tier");
        Assert.Equal(3, projected.Count);
        Assert.Equal("gold", projected[2]["tier"]);

        IReadOnlyDictionary<object, TransitionTableRow> index = newAdapter.BuildIndex("id");
        Assert.Equal("checking", index[1]["tier"]);

        IReadOnlyDictionary<object, IReadOnlyList<TransitionTableRow>> lookup = newAdapter.BuildLookup("tier");
        Assert.Single(lookup["gold"]);

        Assert.Equal(3, newAdapter.Filter(r => r.GetTyped<int>("id") >= 1).Count);
        Assert.Equal(3, newAdapter.GetColumnValues("id").Count);
    }

    [Fact]
    public void TransitionTableAdapter_RejectsInvalidSchemaAndDuplicateKeys()
    {
        var buffer = new RowTransitionBuffer("dup", columnCount: 2);
        buffer.RecordInsert([1, "a"]);
        buffer.RecordInsert([1, "b"]);

        Assert.Throws<ArgumentException>(() => new TransitionTableAdapter(buffer, ["only_one"], TransitionTableKind.NewTable));
        Assert.Throws<ArgumentException>(() => new TransitionTableAdapter(buffer, ["id", "ID"], TransitionTableKind.NewTable));
        Assert.Throws<ArgumentException>(() => new TransitionTableAdapter(buffer, ["id", " "], TransitionTableKind.NewTable));

        var adapter = new TransitionTableAdapter(buffer, ["id", "label"], TransitionTableKind.NewTable);
        Assert.Throws<InvalidOperationException>(() => adapter.BuildIndex("id"));
        Assert.Throws<KeyNotFoundException>(() => adapter.GetColumnOrdinal("missing"));
        Assert.Throws<ArgumentException>(() => adapter.Project());
        Assert.Throws<ArgumentException>(() => adapter.FindChangedRows());
    }

    [Fact]
    public void TriggerExecutionLog_SupportsRingEvictionQueryAndP95Stats()
    {
        var log = new TriggerExecutionLog(maxEntries: 5);
        DateTimeOffset t0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        log.RecordSuccess("trg_a", "orders", TriggerDmlOperation.Insert, TriggerTiming.After, 1, 10, 10.0, "c1");
        log.RecordSuccess("trg_a", "orders", TriggerDmlOperation.Insert, TriggerTiming.After, 1, 5, 20.0, "c1");
        log.RecordSuccess("trg_a", "orders", TriggerDmlOperation.Insert, TriggerTiming.After, 1, 15, 30.0, "c2");
        log.RecordFailure("trg_a", "orders", TriggerDmlOperation.Update, TriggerTiming.After, 2, 40.0, "boom", "c2");
        log.RecordAborted("trg_b", "items", TriggerDmlOperation.Delete, TriggerTiming.Before, 3, "max depth", "c3");
        log.Record("trg_a", "orders", TriggerDmlOperation.Insert, TriggerTiming.After, TriggerExecutionStatus.Succeeded, 1, 20, 100.0, "c3", timestamp: t0);

        Assert.Equal(5, log.Count);
        Assert.Equal(6, log.TotalRecordedCount);
        Assert.Equal(1, log.EvictedCount);

        IReadOnlyList<TriggerExecutionEntry> failures = log.GetRecentFailures(10);
        Assert.Equal(2, failures.Count);
        Assert.Equal("trg_b", failures[0].TriggerName);
        Assert.Equal("trg_a", failures[1].TriggerName);

        IReadOnlyList<TriggerExecutionEntry> filtered = log.Query(
            triggerName: "trg_a",
            minDurationMs: 30.0,
            correlationId: "c2");
        Assert.Equal(2, filtered.Count);

        TriggerExecutionStats? statsA = log.GetStats("trg_a");
        Assert.NotNull(statsA);
        Assert.Equal(4, statsA!.TotalExecutions);
        Assert.Equal(3, statsA.SucceededCount);
        Assert.Equal(1, statsA.FailedCount);
        Assert.Equal(40, statsA.TotalAffectedRows);
        Assert.Equal(100.0, statsA.MaxDurationMs);
        Assert.Equal(100.0, statsA.P95DurationMs);

        Assert.Equal(2, log.GetAllStats().Count);
        Assert.Null(log.GetStats("nonexistent"));
        log.Clear();
        Assert.Equal(0, log.Count);
    }
}
