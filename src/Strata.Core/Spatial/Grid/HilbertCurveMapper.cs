using System;
using System.Collections.Generic;

namespace Strata.Core.Spatial.Grid;

public readonly record struct HilbertRange(ulong Start, ulong End)
{
    public bool Contains(ulong distance) => distance >= Start && distance <= End;
}

public sealed class HilbertCurveMapper
{
    public const int MinOrder = 1;
    public const int MaxOrder = 31;

    public HilbertCurveMapper(int order)
    {
        if (order < MinOrder || order > MaxOrder)
        {
            throw new ArgumentOutOfRangeException(nameof(order), order, $"Order must be between {MinOrder} and {MaxOrder}.");
        }

        Order = order;
        GridSize = 1U << order;
        MaxDistance = (1UL << (order * 2)) - 1UL;
    }

    public int Order { get; }
    public uint GridSize { get; }
    public ulong MaxDistance { get; }

    public ulong Encode(uint x, uint y)
    {
        if (x >= GridSize)
        {
            throw new ArgumentOutOfRangeException(nameof(x), x, $"Coordinate must be < {GridSize}.");
        }

        if (y >= GridSize)
        {
            throw new ArgumentOutOfRangeException(nameof(y), y, $"Coordinate must be < {GridSize}.");
        }

        ulong distance = 0;
        uint px = x;
        uint py = y;

        for (uint s = GridSize >> 1; s > 0; s >>= 1)
        {
            uint rx = (px & s) > 0 ? 1U : 0U;
            uint ry = (py & s) > 0 ? 1U : 0U;
            ulong step = (ulong)s * s;
            distance += step * ((3U * rx) ^ ry);
            Rotate(s, ref px, ref py, rx, ry);
        }

        return distance;
    }

    public (uint X, uint Y) Decode(ulong distance)
    {
        if (distance > MaxDistance)
        {
            throw new ArgumentOutOfRangeException(nameof(distance), distance, $"Distance must be <= {MaxDistance}.");
        }

        uint x = 0;
        uint y = 0;
        ulong t = distance;

        for (uint s = 1; s < GridSize; s <<= 1)
        {
            uint rx = (uint)(1UL & (t >> 1));
            uint ry = (uint)(1UL & (t ^ rx));
            Rotate(s, ref x, ref y, rx, ry);
            x += s * rx;
            y += s * ry;
            t >>= 2;
        }

        return (x, y);
    }

    public ulong EncodeNormalized(double x, double y)
    {
        if (double.IsNaN(x) || x < 0.0 || x > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(x), x, "Normalized coordinate must be between 0.0 and 1.0.");
        }

        if (double.IsNaN(y) || y < 0.0 || y > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(y), y, "Normalized coordinate must be between 0.0 and 1.0.");
        }

        uint maxCoord = GridSize - 1U;
        uint qx = (uint)Math.Min(maxCoord, Math.Round(x * maxCoord));
        uint qy = (uint)Math.Min(maxCoord, Math.Round(y * maxCoord));
        return Encode(qx, qy);
    }

    public (double X, double Y) DecodeNormalized(ulong distance)
    {
        (uint x, uint y) = Decode(distance);
        double maxCoord = GridSize - 1U;
        return (x / maxCoord, y / maxCoord);
    }

    public ulong DistanceAlongCurve(ulong first, ulong second)
    {
        if (first > MaxDistance)
        {
            throw new ArgumentOutOfRangeException(nameof(first), first, $"Distance must be <= {MaxDistance}.");
        }

        if (second > MaxDistance)
        {
            throw new ArgumentOutOfRangeException(nameof(second), second, $"Distance must be <= {MaxDistance}.");
        }

        return first >= second ? first - second : second - first;
    }

    public ulong ManhattanDistanceBetweenCodes(ulong first, ulong second)
    {
        (uint x1, uint y1) = Decode(first);
        (uint x2, uint y2) = Decode(second);
        ulong dx = x1 >= x2 ? x1 - x2 : x2 - x1;
        ulong dy = y1 >= y2 ? y1 - y2 : y2 - y1;
        return dx + dy;
    }

    public List<HilbertRange> DecomposeBoxToRanges(uint minX, uint minY, uint maxX, uint maxY, int maxRanges = 1024)
    {
        if (minX > maxX || maxX >= GridSize)
        {
            throw new ArgumentOutOfRangeException(nameof(minX), "Invalid X bounds for current Hilbert order.");
        }

        if (minY > maxY || maxY >= GridSize)
        {
            throw new ArgumentOutOfRangeException(nameof(minY), "Invalid Y bounds for current Hilbert order.");
        }

        if (maxRanges <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxRanges), maxRanges, "maxRanges must be positive.");
        }

        var ranges = new List<HilbertRange>();
        DecomposeRecursive(0UL, 0UL, GridSize, minX, minY, maxX, maxY, maxRanges, ranges);
        ranges.Sort(static (a, b) => a.Start.CompareTo(b.Start));
        return MergeRanges(ranges);
    }

    public List<(uint X, uint Y)> GenerateTraversal(int maxPoints)
    {
        if (maxPoints <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxPoints), maxPoints, "maxPoints must be positive.");
        }

        ulong totalCells = MaxDistance + 1UL;
        int count = (int)Math.Min((ulong)maxPoints, totalCells);
        var points = new List<(uint X, uint Y)>(count);
        for (int i = 0; i < count; i++)
        {
            points.Add(Decode((ulong)i));
        }

        return points;
    }

    public double ComputeAverageStepManhattan(int maxSamples = 1024)
    {
        if (maxSamples <= 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxSamples), maxSamples, "maxSamples must be > 1.");
        }

        ulong limit = Math.Min((ulong)maxSamples - 1UL, MaxDistance);
        if (limit == 0)
        {
            return 0.0;
        }

        ulong sum = 0;
        for (ulong d = 0; d < limit; d++)
        {
            sum += ManhattanDistanceBetweenCodes(d, d + 1UL);
        }

        return (double)sum / limit;
    }

    private void DecomposeRecursive(
        ulong cellMinX,
        ulong cellMinY,
        uint cellSize,
        uint qMinX,
        uint qMinY,
        uint qMaxX,
        uint qMaxY,
        int maxRanges,
        List<HilbertRange> output)
    {
        ulong cellMaxX = cellMinX + cellSize - 1UL;
        ulong cellMaxY = cellMinY + cellSize - 1UL;

        if (cellMaxX < qMinX || cellMinX > qMaxX || cellMaxY < qMinY || cellMinY > qMaxY)
        {
            return;
        }

        bool contained = cellMinX >= qMinX && cellMaxX <= qMaxX && cellMinY >= qMinY && cellMaxY <= qMaxY;
        if (contained || cellSize == 1 || output.Count >= maxRanges - 1)
        {
            ulong blockSize = (ulong)cellSize * cellSize;
            ulong start = (Encode((uint)cellMinX, (uint)cellMinY) / blockSize) * blockSize;
            ulong end = start + blockSize - 1UL;
            output.Add(new HilbertRange(start, end));
            return;
        }

        uint half = cellSize >> 1;
        DecomposeRecursive(cellMinX, cellMinY, half, qMinX, qMinY, qMaxX, qMaxY, maxRanges, output);
        DecomposeRecursive(cellMinX + half, cellMinY, half, qMinX, qMinY, qMaxX, qMaxY, maxRanges, output);
        DecomposeRecursive(cellMinX, cellMinY + half, half, qMinX, qMinY, qMaxX, qMaxY, maxRanges, output);
        DecomposeRecursive(cellMinX + half, cellMinY + half, half, qMinX, qMinY, qMaxX, qMaxY, maxRanges, output);
    }

    private static List<HilbertRange> MergeRanges(List<HilbertRange> sorted)
    {
        if (sorted.Count <= 1)
        {
            return sorted;
        }

        var merged = new List<HilbertRange>(sorted.Count) { sorted[0] };
        for (int i = 1; i < sorted.Count; i++)
        {
            HilbertRange prev = merged[^1];
            HilbertRange next = sorted[i];
            if (prev.End == ulong.MaxValue || next.Start <= prev.End + 1UL)
            {
                merged[^1] = new HilbertRange(prev.Start, Math.Max(prev.End, next.End));
            }
            else
            {
                merged.Add(next);
            }
        }

        return merged;
    }

    private static void Rotate(uint size, ref uint x, ref uint y, uint rx, uint ry)
    {
        if (ry != 0)
        {
            return;
        }

        if (rx == 1)
        {
            x = size - 1U - x;
            y = size - 1U - y;
        }

        (x, y) = (y, x);
    }
}
