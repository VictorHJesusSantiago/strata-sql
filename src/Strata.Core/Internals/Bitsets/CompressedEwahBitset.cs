using System;
using System.Collections.Generic;
using System.Numerics;

namespace Strata.Core.Internals.Bitsets;

public sealed class CompressedEwahBitset
{
    private const int BitsPerWord = 64;
    private const uint MaxRunningLength = uint.MaxValue;
    private const uint MaxLiteralWords = (1U << 31) - 1U;

    private readonly List<ulong> _buffer;
    private int _currentRlwIndex;
    private int _sizeInWords;
    private int _sizeInBits;

    public CompressedEwahBitset()
    {
        _buffer = new List<ulong> { 0UL };
        _currentRlwIndex = 0;
        _sizeInWords = 0;
        _sizeInBits = 0;
    }

    private CompressedEwahBitset(List<ulong> buffer, int currentRlwIndex, int sizeInWords, int sizeInBits)
    {
        _buffer = buffer;
        _currentRlwIndex = currentRlwIndex;
        _sizeInWords = sizeInWords;
        _sizeInBits = sizeInBits;
    }

    public int SerializedWordCount => _buffer.Count;

    public int SizeInWords => _sizeInWords;

    public int SizeInBits => _sizeInBits;

    public bool IsEmpty => Cardinality() == 0;

    public void Clear()
    {
        _buffer.Clear();
        _buffer.Add(0UL);
        _currentRlwIndex = 0;
        _sizeInWords = 0;
        _sizeInBits = 0;
    }

    public void Set(int bitIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bitIndex);
        if (bitIndex < _sizeInBits)
        {
            throw new ArgumentException($"Bits must be appended in strictly increasing order (got {bitIndex}, current size {_sizeInBits}).", nameof(bitIndex));
        }

        int targetWord = bitIndex >> 6;
        int currentWord = _sizeInWords;
        if (targetWord >= currentWord)
        {
            int gap = targetWord - currentWord;
            if (gap > 0)
            {
                AddStreamOfEmptyWords(value: false, gap);
            }

            AddLiteralWord(1UL << (bitIndex & 63));
        }
        else
        {
            int lastLiteralIndex = _buffer.Count - 1;
            _buffer[lastLiteralIndex] |= 1UL << (bitIndex & 63);
        }

        _sizeInBits = bitIndex + 1;
    }

    public void AddWord(ulong word, int repeatCount = 1)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(repeatCount);
        if (word == 0UL)
        {
            AddStreamOfEmptyWords(value: false, repeatCount);
        }
        else if (word == ulong.MaxValue)
        {
            AddStreamOfEmptyWords(value: true, repeatCount);
        }
        else
        {
            for (int i = 0; i < repeatCount; i++)
            {
                AddLiteralWord(word);
            }
        }

        _sizeInBits = Math.Max(_sizeInBits, _sizeInWords * BitsPerWord);
    }

    public void AddStreamOfEmptyWords(bool value, int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (count == 0)
        {
            return;
        }

        uint remaining = (uint)count;
        while (remaining > 0U)
        {
            ulong rlw = _buffer[_currentRlwIndex];
            bool rlwBit = GetRunningBit(rlw);
            uint runLen = GetRunningLength(rlw);
            uint litLen = GetLiteralLength(rlw);

            if (litLen > 0U || (runLen > 0U && rlwBit != value) || runLen == MaxRunningLength)
            {
                PushNewRlw(value);
                rlw = _buffer[_currentRlwIndex];
                runLen = 0U;
            }
            else if (runLen == 0U)
            {
                rlw = SetRunningBit(rlw, value);
            }

            uint add = Math.Min(remaining, MaxRunningLength - runLen);
            _buffer[_currentRlwIndex] = SetRunningLength(rlw, runLen + add);
            remaining -= add;
            _sizeInWords += (int)add;
        }

        _sizeInBits = Math.Max(_sizeInBits, _sizeInWords * BitsPerWord);
    }

    public int Cardinality()
    {
        int total = 0;
        int pos = 0;
        while (pos < _buffer.Count)
        {
            ulong rlw = _buffer[pos++];
            bool bit = GetRunningBit(rlw);
            uint runLen = GetRunningLength(rlw);
            uint litLen = GetLiteralLength(rlw);
            if (bit)
            {
                total += checked((int)runLen * BitsPerWord);
            }

            for (uint i = 0; i < litLen; i++)
            {
                total += BitOperations.PopCount(_buffer[pos++]);
            }
        }

        return total;
    }

    public int[] ToSetIndices()
    {
        List<int> indices = new List<int>(Cardinality());
        int pos = 0;
        int wordOffset = 0;
        while (pos < _buffer.Count)
        {
            ulong rlw = _buffer[pos++];
            bool bit = GetRunningBit(rlw);
            uint runLen = GetRunningLength(rlw);
            uint litLen = GetLiteralLength(rlw);
            if (bit)
            {
                int startBit = wordOffset * BitsPerWord;
                int count = (int)runLen * BitsPerWord;
                for (int b = 0; b < count; b++)
                {
                    indices.Add(startBit + b);
                }
            }

            wordOffset += (int)runLen;
            for (uint i = 0; i < litLen; i++)
            {
                ulong word = _buffer[pos++];
                int baseBit = wordOffset * BitsPerWord;
                while (word != 0UL)
                {
                    indices.Add(baseBit + BitOperations.TrailingZeroCount(word));
                    word &= word - 1UL;
                }

                wordOffset++;
            }
        }

        return indices.ToArray();
    }

    public CompressedEwahBitset LogicalOr(CompressedEwahBitset other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return Combine(other, CombineOp.Or);
    }

    public CompressedEwahBitset LogicalAnd(CompressedEwahBitset other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return Combine(other, CombineOp.And);
    }

    public CompressedEwahBitset LogicalXor(CompressedEwahBitset other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return Combine(other, CombineOp.Xor);
    }

    public CompressedEwahBitset Clone()
    {
        return new CompressedEwahBitset(new List<ulong>(_buffer), _currentRlwIndex, _sizeInWords, _sizeInBits);
    }

    private void AddLiteralWord(ulong word)
    {
        if (word == 0UL)
        {
            AddStreamOfEmptyWords(value: false, 1);
            return;
        }

        if (word == ulong.MaxValue)
        {
            AddStreamOfEmptyWords(value: true, 1);
            return;
        }

        ulong rlw = _buffer[_currentRlwIndex];
        uint litLen = GetLiteralLength(rlw);
        if (litLen >= MaxLiteralWords)
        {
            PushNewRlw(value: false);
            rlw = _buffer[_currentRlwIndex];
            litLen = 0U;
        }

        _buffer[_currentRlwIndex] = SetLiteralLength(rlw, litLen + 1U);
        _buffer.Add(word);
        _sizeInWords++;
    }

    private void PushNewRlw(bool value)
    {
        _currentRlwIndex = _buffer.Count;
        _buffer.Add(value ? 1UL : 0UL);
    }

    private CompressedEwahBitset Combine(CompressedEwahBitset other, CombineOp op)
    {
        CompressedEwahBitset result = new CompressedEwahBitset();
        RlwCursor left = new RlwCursor(_buffer);
        RlwCursor right = new RlwCursor(other._buffer);

        while (left.HasNext || right.HasNext)
        {
            ulong lw = left.HasNext ? left.ReadNextWord() : 0UL;
            ulong rw = right.HasNext ? right.ReadNextWord() : 0UL;
            ulong combined = op switch
            {
                CombineOp.Or => lw | rw,
                CombineOp.And => lw & rw,
                _ => lw ^ rw
            };
            result.AddWord(combined);
        }

        result._sizeInBits = Math.Max(_sizeInBits, other._sizeInBits);
        return result;
    }

    private static bool GetRunningBit(ulong rlw) => (rlw & 1UL) != 0UL;

    private static uint GetRunningLength(ulong rlw) => (uint)((rlw >> 1) & 0xFFFF_FFFFUL);

    private static uint GetLiteralLength(ulong rlw) => (uint)(rlw >> 33);

    private static ulong SetRunningBit(ulong rlw, bool bit) => bit ? (rlw | 1UL) : (rlw & ~1UL);

    private static ulong SetRunningLength(ulong rlw, uint length)
    {
        return (rlw & ~(0xFFFF_FFFFUL << 1)) | ((ulong)length << 1);
    }

    private static ulong SetLiteralLength(ulong rlw, uint length)
    {
        return (rlw & 0x1_FFFF_FFFFUL) | ((ulong)length << 33);
    }

    private enum CombineOp
    {
        Or,
        And,
        Xor
    }

    private struct RlwCursor
    {
        private readonly List<ulong> _buffer;
        private int _pos;
        private bool _runBit;
        private uint _runRemaining;
        private uint _litRemaining;

        public RlwCursor(List<ulong> buffer)
        {
            _buffer = buffer;
            _pos = 0;
            _runBit = false;
            _runRemaining = 0U;
            _litRemaining = 0U;
            Advance();
        }

        public readonly bool HasNext => _runRemaining > 0U || _litRemaining > 0U;

        public ulong ReadNextWord()
        {
            ulong value;
            if (_runRemaining > 0U)
            {
                value = _runBit ? ulong.MaxValue : 0UL;
                _runRemaining--;
            }
            else if (_litRemaining > 0U)
            {
                value = _buffer[_pos++];
                _litRemaining--;
            }
            else
            {
                value = 0UL;
            }

            if (_runRemaining == 0U && _litRemaining == 0U)
            {
                Advance();
            }

            return value;
        }

        private void Advance()
        {
            while (_pos < _buffer.Count)
            {
                ulong rlw = _buffer[_pos++];
                _runBit = GetRunningBit(rlw);
                _runRemaining = GetRunningLength(rlw);
                _litRemaining = GetLiteralLength(rlw);
                if (_runRemaining > 0U || _litRemaining > 0U)
                {
                    return;
                }
            }
        }
    }
}
