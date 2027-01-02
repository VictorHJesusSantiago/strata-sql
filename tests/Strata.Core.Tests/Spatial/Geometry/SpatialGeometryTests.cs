using System;
using System.Collections.Generic;
using Strata.Core.Spatial.Geometry;
using Xunit;

namespace Strata.Core.Tests.Spatial.Geometry;

public sealed class SpatialGeometryTests
{
    [Fact]
    public void PointCoordinate2D_OperationsAndValidation_WorkCorrectly()
    {
        PointCoordinate2D p1 = new(3.0, 4.0);
        PointCoordinate2D p2 = new(0.0, 0.0);

        Assert.Equal(5.0, p1.DistanceTo(p2), 1e-9);
        Assert.Equal(25.0, p1.DistanceSquaredTo(p2), 1e-9);
        Assert.Equal(7.0, p1.ManhattanDistanceTo(p2), 1e-9);
        Assert.Equal(new PointCoordinate2D(1.5, 2.0), p1.MidpointTo(p2));
        Assert.Equal(new PointCoordinate2D(0.75, 1.0), p2.InterpolateTo(p1, 0.25));
        Assert.Equal(new PointCoordinate2D(4.0, 2.0), p1.Translate(1.0, -2.0));
        Assert.Equal(new PointCoordinate2D(6.0, 12.0), p1.Scale(2.0, 3.0));

        PointCoordinate2D rotated = new PointCoordinate2D(1.0, 0.0).RotateAround(p2, Math.PI / 2.0);
        Assert.True(rotated.NearlyEquals(new PointCoordinate2D(0.0, 1.0), 1e-9));

        Assert.Equal(11.0, new PointCoordinate2D(1.0, 2.0).Dot(new PointCoordinate2D(3.0, 4.0)), 1e-9);
        Assert.Equal(-2.0, new PointCoordinate2D(1.0, 2.0).Cross(new PointCoordinate2D(3.0, 4.0)), 1e-9);
        Assert.StartsWith("POINT (3 4)", p1.ToWkt(), StringComparison.Ordinal);

        Assert.Throws<ArgumentOutOfRangeException>(() => new PointCoordinate2D(double.NaN, 0.0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PointCoordinate2D(0.0, double.PositiveInfinity));
        Assert.Throws<ArgumentOutOfRangeException>(() => PointCoordinate2D.FromLonLat(181.0, 0.0));
        Assert.Throws<ArgumentOutOfRangeException>(() => PointCoordinate2D.FromLonLat(0.0, -91.0));
        Assert.True(PointCoordinate2D.FromLonLat(-46.63, -23.55).IsValidGeographic());
    }

    [Fact]
    public void BoundingBox2D_SpatialOperations_WorkCorrectly()
    {
        BoundingBox2D a = new(0.0, 0.0, 10.0, 10.0);
        BoundingBox2D b = new(5.0, 5.0, 15.0, 15.0);
        BoundingBox2D disjoint = new(20.0, 20.0, 25.0, 25.0);

        Assert.Equal(100.0, a.Area, 1e-9);
        Assert.Equal(40.0, a.Perimeter, 1e-9);
        Assert.Equal(new PointCoordinate2D(5.0, 5.0), a.Center);
        Assert.True(a.Contains(new PointCoordinate2D(5.0, 5.0)));
        Assert.False(a.Contains(new PointCoordinate2D(11.0, 5.0)));
        Assert.True(a.Intersects(b));
        Assert.False(a.Intersects(disjoint));

        BoundingBox2D union = a.Union(b);
        Assert.Equal(new BoundingBox2D(0.0, 0.0, 15.0, 15.0), union);
        Assert.Equal(125.0, a.EnlargementArea(b), 1e-9);

        BoundingBox2D? intersection = a.Intersect(b);
        Assert.NotNull(intersection);
        Assert.Equal(new BoundingBox2D(5.0, 5.0, 10.0, 10.0), intersection);
        Assert.Equal(25.0, a.IntersectionArea(b), 1e-9);
        Assert.Null(a.Intersect(disjoint));
        Assert.Equal(0.0, a.IntersectionArea(disjoint), 1e-9);

        Assert.Equal(new BoundingBox2D(-2.0, -2.0, 12.0, 12.0), a.Expand(2.0));
        Assert.Equal(new PointCoordinate2D(10.0, 10.0), a.Clamp(new PointCoordinate2D(12.0, 14.0)));
        Assert.Equal(5.0, a.MinDistanceTo(new PointCoordinate2D(13.0, 14.0)), 1e-9);
        Assert.Equal(a, BoundingBox2D.FromPoints(new[] { new PointCoordinate2D(0.0, 10.0), new PointCoordinate2D(10.0, 0.0) }));

        Assert.Throws<ArgumentException>(() => BoundingBox2D.FromPoints(Array.Empty<PointCoordinate2D>()));
        Assert.Throws<ArgumentOutOfRangeException>(() => a.Expand(-6.0));
    }

    [Fact]
    public void PolygonWktParser_ParseFormatAndPointInPolygon_WorkCorrectly()
    {
        PolygonWktParser parser = new();

        PointCoordinate2D parsedPoint = parser.ParsePoint("point ( -12.5  34.25 )");
        Assert.Equal(new PointCoordinate2D(-12.5, 34.25), parsedPoint);

        IReadOnlyList<PointCoordinate2D> line = parser.ParseLineString("LINESTRING (0 0, 5 5, 10 0)");
        Assert.Equal(3, line.Count);
        Assert.Empty(parser.ParseLineString("LINESTRING EMPTY"));

        string wkt = "POLYGON ((0 0, 10 0, 10 10, 0 10, 0 0), (2 2, 8 2, 8 8, 2 8, 2 2))";
        PolygonWktParser.ParsedPolygon polygon = parser.ParsePolygon(wkt);

        Assert.False(polygon.IsEmpty);
        Assert.Single(polygon.Holes);
        Assert.Equal(64.0, polygon.Area, 1e-9);
        Assert.True(parser.ContainsPoint(polygon, new PointCoordinate2D(1.0, 1.0)));
        Assert.False(parser.ContainsPoint(polygon, new PointCoordinate2D(5.0, 5.0)));
        Assert.False(parser.ContainsPoint(polygon, new PointCoordinate2D(12.0, 5.0)));
        Assert.True(parser.ContainsPoint(polygon, new PointCoordinate2D(0.0, 5.0)));

        string roundTrip = parser.FormatPolygon(polygon.ExteriorRing, polygon.Holes);
        PolygonWktParser.ParsedPolygon reparsed = parser.ParsePolygon(roundTrip);
        Assert.Equal(polygon.Area, reparsed.Area, 1e-9);

        PolygonWktParser.ParsedPolygon empty = parser.ParsePolygon("POLYGON EMPTY");
        Assert.True(empty.IsEmpty);
        Assert.Equal(0.0, empty.Area, 1e-9);

        Assert.Throws<FormatException>(() => parser.ParsePolygon("POLYGON ((0 0, 1 0, 1 1))"));
        Assert.Throws<FormatException>(() => parser.ParsePolygon("POLYGON ((0 0, 1 0, 1 1, 0 1))"));
        Assert.Throws<FormatException>(() => parser.ParsePoint("POINT (1 abc)"));
    }

    [Fact]
    public void HaversineDistanceCalc_KnownDistancesAndBearings_WorkCorrectly()
    {
        HaversineDistanceCalc calc = new();

        Assert.Equal(0.0, calc.DistanceKm(0.0, 0.0, 0.0, 0.0), 1e-9);

        double londonToParisKm = calc.DistanceKm(51.5074, -0.1278, 48.8566, 2.3522);
        Assert.InRange(londonToParisKm, 340.0, 348.0);
        Assert.Equal(londonToParisKm * 1000.0, calc.DistanceMeters(51.5074, -0.1278, 48.8566, 2.3522), 1e-6);

        double bearingNorth = calc.InitialBearingDegrees(0.0, 0.0, 10.0, 0.0);
        Assert.Equal(0.0, bearingNorth, 1e-6);
        double bearingEast = calc.InitialBearingDegrees(0.0, 0.0, 0.0, 10.0);
        Assert.Equal(90.0, bearingEast, 1e-6);

        PointCoordinate2D dest = calc.DestinationPoint(40.0, -74.0, 90.0, 100.0);
        double roundTripDist = calc.DistanceKm(40.0, -74.0, dest.Y, dest.X);
        Assert.Equal(100.0, roundTripDist, 1e-4);

        PointCoordinate2D midpoint = calc.Midpoint(0.0, 0.0, 0.0, 10.0);
        Assert.Equal(5.0, midpoint.X, 1e-6);
        Assert.Equal(0.0, midpoint.Y, 1e-6);

        Assert.True(calc.IsWithinRadiusKm(51.5074, -0.1278, 48.8566, 2.3522, 350.0));
        Assert.False(calc.IsWithinRadiusKm(51.5074, -0.1278, 48.8566, 2.3522, 300.0));

        BoundingBox2D box = calc.BoundingBoxForRadiusKm(0.0, 0.0, 111.195);
        Assert.True(box.Contains(new PointCoordinate2D(0.5, 0.5)));

        double pathKm = calc.PathLengthKm(new[]
        {
            PointCoordinate2D.FromLonLat(0.0, 0.0),
            PointCoordinate2D.FromLonLat(0.0, 1.0),
            PointCoordinate2D.FromLonLat(0.0, 2.0)
        });
        Assert.InRange(pathKm, 222.0, 223.0);

        Assert.Throws<ArgumentOutOfRangeException>(() => new HaversineDistanceCalc(0.0));
        Assert.Throws<ArgumentOutOfRangeException>(() => calc.DistanceKm(95.0, 0.0, 0.0, 0.0));
    }

    [Fact]
    public void SpatialConvexHullCalc_HullMetricsAndContainment_WorkCorrectly()
    {
        SpatialConvexHullCalc calc = new();
        PointCoordinate2D[] points =
        {
            new(0.0, 0.0),
            new(4.0, 0.0),
            new(4.0, 4.0),
            new(0.0, 4.0),
            new(2.0, 0.0),
            new(2.0, 2.0),
            new(0.0, 0.0)
        };

        IReadOnlyList<PointCoordinate2D> hull = calc.ComputeHull(points);
        Assert.Equal(4, hull.Count);
        Assert.True(calc.IsConvex(hull));
        Assert.Equal(16.0, calc.ComputeHullArea(points), 1e-9);
        Assert.Equal(16.0, calc.ComputeHullPerimeter(points), 1e-9);
        Assert.Equal(new PointCoordinate2D(2.0, 2.0), calc.ComputeCentroid(hull));
        Assert.Equal(Math.Sqrt(32.0), calc.Diameter(hull), 1e-9);
        Assert.Equal(new BoundingBox2D(0.0, 0.0, 4.0, 4.0), calc.ComputeHullBounds(points));

        IReadOnlyList<PointCoordinate2D> hullWithCollinear = calc.ComputeHull(points, includeCollinear: true);
        Assert.Equal(5, hullWithCollinear.Count);

        Assert.True(calc.IsPointInsideHull(hull, new PointCoordinate2D(2.0, 2.0)));
        Assert.True(calc.IsPointInsideHull(hull, new PointCoordinate2D(2.0, 0.0)));
        Assert.False(calc.IsPointInsideHull(hull, new PointCoordinate2D(5.0, 2.0)));

        PointCoordinate2D[] concave =
        {
            new(0.0, 0.0),
            new(4.0, 0.0),
            new(2.0, 1.0),
            new(4.0, 4.0),
            new(0.0, 4.0)
        };
        Assert.False(calc.IsConvex(concave));

        Assert.Empty(calc.ComputeHull(Array.Empty<PointCoordinate2D>()));
        Assert.Throws<ArgumentException>(() => calc.ComputeCentroid(Array.Empty<PointCoordinate2D>()));
    }
}
