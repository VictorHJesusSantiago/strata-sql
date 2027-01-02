using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Spatial.Geometry;

public sealed class SpatialConvexHullCalc
{
    private const double Epsilon = 1e-12;

    public IReadOnlyList<PointCoordinate2D> ComputeHull(
        IEnumerable<PointCoordinate2D> points,
        bool includeCollinear = false)
    {
        ArgumentNullException.ThrowIfNull(points);

        List<PointCoordinate2D> sorted = DeduplicateAndSort(points);
        if (sorted.Count <= 2)
        {
            return sorted;
        }

        List<PointCoordinate2D> lower = new();
        for (int i = 0; i < sorted.Count; i++)
        {
            PointCoordinate2D current = sorted[i];
            while (lower.Count >= 2 && ShouldPop(lower[lower.Count - 2], lower[lower.Count - 1], current, includeCollinear))
            {
                lower.RemoveAt(lower.Count - 1);
            }

            lower.Add(current);
        }

        List<PointCoordinate2D> upper = new();
        for (int i = sorted.Count - 1; i >= 0; i--)
        {
            PointCoordinate2D current = sorted[i];
            while (upper.Count >= 2 && ShouldPop(upper[upper.Count - 2], upper[upper.Count - 1], current, includeCollinear))
            {
                upper.RemoveAt(upper.Count - 1);
            }

            upper.Add(current);
        }

        lower.RemoveAt(lower.Count - 1);
        upper.RemoveAt(upper.Count - 1);
        lower.AddRange(upper);
        return lower;
    }

    public double ComputeHullArea(IEnumerable<PointCoordinate2D> points)
    {
        IReadOnlyList<PointCoordinate2D> hull = ComputeHull(points);
        if (hull.Count < 3)
        {
            return 0.0;
        }

        double signedSum = 0.0;
        for (int i = 0; i < hull.Count; i++)
        {
            PointCoordinate2D a = hull[i];
            PointCoordinate2D b = hull[(i + 1) % hull.Count];
            signedSum += (a.X * b.Y) - (b.X * a.Y);
        }

        return Math.Abs(signedSum) * 0.5;
    }

    public double ComputeHullPerimeter(IEnumerable<PointCoordinate2D> points)
    {
        IReadOnlyList<PointCoordinate2D> hull = ComputeHull(points);
        if (hull.Count < 2)
        {
            return 0.0;
        }

        if (hull.Count == 2)
        {
            return hull[0].DistanceTo(hull[1]);
        }

        double perimeter = 0.0;
        for (int i = 0; i < hull.Count; i++)
        {
            perimeter += hull[i].DistanceTo(hull[(i + 1) % hull.Count]);
        }

        return perimeter;
    }

    public BoundingBox2D ComputeHullBounds(IEnumerable<PointCoordinate2D> points)
    {
        IReadOnlyList<PointCoordinate2D> hull = ComputeHull(points);
        return BoundingBox2D.FromPoints(hull);
    }

    public PointCoordinate2D ComputeCentroid(IReadOnlyList<PointCoordinate2D> hull)
    {
        ArgumentNullException.ThrowIfNull(hull);
        if (hull.Count == 0)
        {
            throw new ArgumentException("Cannot compute centroid of an empty hull.", nameof(hull));
        }

        if (hull.Count == 1)
        {
            return hull[0];
        }

        if (hull.Count == 2)
        {
            return hull[0].MidpointTo(hull[1]);
        }

        double signedAreaTwice = 0.0;
        double cx = 0.0;
        double cy = 0.0;

        for (int i = 0; i < hull.Count; i++)
        {
            PointCoordinate2D a = hull[i];
            PointCoordinate2D b = hull[(i + 1) % hull.Count];
            double cross = (a.X * b.Y) - (b.X * a.Y);
            signedAreaTwice += cross;
            cx += (a.X + b.X) * cross;
            cy += (a.Y + b.Y) * cross;
        }

        if (Math.Abs(signedAreaTwice) <= Epsilon)
        {
            double avgX = hull.Average(p => p.X);
            double avgY = hull.Average(p => p.Y);
            return new PointCoordinate2D(avgX, avgY);
        }

        double factor = 1.0 / (3.0 * signedAreaTwice);
        return new PointCoordinate2D(cx * factor, cy * factor);
    }

    public bool IsPointInsideHull(IReadOnlyList<PointCoordinate2D> hull, PointCoordinate2D point)
    {
        ArgumentNullException.ThrowIfNull(hull);
        ArgumentNullException.ThrowIfNull(point);

        if (hull.Count == 0)
        {
            return false;
        }

        if (hull.Count == 1)
        {
            return hull[0].NearlyEquals(point, Epsilon);
        }

        if (hull.Count == 2)
        {
            return IsOnSegment(point, hull[0], hull[1]);
        }

        for (int i = 0; i < hull.Count; i++)
        {
            double cross = Orientation(hull[i], hull[(i + 1) % hull.Count], point);
            if (cross < -Epsilon)
            {
                return false;
            }
        }

        return true;
    }

    public bool IsConvex(IReadOnlyList<PointCoordinate2D> polygon)
    {
        ArgumentNullException.ThrowIfNull(polygon);
        if (polygon.Count < 3)
        {
            return false;
        }

        int sign = 0;
        for (int i = 0; i < polygon.Count; i++)
        {
            double cross = Orientation(
                polygon[i],
                polygon[(i + 1) % polygon.Count],
                polygon[(i + 2) % polygon.Count]);

            if (Math.Abs(cross) <= Epsilon)
            {
                continue;
            }

            int currentSign = cross > 0.0 ? 1 : -1;
            if (sign == 0)
            {
                sign = currentSign;
            }
            else if (sign != currentSign)
            {
                return false;
            }
        }

        return sign != 0;
    }

    public double Diameter(IReadOnlyList<PointCoordinate2D> hull)
    {
        ArgumentNullException.ThrowIfNull(hull);
        if (hull.Count < 2)
        {
            return 0.0;
        }

        double maxDistSq = 0.0;
        for (int i = 0; i < hull.Count; i++)
        {
            for (int j = i + 1; j < hull.Count; j++)
            {
                double distSq = hull[i].DistanceSquaredTo(hull[j]);
                if (distSq > maxDistSq)
                {
                    maxDistSq = distSq;
                }
            }
        }

        return Math.Sqrt(maxDistSq);
    }

    public static double Orientation(PointCoordinate2D a, PointCoordinate2D b, PointCoordinate2D c)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        ArgumentNullException.ThrowIfNull(c);
        return ((b.X - a.X) * (c.Y - a.Y)) - ((b.Y - a.Y) * (c.X - a.X));
    }

    private static bool ShouldPop(
        PointCoordinate2D a,
        PointCoordinate2D b,
        PointCoordinate2D c,
        bool includeCollinear)
    {
        double cross = Orientation(a, b, c);
        return includeCollinear ? cross < -Epsilon : cross <= Epsilon;
    }

    private static bool IsOnSegment(PointCoordinate2D p, PointCoordinate2D a, PointCoordinate2D b)
    {
        if (Math.Abs(Orientation(a, b, p)) > Epsilon)
        {
            return false;
        }

        return p.X >= Math.Min(a.X, b.X) - Epsilon
            && p.X <= Math.Max(a.X, b.X) + Epsilon
            && p.Y >= Math.Min(a.Y, b.Y) - Epsilon
            && p.Y <= Math.Max(a.Y, b.Y) + Epsilon;
    }

    private static List<PointCoordinate2D> DeduplicateAndSort(IEnumerable<PointCoordinate2D> points)
    {
        HashSet<PointCoordinate2D> unique = new();
        foreach (PointCoordinate2D point in points)
        {
            ArgumentNullException.ThrowIfNull(point);
            unique.Add(point);
        }

        List<PointCoordinate2D> sorted = new(unique);
        sorted.Sort();
        return sorted;
    }
}
