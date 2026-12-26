using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Numerics;

namespace Strata.Core.Storage.Checksums;

public enum TornWriteStatus
{
    Intact = 0,
    InvalidMagic = 1,
    PageIdMismatch = 2,
    HeaderFooterLsnMismatch = 3,
    TornSectorTag = 4,
    ChecksumMismatch = 5
}

public sealed record TornWriteVerificationResult(
    bool IsIntact,
    TornWriteStatus Status,
    int ExpectedPageId,
    long HeaderLsn,
    long FooterLsn,
    uint ExpectedCrc32C,
    uint ActualCrc32C,
    IReadOnlyList<int> CorruptedSectors,
    string DiagnosticMessage);

public sealed record DualCopyComparisonResult(
    bool AreIdentical,
    int TotalSectors,
    int FirstDivergentSector,
    IReadOnlyList<int> DivergentSectors);

/// <summary>
/// Detecta gravações parciais de página (torn writes) combinando três defesas complementares:
/// assinatura rotativa de 2 bits no último byte de cada setor de 512 bytes, LSN/PageId em cabeçalho e rodapé,
/// e verificação CRC-32C da página restaurada.
/// </summary>
public sealed class PageTornWriteDetector
{
    public const int DefaultSectorSize = 512;
    public const int HeaderReservedBytes = 28;
    public const int FooterReservedBytes = 20;
    private const uint HeaderMagicValue = 0x54504745u;
    private const byte TrailerMagicByte0 = 0x54;
    private const byte TrailerMagicByte1 = 0x57;
    private const byte TrailerMagicByte2 = 0x52;
    private const byte ActiveFlag = 0x01;
    private const byte PatternEven = 0x01;
    private const byte PatternOdd = 0x02;

    private readonly int _pageSize;
    private readonly int _sectorSize;
    private readonly int _sectorCount;

    public PageTornWriteDetector(int pageSize = PageManager.PageSize, int sectorSize = DefaultSectorSize)
    {
        if (sectorSize < 512 || !BitOperations.IsPow2((uint)sectorSize))
        {
            throw new StrataStorageException(
                "ST6301",
                $"Tamanho de setor inválido para detecção de torn write: {sectorSize}.");
        }
        if (pageSize < sectorSize * 2 || pageSize % sectorSize != 0)
        {
            throw new StrataStorageException(
                "ST6301",
                $"Tamanho de página ({pageSize}) deve ser múltiplo de {sectorSize} com ao menos 2 setores.");
        }

        int sectors = pageSize / sectorSize;
        if (sectors > 33)
        {
            throw new StrataStorageException(
                "ST6301",
                $"Número de setores ({sectors}) excede o limite de 33 setores por página.");
        }

        _pageSize = pageSize;
        _sectorSize = sectorSize;
        _sectorCount = sectors;
    }

    public int PageSize => _pageSize;

    public int SectorSize => _sectorSize;

    public int SectorCount => _sectorCount;

    public int UsablePayloadBytes => _pageSize - HeaderReservedBytes - FooterReservedBytes;

    public Span<byte> GetPayloadSpan(Span<byte> pageBuffer)
    {
        ValidatePageBufferLength(pageBuffer.Length);
        return pageBuffer.Slice(HeaderReservedBytes, UsablePayloadBytes);
    }

    public ReadOnlySpan<byte> GetPayloadReadOnlySpan(ReadOnlySpan<byte> pageBuffer)
    {
        ValidatePageBufferLength(pageBuffer.Length);
        return pageBuffer.Slice(HeaderReservedBytes, UsablePayloadBytes);
    }

    public static byte SelectTornPatternForLsn(long writeLsn)
    {
        return (writeLsn & 1L) == 0L ? PatternEven : PatternOdd;
    }

    public void ProtectPage(Span<byte> pageBuffer, PageId pageId, long writeLsn, byte? patternOverride = null)
    {
        ValidatePageBufferLength(pageBuffer.Length);
        if (!pageId.IsValid)
        {
            throw new StrataStorageException("ST6302", $"PageId inválido para proteção contra torn write: {pageId}.");
        }
        if (writeLsn < 0)
        {
            throw new StrataStorageException("ST6302", $"LSN de escrita não pode ser negativo: {writeLsn}.");
        }

        byte pattern = patternOverride ?? SelectTornPatternForLsn(writeLsn);
        if (pattern != PatternEven && pattern != PatternOdd)
        {
            throw new StrataStorageException(
                "ST6302",
                $"Padrão de bits de torn write deve ser 0x01 ou 0x02 (recebido 0x{pattern:X2}).");
        }

        int footerStart = _pageSize - FooterReservedBytes;
        BinaryPrimitives.WriteUInt32LittleEndian(pageBuffer.Slice(0, 4), HeaderMagicValue);
        BinaryPrimitives.WriteInt32LittleEndian(pageBuffer.Slice(4, 4), pageId.Value);
        BinaryPrimitives.WriteInt64LittleEndian(pageBuffer.Slice(8, 8), writeLsn);
        BinaryPrimitives.WriteUInt64LittleEndian(pageBuffer.Slice(16, 8), 0UL);
        BinaryPrimitives.WriteUInt16LittleEndian(pageBuffer.Slice(24, 2), (ushort)_sectorCount);
        pageBuffer[26] = pattern;
        pageBuffer[27] = ActiveFlag;

        BinaryPrimitives.WriteInt64LittleEndian(pageBuffer.Slice(footerStart, 8), writeLsn);
        BinaryPrimitives.WriteInt32LittleEndian(pageBuffer.Slice(footerStart + 8, 4), pageId.Value);
        BinaryPrimitives.WriteUInt32LittleEndian(pageBuffer.Slice(footerStart + 12, 4), 0u);
        pageBuffer[footerStart + 16] = TrailerMagicByte0;
        pageBuffer[footerStart + 17] = TrailerMagicByte1;
        pageBuffer[footerStart + 18] = TrailerMagicByte2;
        pageBuffer[footerStart + 19] = (byte)(0xA8 | pattern);

        ulong savedBits = 0UL;
        for (int sector = 1; sector < _sectorCount; sector++)
        {
            int tailIndex = (sector + 1) * _sectorSize - 1;
            ulong originalTwoBits = (ulong)(pageBuffer[tailIndex] & 0x03);
            savedBits |= originalTwoBits << ((sector - 1) * 2);
        }
        BinaryPrimitives.WriteUInt64LittleEndian(pageBuffer.Slice(16, 8), savedBits);

        uint crc = Crc32CastagnoliChecksum.ComputeWithZeroedSlice(pageBuffer, footerStart + 12, sizeof(uint));
        BinaryPrimitives.WriteUInt32LittleEndian(pageBuffer.Slice(footerStart + 12, 4), crc);

        for (int sector = 1; sector < _sectorCount; sector++)
        {
            int tailIndex = (sector + 1) * _sectorSize - 1;
            pageBuffer[tailIndex] = (byte)((pageBuffer[tailIndex] & 0xFC) | pattern);
        }
    }

    public TornWriteVerificationResult VerifyPage(ReadOnlySpan<byte> pageBuffer, PageId? expectedPageId = null)
    {
        return VerifyInternal(pageBuffer, expectedPageId, restoreTarget: Span<byte>.Empty, shouldRestore: false);
    }

    public TornWriteVerificationResult VerifyAndRestorePage(Span<byte> pageBuffer, PageId? expectedPageId = null)
    {
        return VerifyInternal(pageBuffer, expectedPageId, pageBuffer, shouldRestore: true);
    }

    public DualCopyComparisonResult CompareDualCopies(ReadOnlySpan<byte> primaryPage, ReadOnlySpan<byte> mirrorPage)
    {
        ValidatePageBufferLength(primaryPage.Length);
        ValidatePageBufferLength(mirrorPage.Length);

        List<int> divergent = new();
        for (int sector = 0; sector < _sectorCount; sector++)
        {
            int start = sector * _sectorSize;
            ReadOnlySpan<byte> a = primaryPage.Slice(start, _sectorSize);
            ReadOnlySpan<byte> b = mirrorPage.Slice(start, _sectorSize);
            if (!a.SequenceEqual(b))
            {
                divergent.Add(sector);
            }
        }

        int first = divergent.Count > 0 ? divergent[0] : -1;
        return new DualCopyComparisonResult(divergent.Count == 0, _sectorCount, first, divergent);
    }

    public TornWriteVerificationResult RecoverFromDualCopy(
        ReadOnlySpan<byte> primaryPage,
        ReadOnlySpan<byte> mirrorPage,
        Span<byte> restoredDestination,
        PageId? expectedPageId = null)
    {
        ValidatePageBufferLength(primaryPage.Length);
        ValidatePageBufferLength(mirrorPage.Length);
        ValidatePageBufferLength(restoredDestination.Length);

        byte[] candidate = primaryPage.ToArray();
        TornWriteVerificationResult primaryResult = VerifyAndRestorePage(candidate, expectedPageId);
        if (primaryResult.IsIntact)
        {
            candidate.AsSpan().CopyTo(restoredDestination);
            return primaryResult;
        }

        byte[] mirrorCandidate = mirrorPage.ToArray();
        TornWriteVerificationResult mirrorResult = VerifyAndRestorePage(mirrorCandidate, expectedPageId);
        if (mirrorResult.IsIntact)
        {
            mirrorCandidate.AsSpan().CopyTo(restoredDestination);
            return mirrorResult;
        }

        throw new StrataStorageException(
            "ST6303",
            $"Ambas as cópias da página falharam na verificação de torn write (primária: {primaryResult.Status}; espelho: {mirrorResult.Status}).");
    }

    private TornWriteVerificationResult VerifyInternal(
        ReadOnlySpan<byte> source,
        PageId? expectedPageId,
        Span<byte> restoreTarget,
        bool shouldRestore)
    {
        ValidatePageBufferLength(source.Length);

        int footerStart = _pageSize - FooterReservedBytes;
        uint headerMagic = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(0, 4));
        int headerPageId = BinaryPrimitives.ReadInt32LittleEndian(source.Slice(4, 4));
        long headerLsn = BinaryPrimitives.ReadInt64LittleEndian(source.Slice(8, 8));
        ulong savedBits = BinaryPrimitives.ReadUInt64LittleEndian(source.Slice(16, 8));
        ushort declaredSectors = BinaryPrimitives.ReadUInt16LittleEndian(source.Slice(24, 2));
        byte pattern = source[26];
        byte flags = source[27];

        long footerLsn = BinaryPrimitives.ReadInt64LittleEndian(source.Slice(footerStart, 8));
        int footerPageId = BinaryPrimitives.ReadInt32LittleEndian(source.Slice(footerStart + 8, 4));
        uint expectedCrc = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(footerStart + 12, 4));

        bool hasValidMagic = headerMagic == HeaderMagicValue
            && declaredSectors == _sectorCount
            && flags == ActiveFlag
            && (pattern == PatternEven || pattern == PatternOdd)
            && source[footerStart + 16] == TrailerMagicByte0
            && source[footerStart + 17] == TrailerMagicByte1
            && source[footerStart + 18] == TrailerMagicByte2
            && (source[footerStart + 19] & 0xFC) == 0xA8;

        int effectiveExpectedPageId = expectedPageId?.Value ?? headerPageId;
        if (!hasValidMagic)
        {
            return new TornWriteVerificationResult(
                false,
                TornWriteStatus.InvalidMagic,
                effectiveExpectedPageId,
                headerLsn,
                footerLsn,
                expectedCrc,
                0u,
                Array.Empty<int>(),
                "Cabeçalho ou rodapé de proteção contra torn write ausente ou inválido.");
        }

        if (headerPageId != footerPageId || (expectedPageId.HasValue && headerPageId != expectedPageId.Value.Value))
        {
            return new TornWriteVerificationResult(
                false,
                TornWriteStatus.PageIdMismatch,
                effectiveExpectedPageId,
                headerLsn,
                footerLsn,
                expectedCrc,
                0u,
                new[] { 0, _sectorCount - 1 },
                $"PageId divergente entre cabeçalho ({headerPageId}), rodapé ({footerPageId}) e esperado ({effectiveExpectedPageId}).");
        }

        if (headerLsn != footerLsn)
        {
            return new TornWriteVerificationResult(
                false,
                TornWriteStatus.HeaderFooterLsnMismatch,
                effectiveExpectedPageId,
                headerLsn,
                footerLsn,
                expectedCrc,
                0u,
                new[] { 0, _sectorCount - 1 },
                $"Página partida detectada: LSN do cabeçalho ({headerLsn}) diverge do rodapé ({footerLsn}).");
        }

        List<int> tornSectors = new();
        for (int sector = 1; sector < _sectorCount; sector++)
        {
            int tailIndex = (sector + 1) * _sectorSize - 1;
            byte observedTag = (byte)(source[tailIndex] & 0x03);
            if (observedTag != pattern)
            {
                tornSectors.Add(sector);
            }
        }

        if (tornSectors.Count > 0)
        {
            return new TornWriteVerificationResult(
                false,
                TornWriteStatus.TornSectorTag,
                effectiveExpectedPageId,
                headerLsn,
                footerLsn,
                expectedCrc,
                0u,
                tornSectors,
                $"Torn write detectado em {tornSectors.Count} setor(es): [{string.Join(", ", tornSectors)}].");
        }

        byte[] working = source.ToArray();
        for (int sector = 1; sector < _sectorCount; sector++)
        {
            int tailIndex = (sector + 1) * _sectorSize - 1;
            byte origTwoBits = (byte)((savedBits >> ((sector - 1) * 2)) & 0x03UL);
            working[tailIndex] = (byte)((working[tailIndex] & 0xFC) | origTwoBits);
        }

        uint actualCrc = Crc32CastagnoliChecksum.ComputeWithZeroedSlice(working, footerStart + 12, sizeof(uint));
        if (actualCrc != expectedCrc)
        {
            return new TornWriteVerificationResult(
                false,
                TornWriteStatus.ChecksumMismatch,
                effectiveExpectedPageId,
                headerLsn,
                footerLsn,
                expectedCrc,
                actualCrc,
                Array.Empty<int>(),
                $"Corrupção silenciosa detectada via CRC-32C: esperado 0x{expectedCrc:X8}, obtido 0x{actualCrc:X8}.");
        }

        if (shouldRestore)
        {
            working.AsSpan().CopyTo(restoreTarget);
        }

        return new TornWriteVerificationResult(
            true,
            TornWriteStatus.Intact,
            effectiveExpectedPageId,
            headerLsn,
            footerLsn,
            expectedCrc,
            actualCrc,
            Array.Empty<int>(),
            "Página íntegra sem sinais de torn write.");
    }

    private void ValidatePageBufferLength(int length)
    {
        if (length != _pageSize)
        {
            throw new StrataStorageException(
                "ST6301",
                $"Buffer de página deve ter exatamente {_pageSize} bytes (recebido {length}).");
        }
    }
}
