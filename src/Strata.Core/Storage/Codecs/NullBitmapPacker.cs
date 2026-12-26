using System;
using System.Collections.Generic;
using System.Numerics;
using Strata.Core.Engine;
using Strata.Core.Storage;

namespace Strata.Core.Storage.Codecs;

public sealed record NullBitmapSummary(
    int ColumnCount,
    int ByteLength,
    int NullCount,
    int NonNullCount,
    bool HasAnyNull,
    bool AreAllNull);

/// <summary>
/// Empacotador e leitor de bitmap de nulidade (NULL bitmap) em ordem LSB-first por byte,
/// com validação estrita de bits de preenchimento finais e primitivas O(1) e PopCount/TrailingZeroCount.
/// </summary>
public static class NullBitmapPacker
{
    public static int GetRequiredByteCount(int columnCount)
    {
        if (columnCount < 0)
        {
            throw new StrataStorageException("ST6020", $"Contagem de colunas não pode ser negativa: {columnCount}.");
        }
        return (columnCount + 7) >> 3;
    }

    public static byte GetLastByteValidMask(int columnCount)
    {
        if (columnCount < 0)
        {
            throw new StrataStorageException("ST6020", $"Contagem de colunas não pode ser negativa: {columnCount}.");
        }
        if (columnCount == 0)
        {
            return 0x00;
        }
        int remainder = columnCount & 7;
        return remainder == 0 ? (byte)0xFF : (byte)((1 << remainder) - 1);
    }

    public static int Pack(ReadOnlySpan<bool> isNullFlags, Span<byte> destination)
    {
        int requiredBytes = GetRequiredByteCount(isNullFlags.Length);
        if (destination.Length < requiredBytes)
        {
            throw new StrataStorageException(
                "ST6021",
                $"Buffer de destino insuficiente para NULL bitmap: necessário {requiredBytes} byte(s), disponível {destination.Length}.");
        }

        destination[..requiredBytes].Clear();
        for (int i = 0; i < isNullFlags.Length; i++)
        {
            if (isNullFlags[i])
            {
                destination[i >> 3] |= (byte)(1 << (i & 7));
            }
        }
        return requiredBytes;
    }

    public static byte[] Pack(ReadOnlySpan<bool> isNullFlags)
    {
        byte[] bitmap = new byte[GetRequiredByteCount(isNullFlags.Length)];
        _ = Pack(isNullFlags, bitmap);
        return bitmap;
    }

    public static byte[] PackFromValues(IReadOnlyList<DbValue> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        byte[] bitmap = new byte[GetRequiredByteCount(values.Count)];
        _ = PackFromValues(values, bitmap);
        return bitmap;
    }

    public static int PackFromValues(IReadOnlyList<DbValue> values, Span<byte> destination)
    {
        ArgumentNullException.ThrowIfNull(values);
        int requiredBytes = GetRequiredByteCount(values.Count);
        if (destination.Length < requiredBytes)
        {
            throw new StrataStorageException(
                "ST6021",
                $"Buffer de destino insuficiente para NULL bitmap: necessário {requiredBytes} byte(s), disponível {destination.Length}.");
        }

        destination[..requiredBytes].Clear();
        for (int i = 0; i < values.Count; i++)
        {
            if (values[i].IsNull)
            {
                destination[i >> 3] |= (byte)(1 << (i & 7));
            }
        }
        return requiredBytes;
    }

    public static void Validate(ReadOnlySpan<byte> bitmap, int columnCount)
    {
        int requiredBytes = GetRequiredByteCount(columnCount);
        if (bitmap.Length != requiredBytes)
        {
            throw new StrataStorageException(
                "ST6022",
                $"Tamanho do NULL bitmap inválido: esperado {requiredBytes} byte(s) para {columnCount} coluna(s), recebido {bitmap.Length}.");
        }

        if (columnCount > 0)
        {
            byte validMask = GetLastByteValidMask(columnCount);
            byte lastByte = bitmap[requiredBytes - 1];
            if ((lastByte & ~validMask) != 0)
            {
                throw new StrataStorageException(
                    "ST6023",
                    $"Bits de preenchimento não-nulos detectados no último byte do NULL bitmap (0x{lastByte:X2}, máscara válida 0x{validMask:X2}).");
            }
        }
    }

    public static void Unpack(ReadOnlySpan<byte> bitmap, int columnCount, Span<bool> destination)
    {
        Validate(bitmap, columnCount);
        if (destination.Length < columnCount)
        {
            throw new StrataStorageException(
                "ST6024",
                $"Buffer de destino insuficiente para desempacotar {columnCount} flags NULL (tamanho {destination.Length}).");
        }

        for (int i = 0; i < columnCount; i++)
        {
            destination[i] = (bitmap[i >> 3] & (1 << (i & 7))) != 0;
        }
    }

    public static bool[] Unpack(ReadOnlySpan<byte> bitmap, int columnCount)
    {
        Validate(bitmap, columnCount);
        bool[] flags = new bool[columnCount];
        Unpack(bitmap, columnCount, flags);
        return flags;
    }

    public static bool IsNull(ReadOnlySpan<byte> bitmap, int columnIndex, int columnCount, bool validateTail = true)
    {
        if (validateTail)
        {
            Validate(bitmap, columnCount);
        }
        else
        {
            int requiredBytes = GetRequiredByteCount(columnCount);
            if (bitmap.Length != requiredBytes)
            {
                throw new StrataStorageException(
                    "ST6022",
                    $"Tamanho do NULL bitmap inválido: esperado {requiredBytes} byte(s), recebido {bitmap.Length}.");
            }
        }

        EnsureColumnIndex(columnIndex, columnCount);
        return (bitmap[columnIndex >> 3] & (1 << (columnIndex & 7))) != 0;
    }

    public static void SetNull(Span<byte> bitmap, int columnIndex, int columnCount, bool isNull)
    {
        Validate(bitmap, columnCount);
        EnsureColumnIndex(columnIndex, columnCount);

        int byteIndex = columnIndex >> 3;
        byte bitMask = (byte)(1 << (columnIndex & 7));
        if (isNull)
        {
            bitmap[byteIndex] |= bitMask;
        }
        else
        {
            bitmap[byteIndex] &= (byte)~bitMask;
        }
    }

    public static int CountNulls(ReadOnlySpan<byte> bitmap, int columnCount)
    {
        Validate(bitmap, columnCount);
        if (columnCount == 0)
        {
            return 0;
        }

        int total = 0;
        int lastByteIdx = bitmap.Length - 1;
        for (int i = 0; i < lastByteIdx; i++)
        {
            total += BitOperations.PopCount((uint)bitmap[i]);
        }
        byte validMask = GetLastByteValidMask(columnCount);
        total += BitOperations.PopCount((uint)(bitmap[lastByteIdx] & validMask));
        return total;
    }

    public static int CountNonNulls(ReadOnlySpan<byte> bitmap, int columnCount)
    {
        return columnCount - CountNulls(bitmap, columnCount);
    }

    public static bool HasAnyNull(ReadOnlySpan<byte> bitmap, int columnCount)
    {
        Validate(bitmap, columnCount);
        for (int i = 0; i < bitmap.Length; i++)
        {
            if (bitmap[i] != 0)
            {
                return true;
            }
        }
        return false;
    }

    public static bool AreAllNull(ReadOnlySpan<byte> bitmap, int columnCount)
    {
        if (columnCount == 0)
        {
            Validate(bitmap, 0);
            return false;
        }
        return CountNulls(bitmap, columnCount) == columnCount;
    }

    public static NullBitmapSummary Summarize(ReadOnlySpan<byte> bitmap, int columnCount)
    {
        int nullCount = CountNulls(bitmap, columnCount);
        int nonNullCount = columnCount - nullCount;
        return new NullBitmapSummary(
            columnCount,
            bitmap.Length,
            nullCount,
            nonNullCount,
            nullCount > 0,
            columnCount > 0 && nullCount == columnCount);
    }

    public static byte[] CombineOr(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right, int columnCount)
    {
        Validate(left, columnCount);
        Validate(right, columnCount);
        byte[] result = new byte[left.Length];
        for (int i = 0; i < left.Length; i++)
        {
            result[i] = (byte)(left[i] | right[i]);
        }
        return result;
    }

    public static byte[] CombineAnd(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right, int columnCount)
    {
        Validate(left, columnCount);
        Validate(right, columnCount);
        byte[] result = new byte[left.Length];
        for (int i = 0; i < left.Length; i++)
        {
            result[i] = (byte)(left[i] & right[i]);
        }
        return result;
    }

    public static int FindNextNullColumn(ReadOnlySpan<byte> bitmap, int columnCount, int startColumnIndex = 0)
    {
        return FindNextColumnByState(bitmap, columnCount, startColumnIndex, findNull: true);
    }

    public static int FindNextNonNullColumn(ReadOnlySpan<byte> bitmap, int columnCount, int startColumnIndex = 0)
    {
        return FindNextColumnByState(bitmap, columnCount, startColumnIndex, findNull: false);
    }

    public static string FormatBitMask(ReadOnlySpan<byte> bitmap, int columnCount)
    {
        Validate(bitmap, columnCount);
        if (columnCount == 0)
        {
            return string.Empty;
        }

        return string.Create(columnCount, bitmap.ToArray(), static (chars, bytes) =>
        {
            for (int i = 0; i < chars.Length; i++)
            {
                bool isNull = (bytes[i >> 3] & (1 << (i & 7))) != 0;
                chars[i] = isNull ? '1' : '0';
            }
        });
    }

    private static int FindNextColumnByState(
        ReadOnlySpan<byte> bitmap,
        int columnCount,
        int startColumnIndex,
        bool findNull)
    {
        Validate(bitmap, columnCount);
        if (startColumnIndex < 0)
        {
            throw new StrataStorageException("ST6025", $"Índice inicial de coluna inválido: {startColumnIndex}.");
        }
        if (startColumnIndex >= columnCount)
        {
            return -1;
        }

        int firstByteIdx = startColumnIndex >> 3;
        int startBit = startColumnIndex & 7;
        int lastByteIdx = bitmap.Length - 1;
        byte tailMask = GetLastByteValidMask(columnCount);

        for (int byteIdx = firstByteIdx; byteIdx <= lastByteIdx; byteIdx++)
        {
            uint validMask = byteIdx == lastByteIdx ? tailMask : 0xFFU;
            if (byteIdx == firstByteIdx && startBit > 0)
            {
                validMask &= (0xFFU << startBit) & 0xFFU;
            }

            uint rawByte = bitmap[byteIdx];
            uint candidate = (findNull ? rawByte : ~rawByte) & validMask;
            if (candidate != 0U)
            {
                int foundBit = BitOperations.TrailingZeroCount(candidate);
                return (byteIdx << 3) + foundBit;
            }
        }

        return -1;
    }

    private static void EnsureColumnIndex(int columnIndex, int columnCount)
    {
        if (columnIndex < 0 || columnIndex >= columnCount)
        {
            throw new StrataStorageException(
                "ST6025",
                $"Índice de coluna {columnIndex} fora do intervalo válido [0..{columnCount - 1}].");
        }
    }
}
