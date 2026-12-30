using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Columnar.Blocks;

public enum ColumnAccessTemperature : byte
{
    Hot = 1,
    Warm = 2,
    Cold = 3
}

public sealed record ColumnLayoutSpec(
    int ColumnId,
    string ColumnName,
    int EstimatedBytesPerValue,
    bool IsNullable,
    bool IsVariableWidth,
    ColumnAccessTemperature Temperature);

public sealed record StripingOptions(
    int TargetRowGroupRows,
    int StripeAlignmentBytes,
    long MaxStripePayloadBytes,
    double ExpectedCompressionRatio);

public sealed record ColumnStripePlacement(
    int ColumnId,
    string ColumnName,
    int StripeIndex,
    long AlignedOffset,
    long EstimatedPayloadBytes,
    long AlignedLength,
    long PaddingBytes);

public sealed record StripeBucketSummary(
    int StripeIndex,
    long TotalLogicalBytes,
    long TotalAlignedBytes,
    long TotalPaddingBytes,
    int ColumnCount);

public sealed record StripingPlan(
    int PlannedRowGroupRows,
    int StripeCount,
    long TotalLogicalBytes,
    long TotalAlignedBytes,
    double PaddingOverheadRatio,
    IReadOnlyList<ColumnStripePlacement> Placements,
    IReadOnlyList<StripeBucketSummary> Stripes);

public sealed class StripingLayoutPlanner
{
    public StripingPlan BuildPlan(IReadOnlyList<ColumnLayoutSpec> columns, StripingOptions options)
    {
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(options);
        ValidateOptions(options);

        if (columns.Count == 0)
        {
            throw new ArgumentException("At least one column layout specification is required.", nameof(columns));
        }

        ValidateColumns(columns);

        var sizedColumns = columns
            .Select(col => (Spec: col, PayloadBytes: EstimateChunkBytes(col, options)))
            .OrderBy(item => item.Spec.Temperature)
            .ThenBy(item => item.Spec.IsVariableWidth ? 1 : 0)
            .ThenByDescending(item => item.PayloadBytes)
            .ThenBy(item => item.Spec.ColumnId)
            .ToArray();

        var buckets = new List<MutableStripeBucket>();
        var placements = new List<ColumnStripePlacement>(sizedColumns.Length);

        foreach (var item in sizedColumns)
        {
            long alignedLength = AlignUp(item.PayloadBytes, options.StripeAlignmentBytes);
            if (alignedLength > options.MaxStripePayloadBytes)
            {
                throw new InvalidOperationException(
                    $"Column '{item.Spec.ColumnName}' aligned chunk ({alignedLength} bytes) exceeds MaxStripePayloadBytes ({options.MaxStripePayloadBytes}).");
            }

            MutableStripeBucket? target = FindFirstFitBucket(buckets, alignedLength, options.MaxStripePayloadBytes);
            if (target is null)
            {
                target = new MutableStripeBucket(buckets.Count);
                buckets.Add(target);
            }

            long alignedOffset = AlignUp(target.CurrentOffset, options.StripeAlignmentBytes);
            long interColumnGap = alignedOffset - target.CurrentOffset;
            long tailPadding = alignedLength - item.PayloadBytes;
            long totalPadding = interColumnGap + tailPadding;

            target.CurrentOffset = alignedOffset + alignedLength;
            target.LogicalBytes += item.PayloadBytes;
            target.PaddingBytes += totalPadding;
            target.ColumnCount++;

            placements.Add(new ColumnStripePlacement(
                item.Spec.ColumnId,
                item.Spec.ColumnName,
                target.StripeIndex,
                alignedOffset,
                item.PayloadBytes,
                alignedLength,
                totalPadding));
        }

        long totalLogical = buckets.Sum(b => b.LogicalBytes);
        long totalAligned = buckets.Sum(b => b.CurrentOffset);
        double overhead = totalAligned == 0 ? 0.0 : (double)(totalAligned - totalLogical) / totalAligned;

        StripeBucketSummary[] stripeSummaries = buckets
            .Select(b => new StripeBucketSummary(b.StripeIndex, b.LogicalBytes, b.CurrentOffset, b.PaddingBytes, b.ColumnCount))
            .ToArray();

        return new StripingPlan(
            options.TargetRowGroupRows,
            buckets.Count,
            totalLogical,
            totalAligned,
            overhead,
            placements.OrderBy(p => p.StripeIndex).ThenBy(p => p.AlignedOffset).ToArray(),
            stripeSummaries);
    }

    public long EstimateProjectedReadBytes(StripingPlan plan, IReadOnlyCollection<int> projectedColumnIds)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(projectedColumnIds);

        if (projectedColumnIds.Count == 0)
        {
            return 0;
        }

        var wanted = new HashSet<int>(projectedColumnIds);
        long total = 0;
        foreach (ColumnStripePlacement placement in plan.Placements)
        {
            if (wanted.Contains(placement.ColumnId))
            {
                total += placement.AlignedLength;
            }
        }

        return total;
    }

    public int ComputeRecommendedRowGroupSize(IReadOnlyList<ColumnLayoutSpec> columns, long targetRowGroupMemoryBytes, double expectedCompressionRatio)
    {
        ArgumentNullException.ThrowIfNull(columns);
        if (columns.Count == 0)
        {
            throw new ArgumentException("At least one column is required.", nameof(columns));
        }

        if (targetRowGroupMemoryBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(targetRowGroupMemoryBytes), "Target memory budget must be positive.");
        }

        if (expectedCompressionRatio <= 0.0 || expectedCompressionRatio > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(expectedCompressionRatio), "Compression ratio must be in (0, 1].");
        }

        double bytesPerRow = 0.0;
        foreach (ColumnLayoutSpec col in columns)
        {
            double overhead = (col.IsNullable ? 0.125 : 0.0) + (col.IsVariableWidth ? sizeof(int) : 0.0);
            bytesPerRow += (col.EstimatedBytesPerValue + overhead) * expectedCompressionRatio;
        }

        if (bytesPerRow <= 0.0)
        {
            return 1;
        }

        long estimatedRows = (long)Math.Floor(targetRowGroupMemoryBytes / bytesPerRow);
        return (int)Math.Clamp(estimatedRows, 1, ColumnSegmentWriter.MaxRowCount);
    }

    private static MutableStripeBucket? FindFirstFitBucket(List<MutableStripeBucket> buckets, long alignedLength, long maxStripeBytes)
    {
        foreach (MutableStripeBucket bucket in buckets)
        {
            if (bucket.CurrentOffset + alignedLength <= maxStripeBytes)
            {
                return bucket;
            }
        }

        return null;
    }

    private static long EstimateChunkBytes(ColumnLayoutSpec col, StripingOptions options)
    {
        long bitmapBytes = col.IsNullable ? ColumnSegmentWriter.ComputeBitmapLength(options.TargetRowGroupRows) : 0;
        long prefixBytes = col.IsVariableWidth ? (long)options.TargetRowGroupRows * sizeof(int) : 0;
        double rawPayload = (long)options.TargetRowGroupRows * col.EstimatedBytesPerValue + prefixBytes;
        long compressedPayload = Math.Max(1L, (long)Math.Ceiling(rawPayload * options.ExpectedCompressionRatio));
        return ColumnSegmentWriter.HeaderSize + bitmapBytes + compressedPayload;
    }

    private static long AlignUp(long value, int alignment)
    {
        long mask = alignment - 1L;
        return (value + mask) & ~mask;
    }

    private static void ValidateOptions(StripingOptions options)
    {
        if (options.TargetRowGroupRows <= 0 || options.TargetRowGroupRows > ColumnSegmentWriter.MaxRowCount)
        {
            throw new ArgumentOutOfRangeException(nameof(options), $"TargetRowGroupRows must be within [1, {ColumnSegmentWriter.MaxRowCount}].");
        }

        if (options.StripeAlignmentBytes <= 0 || (options.StripeAlignmentBytes & (options.StripeAlignmentBytes - 1)) != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "StripeAlignmentBytes must be a positive power of two.");
        }

        if (options.MaxStripePayloadBytes < options.StripeAlignmentBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxStripePayloadBytes must be at least StripeAlignmentBytes.");
        }

        if (options.ExpectedCompressionRatio <= 0.0 || options.ExpectedCompressionRatio > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "ExpectedCompressionRatio must be in (0, 1].");
        }
    }

    private static void ValidateColumns(IReadOnlyList<ColumnLayoutSpec> columns)
    {
        var seen = new HashSet<int>();
        foreach (ColumnLayoutSpec col in columns)
        {
            if (col is null)
            {
                throw new ArgumentException("Column layout spec cannot be null.", nameof(columns));
            }

            if (col.ColumnId < 0 || !seen.Add(col.ColumnId))
            {
                throw new ArgumentException($"Invalid or duplicate column ID: {col.ColumnId}.", nameof(columns));
            }

            if (string.IsNullOrWhiteSpace(col.ColumnName))
            {
                throw new ArgumentException($"Column {col.ColumnId} must have a non-empty name.", nameof(columns));
            }

            if (col.EstimatedBytesPerValue <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(columns), $"Column '{col.ColumnName}' must have positive estimated bytes per value.");
            }
        }
    }

    private sealed class MutableStripeBucket
    {
        public MutableStripeBucket(int stripeIndex)
        {
            StripeIndex = stripeIndex;
        }

        public int StripeIndex { get; }
        public long CurrentOffset { get; set; }
        public long LogicalBytes { get; set; }
        public long PaddingBytes { get; set; }
        public int ColumnCount { get; set; }
    }
}
