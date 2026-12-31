using System;
using System.Numerics;
using System.Runtime.Intrinsics;

namespace Strata.Core.Internals.Bitsets;

public static class SimdMaskScanner
{
    private const int BitsPerWord = 64;

    public static int CountSetBits(ReadOnlySpan<ulong> words)
    {
        int total = 0;
        int i = 0;
        int unrolledEnd = words.Length & ~3;
        while (i < unrolledEnd)
        {
            total += BitOperations.PopCount(words[i]);
            total += BitOperations.PopCount(words[i + 1]);
            total += BitOperations.PopCount(words[i + 2]);
            total += BitOperations.PopCount(words[i + 3]);
            i += 4;
        }

        while (i < words.Length)
        {
            total += BitOperations.PopCount(words[i]);
            i++;
        }

        return total;
    }

    public static int FindFirstSetBit(ReadOnlySpan<ulong> words, int bitLimit)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bitLimit);
        int maxBits = Math.Min(bitLimit, words.Length * BitsPerWord);
        for (int i = 0; i < words.Length; i++)
        {
            ulong word = words[i];
            if (word != 0UL)
            {
                int index = (i << 6) + BitOperations.TrailingZeroCount(word);
                return index < maxBits ? index : -1;
            }
        }

        return -1;
    }

    public static int FindLastSetBit(ReadOnlySpan<ulong> words, int bitLimit)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bitLimit);
        int maxBits = Math.Min(bitLimit, words.Length * BitsPerWord);
        if (maxBits == 0)
        {
            return -1;
        }

        int lastWord = (maxBits - 1) >> 6;
        int tailBits = maxBits & 63;
        ulong tailMask = tailBits == 0 ? ulong.MaxValue : (1UL << tailBits) - 1UL;
        ulong candidateWord = words[lastWord] & tailMask;
        if (candidateWord != 0UL)
        {
            return (lastWord << 6) + (63 - BitOperations.LeadingZeroCount(candidateWord));
        }

        for (int i = lastWord - 1; i >= 0; i--)
        {
            ulong word = words[i];
            if (word != 0UL)
            {
                return (i << 6) + (63 - BitOperations.LeadingZeroCount(word));
            }
        }

        return -1;
    }

    public static int FindNextSetBit(ReadOnlySpan<ulong> words, int startIndex, int bitLimit)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(startIndex);
        ArgumentOutOfRangeException.ThrowIfNegative(bitLimit);
        int maxBits = Math.Min(bitLimit, words.Length * BitsPerWord);
        if (startIndex >= maxBits)
        {
            return -1;
        }

        int wordIndex = startIndex >> 6;
        ulong word = words[wordIndex] & (ulong.MaxValue << (startIndex & 63));
        while (true)
        {
            if (word != 0UL)
            {
                int idx = (wordIndex << 6) + BitOperations.TrailingZeroCount(word);
                return idx < maxBits ? idx : -1;
            }

            wordIndex++;
            if (wordIndex >= words.Length || (wordIndex << 6) >= maxBits)
            {
                return -1;
            }

            word = words[wordIndex];
        }
    }

    public static int CollectSetIndices(ReadOnlySpan<ulong> words, int bitLimit, Span<int> destination)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bitLimit);
        int maxBits = Math.Min(bitLimit, words.Length * BitsPerWord);
        int written = 0;
        for (int i = 0; i < words.Length && written < destination.Length; i++)
        {
            ulong word = words[i];
            int baseBit = i << 6;
            if (baseBit >= maxBits)
            {
                break;
            }

            while (word != 0UL && written < destination.Length)
            {
                int bit = baseBit + BitOperations.TrailingZeroCount(word);
                if (bit >= maxBits)
                {
                    return written;
                }

                destination[written++] = bit;
                word &= word - 1UL;
            }
        }

        return written;
    }

    public static int CountEqualBytes(ReadOnlySpan<byte> data, byte target)
    {
        int count = 0;
        int i = 0;

        if (Vector256.IsHardwareAccelerated && data.Length >= Vector256<byte>.Count)
        {
            Vector256<byte> needle = Vector256.Create(target);
            int limit = data.Length - Vector256<byte>.Count;
            while (i <= limit)
            {
                Vector256<byte> chunk = Vector256.Create(data.Slice(i, Vector256<byte>.Count));
                uint mask = Vector256.ExtractMostSignificantBits(Vector256.Equals(chunk, needle));
                count += BitOperations.PopCount(mask);
                i += Vector256<byte>.Count;
            }
        }
        else if (Vector128.IsHardwareAccelerated && data.Length >= Vector128<byte>.Count)
        {
            Vector128<byte> needle = Vector128.Create(target);
            int limit = data.Length - Vector128<byte>.Count;
            while (i <= limit)
            {
                Vector128<byte> chunk = Vector128.Create(data.Slice(i, Vector128<byte>.Count));
                uint mask = Vector128.ExtractMostSignificantBits(Vector128.Equals(chunk, needle));
                count += BitOperations.PopCount(mask);
                i += Vector128<byte>.Count;
            }
        }

        while (i < data.Length)
        {
            if (data[i] == target)
            {
                count++;
            }

            i++;
        }

        return count;
    }

    public static int ScanEqualBytes(ReadOnlySpan<byte> data, byte target, Span<int> matches)
    {
        int written = 0;
        int i = 0;

        if (Vector256.IsHardwareAccelerated && data.Length >= Vector256<byte>.Count)
        {
            Vector256<byte> needle = Vector256.Create(target);
            int limit = data.Length - Vector256<byte>.Count;
            while (i <= limit && written < matches.Length)
            {
                Vector256<byte> chunk = Vector256.Create(data.Slice(i, Vector256<byte>.Count));
                uint mask = Vector256.ExtractMostSignificantBits(Vector256.Equals(chunk, needle));
                written = DrainMask(mask, i, matches, written);
                i += Vector256<byte>.Count;
            }
        }

        while (i < data.Length && written < matches.Length)
        {
            if (data[i] == target)
            {
                matches[written++] = i;
            }

            i++;
        }

        return written;
    }

    public static int ScanGreaterThanBytes(ReadOnlySpan<byte> data, byte threshold, Span<int> matches)
    {
        int written = 0;
        int i = 0;

        if (Vector256.IsHardwareAccelerated && data.Length >= Vector256<byte>.Count)
        {
            Vector256<byte> bound = Vector256.Create(threshold);
            int limit = data.Length - Vector256<byte>.Count;
            while (i <= limit && written < matches.Length)
            {
                Vector256<byte> chunk = Vector256.Create(data.Slice(i, Vector256<byte>.Count));
                uint mask = Vector256.ExtractMostSignificantBits(Vector256.GreaterThan(chunk, bound));
                written = DrainMask(mask, i, matches, written);
                i += Vector256<byte>.Count;
            }
        }

        while (i < data.Length && written < matches.Length)
        {
            if (data[i] > threshold)
            {
                matches[written++] = i;
            }

            i++;
        }

        return written;
    }

    public static void BuildEqualityMask(ReadOnlySpan<byte> data, byte target, Span<ulong> maskWords)
    {
        int requiredWords = (data.Length + BitsPerWord - 1) >> 6;
        if (maskWords.Length < requiredWords)
        {
            throw new ArgumentException($"Destination mask requires at least {requiredWords} words.", nameof(maskWords));
        }

        maskWords.Clear();
        int i = 0;
        if (Vector256.IsHardwareAccelerated && data.Length >= Vector256<byte>.Count)
        {
            Vector256<byte> needle = Vector256.Create(target);
            int limit = data.Length - Vector256<byte>.Count;
            while (i <= limit)
            {
                Vector256<byte> chunk = Vector256.Create(data.Slice(i, Vector256<byte>.Count));
                ulong mask = Vector256.ExtractMostSignificantBits(Vector256.Equals(chunk, needle));
                maskWords[i >> 6] |= mask << (i & 63);
                i += Vector256<byte>.Count;
            }
        }

        while (i < data.Length)
        {
            if (data[i] == target)
            {
                maskWords[i >> 6] |= 1UL << (i & 63);
            }

            i++;
        }
    }

    public static bool HasAnyOverlap(ReadOnlySpan<ulong> left, ReadOnlySpan<ulong> right)
    {
        int length = Math.Min(left.Length, right.Length);
        for (int i = 0; i < length; i++)
        {
            if ((left[i] & right[i]) != 0UL)
            {
                return true;
            }
        }

        return false;
    }

    public static int ComputeBitwiseAndCardinality(ReadOnlySpan<ulong> left, ReadOnlySpan<ulong> right)
    {
        int length = Math.Min(left.Length, right.Length);
        int total = 0;
        for (int i = 0; i < length; i++)
        {
            total += BitOperations.PopCount(left[i] & right[i]);
        }

        return total;
    }

    public static int ComputeBitwiseOrCardinality(ReadOnlySpan<ulong> left, ReadOnlySpan<ulong> right)
    {
        int shared = Math.Min(left.Length, right.Length);
        int total = 0;
        for (int i = 0; i < shared; i++)
        {
            total += BitOperations.PopCount(left[i] | right[i]);
        }

        for (int i = shared; i < left.Length; i++)
        {
            total += BitOperations.PopCount(left[i]);
        }

        for (int i = shared; i < right.Length; i++)
        {
            total += BitOperations.PopCount(right[i]);
        }

        return total;
    }

    public static void BuildActiveWordSummary(ReadOnlySpan<ulong> words, Span<ulong> summary)
    {
        int required = (words.Length + BitsPerWord - 1) >> 6;
        if (summary.Length < required)
        {
            throw new ArgumentException($"Summary buffer requires at least {required} words.", nameof(summary));
        }

        summary.Clear();
        for (int i = 0; i < words.Length; i++)
        {
            if (words[i] != 0UL)
            {
                summary[i >> 6] |= 1UL << (i & 63);
            }
        }
    }

    private static int DrainMask(uint mask, int baseIndex, Span<int> matches, int written)
    {
        while (mask != 0U && written < matches.Length)
        {
            int offset = BitOperations.TrailingZeroCount(mask);
            matches[written++] = baseIndex + offset;
            mask &= mask - 1U;
        }

        return written;
    }
}
