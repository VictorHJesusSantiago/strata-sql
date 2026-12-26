using System;
using System.Buffers.Binary;
using System.Numerics;

namespace Strata.Core.Storage.Checksums;

public enum SparseEncodingMode : byte
{
    AllZero = 1,
    ChunkedSparse = 2,
    RawDense = 3
}

public sealed record SparsePageMetadata(
    int PageId,
    int OriginalPageSize,
    int ChunkSize,
    int TotalChunkCount,
    int NonZeroChunkCount,
    SparseEncodingMode Mode,
    uint OriginalPageCrc32C,
    uint EnvelopeCrc32C,
    int EncodedByteCount,
    double SpaceSavingsRatio);

public sealed record PageSparsityStats(
    int PageSize,
    int ChunkSize,
    int ZeroBytes,
    int NonZeroBytes,
    int TotalChunks,
    int ZeroChunks,
    double ZeroByteRatio,
    SparseEncodingMode RecommendedMode,
    int EstimatedEncodedBytes);

/// <summary>
/// Serializa e restaura páginas esparsas usando bitmap de blocos não-nulos e dupla proteção CRC-32C
/// (checksum da página lógica original e checksum do envelope serializado), com atalho para páginas zeradas e fallback bruto.
/// </summary>
public sealed class SparsePageSerializer
{
    public const int HeaderSize = 24;
    public const int FooterSize = 4;
    public const int DefaultChunkSize = 64;
    public const byte FormatVersion = 1;
    private const uint MagicValue = 0x53525053u;

    private readonly int _pageSize;
    private readonly int _chunkSize;
    private readonly int _totalChunks;
    private readonly int _bitmapBytes;

    public SparsePageSerializer(int pageSize = PageManager.PageSize, int chunkSize = DefaultChunkSize)
    {
        if (chunkSize < 16 || chunkSize > 512 || !BitOperations.IsPow2((uint)chunkSize))
        {
            throw new StrataStorageException(
                "ST6501",
                $"Tamanho de chunk esparso inválido: {chunkSize}. Deve ser potência de 2 entre 16 e 512.");
        }
        if (pageSize < chunkSize || pageSize % chunkSize != 0 || pageSize > 1_048_576)
        {
            throw new StrataStorageException(
                "ST6501",
                $"Tamanho de página ({pageSize}) deve ser múltiplo de {chunkSize} e <= 1048576.");
        }

        _pageSize = pageSize;
        _chunkSize = chunkSize;
        _totalChunks = pageSize / chunkSize;
        _bitmapBytes = (_totalChunks + 7) / 8;
    }

    public int PageSize => _pageSize;

    public int ChunkSize => _chunkSize;

    public int TotalChunks => _totalChunks;

    public int BitmapBytes => _bitmapBytes;

    public PageSparsityStats AnalyzeSparsity(ReadOnlySpan<byte> page)
    {
        ValidateSourcePageLength(page.Length);

        int zeroBytes = 0;
        int zeroChunks = 0;
        for (int chunk = 0; chunk < _totalChunks; chunk++)
        {
            ReadOnlySpan<byte> slice = page.Slice(chunk * _chunkSize, _chunkSize);
            int chunkZeroes = 0;
            for (int i = 0; i < slice.Length; i++)
            {
                if (slice[i] == 0)
                {
                    chunkZeroes++;
                }
            }

            zeroBytes += chunkZeroes;
            if (chunkZeroes == _chunkSize)
            {
                zeroChunks++;
            }
        }

        int nonZeroChunks = _totalChunks - zeroChunks;
        SparseEncodingMode mode = SelectEncodingMode(nonZeroChunks, allowRawFallback: true, out int estimatedBytes);
        double zeroRatio = (double)zeroBytes / _pageSize;
        return new PageSparsityStats(
            _pageSize,
            _chunkSize,
            zeroBytes,
            _pageSize - zeroBytes,
            _totalChunks,
            zeroChunks,
            zeroRatio,
            mode,
            estimatedBytes);
    }

    public byte[] Serialize(ReadOnlySpan<byte> page, PageId? pageId = null, bool allowRawFallback = true)
    {
        ValidateSourcePageLength(page.Length);

        bool[] nonZeroMask = new bool[_totalChunks];
        int nonZeroChunks = 0;
        for (int chunk = 0; chunk < _totalChunks; chunk++)
        {
            if (ContainsNonZeroByte(page.Slice(chunk * _chunkSize, _chunkSize)))
            {
                nonZeroMask[chunk] = true;
                nonZeroChunks++;
            }
        }

        SparseEncodingMode mode = SelectEncodingMode(nonZeroChunks, allowRawFallback, out int totalBytes);
        uint originalCrc = Crc32CastagnoliChecksum.Compute(page);
        byte[] output = new byte[totalBytes];

        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(0, 4), MagicValue);
        output[4] = FormatVersion;
        output[5] = (byte)mode;
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(6, 2), (ushort)_chunkSize);
        BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(8, 4), _pageSize);
        BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(12, 4), pageId?.Value ?? PageId.Invalid.Value);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(16, 4), originalCrc);
        BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(20, 4), nonZeroChunks);

        if (mode == SparseEncodingMode.ChunkedSparse)
        {
            Span<byte> bitmap = output.AsSpan(HeaderSize, _bitmapBytes);
            int payloadWriteOffset = HeaderSize + _bitmapBytes;
            for (int chunk = 0; chunk < _totalChunks; chunk++)
            {
                if (!nonZeroMask[chunk])
                {
                    continue;
                }

                bitmap[chunk >> 3] |= (byte)(1 << (chunk & 7));
                page.Slice(chunk * _chunkSize, _chunkSize).CopyTo(output.AsSpan(payloadWriteOffset, _chunkSize));
                payloadWriteOffset += _chunkSize;
            }
        }
        else if (mode == SparseEncodingMode.RawDense)
        {
            page.CopyTo(output.AsSpan(HeaderSize, _pageSize));
        }

        uint envelopeCrc = Crc32CastagnoliChecksum.Compute(output.AsSpan(0, totalBytes - FooterSize));
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(totalBytes - FooterSize, FooterSize), envelopeCrc);
        return output;
    }

    public SparsePageMetadata InspectMetadata(ReadOnlySpan<byte> encoded)
    {
        return ParseAndValidateHeader(encoded, out _);
    }

    public byte[] Deserialize(ReadOnlySpan<byte> encoded, out PageId pageId)
    {
        byte[] page = new byte[_pageSize];
        DeserializeInto(encoded, page, out pageId);
        return page;
    }

    public void DeserializeInto(ReadOnlySpan<byte> encoded, Span<byte> destination, out PageId pageId)
    {
        if (destination.Length != _pageSize)
        {
            throw new StrataStorageException(
                "ST6501",
                $"Buffer de destino deve ter exatamente {_pageSize} bytes (recebido {destination.Length}).");
        }

        SparsePageMetadata metadata = ParseAndValidateHeader(encoded, out _);
        destination.Clear();

        if (metadata.Mode == SparseEncodingMode.ChunkedSparse)
        {
            ReadOnlySpan<byte> bitmap = encoded.Slice(HeaderSize, _bitmapBytes);
            ValidateUnusedBitmapTailBits(bitmap);

            int decodedChunks = 0;
            int readOffset = HeaderSize + _bitmapBytes;
            for (int chunk = 0; chunk < _totalChunks; chunk++)
            {
                bool isSet = (bitmap[chunk >> 3] & (1 << (chunk & 7))) != 0;
                if (!isSet)
                {
                    continue;
                }

                if (decodedChunks >= metadata.NonZeroChunkCount)
                {
                    throw new StrataStorageException(
                        "ST6506",
                        "Bitmap de página esparsa possui mais chunks marcados que o cabeçalho declara.");
                }

                encoded.Slice(readOffset, _chunkSize).CopyTo(destination.Slice(chunk * _chunkSize, _chunkSize));
                readOffset += _chunkSize;
                decodedChunks++;
            }

            if (decodedChunks != metadata.NonZeroChunkCount)
            {
                throw new StrataStorageException(
                    "ST6506",
                    $"Contagem de chunks no bitmap ({decodedChunks}) diverge do cabeçalho ({metadata.NonZeroChunkCount}).");
            }
        }
        else if (metadata.Mode == SparseEncodingMode.RawDense)
        {
            encoded.Slice(HeaderSize, _pageSize).CopyTo(destination);
        }

        uint actualPageCrc = Crc32CastagnoliChecksum.Compute(destination);
        if (actualPageCrc != metadata.OriginalPageCrc32C)
        {
            throw new StrataStorageException(
                "ST6507",
                $"CRC-32C da página reconstruída diverge do esperado (esperado 0x{metadata.OriginalPageCrc32C:X8}, obtido 0x{actualPageCrc:X8}).");
        }

        pageId = new PageId(metadata.PageId);
    }

    public bool VerifyEnvelopeAndPayload(ReadOnlySpan<byte> encoded)
    {
        try
        {
            byte[] scratch = new byte[_pageSize];
            DeserializeInto(encoded, scratch, out _);
            return true;
        }
        catch (StrataStorageException)
        {
            return false;
        }
    }

    private SparsePageMetadata ParseAndValidateHeader(ReadOnlySpan<byte> encoded, out int expectedBytes)
    {
        if (encoded.Length < HeaderSize + FooterSize)
        {
            throw new StrataStorageException(
                "ST6502",
                $"Envelope esparso truncado: tamanho {encoded.Length} menor que mínimo de {HeaderSize + FooterSize} bytes.");
        }

        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(encoded.Slice(0, 4));
        if (magic != MagicValue)
        {
            throw new StrataStorageException("ST6502", $"Magic inválido no envelope esparso: 0x{magic:X8}.");
        }

        byte version = encoded[4];
        if (version != FormatVersion)
        {
            throw new StrataStorageException("ST6503", $"Versão de formato esparso não suportada: v{version}.");
        }

        byte rawMode = encoded[5];
        if (!Enum.IsDefined((SparseEncodingMode)rawMode))
        {
            throw new StrataStorageException("ST6503", $"Modo de codificação esparsa inválido: 0x{rawMode:X2}.");
        }

        SparseEncodingMode mode = (SparseEncodingMode)rawMode;
        ushort chunkSize = BinaryPrimitives.ReadUInt16LittleEndian(encoded.Slice(6, 2));
        int origPageSize = BinaryPrimitives.ReadInt32LittleEndian(encoded.Slice(8, 4));
        int pageIdVal = BinaryPrimitives.ReadInt32LittleEndian(encoded.Slice(12, 4));
        uint origCrc = BinaryPrimitives.ReadUInt32LittleEndian(encoded.Slice(16, 4));
        int nonZeroChunks = BinaryPrimitives.ReadInt32LittleEndian(encoded.Slice(20, 4));

        if (chunkSize != _chunkSize || origPageSize != _pageSize)
        {
            throw new StrataStorageException(
                "ST6504",
                $"Geometria incompatível no envelope esparso (página={origPageSize}, chunk={chunkSize}; esperado {_pageSize}/{_chunkSize}).");
        }

        if (nonZeroChunks < 0 || nonZeroChunks > _totalChunks)
        {
            throw new StrataStorageException("ST6504", $"Contagem de chunks não-nulos inválida: {nonZeroChunks}.");
        }

        expectedBytes = mode switch
        {
            SparseEncodingMode.AllZero => HeaderSize + FooterSize,
            SparseEncodingMode.ChunkedSparse => HeaderSize + _bitmapBytes + nonZeroChunks * _chunkSize + FooterSize,
            SparseEncodingMode.RawDense => HeaderSize + _pageSize + FooterSize,
            _ => throw new StrataStorageException("ST6503", $"Modo desconhecido: {mode}.")
        };

        if (mode == SparseEncodingMode.AllZero && nonZeroChunks != 0)
        {
            throw new StrataStorageException("ST6504", "Modo AllZero não pode declarar chunks não-nulos.");
        }

        if (encoded.Length != expectedBytes)
        {
            throw new StrataStorageException(
                "ST6502",
                $"Tamanho do envelope esparso ({encoded.Length}) diverge do esperado ({expectedBytes}).");
        }

        uint storedEnvelopeCrc = BinaryPrimitives.ReadUInt32LittleEndian(encoded.Slice(encoded.Length - FooterSize, FooterSize));
        uint computedEnvelopeCrc = Crc32CastagnoliChecksum.Compute(encoded.Slice(0, encoded.Length - FooterSize));
        if (storedEnvelopeCrc != computedEnvelopeCrc)
        {
            throw new StrataStorageException(
                "ST6505",
                $"Checksum do envelope esparso inválido (esperado 0x{storedEnvelopeCrc:X8}, obtido 0x{computedEnvelopeCrc:X8}).");
        }

        double savingsRatio = 1.0 - (double)encoded.Length / _pageSize;
        return new SparsePageMetadata(
            pageIdVal,
            origPageSize,
            chunkSize,
            _totalChunks,
            nonZeroChunks,
            mode,
            origCrc,
            storedEnvelopeCrc,
            encoded.Length,
            savingsRatio);
    }

    private SparseEncodingMode SelectEncodingMode(int nonZeroChunks, bool allowRawFallback, out int totalBytes)
    {
        if (nonZeroChunks == 0)
        {
            totalBytes = HeaderSize + FooterSize;
            return SparseEncodingMode.AllZero;
        }

        int sparseSize = HeaderSize + _bitmapBytes + nonZeroChunks * _chunkSize + FooterSize;
        int rawSize = HeaderSize + _pageSize + FooterSize;
        if (allowRawFallback && sparseSize >= rawSize)
        {
            totalBytes = rawSize;
            return SparseEncodingMode.RawDense;
        }

        totalBytes = sparseSize;
        return SparseEncodingMode.ChunkedSparse;
    }

    private void ValidateUnusedBitmapTailBits(ReadOnlySpan<byte> bitmap)
    {
        int remainderBits = _totalChunks & 7;
        if (remainderBits == 0)
        {
            return;
        }

        byte allowedMask = (byte)((1 << remainderBits) - 1);
        byte lastByte = bitmap[bitmap.Length - 1];
        if ((lastByte & ~allowedMask) != 0)
        {
            throw new StrataStorageException(
                "ST6506",
                "Bitmap de página esparsa contém bits excedentes fora dos limites de chunks.");
        }
    }

    private void ValidateSourcePageLength(int length)
    {
        if (length != _pageSize)
        {
            throw new StrataStorageException(
                "ST6501",
                $"Página de entrada deve ter exatamente {_pageSize} bytes (recebido {length}).");
        }
    }

    private static bool ContainsNonZeroByte(ReadOnlySpan<byte> chunk)
    {
        int offset = 0;
        while (offset + sizeof(ulong) <= chunk.Length)
        {
            if (BinaryPrimitives.ReadUInt64LittleEndian(chunk.Slice(offset, sizeof(ulong))) != 0UL)
            {
                return true;
            }
            offset += sizeof(ulong);
        }

        while (offset < chunk.Length)
        {
            if (chunk[offset] != 0)
            {
                return true;
            }
            offset++;
        }

        return false;
    }
}
