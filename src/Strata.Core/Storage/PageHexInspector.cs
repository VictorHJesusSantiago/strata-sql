using System;
using System.Buffers.Binary;
using System.Text;

namespace Strata.Core.Storage;

public sealed record PageInspectionReport(
    int PageId,
    bool IsHeaderPage,
    string MagicOrNextPage,
    int FormatVersion,
    int SlotCount,
    int FreeSpaceBytes);

/// <summary>
/// Utilitário de diagnóstico em baixo nível para inspecionar cabeçalhos, slots
/// e gerar dumps hexadecimais/ASCII legíveis de qualquer página de 4.096 bytes.
/// </summary>
public static class PageHexInspector
{
    public static PageInspectionReport InspectBuffer(PageId pageId, ReadOnlySpan<byte> pageBytes)
    {
        if (pageBytes.Length != PageManager.PageSize)
        {
            throw new StrataStorageException("ST1301", $"Página deve conter exatamente {PageManager.PageSize} bytes.");
        }

        if (pageId.Value == 0)
        {
            string magic = Encoding.ASCII.GetString(pageBytes.Slice(0, 4));
            int version = BinaryPrimitives.ReadInt32LittleEndian(pageBytes.Slice(4, 4));
            int totalPages = BinaryPrimitives.ReadInt32LittleEndian(pageBytes.Slice(8, 4));
            return new PageInspectionReport(0, true, magic, version, totalPages, PageManager.PageSize - 64);
        }

        SlottedPage slotted = new(pageBytes.ToArray());
        return new PageInspectionReport(
            pageId.Value,
            false,
            $"next={slotted.NextPageId.Value}",
            PageManager.FormatVersion,
            slotted.SlotCount,
            slotted.FreeSpaceBytes);
    }

    public static string FormatHexDump(ReadOnlySpan<byte> data, int maxBytes = 256, int bytesPerRow = 16)
    {
        if (bytesPerRow < 4 || bytesPerRow > 32)
        {
            bytesPerRow = 16;
        }
        int limit = Math.Min(data.Length, Math.Max(0, maxBytes));
        StringBuilder sb = new();

        for (int offset = 0; offset < limit; offset += bytesPerRow)
        {
            int count = Math.Min(bytesPerRow, limit - offset);
            sb.Append($"{offset:X4}: ");
            for (int i = 0; i < bytesPerRow; i++)
            {
                if (i < count)
                {
                    sb.Append($"{data[offset + i]:X2} ");
                }
                else
                {
                    sb.Append("   ");
                }
            }
            sb.Append(" |");
            for (int i = 0; i < count; i++)
            {
                byte b = data[offset + i];
                char c = b >= 32 && b <= 126 ? (char)b : '.';
                sb.Append(c);
            }
            sb.AppendLine("|");
        }
        return sb.ToString().TrimEnd();
    }

    public static string FormatPageDiagnostic(PageManager pages, PageId pageId)
    {
        ArgumentNullException.ThrowIfNull(pages);
        byte[] buffer = new byte[PageManager.PageSize];
        pages.ReadPage(pageId, buffer);
        PageInspectionReport rep = InspectBuffer(pageId, buffer);

        StringBuilder sb = new();
        sb.AppendLine($"=== Inspeção da Página {rep.PageId} ===");
        sb.AppendLine($"Tipo     : {(rep.IsHeaderPage ? "Cabeçalho do Arquivo" : "Slotted Page")}");
        sb.AppendLine($"Info     : {rep.MagicOrNextPage} | Versão: v{rep.FormatVersion}");
        sb.AppendLine(rep.IsHeaderPage
            ? $"Páginas  : {rep.SlotCount}"
            : $"Slots    : {rep.SlotCount} | Espaço livre: {rep.FreeSpaceBytes} bytes");
        sb.AppendLine("Hex (primeiros 64 bytes):");
        sb.AppendLine(FormatHexDump(buffer, maxBytes: 64));
        sb.AppendLine($"Ocupação não-nula: {ComputeNonZeroPercentage(buffer):F1}%");
        return sb.ToString().TrimEnd();
    }

    public static double ComputeNonZeroPercentage(ReadOnlySpan<byte> pageBytes)
    {
        if (pageBytes.Length == 0)
        {
            return 0.0;
        }
        int nonZero = 0;
        foreach (byte b in pageBytes)
        {
            if (b != 0)
            {
                nonZero += 1;
            }
        }
        return (nonZero * 100.0) / pageBytes.Length;
    }
}
