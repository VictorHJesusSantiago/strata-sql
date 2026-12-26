using System;
using System.Buffers.Binary;
using System.Collections.Generic;

namespace Strata.Core.Storage;

/// <summary>
/// Encadeia páginas de overflow em disco para armazenar valores TEXT ou blobs que excedem
/// a capacidade de uma única página de 4.096 bytes.
/// </summary>
public static class OverflowPageChain
{
    private const int OverflowHeaderSize = 12; // NextPageId (4), ChunkLen (2), TotalLen/Magic (4 + 2)
    private const ushort ChunkMagic = 0x4F56; // "OV"
    public const int MaxPayloadPerPage = PageManager.PageSize - OverflowHeaderSize;

    public static PageId WriteLargePayload(PageManager pages, ReadOnlySpan<byte> payload)
    {
        ArgumentNullException.ThrowIfNull(pages);
        if (payload.Length == 0)
        {
            throw new StrataStorageException("ST1201", "Payload de overflow não pode ser vazio.");
        }

        int totalLen = payload.Length;
        int chunkCount = (totalLen + MaxPayloadPerPage - 1) / MaxPayloadPerPage;
        List<PageId> pageIds = new(chunkCount);
        for (int i = 0; i < chunkCount; i++)
        {
            pageIds.Add(pages.AllocatePage());
        }

        int offset = 0;
        for (int i = 0; i < chunkCount; i++)
        {
            int take = Math.Min(MaxPayloadPerPage, totalLen - offset);
            PageId nextId = i + 1 < chunkCount ? pageIds[i + 1] : PageId.Invalid;

            byte[] pageBuf = new byte[PageManager.PageSize];
            BinaryPrimitives.WriteInt32LittleEndian(pageBuf.AsSpan(0, 4), nextId.Value);
            BinaryPrimitives.WriteUInt16LittleEndian(pageBuf.AsSpan(4, 2), (ushort)take);
            BinaryPrimitives.WriteUInt16LittleEndian(pageBuf.AsSpan(6, 2), ChunkMagic);
            BinaryPrimitives.WriteInt32LittleEndian(pageBuf.AsSpan(8, 4), i == 0 ? totalLen : 0);

            payload.Slice(offset, take).CopyTo(pageBuf.AsSpan(OverflowHeaderSize, take));
            pages.WritePage(pageIds[i], pageBuf);
            offset += take;
        }

        return pageIds[0];
    }

    public static byte[] ReadLargePayload(PageManager pages, PageId firstPageId)
    {
        ArgumentNullException.ThrowIfNull(pages);
        if (!firstPageId.IsValid)
        {
            throw new StrataStorageException("ST1202", "Página inicial de overflow inválida.");
        }

        List<byte> assembled = new();
        HashSet<int> visited = new();
        PageId current = firstPageId;
        int expectedTotal = -1;
        byte[] buf = new byte[PageManager.PageSize];

        while (current.IsValid)
        {
            if (!visited.Add(current.Value))
            {
                throw new StrataStorageException("ST1203", $"Ciclo detectado na cadeia de overflow na página {current}.");
            }

            pages.ReadPage(current, buf);
            int nextVal = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(0, 4));
            ushort chunkLen = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(4, 2));
            ushort magic = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(6, 2));
            int declaredTotal = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(8, 4));

            if (magic != ChunkMagic || chunkLen == 0 || chunkLen > MaxPayloadPerPage)
            {
                throw new StrataStorageException("ST1204", $"Página de overflow {current} corrompida ou inválida.");
            }
            if (expectedTotal < 0 && declaredTotal > 0)
            {
                expectedTotal = declaredTotal;
            }

            for (int i = 0; i < chunkLen; i++)
            {
                assembled.Add(buf[OverflowHeaderSize + i]);
            }
            current = new PageId(nextVal);
        }

        if (expectedTotal > 0 && assembled.Count != expectedTotal)
        {
            throw new StrataStorageException("ST1205", $"Payload de overflow truncado: esperado {expectedTotal} bytes, lido {assembled.Count}.");
        }
        return assembled.ToArray();
    }

    public static int CountChainPages(PageManager pages, PageId firstPageId)
    {
        ArgumentNullException.ThrowIfNull(pages);
        int count = 0;
        HashSet<int> visited = new();
        PageId current = firstPageId;
        byte[] buf = new byte[PageManager.PageSize];

        while (current.IsValid)
        {
            if (!visited.Add(current.Value))
            {
                throw new StrataStorageException("ST1203", "Ciclo detectado na cadeia de overflow.");
            }
            pages.ReadPage(current, buf);
            ushort magic = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(6, 2));
            if (magic != ChunkMagic)
            {
                throw new StrataStorageException("ST1204", $"Página {current} não pertence a uma cadeia de overflow.");
            }
            count += 1;
            current = new PageId(BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(0, 4)));
        }
        return count;
    }
}
