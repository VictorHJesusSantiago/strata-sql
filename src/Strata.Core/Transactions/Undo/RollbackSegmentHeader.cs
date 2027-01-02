using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Strata.Core.Transactions.Undo;

public enum RollbackSegmentState : byte
{
    Active = 1,
    Draining = 2,
    Truncating = 3,
    Offline = 4
}

public readonly record struct UndoSlotEntry(
    int SlotIndex,
    long TxId,
    int FirstPageId,
    int LastPageId,
    int RecordCount,
    bool IsActive);

public sealed class RollbackSegmentHeader
{
    public const uint MagicNumber = 0x47455352u;
    public const ushort FormatVersion = 1;
    private const int FixedHeaderSize = 56;
    private const int SlotByteSize = 24;
    private const int ChecksumSize = 4;

    private readonly UndoSlotEntry[] _slots;

    public RollbackSegmentHeader(int segmentId, int maxSlots = 64)
    {
        if (segmentId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(segmentId), "Segment ID must be non-negative.");
        }

        if (maxSlots <= 0 || maxSlots > 1024)
        {
            throw new ArgumentOutOfRangeException(nameof(maxSlots), "Max slots must be between 1 and 1024.");
        }

        SegmentId = segmentId;
        MaxSlots = maxSlots;
        State = RollbackSegmentState.Active;
        HistoryHeadPageId = -1;
        HistoryTailPageId = -1;
        _slots = new UndoSlotEntry[maxSlots];
        for (int i = 0; i < maxSlots; i++)
        {
            _slots[i] = new UndoSlotEntry(i, 0, -1, -1, 0, false);
        }
    }

    public int SegmentId { get; }

    public int MaxSlots { get; }

    public RollbackSegmentState State { get; private set; }

    public int HistoryHeadPageId { get; private set; }

    public int HistoryTailPageId { get; private set; }

    public long HistoryLength { get; private set; }

    public long LastPurgedTxId { get; private set; }

    public long LastCheckpointLsn { get; private set; }

    public int ActiveSlotCount => _slots.Count(static s => s.IsActive);

    public int FreeSlotCount => MaxSlots - ActiveSlotCount;

    public UndoSlotEntry GetSlot(int slotIndex)
    {
        ValidateSlotIndex(slotIndex);
        return _slots[slotIndex];
    }

    public IReadOnlyList<UndoSlotEntry> GetActiveSlots()
    {
        return _slots.Where(static s => s.IsActive).ToArray();
    }

    public bool TryAcquireFreeSlot(long txId, int firstPageId, out int slotIndex)
    {
        if (State != RollbackSegmentState.Active)
        {
            slotIndex = -1;
            return false;
        }

        ValidateTxAndPage(txId, firstPageId);
        EnsureTxNotBound(txId);

        for (int i = 0; i < _slots.Length; i++)
        {
            if (!_slots[i].IsActive)
            {
                _slots[i] = new UndoSlotEntry(i, txId, firstPageId, firstPageId, 0, true);
                slotIndex = i;
                return true;
            }
        }

        slotIndex = -1;
        return false;
    }

    public void BindSlot(int slotIndex, long txId, int firstPageId)
    {
        if (State != RollbackSegmentState.Active)
        {
            throw new InvalidOperationException($"Cannot bind slot while segment is in state {State}.");
        }

        ValidateSlotIndex(slotIndex);
        ValidateTxAndPage(txId, firstPageId);
        if (_slots[slotIndex].IsActive)
        {
            throw new InvalidOperationException($"Slot {slotIndex} is already active for transaction {_slots[slotIndex].TxId}.");
        }

        EnsureTxNotBound(txId);
        _slots[slotIndex] = new UndoSlotEntry(slotIndex, txId, firstPageId, firstPageId, 0, true);
    }

    public void AdvanceSlotTail(int slotIndex, int newLastPageId, int addedRecords)
    {
        ValidateSlotIndex(slotIndex);
        if (newLastPageId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(newLastPageId), "Last page ID must be non-negative.");
        }

        if (addedRecords < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(addedRecords), "Added record count cannot be negative.");
        }

        UndoSlotEntry current = _slots[slotIndex];
        if (!current.IsActive)
        {
            throw new InvalidOperationException($"Slot {slotIndex} is not active.");
        }

        _slots[slotIndex] = current with
        {
            LastPageId = newLastPageId,
            RecordCount = current.RecordCount + addedRecords
        };
    }

    public void ReleaseSlot(int slotIndex, bool enqueueToHistory)
    {
        ValidateSlotIndex(slotIndex);
        UndoSlotEntry current = _slots[slotIndex];
        if (!current.IsActive)
        {
            throw new InvalidOperationException($"Slot {slotIndex} is already free.");
        }

        if (enqueueToHistory)
        {
            if (HistoryHeadPageId < 0)
            {
                HistoryHeadPageId = current.FirstPageId;
            }

            HistoryTailPageId = current.LastPageId;
            HistoryLength++;
        }

        _slots[slotIndex] = new UndoSlotEntry(slotIndex, 0, -1, -1, 0, false);
    }

    public void RecordPurgeProgress(long purgedTxId, int reclaimedHistoryEntries, int newHeadPageId)
    {
        if (purgedTxId < LastPurgedTxId)
        {
            throw new ArgumentOutOfRangeException(nameof(purgedTxId), "Purged transaction ID cannot regress.");
        }

        if (reclaimedHistoryEntries < 0 || reclaimedHistoryEntries > HistoryLength)
        {
            throw new ArgumentOutOfRangeException(nameof(reclaimedHistoryEntries), "Reclaimed count exceeds history length.");
        }

        LastPurgedTxId = purgedTxId;
        HistoryLength -= reclaimedHistoryEntries;
        if (HistoryLength == 0)
        {
            HistoryHeadPageId = -1;
            HistoryTailPageId = -1;
        }
        else if (newHeadPageId >= 0)
        {
            HistoryHeadPageId = newHeadPageId;
        }
    }

    public void UpdateCheckpointLsn(long lsn)
    {
        if (lsn < LastCheckpointLsn)
        {
            throw new ArgumentOutOfRangeException(nameof(lsn), "Checkpoint LSN cannot move backwards.");
        }

        LastCheckpointLsn = lsn;
    }

    public void TransitionState(RollbackSegmentState target)
    {
        if (target == State)
        {
            return;
        }

        bool allowed = (State, target) switch
        {
            (RollbackSegmentState.Active, RollbackSegmentState.Draining) => true,
            (RollbackSegmentState.Draining, RollbackSegmentState.Active) => true,
            (RollbackSegmentState.Draining, RollbackSegmentState.Truncating) => ActiveSlotCount == 0,
            (RollbackSegmentState.Truncating, RollbackSegmentState.Offline) => ActiveSlotCount == 0 && HistoryLength == 0,
            (RollbackSegmentState.Truncating, RollbackSegmentState.Active) => true,
            (RollbackSegmentState.Offline, RollbackSegmentState.Active) => true,
            _ => false
        };

        if (!allowed)
        {
            throw new InvalidOperationException(
                $"Invalid rollback segment transition from {State} to {target} (active={ActiveSlotCount}, history={HistoryLength}).");
        }

        State = target;
    }

    public byte[] Serialize()
    {
        int payloadSize = FixedHeaderSize + (MaxSlots * SlotByteSize);
        byte[] buffer = new byte[payloadSize + ChecksumSize];
        Span<byte> span = buffer.AsSpan();

        BinaryPrimitives.WriteUInt32LittleEndian(span[0..4], MagicNumber);
        BinaryPrimitives.WriteUInt16LittleEndian(span[4..6], FormatVersion);
        span[6] = (byte)State;
        span[7] = 0;
        BinaryPrimitives.WriteInt32LittleEndian(span[8..12], SegmentId);
        BinaryPrimitives.WriteInt32LittleEndian(span[12..16], MaxSlots);
        BinaryPrimitives.WriteInt32LittleEndian(span[16..20], HistoryHeadPageId);
        BinaryPrimitives.WriteInt32LittleEndian(span[20..24], HistoryTailPageId);
        BinaryPrimitives.WriteInt64LittleEndian(span[24..32], HistoryLength);
        BinaryPrimitives.WriteInt64LittleEndian(span[32..40], LastPurgedTxId);
        BinaryPrimitives.WriteInt64LittleEndian(span[40..48], LastCheckpointLsn);
        BinaryPrimitives.WriteInt64LittleEndian(span[48..56], ActiveSlotCount);

        int offset = FixedHeaderSize;
        for (int i = 0; i < MaxSlots; i++)
        {
            UndoSlotEntry slot = _slots[i];
            BinaryPrimitives.WriteInt64LittleEndian(span.Slice(offset, 8), slot.TxId);
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(offset + 8, 4), slot.FirstPageId);
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(offset + 12, 4), slot.LastPageId);
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(offset + 16, 4), slot.RecordCount);
            span[offset + 20] = slot.IsActive ? (byte)1 : (byte)0;
            span[offset + 21] = 0;
            span[offset + 22] = 0;
            span[offset + 23] = 0;
            offset += SlotByteSize;
        }

        uint checksum = ComputeChecksum(span[..payloadSize]);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(payloadSize, ChecksumSize), checksum);
        return buffer;
    }

    public static RollbackSegmentHeader Deserialize(ReadOnlySpan<byte> buffer)
    {
        if (buffer.Length < FixedHeaderSize + ChecksumSize)
        {
            throw new InvalidDataException("Rollback segment header buffer is too short.");
        }

        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(buffer[0..4]);
        if (magic != MagicNumber)
        {
            throw new InvalidDataException($"Invalid rollback segment magic: 0x{magic:X8}.");
        }

        ushort version = BinaryPrimitives.ReadUInt16LittleEndian(buffer[4..6]);
        if (version != FormatVersion)
        {
            throw new InvalidDataException($"Unsupported rollback segment version: {version}.");
        }

        int maxSlots = BinaryPrimitives.ReadInt32LittleEndian(buffer[12..16]);
        int expectedPayload = FixedHeaderSize + (maxSlots * SlotByteSize);
        if (maxSlots <= 0 || maxSlots > 1024 || buffer.Length != expectedPayload + ChecksumSize)
        {
            throw new InvalidDataException("Rollback segment header length does not match declared slot count.");
        }

        uint expectedChecksum = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(expectedPayload, ChecksumSize));
        uint actualChecksum = ComputeChecksum(buffer[..expectedPayload]);
        if (expectedChecksum != actualChecksum)
        {
            throw new InvalidDataException(
                $"Rollback segment header checksum mismatch (expected 0x{expectedChecksum:X8}, actual 0x{actualChecksum:X8}).");
        }

        int segmentId = BinaryPrimitives.ReadInt32LittleEndian(buffer[8..12]);
        var header = new RollbackSegmentHeader(segmentId, maxSlots)
        {
            State = (RollbackSegmentState)buffer[6],
            HistoryHeadPageId = BinaryPrimitives.ReadInt32LittleEndian(buffer[16..20]),
            HistoryTailPageId = BinaryPrimitives.ReadInt32LittleEndian(buffer[20..24]),
            HistoryLength = BinaryPrimitives.ReadInt64LittleEndian(buffer[24..32]),
            LastPurgedTxId = BinaryPrimitives.ReadInt64LittleEndian(buffer[32..40]),
            LastCheckpointLsn = BinaryPrimitives.ReadInt64LittleEndian(buffer[40..48])
        };

        int offset = FixedHeaderSize;
        for (int i = 0; i < maxSlots; i++)
        {
            long txId = BinaryPrimitives.ReadInt64LittleEndian(buffer.Slice(offset, 8));
            int firstPage = BinaryPrimitives.ReadInt32LittleEndian(buffer.Slice(offset + 8, 4));
            int lastPage = BinaryPrimitives.ReadInt32LittleEndian(buffer.Slice(offset + 12, 4));
            int recordCount = BinaryPrimitives.ReadInt32LittleEndian(buffer.Slice(offset + 16, 4));
            bool isActive = buffer[offset + 20] != 0;
            header._slots[i] = new UndoSlotEntry(i, txId, firstPage, lastPage, recordCount, isActive);
            offset += SlotByteSize;
        }

        return header;
    }

    private void ValidateSlotIndex(int slotIndex)
    {
        if (slotIndex < 0 || slotIndex >= MaxSlots)
        {
            throw new ArgumentOutOfRangeException(nameof(slotIndex), $"Slot index must be between 0 and {MaxSlots - 1}.");
        }
    }

    private static void ValidateTxAndPage(long txId, int firstPageId)
    {
        if (txId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(txId), "Transaction ID must be positive.");
        }

        if (firstPageId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(firstPageId), "First page ID must be non-negative.");
        }
    }

    private void EnsureTxNotBound(long txId)
    {
        for (int i = 0; i < _slots.Length; i++)
        {
            if (_slots[i].IsActive && _slots[i].TxId == txId)
            {
                throw new InvalidOperationException($"Transaction {txId} already occupies slot {i}.");
            }
        }
    }

    private static uint ComputeChecksum(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        for (int i = 0; i < data.Length; i++)
        {
            crc ^= data[i];
            for (int bit = 0; bit < 8; bit++)
            {
                uint mask = (uint)-(int)(crc & 1u);
                crc = (crc >> 1) ^ (0xEDB88320u & mask);
            }
        }

        return ~crc;
    }
}
