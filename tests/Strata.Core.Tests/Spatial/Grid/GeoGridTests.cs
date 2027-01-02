using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Spatial.Grid;
using Xunit;

namespace Strata.Core.Tests.Spatial.Grid;

public sealed class GeoGridTests
{
    [Fact]
    public void Geohash_EncodeAndDecode_RoundTripsKnownCoordinates()
    {
        var codec = new GeohashEncoderDecoder();
        string hash = codec.Encode(57.64911, 10.40744, 11);
        Assert.Equal("u4pruydqqvj", hash);

        GeohashBounds bounds = codec.DecodeBoundingBox(hash);
        Assert.True(bounds.Contains(57.64911, 10.40744));
        Assert.InRange(bounds.CenterLatitude, 57.6490, 57.6492);
        Assert.InRange(bounds.CenterLongitude, 10.4073, 10.4076);

        (double lat, double lon) = codec.DecodeCenter("9q8yy");
        Assert.InRange(lat, 37.75, 37.79);
        Assert.InRange(lon, -122.44, -122.38);
    }

    [Fact]
    public void Geohash_Neighbors_InvertSymmetricallyAndWrapAntimeridian()
    {
        var codec = new GeohashEncoderDecoder();
        string origin = "u4pruyd";
        Dictionary<GeohashDirection, string> neighbors = codec.GetNeighbors(origin);

        Assert.Equal(8, neighbors.Count);
        Assert.Equal(origin, codec.GetNeighbor(neighbors[GeohashDirection.North], GeohashDirection.South));
        Assert.Equal(origin, codec.GetNeighbor(neighbors[GeohashDirection.East], GeohashDirection.West));
        Assert.Equal(origin, codec.GetNeighbor(neighbors[GeohashDirection.NorthEast], GeohashDirection.SouthWest));
        Assert.Equal(origin, codec.GetNeighbor(neighbors[GeohashDirection.SouthEast], GeohashDirection.NorthWest));

        string edge = codec.Encode(0.0, 179.99, 5);
        string east = codec.GetNeighbor(edge, GeohashDirection.East);
        Assert.Equal(edge, codec.GetNeighbor(east, GeohashDirection.West));
        Assert.True(codec.DecodeCenter(east).Longitude < 0.0);
    }

    [Fact]
    public void Geohash_BoundingBoxAndPrefix_HandleValidAndInvalidInputs()
    {
        var codec = new GeohashEncoderDecoder();
        Assert.Equal("u4pr", codec.GetCommonPrefix("u4pruyd", "u4przz0"));
        Assert.Equal(string.Empty, codec.GetCommonPrefix("abc", "xyz"));

        List<string> cells = codec.ComputeCellsForBoundingBox(37.70, -122.50, 37.80, -122.35, 5);
        Assert.NotEmpty(cells);
        Assert.Contains(codec.Encode(37.75, -122.42, 5), cells);

        Assert.Throws<ArgumentOutOfRangeException>(() => codec.Encode(91.0, 0.0));
        Assert.Throws<ArgumentOutOfRangeException>(() => codec.Encode(0.0, -181.0));
        Assert.Throws<ArgumentOutOfRangeException>(() => codec.Encode(0.0, 0.0, 0));
        Assert.Throws<ArgumentException>(() => codec.DecodeBoundingBox(string.Empty));
        Assert.Throws<ArgumentException>(() => codec.DecodeBoundingBox("a!"));
    }

    [Fact]
    public void MortonCurve_EncodeDecode2DAnd3D_PreserveBoundaries()
    {
        var morton = new ZOrderMortonCurve();
        (uint x, uint y) = (0x12345678u, 0x9ABCDEF0u);
        ulong code2d = morton.Encode2D(x, y);
        Assert.Equal((x, y), morton.Decode2D(code2d));
        Assert.Equal(ulong.MaxValue, morton.Encode2D(uint.MaxValue, uint.MaxValue));
        Assert.Equal((uint.MaxValue, uint.MaxValue), morton.Decode2D(ulong.MaxValue));

        uint max3d = ZOrderMortonCurve.MaxCoordinate3D;
        ulong code3d = morton.Encode3D(12345u, 67890u, max3d);
        Assert.Equal((12345u, 67890u, max3d), morton.Decode3D(code3d));

        ulong normCode = morton.EncodeNormalized2D(0.25, 0.75, 16);
        (double nx, double ny) = morton.DecodeNormalized2D(normCode, 16);
        Assert.InRange(nx, 0.249, 0.251);
        Assert.InRange(ny, 0.749, 0.751);

        Assert.Throws<ArgumentOutOfRangeException>(() => morton.Encode3D(max3d + 1u, 0u, 0u));
        Assert.Throws<ArgumentOutOfRangeException>(() => morton.EncodeNormalized2D(-0.1, 0.5));
        Assert.Throws<ArgumentOutOfRangeException>(() => morton.DecodeNormalized2D(0UL, 33));
    }

    [Fact]
    public void MortonCurve_QueryRangesAndBigMinLitMax_MatchBruteForce()
    {
        var morton = new ZOrderMortonCurve();
        uint minX = 2, minY = 3, maxX = 5, maxY = 6;
        List<MortonRange> ranges = morton.QueryRanges2D(minX, minY, maxX, maxY);

        for (uint x = 0; x <= 8; x++)
        {
            for (uint y = 0; y <= 8; y++)
            {
                ulong code = morton.Encode2D(x, y);
                bool inside = x >= minX && x <= maxX && y >= minY && y <= maxY;
                bool covered = ranges.Any(r => r.Contains(code));
                Assert.Equal(inside, covered);
            }
        }

        ulong zMin = morton.Encode2D(1, 1);
        ulong zMax = morton.Encode2D(3, 3);
        ulong outside = morton.Encode2D(4, 0);
        ulong bigMin = morton.ComputeBigMin2D(zMin, zMax, outside);
        ulong litMax = morton.ComputeLitMax2D(zMin, zMax, outside);
        Assert.True(bigMin > outside || litMax < outside);
        Assert.Throws<ArgumentOutOfRangeException>(() => morton.QueryRanges2D(5, 0, 2, 1));
    }

    [Fact]
    public void HilbertCurve_BijectivityLocalityAndBoxRanges()
    {
        var order1 = new HilbertCurveMapper(1);
        Assert.Equal(0UL, order1.Encode(0, 0));
        Assert.Equal(1UL, order1.Encode(0, 1));
        Assert.Equal(2UL, order1.Encode(1, 1));
        Assert.Equal(3UL, order1.Encode(1, 0));

        var order4 = new HilbertCurveMapper(4);
        var seen = new HashSet<(uint, uint)>();
        for (ulong d = 0; d <= order4.MaxDistance; d++)
        {
            (uint x, uint y) = order4.Decode(d);
            Assert.True(seen.Add((x, y)));
            Assert.Equal(d, order4.Encode(x, y));
        }

        Assert.Equal(1.0, order4.ComputeAverageStepManhattan(256), 6);
        Assert.Equal(1UL, order4.ManhattanDistanceBetweenCodes(10, 11));
        Assert.Equal(5UL, order4.DistanceAlongCurve(10, 15));

        List<HilbertRange> ranges = order4.DecomposeBoxToRanges(2, 3, 6, 7);
        for (uint x = 0; x < order4.GridSize; x++)
        {
            for (uint y = 0; y < order4.GridSize; y++)
            {
                ulong d = order4.Encode(x, y);
                bool inside = x >= 2 && x <= 6 && y >= 3 && y <= 7;
                Assert.Equal(inside, ranges.Any(r => r.Contains(d)));
            }
        }

        Assert.Throws<ArgumentOutOfRangeException>(() => new HilbertCurveMapper(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new HilbertCurveMapper(32));
        Assert.Throws<ArgumentOutOfRangeException>(() => order4.Encode(order4.GridSize, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => order4.Decode(order4.MaxDistance + 1UL));
    }

    [Fact]
    public void QuadTree_InsertQueryRemoveAndKNearest_BehaveCorrectly()
    {
        var tree = new QuadTreeSpatialPartition<string>(new QuadBounds(0, 0, 100, 100), maxItemsPerNode: 2, maxDepth: 6);
        var points = new List<(long Id, double X, double Y)>
        {
            (1, 10, 10), (2, 20, 20), (3, 80, 15), (4, 85, 85), (5, 12, 14), (6, 50, 50)
        };

        foreach ((long id, double x, double y) in points)
        {
            tree.InsertPoint(id, x, y, $"p{id}");
        }

        tree.Insert(7, new QuadBounds(40, 40, 60, 60), "straddle");
        Assert.Equal(7, tree.Count);
        Assert.True(tree.GetStatistics().NodeCount > 1);

        List<QuadItem<string>> rangeHits = tree.QueryRange(new QuadBounds(0, 0, 25, 25));
        Assert.Equal(new[] { 1L, 2L, 5L }, rangeHits.Select(i => i.Id).OrderBy(x => x).ToArray());

        List<(QuadItem<string> Item, double DistanceSquared)> knn = tree.QueryKNearest(11, 11, 3);
        Assert.Equal(3, knn.Count);
        Assert.Equal(1L, knn[0].Item.Id);
        Assert.Equal(5L, knn[1].Item.Id);
        Assert.Equal(2L, knn[2].Item.Id);

        Assert.True(tree.Remove(4));
        Assert.False(tree.Remove(999));
        Assert.Equal(6, tree.Count);

        Assert.Throws<InvalidOperationException>(() => tree.InsertPoint(1, 5, 5, "dup"));
        Assert.Throws<ArgumentOutOfRangeException>(() => tree.InsertPoint(9, 150, 50, "out"));
        Assert.Throws<ArgumentOutOfRangeException>(() => tree.QueryKNearest(0, 0, 0));

        tree.Clear();
        Assert.Equal(0, tree.Count);
    }

    [Fact]
    public void SpatialJoinSweepLine_SelfJoinBipartiteContainmentAndDistance()
    {
        var sweep = new SpatialJoinSweepLine();
        var left = new List<SpatialEnvelope>
        {
            new(1, 0, 0, 10, 10),
            new(2, 5, 5, 15, 15),
            new(3, 30, 30, 40, 40),
            new(4, 2, 2, 4, 4)
        };
        var right = new List<SpatialEnvelope>
        {
            new(10, 8, 8, 12, 12),
            new(11, 42, 30, 45, 35),
            new(12, 3, 3, 3.5, 3.5)
        };

        List<SpatialJoinPair> selfPairs = sweep.SelfJoin(left);
        var selfSet = selfPairs.Select(p => (p.LeftId, p.RightId)).OrderBy(t => t).ToList();
        Assert.Equal(new[] { (1L, 2L), (1L, 4L) }, selfSet);

        List<SpatialJoinPair> joinPairs = sweep.Join(left, right);
        Assert.Equal(joinPairs.Count, sweep.CountOverlaps(left, right));
        Assert.Contains(joinPairs, p => p.LeftId == 1 && p.RightId == 10 && Math.Abs(p.IntersectionArea - 4.0) < 1e-9);
        Assert.Contains(joinPairs, p => p.LeftId == 2 && p.RightId == 10);
        Assert.Contains(joinPairs, p => p.LeftId == 1 && p.RightId == 12);

        List<(long ContainerId, long TargetId)> contained = sweep.FindContainingPairs(left, right);
        Assert.Contains((1L, 12L), contained);
        Assert.Contains((4L, 12L), contained);
        Assert.DoesNotContain((3L, 11L), contained);

        List<(long LeftId, long RightId, double MinDistance)> near = sweep.FindWithinDistance(left, right, 2.5);
        Assert.Contains(near, p => p.LeftId == 3 && p.RightId == 11 && Math.Abs(p.MinDistance - 2.0) < 1e-9);

        Assert.Throws<ArgumentOutOfRangeException>(() => sweep.SelfJoin(left, -1.0));
        Assert.Throws<ArgumentException>(() => sweep.SelfJoin(new[] { new SpatialEnvelope(1, 5, 0, 1, 1), new SpatialEnvelope(2, 0, 0, 1, 1) }));
        Assert.Throws<ArgumentNullException>(() => sweep.Join(null!, right));
    }
}
