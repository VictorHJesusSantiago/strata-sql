using System;
using System.Collections.Generic;

namespace Strata.Core.Spatial.Grid;

public readonly record struct MortonRange(ulong Start, ulong End)
{
    public bool Contains(ulong code) => code >= Start && code <= End;
}

public sealed class ZOrderMortonCurve
{
    public const uint MaxCoordinate3D = (1u << 21) - 1u;

    public ulong Encode2D(uint x, uint y)
    {
        return SplitBy1(x) | (SplitBy1(y) << 1);
    }

    public (uint X, uint Y) Decode2D(ulong code)
    {
        uint x = CompactBy1(code);
        uint y = CompactBy1(code >> 1);
        return (x, y);
    }

    public ulong Encode3D(uint x, uint y, uint z)
    {
        if (x > MaxCoordinate3D)
        {
            throw new ArgumentOutOfRangeException(nameof(x), x, $"Coordinate must be <= {MaxCoordinate3D}.");
        }

        if (y > MaxCoordinate3D)
        {
            throw new ArgumentOutOfRangeException(nameof(y), y, $"Coordinate must be <= {MaxCoordinate3D}.");
        }

        if (z > MaxCoordinate3D)
        {
            throw new ArgumentOutOfRangeException(nameof(z), z, $"Coordinate must be <= {MaxCoordinate3D}.");
        }

        return SplitBy2(x) | (SplitBy2(y) << 1) | (SplitBy2(z) << 2);
    }

    public (uint X, uint Y, uint Z) Decode3D(ulong code)
    {
        uint x = CompactBy2(code);
        uint y = CompactBy2(code >> 1);
        uint z = CompactBy2(code >> 2);
        return (x, y, z);
    }

    public ulong EncodeNormalized2D(double x, double y, int bitsPerAxis = 32)
    {
        ValidateNormalized(x, nameof(x));
        ValidateNormalized(y, nameof(y));
        if (bitsPerAxis < 1 || bitsPerAxis > 32)
        {
            throw new ArgumentOutOfRangeException(nameof(bitsPerAxis), bitsPerAxis, "Bits per axis must be in [1, 32].");
        }

        uint maxVal = bitsPerAxis == 32 ? uint.MaxValue : (1u << bitsPerAxis) - 1u;
        uint qx = (uint)Math.Min(maxVal, Math.Round(x * maxVal));
        uint qy = (uint)Math.Min(maxVal, Math.Round(y * maxVal));
        return Encode2D(qx, qy);
    }

    public (double X, double Y) DecodeNormalized2D(ulong code, int bitsPerAxis = 32)
    {
        if (bitsPerAxis < 1 || bitsPerAxis > 32)
        {
            throw new ArgumentOutOfRangeException(nameof(bitsPerAxis), bitsPerAxis, "Bits per axis must be in [1, 32].");
        }

        uint maxVal = bitsPerAxis == 32 ? uint.MaxValue : (1u << bitsPerAxis) - 1u;
        (uint x, uint y) = Decode2D(code);
        return (Math.Min(1.0, (double)x / maxVal), Math.Min(1.0, (double)y / maxVal));
    }

    public ulong ComputeBigMin2D(ulong boxMinCode, ulong boxMaxCode, ulong currentCode)
    {
        ulong bigMin = ulong.MaxValue;
        ulong min = boxMinCode;
        ulong max = boxMaxCode;

        for (int bit = 63; bit >= 0; bit--)
        {
            ulong mask = 1UL << bit;
            int minBit = (min & mask) != 0 ? 1 : 0;
            int maxBit = (max & mask) != 0 ? 1 : 0;
            int curBit = (currentCode & mask) != 0 ? 1 : 0;

            if (curBit == 0 && minBit == 0 && maxBit == 1)
            {
                bigMin = LoadBits(min, bit, setBit: true);
                max = LoadBits(max, bit, setBit: false);
            }
            else if (curBit == 1 && minBit == 0 && maxBit == 1)
            {
                min = LoadBits(min, bit, setBit: true);
            }
            else if (curBit == 0 && minBit == 1 && maxBit == 1)
            {
                return min;
            }
            else if (curBit == 1 && minBit == 0 && maxBit == 0)
            {
                return bigMin;
            }
        }

        return bigMin;
    }

    public ulong ComputeLitMax2D(ulong boxMinCode, ulong boxMaxCode, ulong currentCode)
    {
        ulong litMax = 0UL;
        ulong min = boxMinCode;
        ulong max = boxMaxCode;

        for (int bit = 63; bit >= 0; bit--)
        {
            ulong mask = 1UL << bit;
            int minBit = (min & mask) != 0 ? 1 : 0;
            int maxBit = (max & mask) != 0 ? 1 : 0;
            int curBit = (currentCode & mask) != 0 ? 1 : 0;

            if (curBit == 1 && minBit == 0 && maxBit == 1)
            {
                litMax = LoadBits(max, bit, setBit: false);
                min = LoadBits(min, bit, setBit: true);
            }
            else if (curBit == 0 && minBit == 0 && maxBit == 1)
            {
                max = LoadBits(max, bit, setBit: false);
            }
            else if (curBit == 1 && minBit == 0 && maxBit == 0)
            {
                return max;
            }
            else if (curBit == 0 && minBit == 1 && maxBit == 1)
            {
                return litMax;
            }
        }

        return litMax;
    }

    public List<MortonRange> QueryRanges2D(uint minX, uint minY, uint maxX, uint maxY, int maxRanges = 1024)
    {
        if (minX > maxX)
        {
            throw new ArgumentOutOfRangeException(nameof(minX), "minX must be <= maxX.");
        }

        if (minY > maxY)
        {
            throw new ArgumentOutOfRangeException(nameof(minY), "minY must be <= maxY.");
        }

        if (maxRanges <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxRanges), maxRanges, "maxRanges must be positive.");
        }

        var ranges = new List<MortonRange>();
        CollectRanges(0UL, 32, minX, minY, maxX, maxY, maxRanges, ranges);
        ranges.Sort(static (a, b) => a.Start.CompareTo(b.Start));
        return MergeAdjacent(ranges);
    }

    private static void CollectRanges(
        ulong prefix,
        int level,
        uint queryMinX,
        uint queryMinY,
        uint queryMaxX,
        uint queryMaxY,
        int maxRanges,
        List<MortonRange> output)
    {
        if (level < 32)
        {
            int shift = 2 * level;
            ulong baseCode = prefix;
            ulong cellMinX = CompactBy1(baseCode);
            ulong cellMinY = CompactBy1(baseCode >> 1);
            ulong size = 1UL << level;
            ulong cellMaxX = cellMinX + size - 1UL;
            ulong cellMaxY = cellMinY + size - 1UL;

            if (cellMaxX < queryMinX || cellMinX > queryMaxX || cellMaxY < queryMinY || cellMinY > queryMaxY)
            {
                return;
            }

            bool fullyContained = cellMinX >= queryMinX && cellMaxX <= queryMaxX && cellMinY >= queryMinY && cellMaxY <= queryMaxY;
            ulong rangeEnd = baseCode | ((1UL << shift) - 1UL);
            if (fullyContained || level == 0 || output.Count >= maxRanges - 1)
            {
                output.Add(new MortonRange(baseCode, rangeEnd));
                return;
            }
        }

        int childLevel = level - 1;
        int childShift = 2 * childLevel;
        for (ulong q = 0; q < 4; q++)
        {
            ulong childPrefix = prefix | (q << childShift);
            CollectRanges(childPrefix, childLevel, queryMinX, queryMinY, queryMaxX, queryMaxY, maxRanges, output);
        }
    }

    private static List<MortonRange> MergeAdjacent(List<MortonRange> sorted)
    {
        if (sorted.Count <= 1)
        {
            return sorted;
        }

        var merged = new List<MortonRange>(sorted.Count) { sorted[0] };
        for (int i = 1; i < sorted.Count; i++)
        {
            MortonRange prev = merged[^1];
            MortonRange next = sorted[i];
            if (prev.End == ulong.MaxValue || next.Start <= prev.End + 1UL)
            {
                merged[^1] = new MortonRange(prev.Start, Math.Max(prev.End, next.End));
            }
            else
            {
                merged.Add(next);
            }
        }

        return merged;
    }

    private static ulong LoadBits(ulong value, int bitIndex, bool setBit)
    {
        ulong axisMask = 0x5555555555555555UL << (bitIndex & 1);
        ulong lowerMask = bitIndex == 0 ? 0UL : (1UL << bitIndex) - 1UL;
        ulong cleared = value & ~(axisMask & lowerMask);
        if (setBit)
        {
            return cleared | (1UL << bitIndex);
        }

        ulong high = value & ~(1UL << bitIndex);
        return high | (axisMask & lowerMask);
    }

    private static ulong SplitBy1(uint value)
    {
        ulong x = value;
        x = (x | (x << 16)) & 0x0000FFFF0000FFFFUL;
        x = (x | (x << 8)) & 0x00FF00FF00FF00FFUL;
        x = (x | (x << 4)) & 0x0F0F0F0F0F0F0F0FUL;
        x = (x | (x << 2)) & 0x3333333333333333UL;
        x = (x | (x << 1)) & 0x5555555555555555UL;
        return x;
    }

    private static uint CompactBy1(ulong value)
    {
        ulong x = value & 0x5555555555555555UL;
        x = (x | (x >> 1)) & 0x3333333333333333UL;
        x = (x | (x >> 2)) & 0x0F0F0F0F0F0F0F0FUL;
        x = (x | (x >> 4)) & 0x00FF00FF00FF00FFUL;
        x = (x | (x >> 8)) & 0x0000FFFF0000FFFFUL;
        x = (x | (x >> 16)) & 0x00000000FFFFFFFFUL;
        return (uint)x;
    }

    private static ulong SplitBy2(uint value)
    {
        ulong x = value & 0x1FFFFFUL;
        x = (x | (x << 32)) & 0x1F00000000FFFFUL;
        x = (x | (x << 16)) & 0x1F0000FF0000FFUL;
        x = (x | (x << 8)) & 0x100F00F00F00F00FUL;
        x = (x | (x << 4)) & 0x10C30C30C30C30C3UL;
        x = (x | (x << 2)) & 0x1249249249249249UL;
        return x;
    }

    private static uint CompactBy2(ulong value)
    {
        ulong x = value & 0x1249249249249249UL;
        x = (x | (x >> 2)) & 0x10C30C30C30C30C3UL;
        x = (x | (x >> 4)) & 0x100F00F00F00F00FUL;
        x = (x | (x >> 8)) & 0x1F0000FF0000FFUL;
        x = (x | (x >> 16)) & 0x1F00000000FFFFUL;
        x = (x | (x >> 32)) & 0x1FFFFFUL;
        return (uint)x;
    }

    private static void ValidateNormalized(double value, string paramName)
    {
        if (double.IsNaN(value) || value < 0.0 || value > 1.0)
        {
            throw new ArgumentOutOfRangeException(paramName, value, "Normalized coordinate must be between 0.0 and 1.0.");
        }
    }
}
