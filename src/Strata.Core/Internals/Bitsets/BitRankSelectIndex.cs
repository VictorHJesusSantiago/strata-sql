using System;
using System.Collections.Generic;
using System.Numerics;

namespace Strata.Core.Internals.Bitsets;

public sealed class BitRankSelectIndex
{
    private const int WordsPerSuperblock = 8;
    private const int SelectSampleStride = 512;

    private readonly ulong[] _words;
    private readonly int _bitLength;
    private readonly int[] _superblockRanks;
    private readonly ushort[] _wordOffsets;
    private readonly int[] _select1Samples;
    private readonly int[] _select0Samples;
    private readonly int _totalOnes;
    private readonly int _totalZeros;

    public BitRankSelectIndex(ReadOnlySpan<ulong> words, int bitLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bitLength);
        int requiredWords = (bitLength + 63) >> 6;
        if (words.Length < requiredWords)
        {
            throw new ArgumentException($"Expected at least {requiredWords} words for {bitLength} bits, got {words.Length}.", nameof(words));
        }

        _bitLength = bitLength;
        _words = requiredWords == 0 ? Array.Empty<ulong>() : new ulong[requiredWords];
        if (requiredWords > 0)
        {
            words.Slice(0, requiredWords).CopyTo(_words);
            int tailBits = bitLength & 63;
            if (tailBits != 0)
            {
                _words[^1] &= (1UL << tailBits) - 1UL;
            }
        }

        int superblockCount = (requiredWords + WordsPerSuperblock - 1) / WordsPerSuperblock;
        _superblockRanks = new int[superblockCount + 1];
        _wordOffsets = new ushort[requiredWords];

        List<int> select1 = new List<int>();
        List<int> select0 = new List<int>();
        int ones = 0;
        int zeros = 0;
        int bitsProcessed = 0;

        for (int w = 0; w < requiredWords; w++)
        {
            if ((w & (WordsPerSuperblock - 1)) == 0)
            {
                _superblockRanks[w / WordsPerSuperblock] = ones;
            }

            _wordOffsets[w] = (ushort)(ones - _superblockRanks[w / WordsPerSuperblock]);
            ulong word = _words[w];
            int validBits = Math.Min(64, bitLength - bitsProcessed);
            int wordOnes = BitOperations.PopCount(word);
            int wordZeros = validBits - wordOnes;

            if (wordOnes > 0)
            {
                int nextSample = select1.Count * SelectSampleStride;
                while (nextSample >= ones && nextSample < ones + wordOnes)
                {
                    select1.Add(w);
                    nextSample += SelectSampleStride;
                }
            }

            if (wordZeros > 0)
            {
                int nextSample = select0.Count * SelectSampleStride;
                while (nextSample >= zeros && nextSample < zeros + wordZeros)
                {
                    select0.Add(w);
                    nextSample += SelectSampleStride;
                }
            }

            ones += wordOnes;
            zeros += wordZeros;
            bitsProcessed += validBits;
        }

        _superblockRanks[superblockCount] = ones;
        _totalOnes = ones;
        _totalZeros = zeros;
        _select1Samples = select1.ToArray();
        _select0Samples = select0.ToArray();
    }

    public int BitLength => _bitLength;

    public int WordCount => _words.Length;

    public int TotalOnes => _totalOnes;

    public int TotalZeros => _totalZeros;

    public long EstimatedBytes =>
        (long)_words.Length * sizeof(ulong) +
        (long)_superblockRanks.Length * sizeof(int) +
        (long)_wordOffsets.Length * sizeof(ushort) +
        (long)(_select1Samples.Length + _select0Samples.Length) * sizeof(int);

    public bool GetBit(int index)
    {
        if ((uint)index >= (uint)_bitLength)
        {
            throw new ArgumentOutOfRangeException(nameof(index), index, $"Index must be in [0, {_bitLength}).");
        }

        return (_words[index >> 6] & (1UL << (index & 63))) != 0UL;
    }

    public int Rank1(int index)
    {
        if ((uint)index > (uint)_bitLength)
        {
            throw new ArgumentOutOfRangeException(nameof(index), index, $"Index must be in [0, {_bitLength}].");
        }

        if (index == 0)
        {
            return 0;
        }

        if (index == _bitLength)
        {
            return _totalOnes;
        }

        int wordIndex = index >> 6;
        int bitOffset = index & 63;
        int rank = _superblockRanks[wordIndex / WordsPerSuperblock] + _wordOffsets[wordIndex];
        if (bitOffset != 0)
        {
            ulong mask = (1UL << bitOffset) - 1UL;
            rank += BitOperations.PopCount(_words[wordIndex] & mask);
        }

        return rank;
    }

    public int Rank0(int index)
    {
        return index - Rank1(index);
    }

    public int Rank1Range(int startInclusive, int endExclusive)
    {
        if (startInclusive < 0 || endExclusive < startInclusive || endExclusive > _bitLength)
        {
            throw new ArgumentOutOfRangeException(nameof(endExclusive), "Invalid rank range.");
        }

        return Rank1(endExclusive) - Rank1(startInclusive);
    }

    public int Select1(int k)
    {
        if ((uint)k >= (uint)_totalOnes)
        {
            throw new ArgumentOutOfRangeException(nameof(k), k, $"Expected k in [0, {_totalOnes}).");
        }

        int sampleIndex = k / SelectSampleStride;
        int wordIndex = _select1Samples[sampleIndex];
        int superblock = wordIndex / WordsPerSuperblock;
        int rankBefore = _superblockRanks[superblock] + _wordOffsets[wordIndex];

        for (int w = wordIndex; w < _words.Length; w++)
        {
            ulong word = _words[w];
            int pop = BitOperations.PopCount(word);
            if (k < rankBefore + pop)
            {
                return (w << 6) + SelectInWord(word, k - rankBefore);
            }

            rankBefore += pop;
        }

        throw new InvalidOperationException("Rank/select index invariant violated during Select1.");
    }

    public int Select0(int k)
    {
        if ((uint)k >= (uint)_totalZeros)
        {
            throw new ArgumentOutOfRangeException(nameof(k), k, $"Expected k in [0, {_totalZeros}).");
        }

        int sampleIndex = k / SelectSampleStride;
        int wordIndex = _select0Samples[sampleIndex];
        int superblock = wordIndex / WordsPerSuperblock;
        int onesBefore = _superblockRanks[superblock] + _wordOffsets[wordIndex];
        int zerosBefore = (wordIndex << 6) - onesBefore;

        for (int w = wordIndex; w < _words.Length; w++)
        {
            int validBits = Math.Min(64, _bitLength - (w << 6));
            ulong validMask = validBits == 64 ? ulong.MaxValue : (1UL << validBits) - 1UL;
            ulong inverted = (~_words[w]) & validMask;
            int pop = BitOperations.PopCount(inverted);
            if (k < zerosBefore + pop)
            {
                return (w << 6) + SelectInWord(inverted, k - zerosBefore);
            }

            zerosBefore += pop;
        }

        throw new InvalidOperationException("Rank/select index invariant violated during Select0.");
    }

    public bool VerifyIntegrity()
    {
        if (_totalOnes + _totalZeros != _bitLength)
        {
            return false;
        }

        for (int i = 1; i < _superblockRanks.Length; i++)
        {
            if (_superblockRanks[i] < _superblockRanks[i - 1])
            {
                return false;
            }
        }

        return _superblockRanks[^1] == _totalOnes;
    }

    public static int SelectInWord(ulong word, int k)
    {
        int total = BitOperations.PopCount(word);
        if ((uint)k >= (uint)total)
        {
            throw new ArgumentOutOfRangeException(nameof(k), k, $"Expected k in [0, {total}).");
        }

        int remaining = k;
        for (int shift = 0; shift < 64; shift += 8)
        {
            uint byteVal = (uint)((word >> shift) & 0xFFUL);
            int pop = BitOperations.PopCount(byteVal);
            if (remaining < pop)
            {
                for (int bit = 0; bit < 8; bit++)
                {
                    if ((byteVal & (1U << bit)) != 0U)
                    {
                        if (remaining == 0)
                        {
                            return shift + bit;
                        }

                        remaining--;
                    }
                }
            }

            remaining -= pop;
        }

        throw new InvalidOperationException("SelectInWord failed to locate set bit.");
    }
}
