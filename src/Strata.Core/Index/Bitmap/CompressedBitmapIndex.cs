using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Index.Bitmap;

public sealed class CompressedBitmapIndex
{
    public const int LiteralBits = 31;
    private const uint FillFlag = 1U << 31;
    private const uint FillValueFlag = 1U << 30;
    private const uint FillLengthMask = (1U << 30) - 1;
    private const uint LiteralMask = (1U << 31) - 1;

    private readonly Dictionary<string, RoaringBitmapLite> _bitmaps;
    private readonly Dictionary<string, uint[]> _compressed;
    private readonly RoaringBitmapLite _nullBitmap;
    private uint[] _compressedNulls;
    private int _maxRowId = -1;
    private bool _isCompacted;

    public CompressedBitmapIndex()
    {
        _bitmaps = new Dictionary<string, RoaringBitmapLite>(StringComparer.Ordinal);
        _compressed = new Dictionary<string, uint[]>(StringComparer.Ordinal);
        _nullBitmap = new RoaringBitmapLite();
        _compressedNulls = Array.Empty<uint>();
        _isCompacted = true;
    }

    public int TotalRows => _maxRowId + 1;

    public int DistinctCount => _bitmaps.Count;

    public bool HasNulls => !_nullBitmap.IsEmpty;

    public bool IsCompacted => _isCompacted;

    public void Add(int rowId, string? value)
    {
        if (rowId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(rowId), rowId, "Row ID must be non-negative.");
        }

        if (rowId > _maxRowId)
        {
            _maxRowId = rowId;
        }

        if (value is null)
        {
            _nullBitmap.Add((uint)rowId);
        }
        else
        {
            if (!_bitmaps.TryGetValue(value, out RoaringBitmapLite? bitmap))
            {
                bitmap = new RoaringBitmapLite();
                _bitmaps[value] = bitmap;
            }
            bitmap.Add((uint)rowId);
        }

        _isCompacted = false;
    }

    public bool Remove(int rowId, string? value)
    {
        if (rowId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(rowId), rowId, "Row ID must be non-negative.");
        }

        bool removed;
        if (value is null)
        {
            removed = _nullBitmap.Remove((uint)rowId);
        }
        else if (_bitmaps.TryGetValue(value, out RoaringBitmapLite? bitmap))
        {
            removed = bitmap.Remove((uint)rowId);
            if (bitmap.IsEmpty)
            {
                _bitmaps.Remove(value);
                _compressed.Remove(value);
            }
        }
        else
        {
            removed = false;
        }

        if (removed)
        {
            _isCompacted = false;
        }
        return removed;
    }

    public void Update(int rowId, string? oldValue, string? newValue)
    {
        Remove(rowId, oldValue);
        Add(rowId, newValue);
    }

    public void Compact()
    {
        _compressed.Clear();
        int totalRows = TotalRows;
        foreach (KeyValuePair<string, RoaringBitmapLite> entry in _bitmaps)
        {
            _compressed[entry.Key] = EncodeRoaring(entry.Value, totalRows);
        }
        _compressedNulls = EncodeRoaring(_nullBitmap, totalRows);
        _isCompacted = true;
    }

    public RoaringBitmapLite GetBitmap(string? value)
    {
        if (value is null)
        {
            return _nullBitmap.Clone();
        }
        return _bitmaps.TryGetValue(value, out RoaringBitmapLite? bitmap)
            ? bitmap.Clone()
            : new RoaringBitmapLite();
    }

    public RoaringBitmapLite GetNullBitmap() => _nullBitmap.Clone();

    public uint[] GetCompressedWords(string? value)
    {
        if (!_isCompacted)
        {
            Compact();
        }

        if (value is null)
        {
            return (uint[])_compressedNulls.Clone();
        }

        return _compressed.TryGetValue(value, out uint[]? words)
            ? (uint[])words.Clone()
            : Array.Empty<uint>();
    }

    public IReadOnlyCollection<string> GetDistinctValues()
    {
        return _bitmaps.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray();
    }

    public long GetCompressedByteCount()
    {
        if (!_isCompacted)
        {
            Compact();
        }

        long totalWords = _compressedNulls.Length;
        foreach (uint[] words in _compressed.Values)
        {
            totalWords += words.Length;
        }
        return totalWords * sizeof(uint);
    }

    public double GetCompressionRatio()
    {
        if (TotalRows == 0 || (_bitmaps.Count == 0 && _nullBitmap.IsEmpty))
        {
            return 1.0;
        }

        int bitmapCount = _bitmaps.Count + (_nullBitmap.IsEmpty ? 0 : 1);
        long rawBytes = ((long)TotalRows * bitmapCount + 7) / 8;
        if (rawBytes == 0)
        {
            return 1.0;
        }
        long compressedBytes = GetCompressedByteCount();
        return compressedBytes == 0 ? 1.0 : (double)rawBytes / compressedBytes;
    }

    public static uint[] EncodeRoaring(RoaringBitmapLite bitmap, int totalRows)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        if (totalRows < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(totalRows), totalRows, "Total rows must be non-negative.");
        }
        if (totalRows == 0)
        {
            return Array.Empty<uint>();
        }

        int wordCount = (totalRows + LiteralBits - 1) / LiteralBits;
        var literals = new uint[wordCount];
        foreach (uint rowId in bitmap.EnumerateValues())
        {
            if (rowId >= (uint)totalRows)
            {
                break;
            }
            int block = (int)(rowId / LiteralBits);
            int bit = (int)(rowId % LiteralBits);
            literals[block] |= 1U << bit;
        }

        return CompressLiterals(literals);
    }

    public static uint[] EncodeBits(bool[] bits)
    {
        ArgumentNullException.ThrowIfNull(bits);
        if (bits.Length == 0)
        {
            return Array.Empty<uint>();
        }

        int wordCount = (bits.Length + LiteralBits - 1) / LiteralBits;
        var literals = new uint[wordCount];
        for (int i = 0; i < bits.Length; i++)
        {
            if (bits[i])
            {
                literals[i / LiteralBits] |= 1U << (i % LiteralBits);
            }
        }
        return CompressLiterals(literals);
    }

    public static RoaringBitmapLite DecodeToRoaring(uint[] words, int totalRows)
    {
        ArgumentNullException.ThrowIfNull(words);
        if (totalRows < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(totalRows), totalRows, "Total rows must be non-negative.");
        }

        var result = new RoaringBitmapLite();
        int bitOffset = 0;
        for (int i = 0; i < words.Length && bitOffset < totalRows; i++)
        {
            uint word = words[i];
            if ((word & FillFlag) != 0)
            {
                bool fillOne = (word & FillValueFlag) != 0;
                uint runBlocks = word & FillLengthMask;
                int runBits = (int)Math.Min((long)runBlocks * LiteralBits, totalRows - bitOffset);
                if (fillOne)
                {
                    for (int b = 0; b < runBits; b++)
                    {
                        result.Add((uint)(bitOffset + b));
                    }
                }
                bitOffset += runBits;
            }
            else
            {
                uint payload = word & LiteralMask;
                int remaining = Math.Min(LiteralBits, totalRows - bitOffset);
                for (int b = 0; b < remaining; b++)
                {
                    if ((payload & (1U << b)) != 0)
                    {
                        result.Add((uint)(bitOffset + b));
                    }
                }
                bitOffset += remaining;
            }
        }

        return result;
    }

    public static uint[] WahAnd(uint[] left, uint[] right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        return CombineWah(left, right, isAnd: true);
    }

    public static uint[] WahOr(uint[] left, uint[] right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        return CombineWah(left, right, isAnd: false);
    }

    private static uint[] CompressLiterals(uint[] literals)
    {
        var output = new List<uint>(literals.Length);
        int i = 0;
        while (i < literals.Length)
        {
            uint current = literals[i];
            if (current == 0U || current == LiteralMask)
            {
                uint fillBit = current == 0U ? 0U : FillValueFlag;
                uint run = 1;
                while (i + (int)run < literals.Length && literals[i + (int)run] == current && run < FillLengthMask)
                {
                    run++;
                }
                output.Add(FillFlag | fillBit | run);
                i += (int)run;
            }
            else
            {
                output.Add(current & LiteralMask);
                i++;
            }
        }
        return output.ToArray();
    }

    private static uint[] CombineWah(uint[] left, uint[] right, bool isAnd)
    {
        var output = new List<uint>();
        var lCursor = new WahCursor(left);
        var rCursor = new WahCursor(right);

        while (lCursor.HasMore && rCursor.HasMore)
        {
            if (lCursor.IsFill && rCursor.IsFill)
            {
                uint take = Math.Min(lCursor.RemainingRuns, rCursor.RemainingRuns);
                uint resultVal = isAnd
                    ? (lCursor.FillOne && rCursor.FillOne ? LiteralMask : 0U)
                    : (lCursor.FillOne || rCursor.FillOne ? LiteralMask : 0U);
                AppendFill(output, resultVal == LiteralMask, take);
                lCursor.Advance(take);
                rCursor.Advance(take);
            }
            else
            {
                uint lv = lCursor.NextLiteral();
                uint rv = rCursor.NextLiteral();
                uint combined = isAnd ? (lv & rv) : (lv | rv);
                if (combined == 0U)
                {
                    AppendFill(output, false, 1);
                }
                else if (combined == LiteralMask)
                {
                    AppendFill(output, true, 1);
                }
                else
                {
                    output.Add(combined);
                }
            }
        }

        return output.ToArray();
    }

    private static void AppendFill(List<uint> output, bool fillOne, uint runLength)
    {
        uint flag = FillFlag | (fillOne ? FillValueFlag : 0U);
        if (output.Count > 0 && (output[^1] & (FillFlag | FillValueFlag)) == flag)
        {
            uint existing = output[^1] & FillLengthMask;
            if (existing + runLength <= FillLengthMask)
            {
                output[^1] = flag | (existing + runLength);
                return;
            }
        }
        output.Add(flag | runLength);
    }

    private struct WahCursor
    {
        private readonly uint[] _words;
        private int _index;
        private uint _remainingRuns;

        public WahCursor(uint[] words)
        {
            _words = words;
            _index = 0;
            _remainingRuns = 0;
            LoadCurrent();
        }

        public readonly bool HasMore => _index < _words.Length;
        public readonly bool IsFill => HasMore && (_words[_index] & FillFlag) != 0;
        public readonly bool FillOne => (_words[_index] & FillValueFlag) != 0;
        public readonly uint RemainingRuns => _remainingRuns;

        public void Advance(uint runs)
        {
            _remainingRuns -= runs;
            if (_remainingRuns == 0)
            {
                _index++;
                LoadCurrent();
            }
        }

        public uint NextLiteral()
        {
            if (IsFill)
            {
                uint value = FillOne ? LiteralMask : 0U;
                Advance(1);
                return value;
            }

            uint literal = _words[_index] & LiteralMask;
            _index++;
            LoadCurrent();
            return literal;
        }

        private void LoadCurrent()
        {
            if (_index >= _words.Length)
            {
                _remainingRuns = 0;
                return;
            }
            uint w = _words[_index];
            _remainingRuns = (w & FillFlag) != 0 ? (w & FillLengthMask) : 1;
        }
    }
}
