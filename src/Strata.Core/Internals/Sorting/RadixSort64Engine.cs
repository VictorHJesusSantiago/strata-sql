using System;
using System.Buffers;

namespace Strata.Core.Internals.Sorting;

public static class RadixSort64Engine
{
    private const int RadixBits = 8;
    private const int BucketCount = 1 << RadixBits;
    private const int BucketMask = BucketCount - 1;
    private const int PassCount = sizeof(ulong);
    private const int InsertionThreshold = 32;
    private const ulong SignBit = 1UL << 63;

    public static void Sort(Span<ulong> keys)
    {
        int length = keys.Length;
        if (length <= 1)
        {
            return;
        }

        if (length <= InsertionThreshold)
        {
            InsertionSort(keys);
            return;
        }

        int passMask = ComputeActivePassMask(keys);
        if (passMask == 0)
        {
            return;
        }

        ulong[] rented = ArrayPool<ulong>.Shared.Rent(length);
        try
        {
            Span<ulong> scratch = rented.AsSpan(0, length);
            Span<int> counts = stackalloc int[BucketCount];
            bool sourceIsPrimary = true;

            for (int pass = 0; pass < PassCount; pass++)
            {
                if ((passMask & (1 << pass)) == 0)
                {
                    continue;
                }

                int shift = pass * RadixBits;
                ReadOnlySpan<ulong> src = sourceIsPrimary ? keys : scratch;
                Span<ulong> dst = sourceIsPrimary ? scratch : keys;

                ScatterPass(src, dst, shift, counts);
                sourceIsPrimary = !sourceIsPrimary;
            }

            if (!sourceIsPrimary)
            {
                scratch.CopyTo(keys);
            }
        }
        finally
        {
            ArrayPool<ulong>.Shared.Return(rented);
        }
    }

    public static void Sort(Span<long> keys)
    {
        if (keys.Length <= 1)
        {
            return;
        }

        ulong[] rented = ArrayPool<ulong>.Shared.Rent(keys.Length);
        try
        {
            Span<ulong> unsignedKeys = rented.AsSpan(0, keys.Length);
            for (int i = 0; i < keys.Length; i++)
            {
                unsignedKeys[i] = unchecked((ulong)keys[i]) ^ SignBit;
            }

            Sort(unsignedKeys);

            for (int i = 0; i < keys.Length; i++)
            {
                keys[i] = unchecked((long)(unsignedKeys[i] ^ SignBit));
            }
        }
        finally
        {
            ArrayPool<ulong>.Shared.Return(rented);
        }
    }

    public static void SortDescending(Span<ulong> keys)
    {
        Sort(keys);
        keys.Reverse();
    }

    public static void SortDescending(Span<long> keys)
    {
        Sort(keys);
        keys.Reverse();
    }

    public static void SortWithPayloads(Span<ulong> keys, Span<int> payloads)
    {
        if (keys.Length != payloads.Length)
        {
            throw new ArgumentException("Keys and payloads spans must have identical lengths.", nameof(payloads));
        }

        int length = keys.Length;
        if (length <= 1)
        {
            return;
        }

        if (length <= InsertionThreshold)
        {
            InsertionSortWithPayloads(keys, payloads);
            return;
        }

        int passMask = ComputeActivePassMask(keys);
        if (passMask == 0)
        {
            return;
        }

        ulong[] rentedKeys = ArrayPool<ulong>.Shared.Rent(length);
        int[] rentedPayloads = ArrayPool<int>.Shared.Rent(length);
        try
        {
            Span<ulong> scratchKeys = rentedKeys.AsSpan(0, length);
            Span<int> scratchPayloads = rentedPayloads.AsSpan(0, length);
            Span<int> counts = stackalloc int[BucketCount];
            bool sourceIsPrimary = true;

            for (int pass = 0; pass < PassCount; pass++)
            {
                if ((passMask & (1 << pass)) == 0)
                {
                    continue;
                }

                int shift = pass * RadixBits;
                ReadOnlySpan<ulong> srcKeys = sourceIsPrimary ? keys : scratchKeys;
                ReadOnlySpan<int> srcPayloads = sourceIsPrimary ? payloads : scratchPayloads;
                Span<ulong> dstKeys = sourceIsPrimary ? scratchKeys : keys;
                Span<int> dstPayloads = sourceIsPrimary ? scratchPayloads : payloads;

                counts.Clear();
                for (int i = 0; i < length; i++)
                {
                    int bucket = (int)((srcKeys[i] >> shift) & BucketMask);
                    counts[bucket]++;
                }

                PrefixSum(counts);

                for (int i = 0; i < length; i++)
                {
                    ulong key = srcKeys[i];
                    int bucket = (int)((key >> shift) & BucketMask);
                    int target = counts[bucket]++;
                    dstKeys[target] = key;
                    dstPayloads[target] = srcPayloads[i];
                }

                sourceIsPrimary = !sourceIsPrimary;
            }

            if (!sourceIsPrimary)
            {
                scratchKeys.CopyTo(keys);
                scratchPayloads.CopyTo(payloads);
            }
        }
        finally
        {
            ArrayPool<ulong>.Shared.Return(rentedKeys);
            ArrayPool<int>.Shared.Return(rentedPayloads);
        }
    }

    public static void SortIndices(ReadOnlySpan<ulong> keys, Span<int> indices)
    {
        if (keys.Length != indices.Length)
        {
            throw new ArgumentException("Keys and indices spans must have identical lengths.", nameof(indices));
        }

        int length = keys.Length;
        for (int i = 0; i < length; i++)
        {
            indices[i] = i;
        }

        if (length <= 1)
        {
            return;
        }

        ulong[] rentedKeys = ArrayPool<ulong>.Shared.Rent(length);
        try
        {
            Span<ulong> keyCopy = rentedKeys.AsSpan(0, length);
            keys.CopyTo(keyCopy);
            SortWithPayloads(keyCopy, indices);
        }
        finally
        {
            ArrayPool<ulong>.Shared.Return(rentedKeys);
        }
    }

    public static int ComputeActivePassMask(ReadOnlySpan<ulong> keys)
    {
        if (keys.Length <= 1)
        {
            return 0;
        }

        ulong baseline = keys[0];
        ulong diff = 0UL;
        for (int i = 1; i < keys.Length; i++)
        {
            diff |= keys[i] ^ baseline;
        }

        int mask = 0;
        for (int pass = 0; pass < PassCount; pass++)
        {
            if (((diff >> (pass * RadixBits)) & BucketMask) != 0)
            {
                mask |= 1 << pass;
            }
        }

        return mask;
    }

    public static bool IsSorted(ReadOnlySpan<ulong> keys)
    {
        for (int i = 1; i < keys.Length; i++)
        {
            if (keys[i] < keys[i - 1])
            {
                return false;
            }
        }

        return true;
    }

    public static bool IsSorted(ReadOnlySpan<long> keys)
    {
        for (int i = 1; i < keys.Length; i++)
        {
            if (keys[i] < keys[i - 1])
            {
                return false;
            }
        }

        return true;
    }

    private static void ScatterPass(ReadOnlySpan<ulong> src, Span<ulong> dst, int shift, Span<int> counts)
    {
        counts.Clear();
        for (int i = 0; i < src.Length; i++)
        {
            int bucket = (int)((src[i] >> shift) & BucketMask);
            counts[bucket]++;
        }

        PrefixSum(counts);

        for (int i = 0; i < src.Length; i++)
        {
            ulong key = src[i];
            int bucket = (int)((key >> shift) & BucketMask);
            dst[counts[bucket]++] = key;
        }
    }

    private static void PrefixSum(Span<int> counts)
    {
        int sum = 0;
        for (int i = 0; i < counts.Length; i++)
        {
            int current = counts[i];
            counts[i] = sum;
            sum += current;
        }
    }

    private static void InsertionSort(Span<ulong> keys)
    {
        for (int i = 1; i < keys.Length; i++)
        {
            ulong key = keys[i];
            int j = i - 1;
            while (j >= 0 && keys[j] > key)
            {
                keys[j + 1] = keys[j];
                j--;
            }

            keys[j + 1] = key;
        }
    }

    private static void InsertionSortWithPayloads(Span<ulong> keys, Span<int> payloads)
    {
        for (int i = 1; i < keys.Length; i++)
        {
            ulong key = keys[i];
            int payload = payloads[i];
            int j = i - 1;
            while (j >= 0 && keys[j] > key)
            {
                keys[j + 1] = keys[j];
                payloads[j + 1] = payloads[j];
                j--;
            }

            keys[j + 1] = key;
            payloads[j + 1] = payload;
        }
    }
}
