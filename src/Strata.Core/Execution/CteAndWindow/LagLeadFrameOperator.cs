using System;
using System.Collections.Generic;

namespace Strata.Core.Execution.CteAndWindow;

public enum WindowFrameBoundKind
{
    UnboundedPreceding,
    PrecedingOffset,
    CurrentRow,
    FollowingOffset,
    UnboundedFollowing
}

public sealed record WindowFrameBound(WindowFrameBoundKind Kind, int Offset = 0)
{
    public static WindowFrameBound UnboundedPreceding { get; } =
        new(WindowFrameBoundKind.UnboundedPreceding);

    public static WindowFrameBound CurrentRow { get; } =
        new(WindowFrameBoundKind.CurrentRow);

    public static WindowFrameBound UnboundedFollowing { get; } =
        new(WindowFrameBoundKind.UnboundedFollowing);

    public static WindowFrameBound Preceding(int offset)
    {
        if (offset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(offset), "Frame offset must be non-negative.");
        }

        return new WindowFrameBound(WindowFrameBoundKind.PrecedingOffset, offset);
    }

    public static WindowFrameBound Following(int offset)
    {
        if (offset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(offset), "Frame offset must be non-negative.");
        }

        return new WindowFrameBound(WindowFrameBoundKind.FollowingOffset, offset);
    }
}

public sealed record WindowFrameSpec(WindowFrameBound Start, WindowFrameBound End)
{
    public static WindowFrameSpec DefaultRows { get; } =
        new(WindowFrameBound.UnboundedPreceding, WindowFrameBound.CurrentRow);

    public static WindowFrameSpec EntirePartition { get; } =
        new(WindowFrameBound.UnboundedPreceding, WindowFrameBound.UnboundedFollowing);
}

public readonly record struct FrameBounds(int StartIndex, int EndIndex)
{
    public bool IsEmpty => EndIndex < StartIndex;
}

public sealed class LagLeadFrameOperator
{
    public IReadOnlyList<object?> EvaluateLag(
        WindowPartition partition,
        int valueColumnIndex,
        int offset = 1,
        object? defaultValue = null)
    {
        ValidatePartitionAndColumn(partition, valueColumnIndex);
        if (offset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(offset), "LAG offset must be non-negative.");
        }

        var count = partition.Rows.Count;
        var results = new object?[count];
        for (var i = 0; i < count; i++)
        {
            int target = i - offset;
            results[i] = target >= 0 ? partition.Rows[target][valueColumnIndex] : defaultValue;
        }

        return results;
    }

    public IReadOnlyList<object?> EvaluateLead(
        WindowPartition partition,
        int valueColumnIndex,
        int offset = 1,
        object? defaultValue = null)
    {
        ValidatePartitionAndColumn(partition, valueColumnIndex);
        if (offset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(offset), "LEAD offset must be non-negative.");
        }

        var count = partition.Rows.Count;
        var results = new object?[count];
        for (var i = 0; i < count; i++)
        {
            int target = i + offset;
            results[i] = target < count ? partition.Rows[target][valueColumnIndex] : defaultValue;
        }

        return results;
    }

    public IReadOnlyList<object?> EvaluateFirstValue(
        WindowPartition partition,
        int valueColumnIndex,
        WindowFrameSpec? frame = null)
    {
        ValidatePartitionAndColumn(partition, valueColumnIndex);
        var activeFrame = frame ?? WindowFrameSpec.DefaultRows;
        ValidateFrame(activeFrame);

        var count = partition.Rows.Count;
        var results = new object?[count];
        for (var i = 0; i < count; i++)
        {
            var bounds = ComputeFrameBounds(i, count, activeFrame);
            results[i] = bounds.IsEmpty ? null : partition.Rows[bounds.StartIndex][valueColumnIndex];
        }

        return results;
    }

    public IReadOnlyList<object?> EvaluateLastValue(
        WindowPartition partition,
        int valueColumnIndex,
        WindowFrameSpec? frame = null)
    {
        ValidatePartitionAndColumn(partition, valueColumnIndex);
        var activeFrame = frame ?? WindowFrameSpec.DefaultRows;
        ValidateFrame(activeFrame);

        var count = partition.Rows.Count;
        var results = new object?[count];
        for (var i = 0; i < count; i++)
        {
            var bounds = ComputeFrameBounds(i, count, activeFrame);
            results[i] = bounds.IsEmpty ? null : partition.Rows[bounds.EndIndex][valueColumnIndex];
        }

        return results;
    }

    public IReadOnlyList<object?> EvaluateNthValue(
        WindowPartition partition,
        int valueColumnIndex,
        int n,
        WindowFrameSpec? frame = null)
    {
        ValidatePartitionAndColumn(partition, valueColumnIndex);
        if (n <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(n), "NTH_VALUE position must be positive.");
        }

        var activeFrame = frame ?? WindowFrameSpec.DefaultRows;
        ValidateFrame(activeFrame);

        var count = partition.Rows.Count;
        var results = new object?[count];
        for (var i = 0; i < count; i++)
        {
            var bounds = ComputeFrameBounds(i, count, activeFrame);
            int target = bounds.StartIndex + (n - 1);
            results[i] = !bounds.IsEmpty && target <= bounds.EndIndex
                ? partition.Rows[target][valueColumnIndex]
                : null;
        }

        return results;
    }

    public IReadOnlyList<object?> EvaluateAggregateOverFrame(
        WindowPartition partition,
        int valueColumnIndex,
        WindowFrameSpec frame,
        Func<IReadOnlyList<object?>, object?> aggregator)
    {
        ValidatePartitionAndColumn(partition, valueColumnIndex);
        ValidateFrame(frame);
        ArgumentNullException.ThrowIfNull(aggregator);

        var count = partition.Rows.Count;
        var results = new object?[count];
        for (var i = 0; i < count; i++)
        {
            var bounds = ComputeFrameBounds(i, count, frame);
            if (bounds.IsEmpty)
            {
                results[i] = aggregator(Array.Empty<object?>());
                continue;
            }

            var slice = new object?[bounds.EndIndex - bounds.StartIndex + 1];
            for (var j = bounds.StartIndex; j <= bounds.EndIndex; j++)
            {
                slice[j - bounds.StartIndex] = partition.Rows[j][valueColumnIndex];
            }

            results[i] = aggregator(slice);
        }

        return results;
    }

    public static FrameBounds ComputeFrameBounds(
        int currentIndex,
        int partitionLength,
        WindowFrameSpec frame)
    {
        ValidateFrame(frame);
        if (partitionLength <= 0)
        {
            return new FrameBounds(0, -1);
        }

        int rawStart = ResolveRawBound(currentIndex, partitionLength, frame.Start);
        int rawEnd = ResolveRawBound(currentIndex, partitionLength, frame.End);
        int clampedStart = Math.Max(0, rawStart);
        int clampedEnd = Math.Min(partitionLength - 1, rawEnd);
        return new FrameBounds(clampedStart, clampedEnd);
    }

    public static void ValidateFrame(WindowFrameSpec frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (frame.Start.Kind == WindowFrameBoundKind.UnboundedFollowing)
        {
            throw new InvalidOperationException("Frame start cannot be UNBOUNDED FOLLOWING.");
        }

        if (frame.End.Kind == WindowFrameBoundKind.UnboundedPreceding)
        {
            throw new InvalidOperationException("Frame end cannot be UNBOUNDED PRECEDING.");
        }

        int relativeStart = RelativePosition(frame.Start);
        int relativeEnd = RelativePosition(frame.End);
        if (relativeStart > relativeEnd)
        {
            throw new InvalidOperationException(
                "Frame start boundary cannot be after frame end boundary.");
        }
    }

    private static int ResolveRawBound(int currentIndex, int length, WindowFrameBound bound) =>
        bound.Kind switch
        {
            WindowFrameBoundKind.UnboundedPreceding => 0,
            WindowFrameBoundKind.PrecedingOffset => currentIndex - bound.Offset,
            WindowFrameBoundKind.CurrentRow => currentIndex,
            WindowFrameBoundKind.FollowingOffset => currentIndex + bound.Offset,
            WindowFrameBoundKind.UnboundedFollowing => length - 1,
            _ => throw new ArgumentOutOfRangeException(nameof(bound), bound.Kind, "Unknown frame bound.")
        };

    private static int RelativePosition(WindowFrameBound bound) =>
        bound.Kind switch
        {
            WindowFrameBoundKind.UnboundedPreceding => int.MinValue,
            WindowFrameBoundKind.PrecedingOffset => -bound.Offset,
            WindowFrameBoundKind.CurrentRow => 0,
            WindowFrameBoundKind.FollowingOffset => bound.Offset,
            WindowFrameBoundKind.UnboundedFollowing => int.MaxValue,
            _ => throw new ArgumentOutOfRangeException(nameof(bound), bound.Kind, "Unknown frame bound.")
        };

    private static void ValidatePartitionAndColumn(WindowPartition partition, int valueColumnIndex)
    {
        ArgumentNullException.ThrowIfNull(partition);
        if (valueColumnIndex < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(valueColumnIndex),
                "Value column index must be non-negative.");
        }

        if (partition.Rows.Count > 0 && valueColumnIndex >= partition.Rows[0].Length)
        {
            throw new ArgumentOutOfRangeException(
                nameof(valueColumnIndex),
                $"Value column index {valueColumnIndex} is out of bounds for width {partition.Rows[0].Length}.");
        }
    }
}
