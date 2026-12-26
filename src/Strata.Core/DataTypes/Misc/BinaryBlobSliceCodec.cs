using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;
using Strata.Core.Storage;

namespace Strata.Core.DataTypes.Misc;

public sealed record BlobSliceChunk(int ChunkIndex, int Offset, byte[] Data);

/// <summary>
/// Codec e manipulador de BLOB/BYTEA SQL com enquadramento binário verificado por FNV-1a,
/// fatiamento (SUBSTRING/OVERLAY), busca lexicográfica, chunking e conversão hex/Base64.
/// </summary>
public sealed class BinaryBlobSliceCodec
{
    public const int DefaultMaxBlobBytes = 16 * 1024 * 1024;
    public const int DefaultChunkSize = 2048;

    private const byte FrameNullMarker = 0x00;
    private const byte FrameRawMarker = 0x01;
    private const byte FrameCheckedMarker = 0x02;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly int _maxBlobBytes;
    private readonly int _defaultChunkSize;

    public BinaryBlobSliceCodec(int maxBlobBytes = DefaultMaxBlobBytes, int defaultChunkSize = DefaultChunkSize)
    {
        if (maxBlobBytes <= 0 || maxBlobBytes > int.MaxValue - 16)
        {
            throw new StrataStorageException("ST3501", "Limite máximo de BLOB inválido.");
        }
        if (defaultChunkSize <= 0 || defaultChunkSize > maxBlobBytes)
        {
            throw new StrataStorageException("ST3501", "Tamanho padrão de chunk inválido para o limite configurado.");
        }

        _maxBlobBytes = maxBlobBytes;
        _defaultChunkSize = defaultChunkSize;
    }

    public int MaxBlobBytes => _maxBlobBytes;
    public int DefaultChunkBytes => _defaultChunkSize;

    public byte[] EncodeFramed(byte[]? data, bool includeChecksum = true)
    {
        if (data is null)
        {
            return [FrameNullMarker];
        }
        if (data.Length > _maxBlobBytes)
        {
            throw new StrataStorageException(
                "ST3502",
                $"Tamanho do BLOB ({data.Length} bytes) excede o limite de {_maxBlobBytes} bytes.");
        }

        int totalLen = 5 + data.Length + (includeChecksum ? 4 : 0);
        byte[] frame = new byte[totalLen];
        frame[0] = includeChecksum ? FrameCheckedMarker : FrameRawMarker;
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(1, 4), data.Length);
        data.AsSpan().CopyTo(frame.AsSpan(5));

        if (includeChecksum)
        {
            uint checksum = ComputeFnv1a32(frame.AsSpan(0, 5 + data.Length));
            BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(5 + data.Length, 4), checksum);
        }

        return frame;
    }

    public byte[] DecodeFramed(ReadOnlySpan<byte> frame)
    {
        byte[]? decoded = DecodeNullableFramed(frame);
        if (decoded is null)
        {
            throw new StrataStorageException("ST3504", "Frame binário representa NULL e não pode ser decodificado como BLOB não-nulo.");
        }
        return decoded;
    }

    public byte[]? DecodeNullableFramed(ReadOnlySpan<byte> frame)
    {
        if (frame.IsEmpty)
        {
            throw new StrataStorageException("ST3503", "Frame binário de BLOB está vazio.");
        }

        byte marker = frame[0];
        if (marker == FrameNullMarker)
        {
            if (frame.Length != 1)
            {
                throw new StrataStorageException("ST3503", "Frame NULL possui bytes excedentes inesperados.");
            }
            return null;
        }

        if (marker != FrameRawMarker && marker != FrameCheckedMarker)
        {
            throw new StrataStorageException("ST3503", $"Marcador de frame BLOB desconhecido: 0x{marker:X2}.");
        }

        bool hasChecksum = marker == FrameCheckedMarker;
        int minSize = hasChecksum ? 9 : 5;
        if (frame.Length < minSize)
        {
            throw new StrataStorageException("ST3503", "Frame BLOB truncado antes do cabeçalho completo.");
        }

        int declaredLength = BinaryPrimitives.ReadInt32LittleEndian(frame.Slice(1, 4));
        if (declaredLength < 0 || declaredLength > _maxBlobBytes)
        {
            throw new StrataStorageException("ST3503", $"Comprimento declarado inválido no frame BLOB: {declaredLength}.");
        }

        int expectedTotal = 5 + declaredLength + (hasChecksum ? 4 : 0);
        if (frame.Length != expectedTotal)
        {
            throw new StrataStorageException(
                "ST3503",
                $"Tamanho do frame BLOB ({frame.Length}) diverge do esperado ({expectedTotal}).");
        }

        if (hasChecksum)
        {
            uint expectedCrc = BinaryPrimitives.ReadUInt32LittleEndian(frame.Slice(5 + declaredLength, 4));
            uint actualCrc = ComputeFnv1a32(frame.Slice(0, 5 + declaredLength));
            if (expectedCrc != actualCrc)
            {
                throw new StrataStorageException(
                    "ST3505",
                    $"Checksum FNV-1a inválido no frame BLOB (esperado 0x{expectedCrc:X8}, obtido 0x{actualCrc:X8}).");
            }
        }

        return frame.Slice(5, declaredLength).ToArray();
    }

    public static byte[] Slice(ReadOnlySpan<byte> blob, int offset, int length)
    {
        if (offset < 0 || length < 0 || offset > blob.Length || length > blob.Length - offset)
        {
            throw new StrataStorageException(
                "ST3506",
                $"Fatia BLOB inválida (offset={offset}, length={length}) para tamanho {blob.Length}.");
        }

        return blob.Slice(offset, length).ToArray();
    }

    public static byte[] SqlSubstring(ReadOnlySpan<byte> blob, int oneBasedStart, int? length = null)
    {
        if (oneBasedStart < 1)
        {
            throw new StrataStorageException("ST3506", $"Posição inicial SQL deve ser >= 1 (recebido {oneBasedStart}).");
        }
        if (length.HasValue && length.Value < 0)
        {
            throw new StrataStorageException("ST3506", $"Comprimento de SUBSTRING não pode ser negativo ({length.Value}).");
        }

        int zeroStart = oneBasedStart - 1;
        if (zeroStart >= blob.Length || length == 0)
        {
            return Array.Empty<byte>();
        }

        int available = blob.Length - zeroStart;
        int take = length.HasValue ? Math.Min(available, length.Value) : available;
        return blob.Slice(zeroStart, take).ToArray();
    }

    public static byte[] Overlay(
        ReadOnlySpan<byte> target,
        ReadOnlySpan<byte> replacement,
        int oneBasedStart,
        int? replacedLength = null)
    {
        if (oneBasedStart < 1)
        {
            throw new StrataStorageException("ST3506", $"Posição inicial de OVERLAY deve ser >= 1 (recebido {oneBasedStart}).");
        }
        if (replacedLength.HasValue && replacedLength.Value < 0)
        {
            throw new StrataStorageException("ST3506", $"Comprimento substituído de OVERLAY não pode ser negativo ({replacedLength.Value}).");
        }

        int startIdx = oneBasedStart - 1;
        if (startIdx > target.Length)
        {
            throw new StrataStorageException(
                "ST3506",
                $"Posição inicial de OVERLAY ({oneBasedStart}) ultrapassa o fim do BLOB ({target.Length}).");
        }

        int spanToReplace = Math.Min(replacedLength ?? replacement.Length, target.Length - startIdx);
        int suffixStart = startIdx + spanToReplace;
        int suffixLen = target.Length - suffixStart;

        byte[] output = new byte[startIdx + replacement.Length + suffixLen];
        target.Slice(0, startIdx).CopyTo(output.AsSpan(0));
        replacement.CopyTo(output.AsSpan(startIdx));
        target.Slice(suffixStart, suffixLen).CopyTo(output.AsSpan(startIdx + replacement.Length));
        return output;
    }

    public static byte GetByte(ReadOnlySpan<byte> blob, int index)
    {
        if (index < 0 || index >= blob.Length)
        {
            throw new StrataStorageException("ST3506", $"Índice de byte {index} fora dos limites [0..{blob.Length - 1}].");
        }
        return blob[index];
    }

    public static byte[] SetByte(ReadOnlySpan<byte> blob, int index, byte value)
    {
        if (index < 0 || index >= blob.Length)
        {
            throw new StrataStorageException("ST3506", $"Índice de byte {index} fora dos limites [0..{blob.Length - 1}].");
        }

        byte[] copy = blob.ToArray();
        copy[index] = value;
        return copy;
    }

    public byte[] Concat(params byte[][] parts)
    {
        ArgumentNullException.ThrowIfNull(parts);
        int totalLength = 0;
        foreach (byte[] part in parts)
        {
            if (part is null)
            {
                throw new StrataStorageException("ST3504", "Segmento nulo não é permitido na concatenação de BLOB.");
            }
            if (part.Length > _maxBlobBytes - totalLength)
            {
                throw new StrataStorageException("ST3502", $"Concatenação excede o limite máximo de {_maxBlobBytes} bytes.");
            }
            totalLength += part.Length;
        }

        byte[] combined = new byte[totalLength];
        int cursor = 0;
        foreach (byte[] part in parts)
        {
            part.AsSpan().CopyTo(combined.AsSpan(cursor));
            cursor += part.Length;
        }
        return combined;
    }

    public static int IndexOf(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> needle, int startIndex = 0)
    {
        if (startIndex < 0 || startIndex > haystack.Length)
        {
            throw new StrataStorageException("ST3506", $"Índice inicial de busca ({startIndex}) fora dos limites.");
        }
        if (needle.IsEmpty)
        {
            return startIndex;
        }

        int rel = haystack.Slice(startIndex).IndexOf(needle);
        return rel < 0 ? -1 : startIndex + rel;
    }

    public static int CompareLexicographical(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
    {
        return left.SequenceCompareTo(right);
    }

    public IReadOnlyList<BlobSliceChunk> SplitIntoChunks(ReadOnlySpan<byte> blob, int? chunkSize = null)
    {
        int size = chunkSize ?? _defaultChunkSize;
        if (size <= 0 || size > _maxBlobBytes)
        {
            throw new StrataStorageException("ST3501", $"Tamanho de chunk inválido: {size}.");
        }
        if (blob.Length > _maxBlobBytes)
        {
            throw new StrataStorageException("ST3502", $"BLOB ({blob.Length} bytes) excede limite máximo ({_maxBlobBytes} bytes).");
        }
        if (blob.IsEmpty)
        {
            return Array.Empty<BlobSliceChunk>();
        }

        int chunkCount = (int)(((long)blob.Length + size - 1L) / size);
        BlobSliceChunk[] chunks = new BlobSliceChunk[chunkCount];
        for (int i = 0; i < chunkCount; i++)
        {
            int offset = i * size;
            int take = Math.Min(size, blob.Length - offset);
            chunks[i] = new BlobSliceChunk(i, offset, blob.Slice(offset, take).ToArray());
        }
        return chunks;
    }

    public byte[] ReassembleChunks(IReadOnlyList<BlobSliceChunk> chunks)
    {
        ArgumentNullException.ThrowIfNull(chunks);
        if (chunks.Count == 0)
        {
            return Array.Empty<byte>();
        }

        int expectedOffset = 0;
        for (int i = 0; i < chunks.Count; i++)
        {
            BlobSliceChunk chunk = chunks[i] ?? throw new StrataStorageException("ST3507", "Chunk nulo na remontagem de BLOB.");
            if (chunk.ChunkIndex != i || chunk.Offset != expectedOffset)
            {
                throw new StrataStorageException(
                    "ST3507",
                    $"Sequência de chunks inconsistente no índice {i} (recebido index={chunk.ChunkIndex}, offset={chunk.Offset}, esperado offset={expectedOffset}).");
            }
            if (chunk.Data.Length > _maxBlobBytes - expectedOffset)
            {
                throw new StrataStorageException("ST3502", "Remontagem de chunks excede tamanho máximo de BLOB.");
            }
            expectedOffset += chunk.Data.Length;
        }

        byte[] assembled = new byte[expectedOffset];
        foreach (BlobSliceChunk chunk in chunks)
        {
            chunk.Data.AsSpan().CopyTo(assembled.AsSpan(chunk.Offset));
        }
        return assembled;
    }

    public static string ToPostgresHex(ReadOnlySpan<byte> blob)
    {
        return "\\x" + Convert.ToHexString(blob).ToLowerInvariant();
    }

    public static string ToSqlHexLiteral(ReadOnlySpan<byte> blob)
    {
        return $"X'{Convert.ToHexString(blob)}'";
    }

    public static byte[] ParseHex(string hexLiteral)
    {
        if (hexLiteral is null)
        {
            throw new StrataStorageException("ST3508", "Literal hexadecimal não pode ser nulo.");
        }

        ReadOnlySpan<char> body = hexLiteral.AsSpan().Trim();
        if (body.StartsWith("\\x", StringComparison.OrdinalIgnoreCase) ||
            body.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            body = body.Slice(2);
        }
        else if (body.StartsWith("X'", StringComparison.OrdinalIgnoreCase))
        {
            if (body.Length < 3 || body[^1] != '\'')
            {
                throw new StrataStorageException("ST3508", $"Literal hexadecimal X'...' não fechado: '{hexLiteral}'.");
            }
            body = body.Slice(2, body.Length - 3);
        }

        if ((body.Length & 1) != 0)
        {
            throw new StrataStorageException("ST3508", $"Literal hexadecimal deve conter quantidade par de dígitos: '{hexLiteral}'.");
        }

        try
        {
            return Convert.FromHexString(body);
        }
        catch (FormatException ex)
        {
            throw new StrataStorageException("ST3508", $"Literal hexadecimal inválido: {ex.Message}");
        }
    }

    public static string ToBase64(ReadOnlySpan<byte> blob)
    {
        return Convert.ToBase64String(blob);
    }

    public static byte[] FromBase64(string base64)
    {
        if (base64 is null)
        {
            throw new StrataStorageException("ST3509", "String Base64 não pode ser nula.");
        }

        try
        {
            return Convert.FromBase64String(base64.Trim());
        }
        catch (FormatException ex)
        {
            throw new StrataStorageException("ST3509", $"String Base64 inválida: {ex.Message}");
        }
    }

    public static byte[] EncodeUtf8(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return StrictUtf8.GetBytes(text);
    }

    public static string DecodeUtf8(ReadOnlySpan<byte> blob)
    {
        try
        {
            return StrictUtf8.GetString(blob);
        }
        catch (DecoderFallbackException ex)
        {
            throw new StrataStorageException("ST3510", $"BLOB não contém sequência UTF-8 válida: {ex.Message}");
        }
    }

    public static uint ComputeFnv1a32(ReadOnlySpan<byte> data)
    {
        uint hash = 2166136261u;
        foreach (byte b in data)
        {
            hash ^= b;
            hash *= 16777619u;
        }
        return hash;
    }
}
