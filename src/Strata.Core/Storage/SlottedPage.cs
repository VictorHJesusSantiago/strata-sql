using System;
using System.Buffers.Binary;
using System.Collections.Generic;

namespace Strata.Core.Storage;

/// <summary>
/// Página com slots (Slotted Page) de 4.096 bytes para registros de tamanho variável.
/// Cabeçalho (16 bytes): NextPageId (4), SlotCount (2), FreeSpaceStart (2), FreeSpaceEnd (2), Flags (2), Reserved (4).
/// </summary>
public sealed class SlottedPage
{
    public const int HeaderSize = 16;
    public const int SlotEntrySize = 4;
    private const int NextPageOffset = 0;
    private const int SlotCountOffset = 4;
    private const int FreeStartOffset = 6;
    private const int FreeEndOffset = 8;
    private const ushort DeletedSlotMarker = 0xFFFF;

    private readonly byte[] _buffer;

    public SlottedPage(byte[] buffer)
    {
        if (buffer.Length != PageManager.PageSize)
        {
            throw new ArgumentException($"Buffer deve ter {PageManager.PageSize} bytes.", nameof(buffer));
        }
        _buffer = buffer;
    }

    public static SlottedPage InitializeNew()
    {
        byte[] buf = new byte[PageManager.PageSize];
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(NextPageOffset, 4), PageId.Invalid.Value);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(SlotCountOffset, 2), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(FreeStartOffset, 2), HeaderSize);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(FreeEndOffset, 2), (ushort)PageManager.PageSize);
        return new SlottedPage(buf);
    }

    public byte[] RawBytes => _buffer;

    public PageId NextPageId
    {
        get => new(BinaryPrimitives.ReadInt32LittleEndian(_buffer.AsSpan(NextPageOffset, 4)));
        set => BinaryPrimitives.WriteInt32LittleEndian(_buffer.AsSpan(NextPageOffset, 4), value.Value);
    }

    public int SlotCount
    {
        get => BinaryPrimitives.ReadUInt16LittleEndian(_buffer.AsSpan(SlotCountOffset, 2));
        private set => BinaryPrimitives.WriteUInt16LittleEndian(_buffer.AsSpan(SlotCountOffset, 2), (ushort)value);
    }

    private int FreeSpaceStart
    {
        get => BinaryPrimitives.ReadUInt16LittleEndian(_buffer.AsSpan(FreeStartOffset, 2));
        set => BinaryPrimitives.WriteUInt16LittleEndian(_buffer.AsSpan(FreeStartOffset, 2), (ushort)value);
    }

    private int FreeSpaceEnd
    {
        get => BinaryPrimitives.ReadUInt16LittleEndian(_buffer.AsSpan(FreeEndOffset, 2));
        set => BinaryPrimitives.WriteUInt16LittleEndian(_buffer.AsSpan(FreeEndOffset, 2), (ushort)value);
    }

    public int FreeSpaceBytes => Math.Max(0, FreeSpaceEnd - FreeSpaceStart);

    public bool TryInsert(ReadOnlySpan<byte> record, out int slotIndex)
    {
        int needed = record.Length + SlotEntrySize;
        if (record.Length == 0 || FreeSpaceBytes < needed)
        {
            slotIndex = -1;
            return false;
        }

        int newEnd = FreeSpaceEnd - record.Length;
        record.CopyTo(_buffer.AsSpan(newEnd, record.Length));

        int idx = SlotCount;
        int slotOffset = HeaderSize + idx * SlotEntrySize;
        BinaryPrimitives.WriteUInt16LittleEndian(_buffer.AsSpan(slotOffset, 2), (ushort)newEnd);
        BinaryPrimitives.WriteUInt16LittleEndian(_buffer.AsSpan(slotOffset + 2, 2), (ushort)record.Length);

        SlotCount = idx + 1;
        FreeSpaceStart = slotOffset + SlotEntrySize;
        FreeSpaceEnd = newEnd;
        slotIndex = idx;
        return true;
    }

    public bool TryGetRecord(int slotIndex, out ReadOnlySpan<byte> record)
    {
        if (slotIndex < 0 || slotIndex >= SlotCount)
        {
            record = default;
            return false;
        }

        int slotOffset = HeaderSize + slotIndex * SlotEntrySize;
        ushort offset = BinaryPrimitives.ReadUInt16LittleEndian(_buffer.AsSpan(slotOffset, 2));
        ushort length = BinaryPrimitives.ReadUInt16LittleEndian(_buffer.AsSpan(slotOffset + 2, 2));

        if (offset == DeletedSlotMarker || length == 0 || offset + length > PageManager.PageSize)
        {
            record = default;
            return false;
        }

        record = _buffer.AsSpan(offset, length);
        return true;
    }

    public bool DeleteRecord(int slotIndex)
    {
        if (slotIndex < 0 || slotIndex >= SlotCount)
        {
            return false;
        }
        int slotOffset = HeaderSize + slotIndex * SlotEntrySize;
        ushort offset = BinaryPrimitives.ReadUInt16LittleEndian(_buffer.AsSpan(slotOffset, 2));
        if (offset == DeletedSlotMarker)
        {
            return false;
        }
        BinaryPrimitives.WriteUInt16LittleEndian(_buffer.AsSpan(slotOffset, 2), DeletedSlotMarker);
        BinaryPrimitives.WriteUInt16LittleEndian(_buffer.AsSpan(slotOffset + 2, 2), 0);
        return true;
    }

    public IReadOnlyList<(int SlotIndex, byte[] Data)> EnumerateLiveRecords()
    {
        List<(int, byte[])> items = new();
        int count = SlotCount;
        for (int i = 0; i < count; i++)
        {
            if (TryGetRecord(i, out ReadOnlySpan<byte> rec))
            {
                items.Add((i, rec.ToArray()));
            }
        }
        return items;
    }
}
