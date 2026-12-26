using System;
using System.Buffers.Binary;
using System.Collections.Generic;

namespace Strata.Core.Storage;

public sealed record CompactionResult(
    int LiveRecordsCount,
    int FreeBytesBefore,
    int FreeBytesAfter,
    int ReclaimedBytes);

/// <summary>
/// Desfragmentador in-place para SlottedPage que preserva os índices dos slots existentes
/// enquanto consolida o espaço morto deixado por exclusões.
/// </summary>
public static class SlottedPageCompactor
{
    private const ushort DeletedMarker = 0xFFFF;

    public static CompactionResult CompactPreservingSlotIds(SlottedPage page)
    {
        ArgumentNullException.ThrowIfNull(page);
        int freeBefore = page.FreeSpaceBytes;
        int slotCount = page.SlotCount;
        PageId nextPage = page.NextPageId;

        List<(int SlotIndex, byte[] Payload)> entries = new(slotCount);
        int liveCount = 0;
        for (int i = 0; i < slotCount; i++)
        {
            if (page.TryGetRecord(i, out ReadOnlySpan<byte> rec))
            {
                entries.Add((i, rec.ToArray()));
                liveCount += 1;
            }
            else
            {
                entries.Add((i, Array.Empty<byte>()));
            }
        }

        byte[] raw = page.RawBytes;
        int headerPlusDir = SlottedPage.HeaderSize + slotCount * SlottedPage.SlotEntrySize;
        Array.Clear(raw, headerPlusDir, PageManager.PageSize - headerPlusDir);

        BinaryPrimitives.WriteInt32LittleEndian(raw.AsSpan(0, 4), nextPage.Value);
        BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(4, 2), (ushort)slotCount);
        BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(6, 2), (ushort)headerPlusDir);

        int writeEnd = PageManager.PageSize;
        foreach ((int slotIdx, byte[] payload) in entries)
        {
            int slotOffset = SlottedPage.HeaderSize + slotIdx * SlottedPage.SlotEntrySize;
            if (payload.Length == 0)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(slotOffset, 2), DeletedMarker);
                BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(slotOffset + 2, 2), 0);
                continue;
            }

            writeEnd -= payload.Length;
            payload.CopyTo(raw.AsSpan(writeEnd, payload.Length));
            BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(slotOffset, 2), (ushort)writeEnd);
            BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(slotOffset + 2, 2), (ushort)payload.Length);
        }

        BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(8, 2), (ushort)writeEnd);
        int freeAfter = page.FreeSpaceBytes;
        return new CompactionResult(liveCount, freeBefore, freeAfter, Math.Max(0, freeAfter - freeBefore));
    }

    public static bool TryReplaceRecordInPage(SlottedPage page, int slotIndex, ReadOnlySpan<byte> newData)
    {
        ArgumentNullException.ThrowIfNull(page);
        if (!page.TryGetRecord(slotIndex, out ReadOnlySpan<byte> current))
        {
            return false;
        }

        byte[] raw = page.RawBytes;
        int slotOffset = SlottedPage.HeaderSize + slotIndex * SlottedPage.SlotEntrySize;
        ushort offset = BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(slotOffset, 2));

        if (newData.Length <= current.Length && newData.Length > 0)
        {
            newData.CopyTo(raw.AsSpan(offset, newData.Length));
            BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(slotOffset + 2, 2), (ushort)newData.Length);
            return true;
        }

        byte[] backup = (byte[])raw.Clone();
        page.DeleteRecord(slotIndex);
        CompactPreservingSlotIds(page);
        if (page.FreeSpaceBytes >= newData.Length && newData.Length > 0)
        {
            int newEnd = PageManager.PageSize;
            for (int i = 0; i < page.SlotCount; i++)
            {
                int off = SlottedPage.HeaderSize + i * SlottedPage.SlotEntrySize;
                ushort recOff = BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(off, 2));
                if (recOff != DeletedMarker && recOff < newEnd)
                {
                    newEnd = recOff;
                }
            }
            int targetOff = newEnd - newData.Length;
            int minDataStart = SlottedPage.HeaderSize + page.SlotCount * SlottedPage.SlotEntrySize;
            if (targetOff >= minDataStart)
            {
                newData.CopyTo(raw.AsSpan(targetOff, newData.Length));
                BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(slotOffset, 2), (ushort)targetOff);
                BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(slotOffset + 2, 2), (ushort)newData.Length);
                BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(8, 2), (ushort)targetOff);
                return true;
            }
        }

        backup.CopyTo(raw, 0);
        return false;
    }
}
