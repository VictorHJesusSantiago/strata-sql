using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Programmability.Tvf;

public sealed record SeriesRow<T>(long Ordinal, T Value);

public sealed record SeriesDescriptor(
    string ColumnName,
    string ValueType,
    long EstimatedRows,
    bool IsAscending);

public sealed class GenerateSeriesTvf
{
    public const long DefaultMaxRows = 10_000_000;

    public IEnumerable<SeriesRow<long>> GenerateInt64(
        long start,
        long stop,
        long step = 1,
        long? maxRows = null)
    {
        if (step == 0)
        {
            throw new ArgumentException("Step value cannot be zero.", nameof(step));
        }

        long limit = ValidateMaxRows(maxRows);
        long count = EstimateRowCountInt64(start, stop, step);
        if (count > limit)
        {
            throw new InvalidOperationException(
                $"Series row count {count} exceeds maximum allowed limit {limit}.");
        }

        return EnumerateInt64(start, step, count);
    }

    public IEnumerable<SeriesRow<long>> SliceInt64(
        long start,
        long stop,
        long step,
        long offset,
        int limit)
    {
        if (step == 0)
        {
            throw new ArgumentException("Step value cannot be zero.", nameof(step));
        }

        if (offset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(offset), "Offset cannot be negative.");
        }

        if (limit < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), "Limit cannot be negative.");
        }

        long total = EstimateRowCountInt64(start, stop, step);
        if (offset >= total || limit == 0)
        {
            yield break;
        }

        long take = Math.Min(limit, total - offset);
        Int128 firstValue = (Int128)start + ((Int128)offset * step);
        for (long i = 0; i < take; i++)
        {
            long value = (long)(firstValue + ((Int128)i * step));
            yield return new SeriesRow<long>(offset + i + 1, value);
        }
    }

    public long EstimateRowCountInt64(long start, long stop, long step)
    {
        if (step == 0)
        {
            throw new ArgumentException("Step value cannot be zero.", nameof(step));
        }

        if ((step > 0 && start > stop) || (step < 0 && start < stop))
        {
            return 0;
        }

        Int128 distance = step > 0
            ? (Int128)stop - start
            : (Int128)start - stop;
        Int128 absStep = step > 0 ? step : -(Int128)step;
        Int128 count = (distance / absStep) + 1;
        return count > long.MaxValue ? long.MaxValue : (long)count;
    }

    public SeriesDescriptor DescribeInt64(long start, long stop, long step = 1)
    {
        long estimated = EstimateRowCountInt64(start, stop, step);
        return new SeriesDescriptor("value", "INT64", estimated, step > 0);
    }

    public IEnumerable<SeriesRow<double>> GenerateDouble(
        double start,
        double stop,
        double step = 1.0,
        long? maxRows = null)
    {
        if (double.IsNaN(start) || double.IsInfinity(start))
        {
            throw new ArgumentException("Start must be a finite number.", nameof(start));
        }

        if (double.IsNaN(stop) || double.IsInfinity(stop))
        {
            throw new ArgumentException("Stop must be a finite number.", nameof(stop));
        }

        if (double.IsNaN(step) || double.IsInfinity(step) || step == 0.0)
        {
            throw new ArgumentException("Step must be a finite non-zero number.", nameof(step));
        }

        long limit = ValidateMaxRows(maxRows);
        if ((step > 0 && start > stop) || (step < 0 && start < stop))
        {
            return Array.Empty<SeriesRow<double>>();
        }

        return EnumerateDouble(start, stop, step, limit);
    }

    private static IEnumerable<SeriesRow<double>> EnumerateDouble(
        double start,
        double stop,
        double step,
        long limit)
    {
        double scale = Math.Max(1.0, Math.Max(Math.Abs(start), Math.Abs(stop)));
        double tolerance = scale * 1e-12;
        long ordinal = 0;

        while (true)
        {
            double value = start + (ordinal * step);
            bool withinBounds = step > 0
                ? value <= stop + tolerance
                : value >= stop - tolerance;
            if (!withinBounds)
            {
                yield break;
            }

            ordinal++;
            if (ordinal > limit)
            {
                throw new InvalidOperationException(
                    $"Series row count exceeded maximum allowed limit {limit}.");
            }

            yield return new SeriesRow<double>(ordinal, value);
        }
    }

    public IEnumerable<SeriesRow<DateTimeOffset>> GenerateTimestamp(
        DateTimeOffset start,
        DateTimeOffset stop,
        TimeSpan step,
        long? maxRows = null)
    {
        if (step == TimeSpan.Zero)
        {
            throw new ArgumentException("Step interval cannot be zero.", nameof(step));
        }

        long limit = ValidateMaxRows(maxRows);
        if ((step > TimeSpan.Zero && start > stop) || (step < TimeSpan.Zero && start < stop))
        {
            return Array.Empty<SeriesRow<DateTimeOffset>>();
        }

        return EnumerateTimestamp(start, stop, step, limit);
    }

    private static IEnumerable<SeriesRow<DateTimeOffset>> EnumerateTimestamp(
        DateTimeOffset start,
        DateTimeOffset stop,
        TimeSpan step,
        long limit)
    {
        DateTimeOffset current = start;
        long ordinal = 0;
        while (step > TimeSpan.Zero ? current <= stop : current >= stop)
        {
            ordinal++;
            if (ordinal > limit)
            {
                throw new InvalidOperationException(
                    $"Series row count exceeded maximum allowed limit {limit}.");
            }

            yield return new SeriesRow<DateTimeOffset>(ordinal, current);

            long nextTicks = current.Ticks + step.Ticks;
            if (nextTicks < DateTimeOffset.MinValue.Ticks || nextTicks > DateTimeOffset.MaxValue.Ticks)
            {
                yield break;
            }

            current = current.Add(step);
        }
    }

    public IEnumerable<SeriesRow<DateOnly>> GenerateDate(
        DateOnly start,
        DateOnly stop,
        int stepDays = 1,
        long? maxRows = null)
    {
        if (stepDays == 0)
        {
            throw new ArgumentException("Step days cannot be zero.", nameof(stepDays));
        }

        long limit = ValidateMaxRows(maxRows);
        if ((stepDays > 0 && start > stop) || (stepDays < 0 && start < stop))
        {
            return Array.Empty<SeriesRow<DateOnly>>();
        }

        int distance = stepDays > 0
            ? stop.DayNumber - start.DayNumber
            : start.DayNumber - stop.DayNumber;
        long count = (distance / (long)Math.Abs((long)stepDays)) + 1;
        if (count > limit)
        {
            throw new InvalidOperationException(
                $"Series row count {count} exceeds maximum allowed limit {limit}.");
        }

        return EnumerateDates(start, stepDays, count);
    }

    private static IEnumerable<SeriesRow<long>> EnumerateInt64(long start, long step, long count)
    {
        for (long i = 0; i < count; i++)
        {
            long value = (long)((Int128)start + ((Int128)i * step));
            yield return new SeriesRow<long>(i + 1, value);
        }
    }

    private static IEnumerable<SeriesRow<DateOnly>> EnumerateDates(DateOnly start, int stepDays, long count)
    {
        for (long i = 0; i < count; i++)
        {
            yield return new SeriesRow<DateOnly>(i + 1, start.AddDays((int)(i * stepDays)));
        }
    }

    private static long ValidateMaxRows(long? maxRows)
    {
        long limit = maxRows ?? DefaultMaxRows;
        if (limit < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxRows), "Maximum rows cannot be negative.");
        }

        return limit;
    }
}
