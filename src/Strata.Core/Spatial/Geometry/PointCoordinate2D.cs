using System;
using System.Globalization;

namespace Strata.Core.Spatial.Geometry;

public sealed class PointCoordinate2D : IEquatable<PointCoordinate2D>, IComparable<PointCoordinate2D>
{
    public static readonly PointCoordinate2D Origin = new(0.0, 0.0);

    public double X { get; }
    public double Y { get; }

    public PointCoordinate2D(double x, double y)
    {
        if (!double.IsFinite(x))
        {
            throw new ArgumentOutOfRangeException(nameof(x), x, "Coordinate X must be a finite number.");
        }

        if (!double.IsFinite(y))
        {
            throw new ArgumentOutOfRangeException(nameof(y), y, "Coordinate Y must be a finite number.");
        }

        X = x == 0.0 ? 0.0 : x;
        Y = y == 0.0 ? 0.0 : y;
    }

    public static PointCoordinate2D FromLonLat(double longitude, double latitude)
    {
        if (!double.IsFinite(longitude) || longitude < -180.0 || longitude > 180.0)
        {
            throw new ArgumentOutOfRangeException(nameof(longitude), longitude, "Longitude must be between -180 and 180 degrees.");
        }

        if (!double.IsFinite(latitude) || latitude < -90.0 || latitude > 90.0)
        {
            throw new ArgumentOutOfRangeException(nameof(latitude), latitude, "Latitude must be between -90 and 90 degrees.");
        }

        return new PointCoordinate2D(longitude, latitude);
    }

    public bool IsValidGeographic()
    {
        return X >= -180.0 && X <= 180.0 && Y >= -90.0 && Y <= 90.0;
    }

    public double DistanceTo(PointCoordinate2D other)
    {
        return Math.Sqrt(DistanceSquaredTo(other));
    }

    public double DistanceSquaredTo(PointCoordinate2D other)
    {
        ArgumentNullException.ThrowIfNull(other);
        double dx = X - other.X;
        double dy = Y - other.Y;
        return (dx * dx) + (dy * dy);
    }

    public double ManhattanDistanceTo(PointCoordinate2D other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return Math.Abs(X - other.X) + Math.Abs(Y - other.Y);
    }

    public PointCoordinate2D Translate(double dx, double dy)
    {
        return new PointCoordinate2D(X + dx, Y + dy);
    }

    public PointCoordinate2D Scale(double factorX, double factorY)
    {
        return new PointCoordinate2D(X * factorX, Y * factorY);
    }

    public PointCoordinate2D RotateAround(PointCoordinate2D pivot, double radians)
    {
        ArgumentNullException.ThrowIfNull(pivot);
        if (!double.IsFinite(radians))
        {
            throw new ArgumentOutOfRangeException(nameof(radians), radians, "Rotation angle must be finite.");
        }

        double cos = Math.Cos(radians);
        double sin = Math.Sin(radians);
        double dx = X - pivot.X;
        double dy = Y - pivot.Y;
        return new PointCoordinate2D(
            pivot.X + (dx * cos) - (dy * sin),
            pivot.Y + (dx * sin) + (dy * cos));
    }

    public PointCoordinate2D MidpointTo(PointCoordinate2D other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return new PointCoordinate2D((X + other.X) * 0.5, (Y + other.Y) * 0.5);
    }

    public PointCoordinate2D InterpolateTo(PointCoordinate2D other, double t)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (!double.IsFinite(t))
        {
            throw new ArgumentOutOfRangeException(nameof(t), t, "Interpolation factor must be finite.");
        }

        return new PointCoordinate2D(X + ((other.X - X) * t), Y + ((other.Y - Y) * t));
    }

    public double Dot(PointCoordinate2D other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return (X * other.X) + (Y * other.Y);
    }

    public double Cross(PointCoordinate2D other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return (X * other.Y) - (Y * other.X);
    }

    public bool NearlyEquals(PointCoordinate2D? other, double epsilon = 1e-9)
    {
        if (other is null)
        {
            return false;
        }

        if (!double.IsFinite(epsilon) || epsilon < 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(epsilon), epsilon, "Epsilon must be non-negative and finite.");
        }

        return Math.Abs(X - other.X) <= epsilon && Math.Abs(Y - other.Y) <= epsilon;
    }

    public string ToWkt()
    {
        return string.Format(CultureInfo.InvariantCulture, "POINT ({0:G17} {1:G17})", X, Y);
    }

    public int CompareTo(PointCoordinate2D? other)
    {
        if (other is null)
        {
            return 1;
        }

        int xCompare = X.CompareTo(other.X);
        return xCompare != 0 ? xCompare : Y.CompareTo(other.Y);
    }

    public bool Equals(PointCoordinate2D? other)
    {
        if (other is null)
        {
            return false;
        }

        return X.Equals(other.X) && Y.Equals(other.Y);
    }

    public override bool Equals(object? obj)
    {
        return obj is PointCoordinate2D other && Equals(other);
    }

    public override int GetHashCode()
    {
        return HashCode.Combine(X, Y);
    }

    public override string ToString()
    {
        return string.Format(CultureInfo.InvariantCulture, "({0:G}, {1:G})", X, Y);
    }

    public static bool operator ==(PointCoordinate2D? left, PointCoordinate2D? right)
    {
        return Equals(left, right);
    }

    public static bool operator !=(PointCoordinate2D? left, PointCoordinate2D? right)
    {
        return !Equals(left, right);
    }
}
