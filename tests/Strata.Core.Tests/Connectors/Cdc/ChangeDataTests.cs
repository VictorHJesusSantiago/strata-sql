using System;
using System.Collections.Generic;
using System.IO;
using Strata.Core.Connectors.Cdc;
using Xunit;

namespace Strata.Core.Tests.Connectors.Cdc;

public sealed class ChangeDataTests
{
    [Fact]
    public void LogicalDecodingEmitter_CommitsFiltersPollsAndComputesDiff()
    {
        var emitter = new LogicalDecodingEmitter();
        emitter.RegisterTableFilter("public", "orders", new[] { "id" });
        emitter.CreateSlot("slot_orders");

        long tx1 = emitter.BeginTransaction();
        var afterInsert = new Dictionary<string, object?> { ["id"] = 1, ["status"] = "open", ["total"] = 42.5m };
        emitter.EmitInsert(tx1, "public", "orders", afterInsert);
        emitter.EmitInsert(tx1, "public", "ignored", new Dictionary<string, object?> { ["id"] = 99 });
        afterInsert["status"] = "mutated";
        long commit1 = emitter.CommitTransaction(tx1);

        long tx2 = emitter.BeginTransaction();
        emitter.EmitInsert(tx2, "public", "orders", new Dictionary<string, object?> { ["id"] = 2, ["status"] = "draft" });
        Assert.True(emitter.RollbackTransaction(tx2));

        long tx3 = emitter.BeginTransaction();
        emitter.EmitUpdate(
            tx3,
            "public",
            "orders",
            new Dictionary<string, object?> { ["id"] = 1, ["status"] = "open", ["total"] = 42.5m },
            new Dictionary<string, object?> { ["id"] = 1, ["status"] = "paid", ["total"] = 42.5m });
        emitter.CommitTransaction(tx3);

        IReadOnlyList<LogicalDecodingRecord> records = emitter.Poll("slot_orders", 10);
        Assert.Equal(2, records.Count);
        Assert.Equal("open", records[0].After?["status"]);
        Assert.Equal(new[] { "status" }, LogicalDecodingEmitter.ComputeChangedColumns(records[1]));

        emitter.AdvanceSlot("slot_orders", commit1);
        Assert.Single(emitter.Poll("slot_orders", 10));
        Assert.Throws<InvalidOperationException>(() => emitter.AdvanceSlot("slot_orders", 1));
        Assert.Throws<InvalidOperationException>(() => emitter.EmitTruncate(9999, "public", "orders"));
        Assert.Throws<KeyNotFoundException>(() => emitter.GetSlotState("missing"));
        Assert.True(emitter.DropSlot("slot_orders"));
    }

    [Fact]
    public void DebeziumStyleEnvelopeFormatter_FormatsRedactsAndRoundTripsJson()
    {
        var formatter = new DebeziumStyleEnvelopeFormatter("strata", "prod-cdc", "appdb");
        formatter.AddRedactedColumn("ssn");
        var timestamp = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var record = new LogicalDecodingRecord(
            500,
            7,
            "public",
            "customers",
            LogicalChangeOperation.Insert,
            null,
            new Dictionary<string, object?>
            {
                ["id"] = 10,
                ["name"] = "Ada",
                ["ssn"] = "123-45-6789",
                ["created_at"] = timestamp
            },
            timestamp,
            new[] { "id" });

        string json = formatter.FormatToJson(record);
        DebeziumEnvelope parsed = DebeziumStyleEnvelopeFormatter.ParseEnvelopeJson(json);
        Assert.Equal("c", parsed.Op);
        Assert.Equal("customers", parsed.Source.Table);
        Assert.Equal(500L, parsed.Source.Lsn);
        Assert.Equal("***REDACTED***", parsed.After?["ssn"]);
        Assert.Equal("{\"id\":10}", formatter.BuildRecordKeyJson(record));

        string wrapped = formatter.FormatWithSchemaJson(record, new Dictionary<string, string> { ["id"] = "int32" });
        DebeziumEnvelope unwrapped = DebeziumStyleEnvelopeFormatter.ParseEnvelopeJson(wrapped);
        Assert.Equal("Ada", unwrapped.After?["name"]);

        Assert.Throws<FormatException>(() => DebeziumStyleEnvelopeFormatter.ParseEnvelopeJson("{\"ts_ms\":1}"));
        Assert.True(formatter.RemoveRedactedColumn("ssn"));
    }

    [Fact]
    public void CdcOffsetCheckpointStore_EnforcesMonotonicityCasAndPersistence()
    {
        var store = new CdcOffsetCheckpointStore(maxHistoryPerPartition: 2);
        var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

        CdcCheckpointEntry first = store.Commit("pg-cdc", "p0", 100, 1, 5, updatedAtUtc: now);
        Assert.True(CdcOffsetCheckpointStore.VerifyIntegrity(first));
        Assert.Throws<InvalidOperationException>(() => store.Commit("pg-cdc", "p0", 90, 2));

        Assert.True(store.CompareAndSwap("pg-cdc", "p0", 1, 110, 2));
        Assert.False(store.CompareAndSwap("pg-cdc", "p0", 1, 120, 3));
        Assert.Equal(2, store.GetHistory("pg-cdc", "p0").Count);

        store.Commit("pg-cdc", "p0", 130, 4, 1, updatedAtUtc: now.AddMinutes(1));
        Assert.Equal(2, store.GetHistory("pg-cdc", "p0").Count);

        string tempFile = Path.Combine(Path.GetTempPath(), $"strata_cdc_{Guid.NewGuid():N}.json");
        try
        {
            store.SaveToFile(tempFile);
            var reloaded = new CdcOffsetCheckpointStore();
            Assert.Equal(1, reloaded.LoadFromFile(tempFile));
            Assert.True(reloaded.VerifyAll());
            Assert.Equal(130L, reloaded.GetCheckpoint("pg-cdc", "p0").CommittedLsn);

            File.WriteAllText(tempFile, File.ReadAllText(tempFile).Replace("130", "999", StringComparison.Ordinal));
            Assert.Throws<InvalidDataException>(() => reloaded.LoadFromFile(tempFile));
        }
        finally
        {
            if (File.Exists(tempFile))
            {
                File.Delete(tempFile);
            }
        }

        Assert.Equal(1, store.PruneStale(TimeSpan.FromSeconds(10), now.AddMinutes(5)));
        Assert.Empty(store.ListCheckpoints("pg-cdc"));
    }

    [Fact]
    public void OutboxEventDispatcher_PreservesAggregateOrderRetriesAndDeadLetters()
    {
        var dispatcher = new OutboxEventDispatcher(
            maxAttempts: 2,
            baseBackoff: TimeSpan.FromSeconds(5),
            maxBackoff: TimeSpan.FromSeconds(30));
        var t0 = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        Guid fixedId = Guid.NewGuid();

        OutboxMessage m1 = dispatcher.Enqueue("Order", "ord-1", "Created", "{\"id\":1}", messageId: fixedId, createdAtUtc: t0);
        OutboxMessage dup = dispatcher.Enqueue("Order", "ord-1", "Created", "{\"id\":1}", messageId: fixedId, createdAtUtc: t0);
        Assert.Equal(m1.Id, dup.Id);

        OutboxMessage m2 = dispatcher.Enqueue("Order", "ord-1", "Paid", "{\"id\":1}", createdAtUtc: t0);
        OutboxMessage m3 = dispatcher.Enqueue("User", "usr-1", "Updated", "{\"id\":9}", createdAtUtc: t0);

        var attemptedIds = new List<Guid>();
        OutboxDispatchResult r1 = dispatcher.DispatchBatch(msg =>
        {
            attemptedIds.Add(msg.Id);
            return msg.Id == m3.Id;
        }, 10, t0);

        Assert.Equal(new[] { m1.Id, m3.Id }, attemptedIds);
        Assert.Equal(1, r1.Dispatched);
        Assert.Equal(1, r1.Retried);

        OutboxDispatchResult r2 = dispatcher.DispatchBatch(_ => false, 10, t0.AddSeconds(1));
        Assert.Equal(0, r2.Attempted);

        OutboxDispatchResult r3 = dispatcher.DispatchBatch(_ => throw new InvalidOperationException("broker down"), 10, t0.AddSeconds(10));
        Assert.Equal(1, r3.DeadLettered);
        Assert.Equal(OutboxMessageStatus.DeadLettered, dispatcher.GetMessage(m1.Id).Status);

        Assert.True(dispatcher.RequeueDeadLetter(m1.Id, t0.AddSeconds(20)));
        OutboxDispatchResult r4 = dispatcher.DispatchBatch(_ => true, 10, t0.AddSeconds(20));
        Assert.Equal(new[] { m1.Id }, r4.DispatchedIds);
        Assert.Equal(OutboxMessageStatus.Pending, dispatcher.GetMessage(m2.Id).Status);
        Assert.Equal(2, dispatcher.PurgeDispatched(t0.AddSeconds(20)));
    }

    [Fact]
    public void IdempotentSinkApplier_DeduplicatesRejectsStaleAndHandlesTruncate()
    {
        var applier = new IdempotentSinkApplier(maxDedupWindowSize: 2);
        var source = new DebeziumSourceMetadata("strata", "cdc", 1000, "db", "public", "items", 1, 100, "false");
        var insert = new DebeziumEnvelope("c", null, new Dictionary<string, object?> { ["id"] = 1, ["qty"] = 5 }, source, 1000, null);
        var stale = new DebeziumEnvelope("u", null, new Dictionary<string, object?> { ["id"] = 1, ["qty"] = 1 }, source with { Lsn = 90 }, 999, null);
        var delete = new DebeziumEnvelope("d", new Dictionary<string, object?> { ["id"] = 1 }, null, source with { Lsn = 110 }, 1100, null);
        var bad = new DebeziumEnvelope("c", null, new Dictionary<string, object?> { ["qty"] = 2 }, source with { Lsn = 120 }, 1200, null);

        var batch = new[]
        {
            ("ev-1", insert),
            ("ev-1", insert),
            ("ev-2", stale),
            ("ev-3", bad),
            ("ev-4", delete)
        };

        (SinkApplySummary summary, _) = applier.ApplyBatch(batch, tombstoneOnDelete: true);
        Assert.Equal(5, summary.Total);
        Assert.Equal(2, summary.Applied);
        Assert.Equal(1, summary.SkippedDuplicate);
        Assert.Equal(1, summary.SkippedStale);
        Assert.Equal(1, summary.Failed);
        Assert.Equal(2, applier.GetDedupWindowCount());

        Assert.True(applier.TryGetRow("public", "items", "1", out IReadOnlyDictionary<string, object?>? row));
        Assert.Null(row);

        var truncate = new DebeziumEnvelope("t", null, null, source with { Lsn = 130 }, 1300, null);
        Assert.Equal(SinkApplyOutcome.Applied, applier.ApplyEnvelope("ev-5", truncate).Outcome);
        Assert.Empty(applier.SnapshotTable("public", "items"));
        Assert.Equal(3L, applier.GetAppliedCount());
    }
}
