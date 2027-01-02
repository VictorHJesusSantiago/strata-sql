using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Strata.Core.Spatial.Geometry;

public sealed class PolygonWktParser
{
    private const double ClosureEpsilon = 1e-9;

    public sealed class ParsedPolygon
    {
        public IReadOnlyList<PointCoordinate2D> ExteriorRing { get; }
        public IReadOnlyList<IReadOnlyList<PointCoordinate2D>> Holes { get; }
        public BoundingBox2D? Bounds { get; }
        public bool IsEmpty => ExteriorRing.Count == 0;

        public ParsedPolygon(
            IReadOnlyList<PointCoordinate2D> exteriorRing,
            IReadOnlyList<IReadOnlyList<PointCoordinate2D>> holes)
        {
            ExteriorRing = exteriorRing ?? throw new ArgumentNullException(nameof(exteriorRing));
            Holes = holes ?? throw new ArgumentNullException(nameof(holes));
            Bounds = exteriorRing.Count > 0 ? BoundingBox2D.FromPoints(exteriorRing) : null;
        }

        public double Area
        {
            get
            {
                if (IsEmpty)
                {
                    return 0.0;
                }

                double area = ComputeRingArea(ExteriorRing);
                for (int i = 0; i < Holes.Count; i++)
                {
                    area -= ComputeRingArea(Holes[i]);
                }

                return Math.Max(0.0, area);
            }
        }
    }

    public PointCoordinate2D ParsePoint(string wkt)
    {
        ArgumentNullException.ThrowIfNull(wkt);
        int pos = 0;
        ExpectKeyword(wkt, ref pos, "POINT");
        SkipWhitespace(wkt, ref pos);
        ExpectChar(wkt, ref pos, '(');
        PointCoordinate2D point = ReadCoordinatePair(wkt, ref pos);
        SkipWhitespace(wkt, ref pos);
        ExpectChar(wkt, ref pos, ')');
        EnsureEnd(wkt, ref pos);
        return point;
    }

    public IReadOnlyList<PointCoordinate2D> ParseLineString(string wkt)
    {
        ArgumentNullException.ThrowIfNull(wkt);
        int pos = 0;
        ExpectKeyword(wkt, ref pos, "LINESTRING");
        SkipWhitespace(wkt, ref pos);
        if (TryConsumeKeyword(wkt, ref pos, "EMPTY"))
        {
            EnsureEnd(wkt, ref pos);
            return Array.Empty<PointCoordinate2D>();
        }

        List<PointCoordinate2D> coords = ReadCoordinateList(wkt, ref pos);
        if (coords.Count < 2)
        {
            throw new FormatException("LINESTRING must contain at least 2 coordinates.");
        }

        EnsureEnd(wkt, ref pos);
        return coords;
    }

    public ParsedPolygon ParsePolygon(string wkt)
    {
        ArgumentNullException.ThrowIfNull(wkt);
        int pos = 0;
        ExpectKeyword(wkt, ref pos, "POLYGON");
        SkipWhitespace(wkt, ref pos);

        if (TryConsumeKeyword(wkt, ref pos, "EMPTY"))
        {
            EnsureEnd(wkt, ref pos);
            return new ParsedPolygon(Array.Empty<PointCoordinate2D>(), Array.Empty<IReadOnlyList<PointCoordinate2D>>());
        }

        ExpectChar(wkt, ref pos, '(');
        List<PointCoordinate2D> exterior = ReadClosedRing(wkt, ref pos);
        List<IReadOnlyList<PointCoordinate2D>> holes = new();

        while (true)
        {
            SkipWhitespace(wkt, ref pos);
            if (pos < wkt.Length && wkt[pos] == ',')
            {
                pos++;
                holes.Add(ReadClosedRing(wkt, ref pos));
                continue;
            }

            break;
        }

        ExpectChar(wkt, ref pos, ')');
        EnsureEnd(wkt, ref pos);
        return new ParsedPolygon(exterior, holes);
    }

    public string FormatPolygon(
        IReadOnlyList<PointCoordinate2D> exteriorRing,
        IReadOnlyList<IReadOnlyList<PointCoordinate2D>>? holes = null)
    {
        ArgumentNullException.ThrowIfNull(exteriorRing);
        if (exteriorRing.Count == 0)
        {
            return "POLYGON EMPTY";
        }

        ValidateClosedRing(exteriorRing, "Exterior ring");
        StringBuilder sb = new("POLYGON (");
        AppendRing(sb, exteriorRing);

        if (holes is not null)
        {
            for (int i = 0; i < holes.Count; i++)
            {
                ValidateClosedRing(holes[i], $"Hole ring {i}");
                sb.Append(", ");
                AppendRing(sb, holes[i]);
            }
        }

        sb.Append(')');
        return sb.ToString();
    }

    public static double ComputeRingArea(IReadOnlyList<PointCoordinate2D> ring)
    {
        ArgumentNullException.ThrowIfNull(ring);
        if (ring.Count < 4)
        {
            return 0.0;
        }

        double sum = 0.0;
        for (int i = 0; i < ring.Count - 1; i++)
        {
            sum += (ring[i].X * ring[i + 1].Y) - (ring[i + 1].X * ring[i].Y);
        }

        return Math.Abs(sum) * 0.5;
    }

    public bool ContainsPoint(ParsedPolygon polygon, PointCoordinate2D point)
    {
        ArgumentNullException.ThrowIfNull(polygon);
        ArgumentNullException.ThrowIfNull(point);

        if (polygon.IsEmpty || polygon.Bounds is null || !polygon.Bounds.Contains(point))
        {
            return false;
        }

        if (!IsPointInRing(polygon.ExteriorRing, point))
        {
            return false;
        }

        for (int i = 0; i < polygon.Holes.Count; i++)
        {
            if (IsPointInRing(polygon.Holes[i], point))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsPointInRing(IReadOnlyList<PointCoordinate2D> ring, PointCoordinate2D point)
    {
        bool inside = false;
        for (int i = 0, j = ring.Count - 2; i < ring.Count - 1; j = i++)
        {
            PointCoordinate2D a = ring[i];
            PointCoordinate2D b = ring[j];
            if (IsPointOnSegment(point, a, b))
            {
                return true;
            }

            bool crosses = (a.Y > point.Y) != (b.Y > point.Y);
            if (crosses)
            {
                double intersectX = (((b.X - a.X) * (point.Y - a.Y)) / (b.Y - a.Y)) + a.X;
                if (point.X < intersectX)
                {
                    inside = !inside;
                }
            }
        }

        return inside;
    }

    private static bool IsPointOnSegment(PointCoordinate2D p, PointCoordinate2D a, PointCoordinate2D b)
    {
        double cross = ((p.Y - a.Y) * (b.X - a.X)) - ((p.X - a.X) * (b.Y - a.Y));
        if (Math.Abs(cross) > ClosureEpsilon)
        {
            return false;
        }

        return p.X >= Math.Min(a.X, b.X) - ClosureEpsilon
            && p.X <= Math.Max(a.X, b.X) + ClosureEpsilon
            && p.Y >= Math.Min(a.Y, b.Y) - ClosureEpsilon
            && p.Y <= Math.Max(a.Y, b.Y) + ClosureEpsilon;
    }

    private static List<PointCoordinate2D> ReadClosedRing(string wkt, ref int pos)
    {
        List<PointCoordinate2D> ring = ReadCoordinateList(wkt, ref pos);
        ValidateClosedRing(ring, "Polygon ring");
        return ring;
    }

    private static void ValidateClosedRing(IReadOnlyList<PointCoordinate2D> ring, string label)
    {
        if (ring.Count < 4)
        {
            throw new FormatException($"{label} must contain at least 4 coordinates.");
        }

        if (!ring[0].NearlyEquals(ring[ring.Count - 1], ClosureEpsilon))
        {
            throw new FormatException($"{label} must be closed (first and last coordinate must match).");
        }
    }

    private static List<PointCoordinate2D> ReadCoordinateList(string wkt, ref int pos)
    {
        SkipWhitespace(wkt, ref pos);
        ExpectChar(wkt, ref pos, '(');
        List<PointCoordinate2D> points = new();

        while (true)
        {
            points.Add(ReadCoordinatePair(wkt, ref pos));
            SkipWhitespace(wkt, ref pos);
            if (pos < wkt.Length && wkt[pos] == ',')
            {
                pos++;
                continue;
            }

            break;
        }

        ExpectChar(wkt, ref pos, ')');
        return points;
    }

    private static PointCoordinate2D ReadCoordinatePair(string wkt, ref int pos)
    {
        double x = ReadNumber(wkt, ref pos);
        double y = ReadNumber(wkt, ref pos);
        return new PointCoordinate2D(x, y);
    }

    private static double ReadNumber(string wkt, ref int pos)
    {
        SkipWhitespace(wkt, ref pos);
        int start = pos;
        while (pos < wkt.Length && !char.IsWhiteSpace(wkt[pos]) && wkt[pos] != ',' && wkt[pos] != ')')
        {
            pos++;
        }

        if (pos == start)
        {
            throw new FormatException($"Expected numeric coordinate at position {start}.");
        }

        ReadOnlySpan<char> token = wkt.AsSpan(start, pos - start);
        if (!double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) || !double.IsFinite(value))
        {
            throw new FormatException($"Invalid numeric coordinate '{token.ToString()}' at position {start}.");
        }

        return value;
    }

    private static void AppendRing(StringBuilder sb, IReadOnlyList<PointCoordinate2D> ring)
    {
        sb.Append('(');
        for (int i = 0; i < ring.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(", ");
            }

            sb.AppendFormat(CultureInfo.InvariantCulture, "{0:G17} {1:G17}", ring[i].X, ring[i].Y);
        }

        sb.Append(')');
    }

    private static void SkipWhitespace(string wkt, ref int pos)
    {
        while (pos < wkt.Length && char.IsWhiteSpace(wkt[pos]))
        {
            pos++;
        }
    }

    private static void ExpectChar(string wkt, ref int pos, char expected)
    {
        SkipWhitespace(wkt, ref pos);
        if (pos >= wkt.Length || wkt[pos] != expected)
        {
            throw new FormatException($"Expected '{expected}' at position {pos}.");
        }

        pos++;
    }

    private static void ExpectKeyword(string wkt, ref int pos, string keyword)
    {
        if (!TryConsumeKeyword(wkt, ref pos, keyword))
        {
            throw new FormatException($"Expected keyword '{keyword}' at position {pos}.");
        }
    }

    private static bool TryConsumeKeyword(string wkt, ref int pos, string keyword)
    {
        SkipWhitespace(wkt, ref pos);
        if (pos + keyword.Length > wkt.Length)
        {
            return false;
        }

        if (!wkt.AsSpan(pos, keyword.Length).Equals(keyword.AsSpan(), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        int after = pos + keyword.Length;
        if (after < wkt.Length && char.IsLetterOrDigit(wkt[after]))
        {
            return false;
        }

        pos = after;
        return true;
    }

    private static void EnsureEnd(string wkt, ref int pos)
    {
        SkipWhitespace(wkt, ref pos);
        if (pos != wkt.Length)
        {
            throw new FormatException($"Unexpected trailing content at position {pos}.");
        }
    }
}
