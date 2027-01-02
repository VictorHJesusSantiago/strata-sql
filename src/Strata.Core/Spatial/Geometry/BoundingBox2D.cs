using System;
using System.Collections.Generic;
using System.Globalization;

namespace Strata.Core.Spatial.Geometry;

public sealed class BoundingBox2D : IEquatable<BoundingBox2D>
{
    public double MinX { get; }
    public double MinY { get; }
    public double MaxX { get; }
    public double MaxY { get; }

    public double Width => MaxX - MinX;
    public double Height => MaxY - MinY;
    public double Area => Width * Height;
    public double Perimeter => 2.0 * (Width + Height);
    public bool IsDegenerate => Width == 0.0 || Height == 0.0;
    public bool IsPoint => Width == 0.0 && Height == 0.0;
    public PointCoordinate2D Center => new((MinX + MaxX) * 0.5, (MinY + MaxY) * 0.5);

    public BoundingBox2D(double minX, double minY, double maxX, double maxY)
    {
        if (!double.IsFinite(minX) || !double.IsFinite(minY) || !double.IsFinite(maxX) || !double.IsFinite(maxY))
        {
            throw new ArgumentOutOfRangeException(nameof(minX), "All bounding box coordinates must be finite numbers.");
        }

        if (minX > maxX)
        {
            throw new ArgumentException("MinX must be less than or equal to MaxX.", nameof(minX));
        }

        if (minY > maxY)
        {
            throw new ArgumentException("MinY must be less than or equal to MaxY.", nameof(minY));
        }

        MinX = minX == 0.0 ? 0.0 : minX;
        MinY = minY == 0.0 ? 0.0 : minY;
        MaxX = maxX == 0.0 ? 0.0 : maxX;
        MaxY = maxY == 0.0 ? 0.0 : maxY;
    }

    public static BoundingBox2D FromPoint(PointCoordinate2D point)
    {
        ArgumentNullException.ThrowIfNull(point);
        return new BoundingBox2D(point.X, point.Y, point.X, point.Y);
    }

    public static BoundingBox2D FromPoints(IEnumerable<PointCoordinate2D> points)
    {
        ArgumentNullException.ThrowIfNull(points);

        double minX = double.PositiveInfinity;
        double minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity;
        double maxY = double.NegativeInfinity;
        bool hasAny = false;

        foreach (PointCoordinate2D point in points)
        {
            ArgumentNullException.ThrowIfNull(point);
            if (point.X < minX) minX = point.X;
            if (point.Y < minY) minY = point.Y;
            if (point.X > maxX) maxX = point.X;
            if (point.Y > maxY) maxY = point.Y;
            hasAny = true;
        }

        if (!hasAny)
        {
            throw new ArgumentException("Cannot construct a bounding box from an empty sequence of points.", nameof(points));
        }

        return new BoundingBox2D(minX, minY, maxX, maxY);
    }

    public bool Contains(double x, double y)
    {
        return x >= MinX && x <= MaxX && y >= MinY && y <= MaxY;
    }

    public bool Contains(PointCoordinate2D point)
    {
        ArgumentNullException.ThrowIfNull(point);
        return Contains(point.X, point.Y);
    }

    public bool Contains(BoundingBox2D other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return other.MinX >= MinX && other.MaxX <= MaxX && other.MinY >= MinY && other.MaxY <= MaxY;
    }

    public bool Intersects(BoundingBox2D other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return other.MinX <= MaxX && other.MaxX >= MinX && other.MinY <= MaxY && other.MaxY >= MinY;
    }

    public BoundingBox2D Union(BoundingBox2D other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return new BoundingBox2D(
            Math.Min(MinX, other.MinX),
            Math.Min(MinY, other.MinY),
            Math.Max(MaxX, other.MaxX),
            Math.Max(MaxY, other.MaxY));
    }

    public BoundingBox2D? Intersect(BoundingBox2D other)
    {
        ArgumentNullException.ThrowIfNull(other);
        double ix1 = Math.Max(MinX, other.MinX);
        double iy1 = Math.Max(MinY, other.MinY);
        double ix2 = Math.Min(MaxX, other.MaxX);
        double iy2 = Math.Min(MaxY, other.MaxY);

        if (ix1 > ix2 || iy1 > iy2)
        {
            return null;
        }

        return new BoundingBox2D(ix1, iy1, ix2, iy2);
    }

    public BoundingBox2D Expand(double margin)
    {
        if (!double.IsFinite(margin))
        {
            throw new ArgumentOutOfRangeException(nameof(margin), margin, "Margin must be finite.");
        }

        double newMinX = MinX - margin;
        double newMinY = MinY - margin;
        double newMaxX = MaxX + margin;
        double newMaxY = MaxY + margin;

        if (newMinX > newMaxX || newMinY > newMaxY)
        {
            throw new ArgumentOutOfRangeException(nameof(margin), margin, "Negative margin exceeds bounding box dimensions.");
        }

        return new BoundingBox2D(newMinX, newMinY, newMaxX, newMaxY);
    }

    public BoundingBox2D ExpandToInclude(PointCoordinate2D point)
    {
        ArgumentNullException.ThrowIfNull(point);
        return new BoundingBox2D(
            Math.Min(MinX, point.X),
            Math.Min(MinY, point.Y),
            Math.Max(MaxX, point.X),
            Math.Max(MaxY, point.Y));
    }

    public double EnlargementArea(BoundingBox2D other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return Union(other).Area - Area;
    }

    public double IntersectionArea(BoundingBox2D other)
    {
        ArgumentNullException.ThrowIfNull(other);
        double overlapX = Math.Min(MaxX, other.MaxX) - Math.Max(MinX, other.MinX);
        double overlapY = Math.Min(MaxY, other.MaxY) - Math.Max(MinY, other.MinY);
        if (overlapX <= 0.0 || overlapY <= 0.0)
        {
            return 0.0;
        }

        return overlapX * overlapY;
    }

    public double MinDistanceSquared(PointCoordinate2D point)
    {
        ArgumentNullException.ThrowIfNull(point);
        double dx = point.X < MinX ? MinX - point.X : (point.X > MaxX ? point.X - MaxX : 0.0);
        double dy = point.Y < MinY ? MinY - point.Y : (point.Y > MaxY ? point.Y - MaxY : 0.0);
        return (dx * dx) + (dy * dy);
    }

    public double MinDistanceTo(PointCoordinate2D point)
    {
        return Math.Sqrt(MinDistanceSquared(point));
    }

    public PointCoordinate2D Clamp(PointCoordinate2D point)
    {
        ArgumentNullException.ThrowIfNull(point);
        double cx = Math.Clamp(point.X, MinX, MaxX);
        double cy = Math.Clamp(point.Y, MinY, MaxY);
        return new PointCoordinate2D(cx, cy);
    }

    public string ToWktPolygon()
    {
        return string.Format(
            CultureInfo.InvariantCulture,
            "POLYGON (({0:G17} {1:G17}, {2:G17} {1:G17}, {2:G17} {3:G17}, {0:G17} {3:G17}, {0:G17} {1:G17}))",
            MinX, MinY, MaxX, MaxY);
    }

    public bool Equals(BoundingBox2D? other)
    {
        if (other is null)
        {
            return false;
        }

        return MinX.Equals(other.MinX) && MinY.Equals(other.MinY)
            && MaxX.Equals(other.MaxX) && MaxY.Equals(other.MaxY);
    }

    public override bool Equals(object? obj)
    {
        return obj is BoundingBox2D other && Equals(other);
    }

    public override int GetHashCode()
    {
        return HashCode.Combine(MinX, MinY, MaxX, MaxY);
    }

    public override string ToString()
    {
        return string.Format(
            CultureInfo.InvariantCulture,
            "BOX({0:G} {1:G}, {2:G} {3:G})",
            MinX, MinY, MaxX, MaxY);
    }

    public static bool operator ==(BoundingBox2D? left, BoundingBox2D? right)
    {
        return Equals(left, right);
    }

    public static bool operator !=(BoundingBox2D? left, BoundingBox2D? right)
    {
        return !Equals(left, right);
    }
}
