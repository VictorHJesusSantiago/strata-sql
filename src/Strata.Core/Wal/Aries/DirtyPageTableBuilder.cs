using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using Strata.Core.Storage;

namespace Strata.Core.Wal.Aries;

public enum AriesLogRecordType : byte
{
    Begin = 1,
    Update = 2,
    Insert = 3,
    Delete = 4,
    Commit = 5,
    Abort = 6,
    End = 7,
    BeginCheckpoint = 8,
    EndCheckpoint = 9,
    Clr = 10
}

public sealed record AriesLogRecord(
    long Lsn,
    long TransactionId,
    long PrevLsn,
    AriesLogRecordType Type,
    PageId PageId,
    int PageOffset,
    long UndoNextLsn,
    byte[] BeforeImage,
    byte[] AfterImage)
{
    public bool IsPageOperation =>
        Type is AriesLogRecordType.Update
            or AriesLogRecordType.Insert
            or AriesLogRecordType.Delete
            or AriesLogRecordType.Clr;

    public bool IsUndoableOperation =>
        Type is AriesLogRecordType.Update
            or AriesLogRecordType.Insert
            or AriesLogRecordType.Delete;

    public bool IsCheckpointRecord =>
        Type is AriesLogRecordType.BeginCheckpoint
            or AriesLogRecordType.EndCheckpoint;

    public static AriesLogRecord Begin(long lsn, long transactionId)
    {
        ValidatePositiveLsnAndTx(lsn, transactionId);
        return new AriesLogRecord(
            lsn,
            transactionId,
            0L,
            AriesLogRecordType.Begin,
            PageId.Invalid,
            0,
            0L,
            Array.Empty<byte>(),
            Array.Empty<byte>());
    }

    public static AriesLogRecord Update(
        long lsn,
        long transactionId,
        long prevLsn,
        PageId pageId,
        int pageOffset,
        byte[] beforeImage,
        byte[] afterImage)
    {
        ValidatePageWriteInputs(lsn, transactionId, prevLsn, pageId, pageOffset, beforeImage, afterImage);
        return new AriesLogRecord(
            lsn,
            transactionId,
            prevLsn,
            AriesLogRecordType.Update,
            pageId,
            pageOffset,
            0L,
            (byte[])beforeImage.Clone(),
            (byte[])afterImage.Clone());
    }

    public static AriesLogRecord Insert(
        long lsn,
        long transactionId,
        long prevLsn,
        PageId pageId,
        int pageOffset,
        byte[] afterImage,
        byte[]? beforeImage = null)
    {
        ArgumentNullException.ThrowIfNull(afterImage);
        byte[] effectiveBefore = beforeImage ?? new byte[afterImage.Length];
        ValidatePageWriteInputs(lsn, transactionId, prevLsn, pageId, pageOffset, effectiveBefore, afterImage);
        return new AriesLogRecord(
            lsn,
            transactionId,
            prevLsn,
            AriesLogRecordType.Insert,
            pageId,
            pageOffset,
            0L,
            (byte[])effectiveBefore.Clone(),
            (byte[])afterImage.Clone());
    }

    public static AriesLogRecord Delete(
        long lsn,
        long transactionId,
        long prevLsn,
        PageId pageId,
        int pageOffset,
        byte[] beforeImage,
        byte[]? afterImage = null)
    {
        ArgumentNullException.ThrowIfNull(beforeImage);
        byte[] effectiveAfter = afterImage ?? new byte[beforeImage.Length];
        ValidatePageWriteInputs(lsn, transactionId, prevLsn, pageId, pageOffset, beforeImage, effectiveAfter);
        return new AriesLogRecord(
            lsn,
            transactionId,
            prevLsn,
            AriesLogRecordType.Delete,
            pageId,
            pageOffset,
            0L,
            (byte[])beforeImage.Clone(),
            (byte[])effectiveAfter.Clone());
    }

    public static AriesLogRecord Commit(long lsn, long transactionId, long prevLsn)
    {
        ValidateControlInputs(lsn, transactionId, prevLsn);
        return new AriesLogRecord(
            lsn,
            transactionId,
            prevLsn,
            AriesLogRecordType.Commit,
            PageId.Invalid,
            0,
            0L,
            Array.Empty<byte>(),
            Array.Empty<byte>());
    }

    public static AriesLogRecord Abort(long lsn, long transactionId, long prevLsn)
    {
        ValidateControlInputs(lsn, transactionId, prevLsn);
        return new AriesLogRecord(
            lsn,
            transactionId,
            prevLsn,
            AriesLogRecordType.Abort,
            PageId.Invalid,
            0,
            0L,
            Array.Empty<byte>(),
            Array.Empty<byte>());
    }

    public static AriesLogRecord End(long lsn, long transactionId, long prevLsn)
    {
        ValidateControlInputs(lsn, transactionId, prevLsn);
        return new AriesLogRecord(
            lsn,
            transactionId,
            prevLsn,
            AriesLogRecordType.End,
            PageId.Invalid,
            0,
            0L,
            Array.Empty<byte>(),
            Array.Empty<byte>());
    }

    public static AriesLogRecord BeginCheckpoint(long lsn)
    {
        if (lsn <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(lsn), "LSN must be positive.");
        }
        return new AriesLogRecord(
            lsn,
            0L,
            0L,
            AriesLogRecordType.BeginCheckpoint,
            PageId.Invalid,
            0,
            0L,
            Array.Empty<byte>(),
            Array.Empty<byte>());
    }

    public static AriesLogRecord EndCheckpoint(long lsn, byte[] checkpointPayload)
    {
        if (lsn <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(lsn), "LSN must be positive.");
        }
        ArgumentNullException.ThrowIfNull(checkpointPayload);
        return new AriesLogRecord(
            lsn,
            0L,
            0L,
            AriesLogRecordType.EndCheckpoint,
            PageId.Invalid,
            0,
            0L,
            Array.Empty<byte>(),
            (byte[])checkpointPayload.Clone());
    }

    public static AriesLogRecord CreateClr(
        long lsn,
        long transactionId,
        long prevLsn,
        PageId pageId,
        int pageOffset,
        long undoNextLsn,
        byte[] compensatedBeforeImage)
    {
        ValidateControlInputs(lsn, transactionId, prevLsn);
        if (!pageId.IsValid)
        {
            throw new ArgumentOutOfRangeException(nameof(pageId), "CLR must reference a valid PageId.");
        }
        if (pageOffset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(pageOffset), "PageOffset cannot be negative.");
        }
        if (undoNextLsn < 0 || undoNextLsn >= lsn)
        {
            throw new ArgumentOutOfRangeException(nameof(undoNextLsn), "UndoNextLsn must be in [0..lsn - 1].");
        }
        ArgumentNullException.ThrowIfNull(compensatedBeforeImage);
        return new AriesLogRecord(
            lsn,
            transactionId,
            prevLsn,
            AriesLogRecordType.Clr,
            pageId,
            pageOffset,
            undoNextLsn,
            Array.Empty<byte>(),
            (byte[])compensatedBeforeImage.Clone());
    }

    private static void ValidatePositiveLsnAndTx(long lsn, long transactionId)
    {
        if (lsn <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(lsn), "LSN must be positive.");
        }
        if (transactionId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(transactionId), "TransactionId must be positive.");
        }
    }

    private static void ValidateControlInputs(long lsn, long transactionId, long prevLsn)
    {
        ValidatePositiveLsnAndTx(lsn, transactionId);
        if (prevLsn < 0 || prevLsn >= lsn)
        {
            throw new ArgumentOutOfRangeException(nameof(prevLsn), "PrevLsn must be in [0..lsn - 1].");
        }
    }

    private static void ValidatePageWriteInputs(
        long lsn,
        long transactionId,
        long prevLsn,
        PageId pageId,
        int pageOffset,
        byte[] beforeImage,
        byte[] afterImage)
    {
        ValidateControlInputs(lsn, transactionId, prevLsn);
        if (!pageId.IsValid)
        {
            throw new ArgumentOutOfRangeException(nameof(pageId), "Page write record requires a valid PageId.");
        }
        if (pageOffset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(pageOffset), "PageOffset cannot be negative.");
        }
        ArgumentNullException.ThrowIfNull(beforeImage);
        ArgumentNullException.ThrowIfNull(afterImage);
    }
}

public sealed record AriesDirtyPageEntry(
    PageId PageId,
    long RecLsn,
    long LastUpdateLsn,
    int MutationCount);

/// <summary>
/// Constrói e mantém a Dirty Page Table (DPT) segundo o protocolo ARIES, preservando o menor
/// RecLsn por página suja para delimitar o ponto inicial da fase Redo.
/// </summary>
public sealed class DirtyPageTableBuilder
{
    private sealed class MutableDirtyEntry
    {
        public MutableDirtyEntry(PageId pageId, long recLsn, long lastUpdateLsn, int mutationCount)
        {
            PageId = pageId;
            RecLsn = recLsn;
            LastUpdateLsn = lastUpdateLsn;
            MutationCount = mutationCount;
        }

        public PageId PageId { get; }
        public long RecLsn { get; set; }
        public long LastUpdateLsn { get; set; }
        public int MutationCount { get; set; }

        public AriesDirtyPageEntry ToImmutable()
        {
            return new AriesDirtyPageEntry(PageId, RecLsn, LastUpdateLsn, MutationCount);
        }
    }

    private readonly Dictionary<int, MutableDirtyEntry> _entries = new();
    private int _seededEntryCount;
    private int _prunedEntryCount;

    public int Count => _entries.Count;
    public int SeededEntryCount => _seededEntryCount;
    public int PrunedEntryCount => _prunedEntryCount;

    public void SeedFromCheckpoint(IEnumerable<AriesDirtyPageEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        _entries.Clear();
        _seededEntryCount = 0;

        foreach (AriesDirtyPageEntry entry in entries)
        {
            ValidateEntry(entry);
            if (_entries.ContainsKey(entry.PageId.Value))
            {
                throw new StrataStorageException(
                    "ST7010",
                    $"Página duplicada {entry.PageId} no snapshot da Dirty Page Table.");
            }
            _entries[entry.PageId.Value] = new MutableDirtyEntry(
                entry.PageId,
                entry.RecLsn,
                entry.LastUpdateLsn,
                entry.MutationCount);
            _seededEntryCount += 1;
        }
    }

    public int MergeCheckpointSnapshot(IEnumerable<AriesDirtyPageEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        int merged = 0;
        foreach (AriesDirtyPageEntry entry in entries)
        {
            ValidateEntry(entry);
            if (_entries.TryGetValue(entry.PageId.Value, out MutableDirtyEntry? existing))
            {
                existing.RecLsn = Math.Min(existing.RecLsn, entry.RecLsn);
                existing.LastUpdateLsn = Math.Max(existing.LastUpdateLsn, entry.LastUpdateLsn);
                existing.MutationCount = Math.Max(existing.MutationCount, entry.MutationCount);
            }
            else
            {
                _entries[entry.PageId.Value] = new MutableDirtyEntry(
                    entry.PageId,
                    entry.RecLsn,
                    entry.LastUpdateLsn,
                    entry.MutationCount);
            }
            merged += 1;
        }
        return merged;
    }

    public bool ObserveLogRecord(AriesLogRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (!record.IsPageOperation)
        {
            return false;
        }
        if (record.Lsn <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(record), "Page operation record must have positive LSN.");
        }
        if (!record.PageId.IsValid)
        {
            throw new StrataStorageException(
                "ST7011",
                $"Registro de página LSN {record.Lsn} possui PageId inválido.");
        }

        if (_entries.TryGetValue(record.PageId.Value, out MutableDirtyEntry? existing))
        {
            if (record.Lsn < existing.RecLsn)
            {
                existing.RecLsn = record.Lsn;
            }
            if (record.Lsn > existing.LastUpdateLsn)
            {
                existing.LastUpdateLsn = record.Lsn;
            }
            existing.MutationCount += 1;
            return true;
        }

        _entries[record.PageId.Value] = new MutableDirtyEntry(
            record.PageId,
            record.Lsn,
            record.Lsn,
            1);
        return true;
    }

    public int ObserveBatch(IEnumerable<AriesLogRecord> records)
    {
        ArgumentNullException.ThrowIfNull(records);
        int applied = 0;
        foreach (AriesLogRecord rec in records)
        {
            if (ObserveLogRecord(rec))
            {
                applied += 1;
            }
        }
        return applied;
    }

    public bool MarkPageFlushed(PageId pageId, long flushedThroughPageLsn)
    {
        if (!pageId.IsValid)
        {
            throw new ArgumentOutOfRangeException(nameof(pageId), "PageId must be valid.");
        }
        if (flushedThroughPageLsn < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(flushedThroughPageLsn), "Flushed PageLSN cannot be negative.");
        }
        if (!_entries.TryGetValue(pageId.Value, out MutableDirtyEntry? existing))
        {
            return false;
        }

        if (flushedThroughPageLsn >= existing.LastUpdateLsn)
        {
            _entries.Remove(pageId.Value);
            _prunedEntryCount += 1;
            return true;
        }

        if (flushedThroughPageLsn >= existing.RecLsn)
        {
            existing.RecLsn = flushedThroughPageLsn + 1;
        }
        return false;
    }

    public int PruneByDiskPageLsns(IReadOnlyDictionary<int, long> diskPageLsns)
    {
        ArgumentNullException.ThrowIfNull(diskPageLsns);
        int affected = 0;
        List<int> toRemove = new();

        foreach (KeyValuePair<int, MutableDirtyEntry> pair in _entries)
        {
            if (!diskPageLsns.TryGetValue(pair.Key, out long diskLsn))
            {
                continue;
            }
            if (diskLsn < 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(diskPageLsns),
                    $"Disk PageLSN for page {pair.Key} cannot be negative.");
            }
            if (diskLsn >= pair.Value.LastUpdateLsn)
            {
                toRemove.Add(pair.Key);
                affected += 1;
            }
            else if (diskLsn >= pair.Value.RecLsn)
            {
                pair.Value.RecLsn = diskLsn + 1;
                affected += 1;
            }
        }

        foreach (int pageKey in toRemove)
        {
            _entries.Remove(pageKey);
            _prunedEntryCount += 1;
        }
        return affected;
    }

    public bool ContainsPage(PageId pageId) => pageId.IsValid && _entries.ContainsKey(pageId.Value);

    public bool TryGetRecLsn(PageId pageId, out long recLsn)
    {
        if (pageId.IsValid && _entries.TryGetValue(pageId.Value, out MutableDirtyEntry? existing))
        {
            recLsn = existing.RecLsn;
            return true;
        }
        recLsn = 0L;
        return false;
    }

    public bool TryGetEntry(PageId pageId, [NotNullWhen(true)] out AriesDirtyPageEntry? entry)
    {
        if (pageId.IsValid && _entries.TryGetValue(pageId.Value, out MutableDirtyEntry? existing))
        {
            entry = existing.ToImmutable();
            return true;
        }
        entry = null;
        return false;
    }

    public long? GetRedoStartLsn()
    {
        if (_entries.Count == 0)
        {
            return null;
        }
        long minRecLsn = long.MaxValue;
        foreach (MutableDirtyEntry entry in _entries.Values)
        {
            if (entry.RecLsn < minRecLsn)
            {
                minRecLsn = entry.RecLsn;
            }
        }
        return minRecLsn;
    }

    public bool NeedsRedo(PageId pageId, long recordLsn, long diskPageLsn)
    {
        if (!pageId.IsValid)
        {
            throw new ArgumentOutOfRangeException(nameof(pageId), "PageId must be valid.");
        }
        if (recordLsn <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(recordLsn), "Record LSN must be positive.");
        }
        if (diskPageLsn < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(diskPageLsn), "Disk PageLSN cannot be negative.");
        }
        if (!_entries.TryGetValue(pageId.Value, out MutableDirtyEntry? existing))
        {
            return false;
        }
        return recordLsn >= existing.RecLsn && diskPageLsn < recordLsn;
    }

    public IReadOnlyList<AriesDirtyPageEntry> BuildSnapshot()
    {
        return _entries.Values
            .Select(e => e.ToImmutable())
            .OrderBy(e => e.RecLsn)
            .ThenBy(e => e.PageId.Value)
            .ToList();
    }

    public IReadOnlyList<AriesDirtyPageEntry> GetPagesModifiedInLsnRange(long minLsnInclusive, long maxLsnInclusive)
    {
        if (minLsnInclusive < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(minLsnInclusive), "Minimum LSN cannot be negative.");
        }
        if (maxLsnInclusive < minLsnInclusive)
        {
            throw new ArgumentOutOfRangeException(nameof(maxLsnInclusive), "Maximum LSN must be >= minimum LSN.");
        }

        return _entries.Values
            .Where(e => e.LastUpdateLsn >= minLsnInclusive && e.RecLsn <= maxLsnInclusive)
            .Select(e => e.ToImmutable())
            .OrderBy(e => e.RecLsn)
            .ThenBy(e => e.PageId.Value)
            .ToList();
    }

    public DirtyPageTableBuilder CreateDeepCopy()
    {
        DirtyPageTableBuilder copy = new();
        copy.SeedFromCheckpoint(BuildSnapshot());
        copy._seededEntryCount = _seededEntryCount;
        copy._prunedEntryCount = _prunedEntryCount;
        return copy;
    }

    public void Clear()
    {
        _entries.Clear();
        _seededEntryCount = 0;
        _prunedEntryCount = 0;
    }

    private static void ValidateEntry(AriesDirtyPageEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (!entry.PageId.IsValid)
        {
            throw new ArgumentOutOfRangeException(nameof(entry), "Dirty page entry PageId must be valid.");
        }
        if (entry.RecLsn <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(entry), "Dirty page entry RecLsn must be positive.");
        }
        if (entry.LastUpdateLsn < entry.RecLsn)
        {
            throw new ArgumentOutOfRangeException(nameof(entry), "Dirty page entry LastUpdateLsn must be >= RecLsn.");
        }
        if (entry.MutationCount < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(entry), "Dirty page entry MutationCount must be >= 1.");
        }
    }
}
