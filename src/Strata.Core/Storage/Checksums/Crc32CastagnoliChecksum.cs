using System;
using System.Buffers.Binary;

namespace Strata.Core.Storage.Checksums;

public readonly record struct Crc32VerificationResult(
    bool IsValid,
    uint ExpectedChecksum,
    uint ActualChecksum,
    int BytesVerified,
    int ChecksumOffset);

/// <summary>
/// Implementa checksum CRC-32C (polinômio Castagnoli 0x82F63B78) usando tabela Slicing-by-8,
/// com suporte a acumulação incremental, mascaramento estilo RocksDB, carimbo em página e combinação GF(2).
/// </summary>
public sealed class Crc32CastagnoliChecksum
{
    public const uint CastagnoliPolynomial = 0x82F63B78u;
    public const uint InitialSeed = 0xFFFFFFFFu;
    private const uint MaskDelta = 0xA282EAD8u;
    private static readonly uint[,] SlicingTable = BuildSlicingBy8Table();

    private readonly uint _initialState;
    private uint _state;
    private long _bytesProcessed;

    public Crc32CastagnoliChecksum()
        : this(0u)
    {
    }

    public Crc32CastagnoliChecksum(uint seed)
    {
        _initialState = InitialSeed ^ seed;
        _state = _initialState;
        _bytesProcessed = 0;
    }

    public long BytesProcessed => _bytesProcessed;

    public uint CurrentChecksum => ~_state;

    public void Reset()
    {
        _state = _initialState;
        _bytesProcessed = 0;
    }

    public void Append(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
        {
            return;
        }

        _state = AdvanceState(_state, data);
        _bytesProcessed += data.Length;
    }

    public void AppendZeroes(int count)
    {
        if (count < 0)
        {
            throw new StrataStorageException("ST6101", $"Contagem de bytes nulos inválida: {count}.");
        }
        if (count == 0)
        {
            return;
        }

        Span<byte> zeroes = stackalloc byte[64];
        zeroes.Clear();
        int remaining = count;
        while (remaining > 0)
        {
            int step = Math.Min(remaining, zeroes.Length);
            Append(zeroes.Slice(0, step));
            remaining -= step;
        }
    }

    public uint GetCurrentChecksum()
    {
        return ~_state;
    }

    public bool TryWriteChecksum(Span<byte> destination)
    {
        if (destination.Length < sizeof(uint))
        {
            return false;
        }

        BinaryPrimitives.WriteUInt32LittleEndian(destination, ~_state);
        return true;
    }

    public static uint Compute(ReadOnlySpan<byte> data)
    {
        return Compute(data, 0u);
    }

    public static uint Compute(ReadOnlySpan<byte> data, uint seed)
    {
        uint initial = InitialSeed ^ seed;
        return ~AdvanceState(initial, data);
    }

    public static uint ComputeWithZeroedSlice(
        ReadOnlySpan<byte> data,
        int zeroOffset,
        int zeroLength,
        uint seed = 0u)
    {
        if (zeroOffset < 0 || zeroLength < 0 || zeroOffset > data.Length || zeroLength > data.Length - zeroOffset)
        {
            throw new StrataStorageException(
                "ST6101",
                $"Fatia zerada inválida (offset={zeroOffset}, length={zeroLength}) para buffer de {data.Length} bytes.");
        }

        Crc32CastagnoliChecksum crc = new(seed);
        crc.Append(data.Slice(0, zeroOffset));
        crc.AppendZeroes(zeroLength);
        crc.Append(data.Slice(zeroOffset + zeroLength));
        return crc.GetCurrentChecksum();
    }

    public static uint ComputeMasked(ReadOnlySpan<byte> data)
    {
        return Mask(Compute(data));
    }

    public static uint Mask(uint crc)
    {
        return unchecked(((crc >> 15) | (crc << 17)) + MaskDelta);
    }

    public static uint Unmask(uint maskedCrc)
    {
        uint rotated = unchecked(maskedCrc - MaskDelta);
        return (rotated >> 17) | (rotated << 15);
    }

    public static uint DerivePageSeed(int pageId)
    {
        return unchecked((uint)pageId * 0x9E3779B1u);
    }

    public static uint StampPageChecksum(Span<byte> pageBuffer, int checksumOffset, int? pageIdSeed = null)
    {
        ValidateChecksumOffset(pageBuffer.Length, checksumOffset);
        uint seed = pageIdSeed.HasValue ? DerivePageSeed(pageIdSeed.Value) : 0u;
        uint crc = ComputeWithZeroedSlice(pageBuffer, checksumOffset, sizeof(uint), seed);
        BinaryPrimitives.WriteUInt32LittleEndian(pageBuffer.Slice(checksumOffset, sizeof(uint)), crc);
        return crc;
    }

    public static Crc32VerificationResult VerifyPageChecksum(
        ReadOnlySpan<byte> pageBuffer,
        int checksumOffset,
        int? pageIdSeed = null)
    {
        ValidateChecksumOffset(pageBuffer.Length, checksumOffset);
        uint seed = pageIdSeed.HasValue ? DerivePageSeed(pageIdSeed.Value) : 0u;
        uint expected = BinaryPrimitives.ReadUInt32LittleEndian(pageBuffer.Slice(checksumOffset, sizeof(uint)));
        uint actual = ComputeWithZeroedSlice(pageBuffer, checksumOffset, sizeof(uint), seed);
        return new Crc32VerificationResult(expected == actual, expected, actual, pageBuffer.Length, checksumOffset);
    }

    public static bool Verify(ReadOnlySpan<byte> data, uint expectedChecksum, uint seed = 0u)
    {
        return Compute(data, seed) == expectedChecksum;
    }

    public static void VerifyOrThrow(
        ReadOnlySpan<byte> data,
        uint expectedChecksum,
        uint seed = 0u,
        string? context = null)
    {
        uint actual = Compute(data, seed);
        if (actual != expectedChecksum)
        {
            string label = string.IsNullOrWhiteSpace(context) ? "bloco" : context.Trim();
            throw new StrataStorageException(
                "ST6104",
                $"Falha de checksum CRC-32C em {label}: esperado 0x{expectedChecksum:X8}, obtido 0x{actual:X8}.");
        }
    }

    public static uint Combine(uint crcFirst, uint crcSecond, long secondSegmentLength)
    {
        if (secondSegmentLength < 0)
        {
            throw new StrataStorageException(
                "ST6102",
                $"Comprimento do segundo segmento não pode ser negativo: {secondSegmentLength}.");
        }
        if (secondSegmentLength == 0)
        {
            return crcFirst;
        }

        uint[] odd = new uint[32];
        uint[] even = new uint[32];
        odd[0] = CastagnoliPolynomial;
        uint row = 1u;
        for (int i = 1; i < 32; i++)
        {
            odd[i] = row;
            row <<= 1;
        }

        SquareGf2Matrix(even, odd);
        SquareGf2Matrix(odd, even);

        uint combined = crcFirst;
        long remaining = secondSegmentLength;
        while (true)
        {
            SquareGf2Matrix(even, odd);
            if ((remaining & 1L) != 0L)
            {
                combined = MultiplyGf2Matrix(even, combined);
            }
            remaining >>= 1;
            if (remaining == 0L)
            {
                break;
            }

            SquareGf2Matrix(odd, even);
            if ((remaining & 1L) != 0L)
            {
                combined = MultiplyGf2Matrix(odd, combined);
            }
            remaining >>= 1;
            if (remaining == 0L)
            {
                break;
            }
        }

        return combined ^ crcSecond;
    }

    private static void ValidateChecksumOffset(int bufferLength, int checksumOffset)
    {
        if (checksumOffset < 0 || checksumOffset > bufferLength - sizeof(uint))
        {
            throw new StrataStorageException(
                "ST6103",
                $"Offset de checksum CRC-32C inválido ({checksumOffset}) para página de {bufferLength} bytes.");
        }
    }

    private static uint AdvanceState(uint state, ReadOnlySpan<byte> data)
    {
        int offset = 0;
        int remaining = data.Length;

        while (remaining >= 8)
        {
            uint low = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset, 4)) ^ state;
            uint high = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset + 4, 4));
            state = SlicingTable[7, (int)(low & 0xFFu)]
                ^ SlicingTable[6, (int)((low >> 8) & 0xFFu)]
                ^ SlicingTable[5, (int)((low >> 16) & 0xFFu)]
                ^ SlicingTable[4, (int)((low >> 24) & 0xFFu)]
                ^ SlicingTable[3, (int)(high & 0xFFu)]
                ^ SlicingTable[2, (int)((high >> 8) & 0xFFu)]
                ^ SlicingTable[1, (int)((high >> 16) & 0xFFu)]
                ^ SlicingTable[0, (int)((high >> 24) & 0xFFu)];
            offset += 8;
            remaining -= 8;
        }

        while (remaining > 0)
        {
            byte current = data[offset];
            state = (state >> 8) ^ SlicingTable[0, (int)((state ^ current) & 0xFFu)];
            offset++;
            remaining--;
        }

        return state;
    }

    private static uint[,] BuildSlicingBy8Table()
    {
        uint[,] table = new uint[8, 256];
        for (int i = 0; i < 256; i++)
        {
            uint crc = (uint)i;
            for (int bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1u) != 0u ? (crc >> 1) ^ CastagnoliPolynomial : crc >> 1;
            }
            table[0, i] = crc;
        }

        for (int slice = 1; slice < 8; slice++)
        {
            for (int i = 0; i < 256; i++)
            {
                uint prev = table[slice - 1, i];
                table[slice, i] = (prev >> 8) ^ table[0, (int)(prev & 0xFFu)];
            }
        }

        return table;
    }

    private static uint MultiplyGf2Matrix(uint[] matrix, uint vector)
    {
        uint sum = 0u;
        int rowIndex = 0;
        while (vector != 0u)
        {
            if ((vector & 1u) != 0u)
            {
                sum ^= matrix[rowIndex];
            }
            vector >>= 1;
            rowIndex++;
        }
        return sum;
    }

    private static void SquareGf2Matrix(uint[] target, uint[] source)
    {
        for (int i = 0; i < 32; i++)
        {
            target[i] = MultiplyGf2Matrix(source, source[i]);
        }
    }
}
