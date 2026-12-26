using System;
using System.Collections.Generic;
using System.Numerics;

namespace Strata.Core.Storage.Checksums;

public enum AlignmentFailureReason
{
    None = 0,
    NegativeOffset = 1,
    NonPositiveLength = 2,
    OffsetOverflow = 3,
    NotSectorAligned = 4,
    NotPageAligned = 5,
    NotExtentAligned = 6
}

public readonly record struct PageIoLayout(
    long FileOffset,
    int ByteLength,
    int StartPageId,
    int PageCount,
    int EndPageIdExclusive,
    long SectorOffset,
    int SectorCount,
    int StartExtentId,
    int ExtentOffsetPages,
    bool SpansExtentBoundary);

public readonly record struct AlignmentValidationResult(
    bool IsValid,
    AlignmentFailureReason FailureReason,
    PageIoLayout? Layout,
    string Message);

public readonly record struct AlignedSectorWindow(
    long LogicalOffset,
    int LogicalLength,
    long AlignedStartOffset,
    int AlignedByteLength,
    int LeadingTrimBytes,
    int TrailingPadBytes,
    int AffectedPageStart,
    int AffectedPageCount);

public sealed record FileAlignmentReport(
    bool IsValid,
    long FileLengthBytes,
    long PhysicalPageCount,
    long TrailingUnalignedBytes,
    bool HasPartialSector,
    long CompleteExtents,
    int ResidualPagesInLastExtent,
    IReadOnlyList<string> Issues);

/// <summary>
/// Valida alinhamento físico de setores, páginas, extensões (extents) e janelas de I/O direto,
/// decompondo acessos desalinhados em janelas Read-Modify-Write seguras e auditando geometria de arquivos.
/// </summary>
public sealed class PageAlignmentValidator
{
    public const int DefaultSectorSize = 512;
    public const int DefaultExtentPages = 8;

    public PageAlignmentValidator(
        int pageSize = PageManager.PageSize,
        int sectorSize = DefaultSectorSize,
        int extentPages = DefaultExtentPages)
    {
        if (!IsPowerOfTwo(sectorSize) || sectorSize < 512 || sectorSize > 65536)
        {
            throw new StrataStorageException(
                "ST6401",
                $"Tamanho de setor inválido: {sectorSize}. Deve ser potência de 2 entre 512 e 65536.");
        }
        if (!IsPowerOfTwo(pageSize) || pageSize < sectorSize || pageSize > 1_048_576)
        {
            throw new StrataStorageException(
                "ST6401",
                $"Tamanho de página inválido: {pageSize}. Deve ser potência de 2 >= {sectorSize} e <= 1048576.");
        }
        if (extentPages < 1 || extentPages > 4096)
        {
            throw new StrataStorageException(
                "ST6401",
                $"Quantidade de páginas por extent inválida: {extentPages}.");
        }

        SectorSize = sectorSize;
        PageSize = pageSize;
        ExtentPages = extentPages;
    }

    public int SectorSize { get; }

    public int PageSize { get; }

    public int ExtentPages { get; }

    public int SectorsPerPage => PageSize / SectorSize;

    public long ExtentSizeBytes => (long)PageSize * ExtentPages;

    public static bool IsPowerOfTwo(long value)
    {
        return value > 0 && BitOperations.IsPow2((ulong)value);
    }

    public static bool IsAlignedTo(long value, long alignment)
    {
        if (!IsPowerOfTwo(alignment))
        {
            throw new StrataStorageException(
                "ST6402",
                $"Alinhamento deve ser uma potência de 2 positiva (recebido {alignment}).");
        }
        if (value < 0)
        {
            return false;
        }

        return (value & (alignment - 1L)) == 0L;
    }

    public static long AlignDown(long value, long alignment)
    {
        if (!IsPowerOfTwo(alignment))
        {
            throw new StrataStorageException(
                "ST6402",
                $"Alinhamento deve ser uma potência de 2 positiva (recebido {alignment}).");
        }
        if (value < 0)
        {
            throw new StrataStorageException("ST6403", $"Valor não pode ser negativo para AlignDown: {value}.");
        }

        return value & ~(alignment - 1L);
    }

    public static long AlignUp(long value, long alignment)
    {
        if (!IsPowerOfTwo(alignment))
        {
            throw new StrataStorageException(
                "ST6402",
                $"Alinhamento deve ser uma potência de 2 positiva (recebido {alignment}).");
        }
        if (value < 0)
        {
            throw new StrataStorageException("ST6403", $"Valor não pode ser negativo para AlignUp: {value}.");
        }

        long mask = alignment - 1L;
        if (value > long.MaxValue - mask)
        {
            throw new StrataStorageException(
                "ST6403",
                $"Estouro aritmético ao alinhar {value} para cima em fronteira de {alignment} bytes.");
        }

        return (value + mask) & ~mask;
    }

    public static long ComputePaddingBytes(long length, long alignment)
    {
        return AlignUp(length, alignment) - length;
    }

    public bool IsSectorAligned(long offsetOrLength)
    {
        return IsAlignedTo(offsetOrLength, SectorSize);
    }

    public bool IsPageAligned(long offsetOrLength)
    {
        return IsAlignedTo(offsetOrLength, PageSize);
    }

    public bool IsExtentAligned(long offsetOrLength)
    {
        if (offsetOrLength < 0)
        {
            return false;
        }
        return offsetOrLength % ExtentSizeBytes == 0L;
    }

    public long GetPageFileOffset(int pageId)
    {
        if (pageId < 0)
        {
            throw new StrataStorageException("ST6404", $"PageId inválido para cálculo de offset: {pageId}.");
        }
        return (long)pageId * PageSize;
    }

    public int GetPageIdForOffset(long alignedFileOffset)
    {
        if (alignedFileOffset < 0 || !IsPageAligned(alignedFileOffset))
        {
            throw new StrataStorageException(
                "ST6404",
                $"Offset de arquivo {alignedFileOffset} não está alinhado à página de {PageSize} bytes.");
        }

        long pageId = alignedFileOffset / PageSize;
        if (pageId > int.MaxValue)
        {
            throw new StrataStorageException("ST6404", $"PageId excede o limite de Int32: {pageId}.");
        }
        return (int)pageId;
    }

    public AlignmentValidationResult TryValidateIoRequest(
        long fileOffset,
        int byteLength,
        bool requirePageAlignment = true,
        bool requireExtentAlignment = false)
    {
        if (fileOffset < 0)
        {
            return new AlignmentValidationResult(
                false,
                AlignmentFailureReason.NegativeOffset,
                null,
                $"Offset de I/O negativo: {fileOffset}.");
        }
        if (byteLength <= 0)
        {
            return new AlignmentValidationResult(
                false,
                AlignmentFailureReason.NonPositiveLength,
                null,
                $"Comprimento de I/O deve ser positivo (recebido {byteLength}).");
        }
        if (fileOffset > long.MaxValue - byteLength)
        {
            return new AlignmentValidationResult(
                false,
                AlignmentFailureReason.OffsetOverflow,
                null,
                "Intervalo de I/O causa overflow de Int64.");
        }
        if (!IsSectorAligned(fileOffset) || !IsSectorAligned(byteLength))
        {
            return new AlignmentValidationResult(
                false,
                AlignmentFailureReason.NotSectorAligned,
                null,
                $"I/O desalinhado ao setor de {SectorSize} bytes (offset={fileOffset}, len={byteLength}).");
        }
        if (requirePageAlignment && (!IsPageAligned(fileOffset) || !IsPageAligned(byteLength)))
        {
            return new AlignmentValidationResult(
                false,
                AlignmentFailureReason.NotPageAligned,
                null,
                $"I/O desalinhado à página de {PageSize} bytes (offset={fileOffset}, len={byteLength}).");
        }
        if (requireExtentAlignment && (!IsExtentAligned(fileOffset) || !IsExtentAligned(byteLength)))
        {
            return new AlignmentValidationResult(
                false,
                AlignmentFailureReason.NotExtentAligned,
                null,
                $"I/O desalinhado ao extent de {ExtentSizeBytes} bytes (offset={fileOffset}, len={byteLength}).");
        }

        long rawStartPage = fileOffset / PageSize;
        long rawEndPage = (fileOffset + byteLength - 1L) / PageSize;
        if (rawStartPage > int.MaxValue || rawEndPage >= int.MaxValue)
        {
            return new AlignmentValidationResult(
                false,
                AlignmentFailureReason.OffsetOverflow,
                null,
                "Índices de página excedem o limite de Int32.");
        }

        int startPage = (int)rawStartPage;
        int endPageExclusive = (int)rawEndPage + 1;
        int pageCount = endPageExclusive - startPage;
        int startExtent = startPage / ExtentPages;
        int endExtent = (endPageExclusive - 1) / ExtentPages;
        int extentOffsetPages = startPage % ExtentPages;

        PageIoLayout layout = new(
            fileOffset,
            byteLength,
            startPage,
            pageCount,
            endPageExclusive,
            fileOffset / SectorSize,
            byteLength / SectorSize,
            startExtent,
            extentOffsetPages,
            endExtent != startExtent);

        return new AlignmentValidationResult(true, AlignmentFailureReason.None, layout, "Alinhamento de I/O válido.");
    }

    public PageIoLayout ValidateIoRequest(
        long fileOffset,
        int byteLength,
        bool requirePageAlignment = true,
        bool requireExtentAlignment = false)
    {
        AlignmentValidationResult result = TryValidateIoRequest(
            fileOffset,
            byteLength,
            requirePageAlignment,
            requireExtentAlignment);
        if (!result.IsValid || !result.Layout.HasValue)
        {
            throw new StrataStorageException("ST6405", result.Message);
        }

        return result.Layout.Value;
    }

    public AlignedSectorWindow DecomposeToAlignedWindow(long logicalOffset, int logicalLength, bool alignToPage = false)
    {
        if (logicalOffset < 0)
        {
            throw new StrataStorageException("ST6403", $"Offset lógico negativo: {logicalOffset}.");
        }
        if (logicalLength <= 0)
        {
            throw new StrataStorageException("ST6403", $"Comprimento lógico deve ser positivo (recebido {logicalLength}).");
        }
        if (logicalOffset > long.MaxValue - logicalLength)
        {
            throw new StrataStorageException("ST6403", "Janela lógica causa overflow de Int64.");
        }

        long boundary = alignToPage ? PageSize : SectorSize;
        long alignedStart = AlignDown(logicalOffset, boundary);
        long logicalEnd = logicalOffset + logicalLength;
        long alignedEnd = AlignUp(logicalEnd, boundary);
        long spanLength = alignedEnd - alignedStart;
        if (spanLength > int.MaxValue)
        {
            throw new StrataStorageException("ST6403", $"Janela alinhada excede limite de Int32: {spanLength}.");
        }

        long firstAffectedPage = logicalOffset / PageSize;
        long lastAffectedPage = (logicalEnd - 1L) / PageSize;
        return new AlignedSectorWindow(
            logicalOffset,
            logicalLength,
            alignedStart,
            (int)spanLength,
            (int)(logicalOffset - alignedStart),
            (int)(alignedEnd - logicalEnd),
            checked((int)firstAffectedPage),
            checked((int)(lastAffectedPage - firstAffectedPage + 1L)));
    }

    public FileAlignmentReport ValidateFileGeometry(
        long fileLengthBytes,
        int? expectedPageCount = null,
        bool requireHeaderPage = true)
    {
        if (fileLengthBytes < 0)
        {
            throw new StrataStorageException("ST6406", $"Tamanho de arquivo negativo inválido: {fileLengthBytes}.");
        }
        if (expectedPageCount.HasValue && expectedPageCount.Value < 0)
        {
            throw new StrataStorageException(
                "ST6406",
                $"Contagem esperada de páginas inválida: {expectedPageCount.Value}.");
        }

        List<string> issues = new();
        long physicalPages = fileLengthBytes / PageSize;
        long trailingBytes = fileLengthBytes % PageSize;
        bool hasPartialSector = fileLengthBytes % SectorSize != 0L;

        if (requireHeaderPage && fileLengthBytes < PageSize)
        {
            issues.Add($"Arquivo possui {fileLengthBytes} bytes, inferior a uma página de cabeçalho ({PageSize} bytes).");
        }
        if (hasPartialSector)
        {
            issues.Add($"Arquivo termina em setor incompleto ({fileLengthBytes % SectorSize} bytes excedentes de {SectorSize}).");
        }
        if (trailingBytes != 0L)
        {
            issues.Add($"Arquivo possui cauda desalinhada de {trailingBytes} bytes após {physicalPages} páginas.");
        }
        if (expectedPageCount.HasValue && physicalPages != expectedPageCount.Value)
        {
            issues.Add($"Contagem física de páginas ({physicalPages}) diverge da esperada ({expectedPageCount.Value}).");
        }

        long completeExtents = physicalPages / ExtentPages;
        int residualPages = (int)(physicalPages % ExtentPages);
        return new FileAlignmentReport(
            issues.Count == 0,
            fileLengthBytes,
            physicalPages,
            trailingBytes,
            hasPartialSector,
            completeExtents,
            residualPages,
            issues);
    }
}
