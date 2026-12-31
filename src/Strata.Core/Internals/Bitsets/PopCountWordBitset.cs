using System;
using System.Collections.Generic;
using System.Numerics;

namespace Strata.Core.Internals.Bitsets;

public sealed class PopCountWordBitset : IEquatable<PopCountWordBitset>
{
    private const int BitsPerWord = 64;
    private const int WordShift = 6;
    private const int BitMask = 63;

    private readonly ulong[] _words;
    private readonly int _bitLength;

    public PopCountWordBitset(int bitLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bitLength);
        _bitLength = bitLength;
        int wordCount = (bitLength + BitsPerWord - 1) >> WordShift;
        _words = wordCount == 0 ? Array.Empty<ulong>() : new ulong[wordCount];
    }

    private PopCountWordBitset(ulong[] words, int bitLength)
    {
        _words = words;
        _bitLength = bitLength;
    }

    public int BitLength => _bitLength;

    public int WordCount => _words.Length;

    public ReadOnlySpan<ulong> RawWords => _words;

    public void Set(int index)
    {
        ValidateIndex(index);
        _words[index >> WordShift] |= 1UL << (index & BitMask);
    }

    public void Clear(int index)
    {
        ValidateIndex(index);
        _words[index >> WordShift] &= ~(1UL << (index & BitMask));
    }

    public void Flip(int index)
    {
        ValidateIndex(index);
        _words[index >> WordShift] ^= 1UL << (index & BitMask);
    }

    public bool Test(int index)
    {
        ValidateIndex(index);
        return (_words[index >> WordShift] & (1UL << (index & BitMask))) != 0UL;
    }

    public void SetRange(int startIndex, int count)
    {
        ValidateRange(startIndex, count);
        if (count == 0)
        {
            return;
        }

        int endExclusive = startIndex + count;
        int firstWord = startIndex >> WordShift;
        int lastWord = (endExclusive - 1) >> WordShift;
        ulong startMask = ulong.MaxValue << (startIndex & BitMask);
        int endRemainder = endExclusive & BitMask;
        ulong endMask = endRemainder == 0 ? ulong.MaxValue : (1UL << endRemainder) - 1UL;

        if (firstWord == lastWord)
        {
            _words[firstWord] |= startMask & endMask;
            return;
        }

        _words[firstWord] |= startMask;
        for (int i = firstWord + 1; i < lastWord; i++)
        {
            _words[i] = ulong.MaxValue;
        }

        _words[lastWord] |= endMask;
    }

    public void ClearRange(int startIndex, int count)
    {
        ValidateRange(startIndex, count);
        if (count == 0)
        {
            return;
        }

        int endExclusive = startIndex + count;
        int firstWord = startIndex >> WordShift;
        int lastWord = (endExclusive - 1) >> WordShift;
        ulong startMask = ulong.MaxValue << (startIndex & BitMask);
        int endRemainder = endExclusive & BitMask;
        ulong endMask = endRemainder == 0 ? ulong.MaxValue : (1UL << endRemainder) - 1UL;

        if (firstWord == lastWord)
        {
            _words[firstWord] &= ~(startMask & endMask);
            return;
        }

        _words[firstWord] &= ~startMask;
        for (int i = firstWord + 1; i < lastWord; i++)
        {
            _words[i] = 0UL;
        }

        _words[lastWord] &= ~endMask;
    }

    public void ClearAll()
    {
        Array.Clear(_words, 0, _words.Length);
    }

    public void SetAll()
    {
        if (_words.Length == 0)
        {
            return;
        }

        Array.Fill(_words, ulong.MaxValue);
        TrimTailWord();
    }

    public int Cardinality()
    {
        int total = 0;
        for (int i = 0; i < _words.Length; i++)
        {
            total += BitOperations.PopCount(_words[i]);
        }

        return total;
    }

    public bool IsEmpty()
    {
        for (int i = 0; i < _words.Length; i++)
        {
            if (_words[i] != 0UL)
            {
                return false;
            }
        }

        return true;
    }

    public bool IsFull()
    {
        if (_words.Length == 0)
        {
            return true;
        }

        for (int i = 0; i < _words.Length - 1; i++)
        {
            if (_words[i] != ulong.MaxValue)
            {
                return false;
            }
        }

        return _words[^1] == ComputeTailMask();
    }

    public int NextSetBit(int fromIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(fromIndex);
        if (fromIndex >= _bitLength)
        {
            return -1;
        }

        int wordIndex = fromIndex >> WordShift;
        ulong word = _words[wordIndex] & (ulong.MaxValue << (fromIndex & BitMask));
        while (true)
        {
            if (word != 0UL)
            {
                int candidate = (wordIndex << WordShift) + BitOperations.TrailingZeroCount(word);
                return candidate < _bitLength ? candidate : -1;
            }

            wordIndex++;
            if (wordIndex >= _words.Length)
            {
                return -1;
            }

            word = _words[wordIndex];
        }
    }

    public int PreviousSetBit(int fromIndex)
    {
        if (fromIndex < 0)
        {
            return -1;
        }

        if (fromIndex >= _bitLength)
        {
            fromIndex = _bitLength - 1;
        }

        int wordIndex = fromIndex >> WordShift;
        int bitOffset = fromIndex & BitMask;
        ulong mask = bitOffset == 63 ? ulong.MaxValue : (1UL << (bitOffset + 1)) - 1UL;
        ulong word = _words[wordIndex] & mask;
        while (true)
        {
            if (word != 0UL)
            {
                return (wordIndex << WordShift) + (63 - BitOperations.LeadingZeroCount(word));
            }

            wordIndex--;
            if (wordIndex < 0)
            {
                return -1;
            }

            word = _words[wordIndex];
        }
    }

    public void AndWith(PopCountWordBitset other)
    {
        ValidateCompatible(other);
        for (int i = 0; i < _words.Length; i++)
        {
            _words[i] &= other._words[i];
        }
    }

    public void OrWith(PopCountWordBitset other)
    {
        ValidateCompatible(other);
        for (int i = 0; i < _words.Length; i++)
        {
            _words[i] |= other._words[i];
        }
    }

    public void XorWith(PopCountWordBitset other)
    {
        ValidateCompatible(other);
        for (int i = 0; i < _words.Length; i++)
        {
            _words[i] ^= other._words[i];
        }
    }

    public void AndNotWith(PopCountWordBitset other)
    {
        ValidateCompatible(other);
        for (int i = 0; i < _words.Length; i++)
        {
            _words[i] &= ~other._words[i];
        }
    }

    public int IntersectionCardinality(PopCountWordBitset other)
    {
        ValidateCompatible(other);
        int total = 0;
        for (int i = 0; i < _words.Length; i++)
        {
            total += BitOperations.PopCount(_words[i] & other._words[i]);
        }

        return total;
    }

    public int UnionCardinality(PopCountWordBitset other)
    {
        ValidateCompatible(other);
        int total = 0;
        for (int i = 0; i < _words.Length; i++)
        {
            total += BitOperations.PopCount(_words[i] | other._words[i]);
        }

        return total;
    }

    public int[] ToSetIndices()
    {
        List<int> indices = new List<int>(Cardinality());
        for (int i = 0; i < _words.Length; i++)
        {
            ulong word = _words[i];
            int baseBit = i << WordShift;
            while (word != 0UL)
            {
                int tz = BitOperations.TrailingZeroCount(word);
                indices.Add(baseBit + tz);
                word &= word - 1UL;
            }
        }

        return indices.ToArray();
    }

    public PopCountWordBitset Clone()
    {
        ulong[] copy = _words.Length == 0 ? Array.Empty<ulong>() : new ulong[_words.Length];
        Array.Copy(_words, copy, _words.Length);
        return new PopCountWordBitset(copy, _bitLength);
    }

    public bool Equals(PopCountWordBitset? other)
    {
        if (other is null || other._bitLength != _bitLength)
        {
            return false;
        }

        return _words.AsSpan().SequenceEqual(other._words.AsSpan());
    }

    public override bool Equals(object? obj)
    {
        return obj is PopCountWordBitset other && Equals(other);
    }

    public override int GetHashCode()
    {
        HashCode hash = new HashCode();
        hash.Add(_bitLength);
        for (int i = 0; i < _words.Length; i++)
        {
            hash.Add(_words[i]);
        }

        return hash.ToHashCode();
    }

    private ulong ComputeTailMask()
    {
        int remainder = _bitLength & BitMask;
        return remainder == 0 ? ulong.MaxValue : (1UL << remainder) - 1UL;
    }

    private void TrimTailWord()
    {
        if (_words.Length > 0)
        {
            _words[^1] &= ComputeTailMask();
        }
    }

    private void ValidateIndex(int index)
    {
        if ((uint)index >= (uint)_bitLength)
        {
            throw new ArgumentOutOfRangeException(nameof(index), index, $"Index must be in [0, {_bitLength}).");
        }
    }

    private void ValidateRange(int startIndex, int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(startIndex);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (startIndex > _bitLength || count > _bitLength - startIndex)
        {
            throw new ArgumentOutOfRangeException(nameof(count), count, "Range exceeds bitset length.");
        }
    }

    private void ValidateCompatible(PopCountWordBitset other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (other._bitLength != _bitLength)
        {
            throw new ArgumentException($"Bitset length mismatch: expected {_bitLength}, got {other._bitLength}.", nameof(other));
        }
    }
}
