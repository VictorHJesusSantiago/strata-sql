using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Storage;

namespace Strata.Core.Wal.Aries;

public sealed class AriesPageStore
{
    private sealed class PageSlot
    {
        public PageSlot(int pageSize)
        {
            Data = new byte[pageSize];
        }

        public long PageLsn { get; set; }
        public byte[] Data { get; }
    }

    private readonly int _pageSize;
    private readonly Dictionary<int, PageSlot> _pages = new();

    public AriesPageStore(int pageSize = PageManager.PageSize)
    {
        if (pageSize < 64)
        {
            throw new ArgumentOutOfRangeException(nameof(pageSize), "PageSize must be at least 64 bytes.");
        }
        _pageSize = pageSize;
    }

    public int PageSize => _pageSize;
    public int PageCount => _pages.Count;

    public void SeedPage(PageId pageId, long pageLsn, ReadOnlySpan<byte> data, int offset = 0)
    {
        ValidateWriteBounds(pageId, pageLsn, offset, data.Length, allowZeroLsn: true);
        PageSlot slot = GetOrCreateSlot(pageId);
        data.CopyTo(slot.Data.AsSpan(offset, data.Length));
        slot.PageLsn = pageLsn;
    }

    public void ApplyWrite(PageId pageId, long lsn, int offset, ReadOnlySpan<byte> image)
    {
        ValidateWriteBounds(pageId, lsn, offset, image.Length, allowZeroLsn: false);
        PageSlot slot = GetOrCreateSlot(pageId);
        if (!image.IsEmpty)
        {
            image.CopyTo(slot.Data.AsSpan(offset, image.Length));
        }
        slot.PageLsn = lsn;
    }

    public bool HasPage(PageId pageId) => pageId.IsValid && _pages.ContainsKey(pageId.Value);

    public long GetPageLsn(PageId pageId)
    {
        if (!pageId.IsValid)
        {
            throw new ArgumentOutOfRangeException(nameof(pageId), "PageId must be valid.");
        }
        return _pages.TryGetValue(pageId.Value, out PageSlot? slot) ? slot.PageLsn : 0L;
    }

    public byte[] ReadSlice(PageId pageId, int offset, int length)
    {
        if (!pageId.IsValid)
        {
            throw new ArgumentOutOfRangeException(nameof(pageId), "PageId must be valid.");
        }
        if (offset < 0 || length < 0 || offset + length > _pageSize)
        {
            throw new ArgumentOutOfRangeException(nameof(offset), "Requested page slice exceeds page boundaries.");
        }
        if (!_pages.TryGetValue(pageId.Value, out PageSlot? slot))
        {
            return new byte[length];
        }
        return slot.Data.AsSpan(offset, length).ToArray();
    }

    public byte[] ReadPageCopy(PageId pageId) => ReadSlice(pageId, 0, _pageSize);

    public IReadOnlyDictionary<int, long> GetAllPageLsns()
    {
        Dictionary<int, long> result = new(_pages.Count);
        foreach (KeyValuePair<int, PageSlot> pair in _pages)
        {
            result[pair.Key] = pair.Value.PageLsn;
        }
        return result;
    }

    public AriesPageStore Clone()
    {
        AriesPageStore copy = new(_pageSize);
        foreach (KeyValuePair<int, PageSlot> pair in _pages)
        {
            copy.SeedPage(new PageId(pair.Key), pair.Value.PageLsn, pair.Value.Data);
        }
        return copy;
    }

    private PageSlot GetOrCreateSlot(PageId pageId)
    {
        if (!_pages.TryGetValue(pageId.Value, out PageSlot? slot))
        {
            slot = new PageSlot(_pageSize);
            _pages[pageId.Value] = slot;
        }
        return slot;
    }

    private void ValidateWriteBounds(PageId pageId, long lsn, int offset, int length, bool allowZeroLsn)
    {
        if (!pageId.IsValid)
        {
            throw new ArgumentOutOfRangeException(nameof(pageId), "PageId must be valid.");
        }
        if (allowZeroLsn ? lsn < 0 : lsn <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(lsn), "LSN is out of valid range.");
        }
        if (offset < 0 || length < 0 || offset + length > _pageSize)
        {
            throw new StrataStorageException(
                "ST7008",
                $"Escrita fora dos limites da página {pageId} (offset={offset}, len={length}, pageSize={_pageSize}).");
        }
    }
}

public sealed record AriesAnalysisResult(
    long? CheckpointBeginLsn,
    long? CheckpointEndLsn,
    long AnalysisStartLsn,
    long RedoStartLsn,
    int RecordsScanned,
    IReadOnlyList<AriesDirtyPageEntry> DirtyPages,
    IReadOnlyList<AriesTransactionEntry> ActiveTransactions,
    IReadOnlyList<AriesTransactionEntry> LoserTransactions,
    IReadOnlyList<AriesTransactionEntry> CommittingWithoutEnd);

public sealed record AriesRedoResult(
    long RedoStartLsn,
    int RecordsVisited,
    int OperationsRedone,
    int ClrsRedone,
    int SkippedNotDirty,
    int SkippedBeforeRecLsn,
    int SkippedAlreadyAppliedOnPage,
    IReadOnlyList<long> RedoneLsns);

public sealed record AriesUndoResult(
    int LoserTransactionsUndone,
    int OperationsUndone,
    int ClrRecordsWritten,
    int EndRecordsWritten,
    int ClrSkipsFollowed,
    IReadOnlyList<AriesLogRecord> AppendedRecords);

public sealed record AriesRecoveryReport(
    AriesAnalysisResult Analysis,
    AriesRedoResult Redo,
    AriesUndoResult Undo,
    IReadOnlyList<AriesLogRecord> FinalLog);

/// <summary>
/// Orquestrador completo das três fases do protocolo ARIES (Analysis -> Redo -> Undo),
/// suportando STEAL/NO-FORCE, checkpoints fuzzy e retomada idempotente após queda no Undo.
/// </summary>
public sealed class AriesThreePhaseEngine
{
    private readonly FuzzyCheckpointWriter _checkpointWriter;
    private readonly DirtyPageTableBuilder _dirtyPageBuilder;
    private readonly TransactionTableSnapshot _transactionTable;
    private readonly CompensationLogWriter _clrWriter;

    public AriesThreePhaseEngine(
        FuzzyCheckpointWriter? checkpointWriter = null,
        DirtyPageTableBuilder? dirtyPageBuilder = null,
        TransactionTableSnapshot? transactionTable = null,
        CompensationLogWriter? clrWriter = null)
    {
        _checkpointWriter = checkpointWriter ?? new FuzzyCheckpointWriter();
        _dirtyPageBuilder = dirtyPageBuilder ?? new DirtyPageTableBuilder();
        _transactionTable = transactionTable ?? new TransactionTableSnapshot();
        _clrWriter = clrWriter ?? new CompensationLogWriter();
    }

    public FuzzyCheckpointWriter CheckpointWriter => _checkpointWriter;
    public DirtyPageTableBuilder DirtyPageTable => _dirtyPageBuilder;
    public TransactionTableSnapshot TransactionTable => _transactionTable;
    public CompensationLogWriter CompensationWriter => _clrWriter;

    public static void ValidateLogSequence(IReadOnlyList<AriesLogRecord> logRecords)
    {
        ArgumentNullException.ThrowIfNull(logRecords);
        long prevLsn = 0L;

        foreach (AriesLogRecord rec in logRecords)
        {
            if (rec is null)
            {
                throw new StrataStorageException("ST7009", "Registro WAL nulo na sequência de recuperação.");
            }
            if (rec.Lsn <= 0 || rec.Lsn <= prevLsn)
            {
                throw new StrataStorageException(
                    "ST7009",
                    $"LSN fora de ordem monotônica crescente: {rec.Lsn} após {prevLsn}.");
            }
            if (rec.PrevLsn < 0 || rec.PrevLsn >= rec.Lsn)
            {
                throw new StrataStorageException(
                    "ST7009",
                    $"PrevLsn inválido ({rec.PrevLsn}) no registro LSN {rec.Lsn}.");
            }
            if (rec.IsPageOperation && !rec.PageId.IsValid)
            {
                throw new StrataStorageException(
                    "ST7009",
                    $"Registro de página LSN {rec.Lsn} possui PageId inválido.");
            }
            if (rec.Type == AriesLogRecordType.Clr && (rec.UndoNextLsn < 0 || rec.UndoNextLsn >= rec.Lsn))
            {
                throw new StrataStorageException(
                    "ST7009",
                    $"CLR LSN {rec.Lsn} possui UndoNextLsn inválido ({rec.UndoNextLsn}).");
            }
            prevLsn = rec.Lsn;
        }
    }

    public AriesAnalysisResult RunAnalysis(IReadOnlyList<AriesLogRecord> logRecords)
    {
        ValidateLogSequence(logRecords);
        _dirtyPageBuilder.Clear();
        _transactionTable.Clear();

        if (logRecords.Count == 0)
        {
            return new AriesAnalysisResult(
                null,
                null,
                0L,
                1L,
                0,
                Array.Empty<AriesDirtyPageEntry>(),
                Array.Empty<AriesTransactionEntry>(),
                Array.Empty<AriesTransactionEntry>(),
                Array.Empty<AriesTransactionEntry>());
        }

        FuzzyCheckpointPair? checkpoint = _checkpointWriter.FindLatestCompleteCheckpoint(logRecords);
        int startIndex = 0;
        long? ckptBeginLsn = null;
        long? ckptEndLsn = null;

        if (checkpoint is not null)
        {
            ckptBeginLsn = checkpoint.BeginRecord.Lsn;
            ckptEndLsn = checkpoint.EndRecord.Lsn;
            startIndex = FindIndexByLsn(logRecords, ckptBeginLsn.Value);
        }

        long analysisStartLsn = logRecords[startIndex].Lsn;
        int scanned = 0;
        HashSet<long> endedBeforeEndCheckpoint = new();
        bool mergedCheckpointPayload = false;

        for (int i = startIndex; i < logRecords.Count; i++)
        {
            AriesLogRecord rec = logRecords[i];
            scanned += 1;

            if (rec.Type == AriesLogRecordType.BeginCheckpoint)
            {
                continue;
            }
            if (rec.Type == AriesLogRecordType.EndCheckpoint)
            {
                if (checkpoint is not null && !mergedCheckpointPayload && rec.Lsn == ckptEndLsn)
                {
                    _transactionTable.MergeCheckpointSnapshot(
                        checkpoint.Payload.ActiveTransactions,
                        endedBeforeEndCheckpoint);
                    _dirtyPageBuilder.MergeCheckpointSnapshot(checkpoint.Payload.DirtyPages);
                    mergedCheckpointPayload = true;
                }
                continue;
            }

            if (rec.Type == AriesLogRecordType.End && checkpoint is not null && !mergedCheckpointPayload)
            {
                endedBeforeEndCheckpoint.Add(rec.TransactionId);
            }

            _transactionTable.ObserveLogRecord(rec);
            _dirtyPageBuilder.ObserveLogRecord(rec);
        }

        long redoStartLsn = _dirtyPageBuilder.GetRedoStartLsn() ?? (logRecords[^1].Lsn + 1L);
        return new AriesAnalysisResult(
            ckptBeginLsn,
            ckptEndLsn,
            analysisStartLsn,
            redoStartLsn,
            scanned,
            _dirtyPageBuilder.BuildSnapshot(),
            _transactionTable.TakeSnapshot(),
            _transactionTable.GetLoserTransactions(),
            _transactionTable.GetCommittingWithoutEndTransactions());
    }

    public AriesRedoResult RunRedo(
        IReadOnlyList<AriesLogRecord> logRecords,
        AriesAnalysisResult analysis,
        AriesPageStore pageStore)
    {
        ArgumentNullException.ThrowIfNull(logRecords);
        ArgumentNullException.ThrowIfNull(analysis);
        ArgumentNullException.ThrowIfNull(pageStore);

        DirtyPageTableBuilder dpt = new();
        dpt.SeedFromCheckpoint(analysis.DirtyPages);

        int visited = 0;
        int redone = 0;
        int clrsRedone = 0;
        int skippedNotDirty = 0;
        int skippedBeforeRecLsn = 0;
        int skippedAlreadyApplied = 0;
        List<long> redoneLsns = new();

        foreach (AriesLogRecord rec in logRecords)
        {
            if (rec.Lsn < analysis.RedoStartLsn)
            {
                continue;
            }
            visited += 1;

            if (!rec.IsPageOperation)
            {
                continue;
            }

            long diskPageLsn = pageStore.GetPageLsn(rec.PageId);
            if (!dpt.TryGetRecLsn(rec.PageId, out long recLsn))
            {
                skippedNotDirty += 1;
                continue;
            }
            if (rec.Lsn < recLsn)
            {
                skippedBeforeRecLsn += 1;
                continue;
            }
            if (diskPageLsn >= rec.Lsn)
            {
                skippedAlreadyApplied += 1;
                continue;
            }

            pageStore.ApplyWrite(rec.PageId, rec.Lsn, rec.PageOffset, rec.AfterImage);
            redone += 1;
            if (rec.Type == AriesLogRecordType.Clr)
            {
                clrsRedone += 1;
            }
            redoneLsns.Add(rec.Lsn);
        }

        return new AriesRedoResult(
            analysis.RedoStartLsn,
            visited,
            redone,
            clrsRedone,
            skippedNotDirty,
            skippedBeforeRecLsn,
            skippedAlreadyApplied,
            redoneLsns);
    }

    public AriesUndoResult RunUndo(
        IList<AriesLogRecord> mutableLog,
        AriesAnalysisResult analysis,
        AriesPageStore pageStore,
        int? maxUndoOperations = null)
    {
        ArgumentNullException.ThrowIfNull(mutableLog);
        ArgumentNullException.ThrowIfNull(analysis);
        ArgumentNullException.ThrowIfNull(pageStore);
        if (maxUndoOperations.HasValue && maxUndoOperations.Value < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxUndoOperations), "Max undo operations cannot be negative.");
        }

        long nextLsn = mutableLog.Count == 0 ? 1L : mutableLog[^1].Lsn + 1L;
        Dictionary<long, AriesLogRecord> logByLsn = new(mutableLog.Count);
        foreach (AriesLogRecord rec in mutableLog)
        {
            logByLsn[rec.Lsn] = rec;
        }

        List<AriesLogRecord> appended = new();
        int endRecordsWritten = 0;

        foreach (AriesTransactionEntry winner in analysis.CommittingWithoutEnd)
        {
            AriesLogRecord end = _clrWriter.CreateEndRecord(nextLsn++, winner.TransactionId, winner.LastLsn);
            AppendLogRecord(mutableLog, logByLsn, appended, end);
            endRecordsWritten += 1;
        }

        if (maxUndoOperations == 0)
        {
            return new AriesUndoResult(0, 0, 0, endRecordsWritten, 0, appended);
        }

        Comparer<long> maxHeapComparer = Comparer<long>.Create((a, b) => b.CompareTo(a));
        PriorityQueue<(long TxId, long UndoLsn), long> undoQueue = new(maxHeapComparer);
        Dictionary<long, long> txLastLsn = new();

        foreach (AriesTransactionEntry loser in analysis.LoserTransactions)
        {
            txLastLsn[loser.TransactionId] = loser.LastLsn;
            if (loser.UndoNextLsn == 0L)
            {
                AriesLogRecord end = _clrWriter.CreateEndRecord(nextLsn++, loser.TransactionId, loser.LastLsn);
                AppendLogRecord(mutableLog, logByLsn, appended, end);
                endRecordsWritten += 1;
                continue;
            }
            undoQueue.Enqueue((loser.TransactionId, loser.UndoNextLsn), loser.UndoNextLsn);
        }

        int losersUndone = 0;
        int operationsUndone = 0;
        int clrWritten = 0;
        int clrSkipsFollowed = 0;
        HashSet<long> completedLosers = new();

        while (undoQueue.TryDequeue(out (long TxId, long UndoLsn) item, out _))
        {
            if (item.UndoLsn == 0L)
            {
                EmitEndForLoser(item.TxId, ref nextLsn, txLastLsn, mutableLog, logByLsn, appended, completedLosers, ref losersUndone, ref endRecordsWritten);
                continue;
            }

            if (!logByLsn.TryGetValue(item.UndoLsn, out AriesLogRecord? rec))
            {
                throw new StrataStorageException(
                    "ST7007",
                    $"Registro LSN {item.UndoLsn} não encontrado durante fase Undo da transação {item.TxId}.");
            }
            if (rec.TransactionId != item.TxId)
            {
                throw new StrataStorageException(
                    "ST7007",
                    $"Registro LSN {item.UndoLsn} pertence à transação {rec.TransactionId}, esperada {item.TxId}.");
            }

            if (rec.Type == AriesLogRecordType.Clr)
            {
                clrSkipsFollowed += 1;
                EnqueueOrFinish(item.TxId, rec.UndoNextLsn, undoQueue, ref nextLsn, txLastLsn, mutableLog, logByLsn, appended, completedLosers, ref losersUndone, ref endRecordsWritten);
                continue;
            }

            if (rec.Type == AriesLogRecordType.Begin)
            {
                EmitEndForLoser(item.TxId, ref nextLsn, txLastLsn, mutableLog, logByLsn, appended, completedLosers, ref losersUndone, ref endRecordsWritten);
                continue;
            }

            if (rec.Type == AriesLogRecordType.Abort)
            {
                EnqueueOrFinish(item.TxId, rec.PrevLsn, undoQueue, ref nextLsn, txLastLsn, mutableLog, logByLsn, appended, completedLosers, ref losersUndone, ref endRecordsWritten);
                continue;
            }

            if (!rec.IsUndoableOperation)
            {
                throw new StrataStorageException(
                    "ST7007",
                    $"Registro {rec.Type} (LSN {rec.Lsn}) não pode ser desfeito na fase Undo.");
            }

            if (maxUndoOperations.HasValue && operationsUndone >= maxUndoOperations.Value)
            {
                break;
            }

            long clrLsn = nextLsn++;
            long prevTxLsn = txLastLsn[item.TxId];
            AriesLogRecord clr = _clrWriter.CreateCompensationRecord(clrLsn, prevTxLsn, rec);
            pageStore.ApplyWrite(clr.PageId, clr.Lsn, clr.PageOffset, clr.AfterImage);
            AppendLogRecord(mutableLog, logByLsn, appended, clr);

            txLastLsn[item.TxId] = clr.Lsn;
            operationsUndone += 1;
            clrWritten += 1;

            EnqueueOrFinish(item.TxId, clr.UndoNextLsn, undoQueue, ref nextLsn, txLastLsn, mutableLog, logByLsn, appended, completedLosers, ref losersUndone, ref endRecordsWritten);
        }

        return new AriesUndoResult(
            losersUndone,
            operationsUndone,
            clrWritten,
            endRecordsWritten,
            clrSkipsFollowed,
            appended);
    }

    public AriesRecoveryReport Recover(
        IList<AriesLogRecord> mutableLog,
        AriesPageStore pageStore,
        int? maxUndoOperations = null)
    {
        ArgumentNullException.ThrowIfNull(mutableLog);
        ArgumentNullException.ThrowIfNull(pageStore);

        List<AriesLogRecord> snapshotBeforeUndo = mutableLog.ToList();
        AriesAnalysisResult analysis = RunAnalysis(snapshotBeforeUndo);
        AriesRedoResult redo = RunRedo(snapshotBeforeUndo, analysis, pageStore);
        AriesUndoResult undo = RunUndo(mutableLog, analysis, pageStore, maxUndoOperations);

        return new AriesRecoveryReport(
            analysis,
            redo,
            undo,
            mutableLog.ToList());
    }

    private void EnqueueOrFinish(
        long txId,
        long nextUndoLsn,
        PriorityQueue<(long TxId, long UndoLsn), long> undoQueue,
        ref long nextLsn,
        Dictionary<long, long> txLastLsn,
        IList<AriesLogRecord> mutableLog,
        Dictionary<long, AriesLogRecord> logByLsn,
        List<AriesLogRecord> appended,
        HashSet<long> completedLosers,
        ref int losersUndone,
        ref int endRecordsWritten)
    {
        if (nextUndoLsn == 0L)
        {
            EmitEndForLoser(txId, ref nextLsn, txLastLsn, mutableLog, logByLsn, appended, completedLosers, ref losersUndone, ref endRecordsWritten);
            return;
        }
        undoQueue.Enqueue((txId, nextUndoLsn), nextUndoLsn);
    }

    private void EmitEndForLoser(
        long txId,
        ref long nextLsn,
        Dictionary<long, long> txLastLsn,
        IList<AriesLogRecord> mutableLog,
        Dictionary<long, AriesLogRecord> logByLsn,
        List<AriesLogRecord> appended,
        HashSet<long> completedLosers,
        ref int losersUndone,
        ref int endRecordsWritten)
    {
        if (!completedLosers.Add(txId))
        {
            return;
        }
        AriesLogRecord end = _clrWriter.CreateEndRecord(nextLsn++, txId, txLastLsn[txId]);
        AppendLogRecord(mutableLog, logByLsn, appended, end);
        txLastLsn[txId] = end.Lsn;
        losersUndone += 1;
        endRecordsWritten += 1;
    }

    private static void AppendLogRecord(
        IList<AriesLogRecord> mutableLog,
        Dictionary<long, AriesLogRecord> logByLsn,
        List<AriesLogRecord> appended,
        AriesLogRecord record)
    {
        mutableLog.Add(record);
        logByLsn[record.Lsn] = record;
        appended.Add(record);
    }

    private static int FindIndexByLsn(IReadOnlyList<AriesLogRecord> logRecords, long lsn)
    {
        for (int i = 0; i < logRecords.Count; i++)
        {
            if (logRecords[i].Lsn == lsn)
            {
                return i;
            }
        }
        throw new StrataStorageException("ST7009", $"LSN {lsn} não encontrado no log de recuperação.");
    }
}
