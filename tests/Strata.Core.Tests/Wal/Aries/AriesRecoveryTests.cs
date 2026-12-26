using System;
using System.Collections.Generic;
using Strata.Core.Storage;
using Strata.Core.Wal.Aries;
using Xunit;

namespace Strata.Core.Tests.Wal.Aries;

public sealed class AriesRecoveryTests
{
    [Fact]
    public void DirtyPageTableBuilder_PreservesRecLsnHandlesFlushesAndEvaluatesNeedsRedo()
    {
        DirtyPageTableBuilder dpt = new();
        PageId p1 = new(1);
        PageId p2 = new(2);
        PageId p3 = new(3);

        Assert.False(dpt.ObserveLogRecord(AriesLogRecord.Begin(1L, 10L)));
        Assert.True(dpt.ObserveLogRecord(AriesLogRecord.Update(2L, 10L, 1L, p1, 0, new byte[] { 0 }, new byte[] { 1 })));
        Assert.True(dpt.ObserveLogRecord(AriesLogRecord.Update(8L, 10L, 2L, p1, 4, new byte[] { 0 }, new byte[] { 2 })));
        Assert.True(dpt.ObserveLogRecord(AriesLogRecord.Insert(5L, 11L, 0L, p2, 0, new byte[] { 9 })));

        Assert.Equal(2, dpt.Count);
        Assert.Equal(2L, dpt.GetRedoStartLsn());

        Assert.True(dpt.TryGetEntry(p1, out AriesDirtyPageEntry? p1Entry));
        Assert.NotNull(p1Entry);
        Assert.Equal(2L, p1Entry.RecLsn);
        Assert.Equal(8L, p1Entry.LastUpdateLsn);
        Assert.Equal(2, p1Entry.MutationCount);

        Assert.True(dpt.NeedsRedo(p1, recordLsn: 6L, diskPageLsn: 3L));
        Assert.False(dpt.NeedsRedo(p1, recordLsn: 6L, diskPageLsn: 6L));
        Assert.False(dpt.NeedsRedo(p3, recordLsn: 6L, diskPageLsn: 0L));

        Assert.False(dpt.MarkPageFlushed(p1, flushedThroughPageLsn: 4L));
        Assert.True(dpt.TryGetRecLsn(p1, out long tightenedRecLsn));
        Assert.Equal(5L, tightenedRecLsn);
        Assert.False(dpt.NeedsRedo(p1, recordLsn: 3L, diskPageLsn: 0L));

        Assert.True(dpt.MarkPageFlushed(p1, flushedThroughPageLsn: 8L));
        Assert.False(dpt.ContainsPage(p1));
        Assert.Equal(5L, dpt.GetRedoStartLsn());

        Dictionary<int, long> diskLsns = new() { [2] = 5L };
        Assert.Equal(1, dpt.PruneByDiskPageLsns(diskLsns));
        Assert.Null(dpt.GetRedoStartLsn());

        dpt.SeedFromCheckpoint(new[]
        {
            new AriesDirtyPageEntry(p2, 20L, 25L, 2),
            new AriesDirtyPageEntry(p1, 10L, 15L, 1)
        });
        IReadOnlyList<AriesDirtyPageEntry> snapshot = dpt.BuildSnapshot();
        Assert.Equal(2, snapshot.Count);
        Assert.Equal(p1, snapshot[0].PageId);
        Assert.Equal(p2, snapshot[1].PageId);
        Assert.Single(dpt.GetPagesModifiedInLsnRange(12L, 18L));

        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = dpt.NeedsRedo(PageId.Invalid, 1L, 0L); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = dpt.NeedsRedo(p1, 0L, 0L); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = dpt.MarkPageFlushed(p1, -1L); });
        Assert.Throws<StrataStorageException>(() => dpt.SeedFromCheckpoint(new[]
        {
            new AriesDirtyPageEntry(p1, 10L, 10L, 1),
            new AriesDirtyPageEntry(p1, 12L, 12L, 1)
        }));
    }

    [Fact]
    public void TransactionTableSnapshot_TracksStatesMergesCheckpointAndRejectsInvalidTransitions()
    {
        TransactionTableSnapshot att = new();
        Assert.Null(att.GetEarliestActiveLsn());
        Assert.Null(att.GetMaxUndoNextLsn());

        att.ObserveBatch(new[]
        {
            AriesLogRecord.Begin(1L, 100L),
            AriesLogRecord.Update(2L, 100L, 1L, new PageId(1), 0, new byte[] { 1 }, new byte[] { 2 }),
            AriesLogRecord.Begin(3L, 200L),
            AriesLogRecord.Insert(4L, 200L, 3L, new PageId(2), 0, new byte[] { 7 }),
            AriesLogRecord.Commit(5L, 200L, 4L),
            AriesLogRecord.Begin(6L, 300L),
            AriesLogRecord.Delete(7L, 300L, 6L, new PageId(3), 0, new byte[] { 8 }),
            AriesLogRecord.Abort(8L, 300L, 7L),
            AriesLogRecord.CreateClr(9L, 300L, 8L, new PageId(3), 0, 6L, new byte[] { 8 })
        });

        Assert.Equal(3, att.Count);
        Assert.Equal((1, 1, 1), att.CountByStatus());
        Assert.Equal(1L, att.GetEarliestActiveLsn());
        Assert.Equal(6L, att.GetMaxUndoNextLsn());

        IReadOnlyList<AriesTransactionEntry> losers = att.GetLoserTransactions();
        Assert.Equal(2, losers.Count);
        Assert.Equal(300L, losers[0].TransactionId);
        Assert.Equal(100L, losers[1].TransactionId);
        IReadOnlyList<AriesTransactionEntry> winnersWithoutEnd = att.GetCommittingWithoutEndTransactions();
        Assert.Single(winnersWithoutEnd);
        Assert.Equal(200L, winnersWithoutEnd[0].TransactionId);

        att.MergeCheckpointSnapshot(new[]
        {
            new AriesTransactionEntry(100L, AriesTransactionStatus.Running, 1L, 1L, 0L, 0),
            new AriesTransactionEntry(400L, AriesTransactionStatus.Running, 1L, 1L, 1L, 1)
        });
        Assert.Equal(4, att.Count);
        Assert.True(att.TryGetTransaction(100L, out AriesTransactionEntry? tx100));
        Assert.NotNull(tx100);
        Assert.Equal(2L, tx100.LastLsn);

        Assert.True(att.ObserveLogRecord(AriesLogRecord.End(10L, 200L, 5L)));
        Assert.Equal(1, att.CompletedTransactionCount);
        Assert.False(att.ContainsTransaction(200L));

        TransactionTableSnapshot copy = att.CreateDeepCopy();
        copy.Clear();
        Assert.Equal(0, copy.Count);
        Assert.Equal(3, att.Count);

        Assert.Throws<StrataStorageException>(() => att.ObserveLogRecord(AriesLogRecord.Begin(11L, 100L)));
        Assert.Throws<StrataStorageException>(() => att.ObserveLogRecord(AriesLogRecord.Commit(12L, 300L, 9L)));
        att.ObserveLogRecord(AriesLogRecord.Begin(13L, 500L));
        att.ObserveLogRecord(AriesLogRecord.Commit(14L, 500L, 13L));
        Assert.Throws<StrataStorageException>(() =>
            att.ObserveLogRecord(AriesLogRecord.Update(15L, 500L, 14L, new PageId(1), 0, new byte[] { 1 }, new byte[] { 2 })));
    }

    [Fact]
    public void FuzzyCheckpointWriter_SerializesPayloadComputesFloorAndSkipsIncompleteCheckpoint()
    {
        TransactionTableSnapshot att = new();
        att.ObserveLogRecord(AriesLogRecord.Begin(10L, 1L));
        att.ObserveLogRecord(AriesLogRecord.Update(12L, 1L, 10L, new PageId(4), 0, new byte[] { 1 }, new byte[] { 2 }));

        DirtyPageTableBuilder dpt = new();
        dpt.ObserveLogRecord(AriesLogRecord.Update(12L, 1L, 10L, new PageId(4), 0, new byte[] { 1 }, new byte[] { 2 }));
        dpt.ObserveLogRecord(AriesLogRecord.Update(14L, 1L, 12L, new PageId(5), 0, new byte[] { 3 }, new byte[] { 4 }));

        FuzzyCheckpointWriter writer = new();
        FuzzyCheckpointPair pair = writer.WriteFullFuzzyCheckpoint(
            beginCheckpointLsn: 15L,
            endCheckpointLsn: 18L,
            att,
            dpt,
            new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero));

        Assert.False(writer.HasPendingCheckpoint);
        Assert.Equal(10L, pair.Payload.SafeTruncationLsn);
        Assert.True(writer.CanSafelyTruncateThrough(9L));
        Assert.False(writer.CanSafelyTruncateThrough(10L));
        Assert.NotNull(writer.MasterRecord);
        Assert.Equal(18L, writer.MasterRecord.LastEndCheckpointLsn);

        FuzzyCheckpointPayload decoded = FuzzyCheckpointWriter.DeserializePayload(pair.EndRecord.AfterImage);
        Assert.Equal(pair.Payload.BeginCheckpointLsn, decoded.BeginCheckpointLsn);
        Assert.Equal(pair.Payload.EndCheckpointLsn, decoded.EndCheckpointLsn);
        Assert.Single(decoded.ActiveTransactions);
        Assert.Equal(2, decoded.DirtyPages.Count);

        byte[] corrupted = (byte[])pair.EndRecord.AfterImage.Clone();
        corrupted[^1] ^= 0xFF;
        Assert.Throws<StrataStorageException>(() => FuzzyCheckpointWriter.DeserializePayload(corrupted));
        Assert.Throws<StrataStorageException>(() => FuzzyCheckpointWriter.DeserializePayload(corrupted.AsSpan(0, 12)));

        List<AriesLogRecord> wal = new()
        {
            AriesLogRecord.Begin(10L, 1L),
            pair.BeginRecord,
            pair.EndRecord,
            AriesLogRecord.BeginCheckpoint(25L)
        };
        FuzzyCheckpointPair? found = writer.FindLatestCompleteCheckpoint(wal);
        Assert.NotNull(found);
        Assert.Equal(15L, found.BeginRecord.Lsn);
        Assert.Equal(18L, found.EndRecord.Lsn);

        Assert.Throws<StrataStorageException>(() => writer.EndFuzzyCheckpoint(30L, att, dpt));
        writer.BeginFuzzyCheckpoint(20L);
        Assert.Throws<StrataStorageException>(() => writer.BeginFuzzyCheckpoint(21L));
        Assert.Throws<ArgumentOutOfRangeException>(() => writer.EndFuzzyCheckpoint(20L, att, dpt));
        Assert.True(writer.CancelPendingCheckpoint());
        Assert.False(writer.CancelPendingCheckpoint());
    }

    [Fact]
    public void CompensationLogWriter_FollowsClrUndoNextLsnValidatesChainsAndRejectsInvalidOps()
    {
        CompensationLogWriter clrWriter = new();
        AriesLogRecord r1 = AriesLogRecord.Begin(1L, 7L);
        AriesLogRecord r2 = AriesLogRecord.Update(2L, 7L, 1L, new PageId(1), 0, new byte[] { 10, 11 }, new byte[] { 20, 21 });
        AriesLogRecord r3 = AriesLogRecord.Update(3L, 7L, 2L, new PageId(1), 8, new byte[] { 30, 31 }, new byte[] { 40, 41 });
        AriesLogRecord r4Clr = AriesLogRecord.CreateClr(4L, 7L, 3L, new PageId(1), 8, 2L, new byte[] { 30, 31 });

        Dictionary<long, AriesLogRecord> logByLsn = new()
        {
            [1L] = r1,
            [2L] = r2,
            [3L] = r3,
            [4L] = r4Clr
        };

        UndoChainValidationResult valid = clrWriter.ValidateUndoChain(7L, 4L, logByLsn);
        Assert.True(valid.IsValid);
        Assert.Equal(1, valid.ClrSkipsEncountered);

        IReadOnlyList<AriesLogRecord> planned = clrWriter.PlanReverseUndoChain(7L, 4L, logByLsn);
        Assert.Single(planned);
        Assert.Equal(2L, planned[0].Lsn);

        long nextLsn = 5L;
        TransactionRollbackOutput output = clrWriter.RollbackTransaction(
            7L,
            startUndoLsn: 4L,
            initialTransactionLastLsn: 4L,
            () => nextLsn++,
            logByLsn);

        Assert.Equal(1, output.OperationsUndone);
        Assert.Equal(1, output.ClrSkipsFollowed);
        Assert.Equal(2, output.GeneratedRecords.Count);
        Assert.Equal(AriesLogRecordType.Clr, output.GeneratedRecords[0].Type);
        Assert.Equal(new byte[] { 10, 11 }, output.GeneratedRecords[0].AfterImage);
        Assert.Equal(AriesLogRecordType.End, output.GeneratedRecords[1].Type);
        Assert.Equal(6L, output.FinalTransactionLsn);

        Assert.Throws<StrataStorageException>(() => clrWriter.CreateCompensationRecord(10L, 4L, r4Clr));
        Assert.Throws<StrataStorageException>(() => clrWriter.CreateCompensationRecord(10L, 4L, r1));
        Assert.Throws<ArgumentOutOfRangeException>(() => clrWriter.CreateCompensationRecord(2L, 1L, r2));

        Dictionary<long, AriesLogRecord> missingLinkLog = new()
        {
            [2L] = AriesLogRecord.Update(2L, 7L, 1L, new PageId(1), 0, new byte[] { 1 }, new byte[] { 2 })
        };
        UndoChainValidationResult missingPtr = clrWriter.ValidateUndoChain(7L, 2L, missingLinkLog);
        Assert.False(missingPtr.IsValid);

        Dictionary<long, AriesLogRecord> cyclicLog = new()
        {
            [2L] = new AriesLogRecord(2L, 7L, 3L, AriesLogRecordType.Update, new PageId(1), 0, 0L, new byte[] { 1 }, new byte[] { 2 }),
            [3L] = new AriesLogRecord(3L, 7L, 2L, AriesLogRecordType.Update, new PageId(1), 4, 0L, new byte[] { 3 }, new byte[] { 4 })
        };
        UndoChainValidationResult cycleResult = clrWriter.ValidateUndoChain(7L, 3L, cyclicLog);
        Assert.False(cycleResult.IsValid);
    }

    [Fact]
    public void AriesThreePhaseEngine_HandlesStealNoForceAndFuzzyCheckpointWithoutZombieTx()
    {
        AriesThreePhaseEngine engine = new();
        PageId pageSteal = new(1);
        PageId pageNoForce = new(2);
        PageId pageAlreadyFlushed = new(3);

        TransactionTableSnapshot liveAtt = new();
        DirtyPageTableBuilder liveDpt = new();

        List<AriesLogRecord> wal = new();
        AriesLogRecord tx1Begin = AriesLogRecord.Begin(1L, 1L);
        AriesLogRecord tx1Write = AriesLogRecord.Update(2L, 1L, 1L, pageAlreadyFlushed, 0, new byte[] { 0, 0 }, new byte[] { 55, 66 });
        wal.Add(tx1Begin);
        wal.Add(tx1Write);
        liveAtt.ObserveLogRecord(tx1Begin);
        liveAtt.ObserveLogRecord(tx1Write);
        liveDpt.ObserveLogRecord(tx1Write);

        AriesLogRecord ckptBegin = engine.CheckpointWriter.BeginFuzzyCheckpoint(3L);
        wal.Add(ckptBegin);

        AriesLogRecord tx2Begin = AriesLogRecord.Begin(4L, 2L);
        AriesLogRecord tx2Write = AriesLogRecord.Update(5L, 2L, 4L, pageNoForce, 0, new byte[] { 0, 0 }, new byte[] { 77, 88 });
        AriesLogRecord tx1Commit = AriesLogRecord.Commit(6L, 1L, 2L);
        AriesLogRecord tx1End = AriesLogRecord.End(7L, 1L, 6L);

        (AriesLogRecord ckptEnd, _) = engine.CheckpointWriter.EndFuzzyCheckpoint(8L, liveAtt, liveDpt);

        AriesLogRecord tx2Commit = AriesLogRecord.Commit(9L, 2L, 5L);
        AriesLogRecord tx3Begin = AriesLogRecord.Begin(10L, 3L);
        AriesLogRecord tx3StealWrite = AriesLogRecord.Update(11L, 3L, 10L, pageSteal, 0, new byte[] { 10, 20 }, new byte[] { 99, 100 });

        wal.AddRange(new[] { tx2Begin, tx2Write, tx1Commit, tx1End, ckptEnd, tx2Commit, tx3Begin, tx3StealWrite });

        AriesPageStore pageStore = new(pageSize: 128);
        pageStore.SeedPage(pageSteal, pageLsn: 11L, new byte[] { 99, 100 });
        pageStore.SeedPage(pageNoForce, pageLsn: 0L, new byte[] { 0, 0 });
        pageStore.SeedPage(pageAlreadyFlushed, pageLsn: 2L, new byte[] { 55, 66 });

        AriesRecoveryReport report = engine.Recover(wal, pageStore);

        Assert.Equal(3L, report.Analysis.AnalysisStartLsn);
        Assert.Equal(2L, report.Analysis.RedoStartLsn);
        Assert.DoesNotContain(report.Analysis.ActiveTransactions, tx => tx.TransactionId == 1L);
        Assert.Single(report.Analysis.LoserTransactions);
        Assert.Equal(3L, report.Analysis.LoserTransactions[0].TransactionId);
        Assert.Single(report.Analysis.CommittingWithoutEnd);
        Assert.Equal(2L, report.Analysis.CommittingWithoutEnd[0].TransactionId);

        Assert.Equal(1, report.Redo.OperationsRedone);
        Assert.Equal(2, report.Redo.SkippedAlreadyAppliedOnPage);

        Assert.Equal(1, report.Undo.LoserTransactionsUndone);
        Assert.Equal(1, report.Undo.OperationsUndone);
        Assert.Equal(1, report.Undo.ClrRecordsWritten);
        Assert.Equal(2, report.Undo.EndRecordsWritten);

        Assert.Equal(new byte[] { 10, 20 }, pageStore.ReadSlice(pageSteal, 0, 2));
        Assert.Equal(new byte[] { 77, 88 }, pageStore.ReadSlice(pageNoForce, 0, 2));
        Assert.Equal(new byte[] { 55, 66 }, pageStore.ReadSlice(pageAlreadyFlushed, 0, 2));
        Assert.True(pageStore.GetPageLsn(pageSteal) > 11L);
    }

    [Fact]
    public void AriesThreePhaseEngine_CrashDuringUndoResumesViaClrUndoNextLsnWithoutDoubleUndo()
    {
        PageId p1 = new(1);
        PageId p2 = new(2);

        List<AriesLogRecord> wal = new()
        {
            AriesLogRecord.Begin(1L, 10L),
            AriesLogRecord.Begin(2L, 20L),
            AriesLogRecord.Update(3L, 10L, 1L, p1, 0, new byte[] { 1 }, new byte[] { 11 }),
            AriesLogRecord.Update(4L, 20L, 2L, p2, 0, new byte[] { 2 }, new byte[] { 22 }),
            AriesLogRecord.Update(5L, 10L, 3L, p1, 8, new byte[] { 3 }, new byte[] { 33 }),
            AriesLogRecord.Update(6L, 20L, 4L, p2, 8, new byte[] { 4 }, new byte[] { 44 }),
            AriesLogRecord.Begin(7L, 30L),
            AriesLogRecord.Update(8L, 30L, 7L, p1, 16, new byte[] { 0 }, new byte[] { 99 }),
            AriesLogRecord.Commit(9L, 30L, 8L),
            AriesLogRecord.End(10L, 30L, 9L)
        };

        AriesPageStore diskStore = new(pageSize: 128);
        diskStore.SeedPage(p1, pageLsn: 5L, new byte[] { 11 });
        diskStore.ApplyWrite(p1, 5L, 8, new byte[] { 33 });
        diskStore.SeedPage(p2, pageLsn: 6L, new byte[] { 22 });
        diskStore.ApplyWrite(p2, 6L, 8, new byte[] { 44 });

        AriesThreePhaseEngine firstBoot = new();
        AriesRecoveryReport partialReport = firstBoot.Recover(wal, diskStore, maxUndoOperations: 2);

        Assert.Equal(2, partialReport.Undo.OperationsUndone);
        Assert.Equal(2, partialReport.Undo.ClrRecordsWritten);
        Assert.Equal(0, partialReport.Undo.EndRecordsWritten);

        diskStore.SeedPage(p1, pageLsn: 8L, new byte[] { 11 });
        diskStore.ApplyWrite(p1, 8L, 8, new byte[] { 33 });
        diskStore.ApplyWrite(p1, 8L, 16, new byte[] { 99 });

        AriesThreePhaseEngine secondBoot = new();
        AriesRecoveryReport finalReport = secondBoot.Recover(wal, diskStore);

        Assert.Equal(1, finalReport.Redo.ClrsRedone);
        Assert.Equal(1, finalReport.Redo.OperationsRedone);
        Assert.Equal(6, finalReport.Redo.SkippedAlreadyAppliedOnPage);
        Assert.Equal(2, finalReport.Undo.LoserTransactionsUndone);
        Assert.Equal(2, finalReport.Undo.OperationsUndone);
        Assert.Equal(2, finalReport.Undo.ClrRecordsWritten);
        Assert.Equal(2, finalReport.Undo.EndRecordsWritten);

        Assert.Equal(new byte[] { 1 }, diskStore.ReadSlice(p1, 0, 1));
        Assert.Equal(new byte[] { 3 }, diskStore.ReadSlice(p1, 8, 1));
        Assert.Equal(new byte[] { 99 }, diskStore.ReadSlice(p1, 16, 1));
        Assert.Equal(new byte[] { 2 }, diskStore.ReadSlice(p2, 0, 1));
        Assert.Equal(new byte[] { 4 }, diskStore.ReadSlice(p2, 8, 1));
    }

    [Fact]
    public void AriesThreePhaseEngine_ValidatesEmptyLogsMonotonicLsnsAndPageBounds()
    {
        AriesThreePhaseEngine engine = new();
        AriesPageStore store = new(pageSize: 64);
        List<AriesLogRecord> emptyLog = new();

        AriesRecoveryReport emptyReport = engine.Recover(emptyLog, store);
        Assert.Equal(0, emptyReport.Analysis.RecordsScanned);
        Assert.Empty(emptyReport.Undo.AppendedRecords);

        List<AriesLogRecord> nonMonotonic = new()
        {
            AriesLogRecord.Begin(5L, 1L),
            AriesLogRecord.Begin(5L, 2L)
        };
        Assert.Throws<StrataStorageException>(() => engine.RunAnalysis(nonMonotonic));

        List<AriesLogRecord> outOfBoundsWrite = new()
        {
            AriesLogRecord.Begin(1L, 1L),
            AriesLogRecord.Update(2L, 1L, 1L, new PageId(1), 60, new byte[8], new byte[8])
        };
        Assert.Throws<StrataStorageException>(() => engine.Recover(outOfBoundsWrite, store));
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = new AriesPageStore(32); });
        Assert.Throws<ArgumentOutOfRangeException>(() => engine.RunUndo(emptyLog, emptyReport.Analysis, store, maxUndoOperations: -1));
    }
}
