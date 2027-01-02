using System;
using System.Collections.Generic;

namespace Strata.Core.TimeSeries.Compression;

/// <summary>
/// Packs non-negative 60-bit integers into 64-bit Simple-8b words with a 4-bit selector header.
/// </summary>
public sealed class Simple8bIntegerPacker
{
    public const int MaxBitWidth = 60;
    public const ulong MaxPackableValue = (1UL << MaxBitWidth) - 1UL;
    private const int PayloadBits = 60;
    private const int SelectorShift = 60;

    private static readonly (int Count, int BitWidth)[] SelectorTable =
    [
        (240, 0),
        (120, 0),
        (60, 1),
        (30, 2),
        (20, 3),
        (15, 4),
        (12, 5),
        (10, 6),
        (8, 7),
        (7, 8),
        (6, 10),
        (5, 12),
        (4, 15),
        (3, 20),
        (2, 30),
        (1, 60)
    ];

    /// <summary>
    /// Returns the number of integers represented by the specified selector.
    /// </summary>
    public static int GetSelectorCount(int selector)
    {
        ValidateSelector(selector);
        return SelectorTable[selector].Count;
    }

    /// <summary>
    /// Returns the per-integer bit width used by the specified selector.
    /// </summary>
    public static int GetSelectorBitWidth(int selector)
    {
        ValidateSelector(selector);
        return SelectorTable[selector].BitWidth;
    }

    /// <summary>
    /// Packs a sequence of unsigned integers (each at most 60 bits) into Simple-8b words.
    /// </summary>
    public ulong[] Pack(IReadOnlyList<ulong> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (values.Count == 0)
        {
            return Array.Empty<ulong>();
        }

        var output = new List<ulong>(Math.Max(1, values.Count / 4));
        int index = 0;

        while (index < values.Count)
        {
            int remaining = values.Count - index;
            if (values[index] == 0 && remaining >= 120)
            {
                int zeroRun = CountLeadingZeros(values, index, Math.Min(240, remaining));
                if (zeroRun == 240)
                {
                    output.Add(0UL << SelectorShift);
                    index += 240;
                    continue;
                }

                if (zeroRun >= 120)
                {
                    output.Add(1UL << SelectorShift);
                    index += 120;
                    continue;
                }
            }

            int selector = ChooseBestSelector(values, index, remaining);
            (int count, int bitWidth) = SelectorTable[selector];

            ulong word = (ulong)selector << SelectorShift;
            int shift = 0;
            for (int i = 0; i < count; i++)
            {
                ulong value = values[index + i];
                if (value > MaxPackableValue)
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(values),
                        $"Value at index {index + i} exceeds 60-bit Simple-8b limit ({MaxPackableValue}).");
                }

                word |= value << shift;
                shift += bitWidth;
            }

            output.Add(word);
            index += count;
        }

        return output.ToArray();
    }

    /// <summary>
    /// Unpacks Simple-8b encoded words into the expected number of unsigned integers.
    /// </summary>
    public ulong[] Unpack(ReadOnlySpan<ulong> packedWords, int expectedCount)
    {
        if (expectedCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(expectedCount), "Expected count cannot be negative.");
        }

        if (expectedCount == 0)
        {
            return Array.Empty<ulong>();
        }

        ulong[] result = new ulong[expectedCount];
        int written = 0;

        for (int w = 0; w < packedWords.Length && written < expectedCount; w++)
        {
            ulong word = packedWords[w];
            int selector = (int)(word >> SelectorShift);
            ValidateSelector(selector);

            (int count, int bitWidth) = SelectorTable[selector];
            int toEmit = Math.Min(count, expectedCount - written);

            if (bitWidth == 0)
            {
                for (int i = 0; i < toEmit; i++)
                {
                    result[written++] = 0UL;
                }

                continue;
            }

            ulong mask = (1UL << bitWidth) - 1UL;
            ulong payload = word & MaxPackableValue;

            for (int i = 0; i < toEmit; i++)
            {
                result[written++] = payload & mask;
                payload >>= bitWidth;
            }
        }

        if (written < expectedCount)
        {
            throw new FormatException(
                $"Simple-8b stream ended prematurely: decoded {written} of {expectedCount} integers.");
        }

        return result;
    }

    /// <summary>
    /// ZigZag-encodes signed integers and packs them using Simple-8b.
    /// </summary>
    public ulong[] PackSigned(IReadOnlyList<long> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (values.Count == 0)
        {
            return Array.Empty<ulong>();
        }

        ulong[] mapped = new ulong[values.Count];
        for (int i = 0; i < values.Count; i++)
        {
            ulong zigzag = EncodeZigZag(values[i]);
            if (zigzag > MaxPackableValue)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(values),
                    $"Signed value at index {i} cannot be represented in 60-bit ZigZag Simple-8b encoding.");
            }

            mapped[i] = zigzag;
        }

        return Pack(mapped);
    }

    /// <summary>
    /// Unpacks Simple-8b words and reverses ZigZag encoding into signed integers.
    /// </summary>
    public long[] UnpackSigned(ReadOnlySpan<ulong> packedWords, int expectedCount)
    {
        ulong[] raw = Unpack(packedWords, expectedCount);
        long[] result = new long[raw.Length];
        for (int i = 0; i < raw.Length; i++)
        {
            result[i] = DecodeZigZag(raw[i]);
        }

        return result;
    }

    private static int ChooseBestSelector(IReadOnlyList<ulong> values, int startIndex, int remaining)
    {
        for (int selector = 2; selector < SelectorTable.Length; selector++)
        {
            (int count, int bitWidth) = SelectorTable[selector];
            if (remaining < count)
            {
                continue;
            }

            ulong maxAllowed = bitWidth == PayloadBits ? MaxPackableValue : (1UL << bitWidth) - 1UL;
            bool fits = true;

            for (int i = 0; i < count; i++)
            {
                ulong value = values[startIndex + i];
                if (value > MaxPackableValue)
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(values),
                        $"Value at index {startIndex + i} exceeds 60-bit Simple-8b limit ({MaxPackableValue}).");
                }

                if (value > maxAllowed)
                {
                    fits = false;
                    break;
                }
            }

            if (fits)
            {
                return selector;
            }
        }

        return 15;
    }

    private static int CountLeadingZeros(IReadOnlyList<ulong> values, int startIndex, int maxCheck)
    {
        int count = 0;
        while (count < maxCheck && values[startIndex + count] == 0)
        {
            count++;
        }

        return count;
    }

    private static ulong EncodeZigZag(long value)
    {
        return unchecked((ulong)((value << 1) ^ (value >> 63)));
    }

    private static long DecodeZigZag(ulong value)
    {
        return unchecked((long)((value >> 1) ^ (0UL - (value & 1UL))));
    }

    private static void ValidateSelector(int selector)
    {
        if ((uint)selector >= (uint)SelectorTable.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(selector), $"Invalid Simple-8b selector: {selector}.");
        }
    }
}
