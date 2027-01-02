using System;
using System.Collections.Generic;
using System.IO;
using Strata.Core.Columnar.Blocks;
using Xunit;

namespace Strata.Core.Tests.Columnar.Blocks;

public sealed class ColumnarBlocksTests
{
    private readonly ColumnSegmentWriter _writer = new();
    private readonly ColumnChunkReader _reader = new();

    [Fact]
    public void WriteAndRead_Int32Segment_PreservesValuesNullsAndStats()
    {
        int?[] source = [10, null, -42, 0, 999, null];
        ColumnSegmentArtifact artifact = _writer.WriteInt32Segment(columnId: 1, source);

        Assert.Equal(ColumnSegmentWriter.MagicBytes, artifact.Header.Magic);
        Assert.Equal(6, artifact.Header.RowCount);
        Assert.Equal(2, artifact.Header.NullCount);
        Assert.True(artifact.Stats.HasNonNullValues);
        Assert.Equal(-42L, artifact.Stats.MinInt64);
        Assert.Equal(999L, artifact.Stats.MaxInt64);

        int?[] decoded = _reader.ReadInt32Chunk(artifact.Data);
        Assert.Equal(source, decoded);
        Assert.Equal(new int?[] { null, 999, 10 }, _reader.ReadInt32AtPositions(artifact.Data, [1, 4, 0]));
    }

    [Fact]
    public void WriteAndRead_Int64DoubleAndStringSegments_RoundTripCorrectly()
    {
        long?[] longs = [long.MinValue, 0L, null, long.MaxValue];
        double?[] doubles = [-3.5, null, 2.25, double.NaN];
        string?[] strings = ["delta", null, "", "alpha", "omega"];

        ColumnSegmentArtifact longArtifact = _writer.WriteInt64Segment(2, longs);
        ColumnSegmentArtifact doubleArtifact = _writer.WriteDoubleSegment(3, doubles);
        ColumnSegmentArtifact stringArtifact = _writer.WriteStringSegment(4, strings);

        Assert.Equal(longs, _reader.ReadInt64Chunk(longArtifact.Data));
        Assert.Equal(long.MinValue, longArtifact.Stats.MinInt64);
        Assert.Equal(long.MaxValue, longArtifact.Stats.MaxInt64);

        double?[] readDoubles = _reader.ReadDoubleChunk(doubleArtifact.Data);
        Assert.Equal(-3.5, readDoubles[0]);
        Assert.Null(readDoubles[1]);
        Assert.Equal(2.25, readDoubles[2]);
        Assert.True(double.IsNaN(readDoubles[3]!.Value));
        Assert.Equal(-3.5, doubleArtifact.Stats.MinDouble);
        Assert.Equal(2.25, doubleArtifact.Stats.MaxDouble);

        Assert.Equal(strings, _reader.ReadStringChunk(stringArtifact.Data));
        Assert.Equal("", stringArtifact.Stats.MinString);
        Assert.Equal("omega", stringArtifact.Stats.MaxString);
        Assert.Equal(new[] { false, true, false, false, false }, _reader.ReadNullMask(stringArtifact.Data));
    }

    [Fact]
    public void WriteAndRead_AllNullAndEmptySegments_HandleEdgeCases()
    {
        ColumnSegmentArtifact allNull = _writer.WriteStringSegment(5, [null, null, null]);
        Assert.False(allNull.Stats.HasNonNullValues);
        Assert.Equal(3, allNull.Header.NullCount);
        Assert.Equal(new string?[] { null, null, null }, _reader.ReadStringChunk(allNull.Data));

        ColumnSegmentArtifact empty = _writer.WriteInt32Segment(6, Array.Empty<int?>());
        Assert.Equal(0, empty.Header.RowCount);
        Assert.Empty(_reader.ReadInt32Chunk(empty.Data));
    }

    [Fact]
    public void ColumnChunkReader_DetectsCorruptionAndInvalidRequests()
    {
        ColumnSegmentArtifact artifact = _writer.WriteInt32Segment(7, [1, 2, 3]);
        byte[] badCrc = (byte[])artifact.Data.Clone();
        badCrc[^1] ^= 0xFF;
        Assert.Throws<InvalidDataException>(() => _reader.ReadInt32Chunk(badCrc));

        byte[] badMagic = (byte[])artifact.Data.Clone();
        badMagic[0] = 0x00;
        Assert.Throws<InvalidDataException>(() => _reader.ReadHeader(badMagic));

        Assert.Throws<InvalidDataException>(() => _reader.ReadInt64Chunk(artifact.Data));
        Assert.Throws<InvalidDataException>(() => _reader.ReadHeader(artifact.Data.AsSpan(0, 8)));
        Assert.Throws<ArgumentOutOfRangeException>(() => _reader.ReadInt32AtPositions(artifact.Data, [3]));
        Assert.Throws<ArgumentOutOfRangeException>(() => _writer.WriteInt32Segment(-1, [1]));
    }

    [Fact]
    public void RowGroupMetadataStore_PrunesRangesNullsAndTracksTombstones()
    {
        var store = new RowGroupMetadataStore();
        DateTimeOffset now = DateTimeOffset.UtcNow;

        var g0 = new RowGroupDescriptor(
            0, 0, 100, 1024, now, false,
            [new ColumnChunkDescriptor(1, "id", ColumnValueType.Int64, 0, 512, 100, 0, 11u, new ColumnSegmentStats(true, 1, 100, null, null, null, null)),
             new ColumnChunkDescriptor(2, "region", ColumnValueType.Utf8String, 512, 512, 100, 10, 12u, new ColumnSegmentStats(true, null, null, null, null, "east", "north"))]);

        var g1 = new RowGroupDescriptor(
            1, 100, 100, 2048, now, false,
            [new ColumnChunkDescriptor(1, "id", ColumnValueType.Int64, 1024, 1024, 100, 100, 21u, new ColumnSegmentStats(false, null, null, null, null, null, null)),
             new ColumnChunkDescriptor(2, "region", ColumnValueType.Utf8String, 2048, 1024, 100, 0, 22u, new ColumnSegmentStats(true, null, null, null, null, "south", "west"))]);

        store.RegisterRowGroup(g0);
        store.RegisterRowGroup(g1);

        Assert.Single(store.FindCandidatesForInt64Range(1, 50, 75));
        Assert.Empty(store.FindCandidatesForInt64Range(1, 200, 100));
        Assert.Single(store.FindCandidatesForStringRange(2, "r", "z"));
        Assert.Single(store.FindCandidatesForNullFilter(1, requireNullsPresent: false));
        Assert.Single(store.FindCandidatesForNullFilter(1, requireNullsPresent: true));

        Assert.True(store.MarkRowGroupTombstoned(0));
        Assert.False(store.MarkRowGroupTombstoned(0));
        StorageCatalogSummary summary = store.ComputeStorageSummary();
        Assert.Equal(1, summary.ActiveRowGroupCount);
        Assert.Equal(1, summary.TombstonedRowGroupCount);
        Assert.Equal(100, summary.ActiveRowCount);
        Assert.Equal(2048, summary.ActiveByteSize);
        Assert.Equal(2, summary.ColumnMetrics.Count);

        var overlapping = g1 with { RowGroupId = 2, StartRowOffset = 150 };
        Assert.Throws<InvalidOperationException>(() => store.RegisterRowGroup(overlapping));
    }

    [Fact]
    public void StripingLayoutPlanner_AlignsPacksAndEstimatesProjectedReads()
    {
        var planner = new StripingLayoutPlanner();
        var options = new StripingOptions(
            TargetRowGroupRows: 1024,
            StripeAlignmentBytes: 64,
            MaxStripePayloadBytes: 16384,
            ExpectedCompressionRatio: 0.75);

        ColumnLayoutSpec[] specs =
        [
            new ColumnLayoutSpec(1, "ts", 8, false, false, ColumnAccessTemperature.Hot),
            new ColumnLayoutSpec(2, "user_id", 4, true, false, ColumnAccessTemperature.Hot),
            new ColumnLayoutSpec(3, "payload", 12, true, true, ColumnAccessTemperature.Cold)
        ];

        StripingPlan plan = planner.BuildPlan(specs, options);
        Assert.True(plan.StripeCount >= 2);
        Assert.Equal(3, plan.Placements.Count);
        foreach (ColumnStripePlacement p in plan.Placements)
        {
            Assert.Equal(0, p.AlignedOffset % 64);
            Assert.Equal(0, p.AlignedLength % 64);
        }

        long hotBytes = planner.EstimateProjectedReadBytes(plan, [1, 2]);
        long allBytes = planner.EstimateProjectedReadBytes(plan, [1, 2, 3]);
        Assert.True(hotBytes > 0 && hotBytes < allBytes);

        int recRows = planner.ComputeRecommendedRowGroupSize(specs, 256 * 1024, 0.8);
        Assert.InRange(recRows, 1000, ColumnSegmentWriter.MaxRowCount);

        var badOptions = options with { StripeAlignmentBytes = 100 };
        Assert.Throws<ArgumentOutOfRangeException>(() => planner.BuildPlan(specs, badOptions));
    }

    [Fact]
    public void LateTupleReconstructor_DecodesProjectedColumnsAndSortsWhenRequested()
    {
        ColumnSegmentArtifact idSeg = _writer.WriteInt32Segment(1, [100, 101, 102, 103]);
        ColumnSegmentArtifact amtSeg = _writer.WriteDoubleSegment(2, [1.5, null, 3.25, 9.0]);
        ColumnSegmentArtifact noteSeg = _writer.WriteStringSegment(3, ["a", "b", null, "d"]);

        var reconstructor = new LateTupleReconstructor();
        reconstructor.RegisterColumn(1, "id", idSeg.Data);
        reconstructor.RegisterColumn(2, "amount", amtSeg.Data);
        reconstructor.RegisterColumn(3, "note", noteSeg.Data);

        MaterializedTupleBatch batch = reconstructor.Reconstruct([3, 1], [1, 3], RowOrderMode.SortByRowId);
        Assert.Equal(new[] { 1, 3 }, batch.RowIds);
        Assert.Equal(2, batch.ColumnCount);
        Assert.Equal(101, batch.GetInt32(1, 0));
        Assert.Equal("b", batch.GetString(3, 0));
        Assert.Equal(103, batch.GetInt32(1, 1));
        Assert.Equal("d", batch.GetString(3, 1));

        IReadOnlyDictionary<string, object?> row = batch.MaterializeRow(0);
        Assert.Equal(101, row["id"]);
        Assert.Equal("b", row["note"]);

        MaterializedTupleBatch narrowed = batch.ProjectSubset([3]);
        Assert.Equal(1, narrowed.ColumnCount);
        Assert.False(narrowed.IsNull(3, 1));

        Assert.Throws<KeyNotFoundException>(() => reconstructor.Reconstruct([0], [99]));
        Assert.Throws<InvalidOperationException>(() => batch.GetString(1, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => reconstructor.Reconstruct([4], [1]));
    }
}
