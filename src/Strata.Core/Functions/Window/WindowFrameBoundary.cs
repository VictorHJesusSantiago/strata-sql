using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Strata.Core.Catalog;
using Strata.Core.Engine;
using Strata.Core.Storage;

namespace Strata.Core.Functions.Window;

public enum WindowFrameMode
{
    Rows = 1,
    Range = 2,
    Groups = 3
}

public enum WindowBoundaryKind
{
    UnboundedPreceding = 1,
    Preceding = 2,
    CurrentRow = 3,
    Following = 4,
    UnboundedFollowing = 5
}

public enum WindowFrameExclusion
{
    NoOthers = 1,
    CurrentRow = 2,
    Group = 3,
    Ties = 4
}

public enum SortDirection
{
    Ascending = 1,
    Descending = 2
}

public enum SqlNullOrdering
{
    Default = 0,
    NullsFirst = 1,
    NullsLast = 2
}

public sealed record WindowOrderKey(
    int ColumnIndex,
    SortDirection Direction = SortDirection.Ascending,
    SqlNullOrdering NullOrdering = SqlNullOrdering.Default);

public sealed record WindowFrameResolution(
    int StartIndexInclusive,
    int EndIndexInclusive,
    int PeerGroupStartInclusive,
    int PeerGroupEndInclusive,
    IReadOnlyList<int> IncludedRowIndices)
{
    public bool IsEmpty => IncludedRowIndices.Count == 0;
}

internal readonly record struct PeerGroupRange(int StartInclusive, int EndInclusive);

/// <summary>
/// Shared SQL value comparison, null-ordering, and canonical partition-key helpers used by
/// window framing, peer detection, accumulators, and window evaluation.
/// </summary>
public static class WindowValueComparer
{
    public static int CompareNonNull(DbValue left, DbValue right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);

        if (left.Type == right.Type)
        {
            return left.Type switch
            {
                ColumnType.Int => left.IntValue.CompareTo(right.IntValue),
                ColumnType.Real => CompareDoubles(left.RealValue, right.RealValue),
                ColumnType.Text => string.CompareOrdinal(left.TextValue ?? string.Empty, right.TextValue ?? string.Empty),
                ColumnType.Bool => left.BoolValue.CompareTo(right.BoolValue),
                _ => throw new StrataStorageException("ST5130", $"Unsupported column type for comparison: {left.Type}.")
            };
        }

        if (left.Type == ColumnType.Int && right.Type == ColumnType.Real)
        {
            return CompareIntAndDouble(left.IntValue, right.RealValue);
        }
        if (left.Type == ColumnType.Real && right.Type == ColumnType.Int)
        {
            return -CompareIntAndDouble(right.IntValue, left.RealValue);
        }

        throw new StrataStorageException(
            "ST5130",
            $"Cannot compare incompatible SQL types {left.Type} and {right.Type}.");
    }

    public static int CompareForOrder(
        DbValue left,
        DbValue right,
        SortDirection direction,
        SqlNullOrdering nullOrdering)
    {
        if (left.IsNull && right.IsNull)
        {
            return 0;
        }

        bool nullsFirst = nullOrdering switch
        {
            SqlNullOrdering.NullsFirst => true,
            SqlNullOrdering.NullsLast => false,
            _ => direction == SortDirection.Descending
        };

        if (left.IsNull)
        {
            return nullsFirst ? -1 : 1;
        }
        if (right.IsNull)
        {
            return nullsFirst ? 1 : -1;
        }

        int cmp = CompareNonNull(left, right);
        return direction == SortDirection.Descending ? -cmp : cmp;
    }

    public static int CompareRows(
        DbValue[] left,
        DbValue[] right,
        IReadOnlyList<WindowOrderKey> orderBy)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        ArgumentNullException.ThrowIfNull(orderBy);

        for (int i = 0; i < orderBy.Count; i++)
        {
            WindowOrderKey key = orderBy[i];
            if (key.ColumnIndex < 0 || key.ColumnIndex >= left.Length || key.ColumnIndex >= right.Length)
            {
                throw new StrataStorageException(
                    "ST5131",
                    $"ORDER BY column index {key.ColumnIndex} is out of bounds for row width.");
            }
            int cmp = CompareForOrder(left[key.ColumnIndex], right[key.ColumnIndex], key.Direction, key.NullOrdering);
            if (cmp != 0)
            {
                return cmp;
            }
        }
        return 0;
    }

    public static bool ArePeers(DbValue[] left, DbValue[] right, IReadOnlyList<WindowOrderKey> orderBy)
    {
        return CompareRows(left, right, orderBy) == 0;
    }

    public static string BuildPartitionSignature(DbValue[] row, IReadOnlyList<int> partitionColumns)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(partitionColumns);

        if (partitionColumns.Count == 0)
        {
            return "__ALL__";
        }

        StringBuilder sb = new();
        for (int i = 0; i < partitionColumns.Count; i++)
        {
            int col = partitionColumns[i];
            if (col < 0 || col >= row.Length)
            {
                throw new StrataStorageException(
                    "ST5131",
                    $"PARTITION BY column index {col} is out of bounds for row width {row.Length}.");
            }

            DbValue cell = row[col];
            if (i > 0)
            {
                sb.Append('|');
            }
            if (cell.IsNull)
            {
                sb.Append("N:").Append((int)cell.Type);
            }
            else
            {
                string display = cell.FormatDisplay();
                sb.Append("V:").Append((int)cell.Type).Append(':').Append(display.Length).Append(':').Append(display);
            }
        }
        return sb.ToString();
    }

    public static double ExtractNumericDouble(DbValue value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.IsNull)
        {
            throw new StrataStorageException("ST5132", "Cannot extract numeric value from SQL NULL.");
        }
        return value.Type switch
        {
            ColumnType.Int => value.IntValue,
            ColumnType.Real => value.RealValue,
            _ => throw new StrataStorageException("ST5132", $"RANGE numeric offset requires numeric ORDER BY column, got {value.Type}.")
        };
    }

    private static int CompareDoubles(double a, double b)
    {
        bool aNan = double.IsNaN(a);
        bool bNan = double.IsNaN(b);
        if (aNan && bNan) return 0;
        if (aNan) return 1;
        if (bNan) return -1;
        return a.CompareTo(b);
    }

    private static int CompareIntAndDouble(long intVal, double realVal)
    {
        if (double.IsNaN(realVal))
        {
            return -1;
        }
        if (double.IsPositiveInfinity(realVal))
        {
            return -1;
        }
        if (double.IsNegativeInfinity(realVal))
        {
            return 1;
        }
        if (realVal >= 9223372036854775808.0)
        {
            return -1;
        }
        if (realVal < -9223372036854775808.0)
        {
            return 1;
        }

        double truncated = System.Math.Truncate(realVal);
        long realInt = (long)truncated;
        int cmp = intVal.CompareTo(realInt);
        if (cmp != 0)
        {
            return cmp;
        }

        double frac = realVal - truncated;
        if (frac > 0.0) return -1;
        if (frac < 0.0) return 1;
        return 0;
    }
}

/// <summary>
/// Represents a single SQL window frame boundary (UNBOUNDED PRECEDING, n PRECEDING, CURRENT ROW,
/// n FOLLOWING, UNBOUNDED FOLLOWING) with parsing, ANSI SQL validation, and runtime resolution.
/// </summary>
public sealed class WindowFrameBoundary : IEquatable<WindowFrameBoundary>
{
    public WindowBoundaryKind Kind { get; }
    public double? NumericOffset { get; }

    private WindowFrameBoundary(WindowBoundaryKind kind, double? numericOffset)
    {
        Kind = kind;
        NumericOffset = numericOffset;
    }

    public bool HasOffset => NumericOffset.HasValue;

    public long? IntegerOffset
    {
        get
        {
            if (!NumericOffset.HasValue)
            {
                return null;
            }
            double val = NumericOffset.Value;
            if (val < 0.0 || val > long.MaxValue || System.Math.Truncate(val) != val)
            {
                return null;
            }
            return (long)val;
        }
    }

    public static WindowFrameBoundary UnboundedPreceding() => new(WindowBoundaryKind.UnboundedPreceding, null);

    public static WindowFrameBoundary CurrentRow() => new(WindowBoundaryKind.CurrentRow, null);

    public static WindowFrameBoundary UnboundedFollowing() => new(WindowBoundaryKind.UnboundedFollowing, null);

    public static WindowFrameBoundary Preceding(long countOffset)
    {
        if (countOffset < 0)
        {
            throw new StrataStorageException("ST5133", $"PRECEDING offset ({countOffset}) cannot be negative.");
        }
        return new(WindowBoundaryKind.Preceding, countOffset);
    }

    public static WindowFrameBoundary Following(long countOffset)
    {
        if (countOffset < 0)
        {
            throw new StrataStorageException("ST5133", $"FOLLOWING offset ({countOffset}) cannot be negative.");
        }
        return new(WindowBoundaryKind.Following, countOffset);
    }

    public static WindowFrameBoundary PrecedingValue(double valueOffset)
    {
        ValidateNumericOffset(valueOffset, "PRECEDING");
        return new(WindowBoundaryKind.Preceding, valueOffset);
    }

    public static WindowFrameBoundary FollowingValue(double valueOffset)
    {
        ValidateNumericOffset(valueOffset, "FOLLOWING");
        return new(WindowBoundaryKind.Following, valueOffset);
    }

    public static WindowFrameBoundary Parse(string boundaryClause)
    {
        if (string.IsNullOrWhiteSpace(boundaryClause))
        {
            throw new StrataStorageException("ST5134", "Window frame boundary clause cannot be empty.");
        }

        string[] tokens = boundaryClause.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length != 2)
        {
            throw new StrataStorageException("ST5134", $"Invalid window frame boundary clause: '{boundaryClause}'.");
        }

        string first = tokens[0].ToUpperInvariant();
        string second = tokens[1].ToUpperInvariant();

        if (first == "UNBOUNDED" && second == "PRECEDING")
        {
            return UnboundedPreceding();
        }
        if (first == "UNBOUNDED" && second == "FOLLOWING")
        {
            return UnboundedFollowing();
        }
        if (first == "CURRENT" && second == "ROW")
        {
            return CurrentRow();
        }

        if (!double.TryParse(tokens[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double offset))
        {
            throw new StrataStorageException("ST5134", $"Invalid offset '{tokens[0]}' in window boundary '{boundaryClause}'.");
        }

        return second switch
        {
            "PRECEDING" => PrecedingValue(offset),
            "FOLLOWING" => FollowingValue(offset),
            _ => throw new StrataStorageException("ST5134", $"Unknown boundary direction '{tokens[1]}' in '{boundaryClause}'.")
        };
    }

    public void ValidateForMode(WindowFrameMode mode, bool isStartBoundary, bool hasOrderBy, int orderByCount)
    {
        if (isStartBoundary && Kind == WindowBoundaryKind.UnboundedFollowing)
        {
            throw new StrataStorageException("ST5135", "Window frame start cannot be UNBOUNDED FOLLOWING.");
        }
        if (!isStartBoundary && Kind == WindowBoundaryKind.UnboundedPreceding)
        {
            throw new StrataStorageException("ST5135", "Window frame end cannot be UNBOUNDED PRECEDING.");
        }

        if (Kind is WindowBoundaryKind.Preceding or WindowBoundaryKind.Following)
        {
            if (mode is WindowFrameMode.Rows or WindowFrameMode.Groups)
            {
                if (!IntegerOffset.HasValue)
                {
                    throw new StrataStorageException(
                        "ST5135",
                        $"{mode} frame boundary '{ToSqlString()}' requires a non-negative integer offset.");
                }
            }
            else if (mode == WindowFrameMode.Range)
            {
                if (!hasOrderBy || orderByCount != 1)
                {
                    throw new StrataStorageException(
                        "ST5135",
                        $"RANGE with value offset '{ToSqlString()}' requires an ORDER BY clause with exactly one key.");
                }
            }
        }
    }

    public static void ValidateFramePair(
        WindowFrameMode mode,
        WindowFrameBoundary start,
        WindowFrameBoundary end,
        bool hasOrderBy,
        int orderByCount)
    {
        ArgumentNullException.ThrowIfNull(start);
        ArgumentNullException.ThrowIfNull(end);

        start.ValidateForMode(mode, isStartBoundary: true, hasOrderBy, orderByCount);
        end.ValidateForMode(mode, isStartBoundary: false, hasOrderBy, orderByCount);

        if (start.Kind == WindowBoundaryKind.CurrentRow && end.Kind == WindowBoundaryKind.Preceding)
        {
            throw new StrataStorageException("ST5135", "Frame start CURRENT ROW cannot precede frame end PRECEDING.");
        }
        if (start.Kind == WindowBoundaryKind.Following && end.Kind is WindowBoundaryKind.Preceding or WindowBoundaryKind.CurrentRow)
        {
            throw new StrataStorageException("ST5135", $"Frame start FOLLOWING cannot precede frame end {end.ToSqlString()}.");
        }
    }

    public string ToSqlString() => Kind switch
    {
        WindowBoundaryKind.UnboundedPreceding => "UNBOUNDED PRECEDING",
        WindowBoundaryKind.UnboundedFollowing => "UNBOUNDED FOLLOWING",
        WindowBoundaryKind.CurrentRow => "CURRENT ROW",
        WindowBoundaryKind.Preceding => $"{FormatOffset()} PRECEDING",
        WindowBoundaryKind.Following => $"{FormatOffset()} FOLLOWING",
        _ => Kind.ToString()
    };

    public bool Equals(WindowFrameBoundary? other)
    {
        if (other is null) return false;
        return Kind == other.Kind && Nullable.Equals(NumericOffset, other.NumericOffset);
    }

    public override bool Equals(object? obj) => obj is WindowFrameBoundary other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(Kind, NumericOffset);

    public override string ToString() => ToSqlString();

    private string FormatOffset()
    {
        if (!NumericOffset.HasValue)
        {
            return "0";
        }
        return NumericOffset.Value.ToString("G", CultureInfo.InvariantCulture);
    }

    private static void ValidateNumericOffset(double offset, string direction)
    {
        if (double.IsNaN(offset) || double.IsInfinity(offset) || offset < 0.0)
        {
            throw new StrataStorageException("ST5133", $"{direction} offset ({offset}) must be a finite non-negative value.");
        }
    }
}

public sealed record WindowFrameSpec(
    WindowFrameMode Mode,
    WindowFrameBoundary Start,
    WindowFrameBoundary End,
    WindowFrameExclusion Exclusion = WindowFrameExclusion.NoOthers)
{
    public static WindowFrameSpec DefaultWithOrderBy => new(
        WindowFrameMode.Range,
        WindowFrameBoundary.UnboundedPreceding(),
        WindowFrameBoundary.CurrentRow(),
        WindowFrameExclusion.NoOthers);

    public static WindowFrameSpec DefaultWithoutOrderBy => new(
        WindowFrameMode.Range,
        WindowFrameBoundary.UnboundedPreceding(),
        WindowFrameBoundary.UnboundedFollowing(),
        WindowFrameExclusion.NoOthers);

    public static WindowFrameSpec RowsUnboundedToCurrent => new(
        WindowFrameMode.Rows,
        WindowFrameBoundary.UnboundedPreceding(),
        WindowFrameBoundary.CurrentRow(),
        WindowFrameExclusion.NoOthers);

    public void Validate(bool hasOrderBy, int orderByCount)
    {
        WindowFrameBoundary.ValidateFramePair(Mode, Start, End, hasOrderBy, orderByCount);
    }

    public WindowFrameResolution ResolveFrame(
        IReadOnlyList<DbValue[]> partitionRows,
        int currentRowIndex,
        IReadOnlyList<WindowOrderKey> orderBy)
    {
        ArgumentNullException.ThrowIfNull(partitionRows);
        ArgumentNullException.ThrowIfNull(orderBy);

        if (currentRowIndex < 0 || currentRowIndex >= partitionRows.Count)
        {
            throw new StrataStorageException("ST5136", $"Current row index {currentRowIndex} is out of partition bounds [0..{partitionRows.Count - 1}].");
        }

        Validate(orderBy.Count > 0, orderBy.Count);

        IReadOnlyList<PeerGroupRange> peerGroups = ComputePeerGroups(partitionRows, orderBy);
        int currentGroupIdx = FindPeerGroupIndex(peerGroups, currentRowIndex);
        PeerGroupRange currentGroup = peerGroups[currentGroupIdx];

        (int startIdx, int endIdx) = Mode switch
        {
            WindowFrameMode.Rows => ResolveRowsBounds(partitionRows.Count, currentRowIndex),
            WindowFrameMode.Groups => ResolveGroupsBounds(peerGroups, currentGroupIdx),
            WindowFrameMode.Range => ResolveRangeBounds(partitionRows, currentRowIndex, orderBy, currentGroup),
            _ => throw new StrataStorageException("ST5136", $"Unsupported frame mode: {Mode}.")
        };

        if (startIdx > endIdx || startIdx >= partitionRows.Count || endIdx < 0)
        {
            return new WindowFrameResolution(0, -1, currentGroup.StartInclusive, currentGroup.EndInclusive, Array.Empty<int>());
        }

        List<int> included = ApplyExclusion(startIdx, endIdx, currentRowIndex, currentGroup);
        return new WindowFrameResolution(startIdx, endIdx, currentGroup.StartInclusive, currentGroup.EndInclusive, included);
    }

    internal static PeerGroupRange[] ComputePeerGroups(
        IReadOnlyList<DbValue[]> partitionRows,
        IReadOnlyList<WindowOrderKey> orderBy)
    {
        if (partitionRows.Count == 0)
        {
            return Array.Empty<PeerGroupRange>();
        }
        if (orderBy.Count == 0)
        {
            return new[] { new PeerGroupRange(0, partitionRows.Count - 1) };
        }

        List<PeerGroupRange> groups = new();
        int groupStart = 0;
        for (int i = 1; i < partitionRows.Count; i++)
        {
            if (!WindowValueComparer.ArePeers(partitionRows[i - 1], partitionRows[i], orderBy))
            {
                groups.Add(new PeerGroupRange(groupStart, i - 1));
                groupStart = i;
            }
        }
        groups.Add(new PeerGroupRange(groupStart, partitionRows.Count - 1));
        return groups.ToArray();
    }

    internal static int FindPeerGroupIndex(IReadOnlyList<PeerGroupRange> groups, int rowIndex)
    {
        int lo = 0;
        int hi = groups.Count - 1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) / 2);
            PeerGroupRange g = groups[mid];
            if (rowIndex < g.StartInclusive)
            {
                hi = mid - 1;
            }
            else if (rowIndex > g.EndInclusive)
            {
                lo = mid + 1;
            }
            else
            {
                return mid;
            }
        }
        throw new StrataStorageException("ST5136", $"Failed to locate peer group for row {rowIndex}.");
    }

    private (int Start, int End) ResolveRowsBounds(int rowCount, int currentIdx)
    {
        long rawStart = Start.Kind switch
        {
            WindowBoundaryKind.UnboundedPreceding => 0L,
            WindowBoundaryKind.Preceding => currentIdx - Start.IntegerOffset!.Value,
            WindowBoundaryKind.CurrentRow => currentIdx,
            WindowBoundaryKind.Following => currentIdx + Start.IntegerOffset!.Value,
            _ => 0L
        };

        long rawEnd = End.Kind switch
        {
            WindowBoundaryKind.UnboundedFollowing => rowCount - 1L,
            WindowBoundaryKind.Preceding => currentIdx - End.IntegerOffset!.Value,
            WindowBoundaryKind.CurrentRow => currentIdx,
            WindowBoundaryKind.Following => currentIdx + End.IntegerOffset!.Value,
            _ => rowCount - 1L
        };

        if (rawStart > rawEnd)
        {
            return (0, -1);
        }

        int clampedStart = (int)System.Math.Max(0L, rawStart);
        int clampedEnd = (int)System.Math.Min(rowCount - 1L, rawEnd);
        return clampedStart > clampedEnd ? (0, -1) : (clampedStart, clampedEnd);
    }

    private (int Start, int End) ResolveGroupsBounds(IReadOnlyList<PeerGroupRange> groups, int currentGroupIdx)
    {
        long rawStartGroup = Start.Kind switch
        {
            WindowBoundaryKind.UnboundedPreceding => 0L,
            WindowBoundaryKind.Preceding => currentGroupIdx - Start.IntegerOffset!.Value,
            WindowBoundaryKind.CurrentRow => currentGroupIdx,
            WindowBoundaryKind.Following => currentGroupIdx + Start.IntegerOffset!.Value,
            _ => 0L
        };

        long rawEndGroup = End.Kind switch
        {
            WindowBoundaryKind.UnboundedFollowing => groups.Count - 1L,
            WindowBoundaryKind.Preceding => currentGroupIdx - End.IntegerOffset!.Value,
            WindowBoundaryKind.CurrentRow => currentGroupIdx,
            WindowBoundaryKind.Following => currentGroupIdx + End.IntegerOffset!.Value,
            _ => groups.Count - 1L
        };

        if (rawStartGroup > rawEndGroup)
        {
            return (0, -1);
        }

        int clampedStartGroup = (int)System.Math.Max(0L, rawStartGroup);
        int clampedEndGroup = (int)System.Math.Min(groups.Count - 1L, rawEndGroup);
        if (clampedStartGroup > clampedEndGroup)
        {
            return (0, -1);
        }

        return (groups[clampedStartGroup].StartInclusive, groups[clampedEndGroup].EndInclusive);
    }

    private (int Start, int End) ResolveRangeBounds(
        IReadOnlyList<DbValue[]> partitionRows,
        int currentRowIndex,
        IReadOnlyList<WindowOrderKey> orderBy,
        PeerGroupRange currentGroup)
    {
        if (!Start.HasOffset && !End.HasOffset)
        {
            int startIdx = Start.Kind switch
            {
                WindowBoundaryKind.UnboundedPreceding => 0,
                WindowBoundaryKind.CurrentRow => currentGroup.StartInclusive,
                _ => 0
            };
            int endIdx = End.Kind switch
            {
                WindowBoundaryKind.UnboundedFollowing => partitionRows.Count - 1,
                WindowBoundaryKind.CurrentRow => currentGroup.EndInclusive,
                _ => partitionRows.Count - 1
            };
            return startIdx > endIdx ? (0, -1) : (startIdx, endIdx);
        }

        WindowOrderKey key = orderBy[0];
        DbValue currentCell = partitionRows[currentRowIndex][key.ColumnIndex];
        if (currentCell.IsNull)
        {
            return ResolveNullPeerRangeBounds(currentGroup);
        }

        double currentVal = WindowValueComparer.ExtractNumericDouble(currentCell);
        bool descending = key.Direction == SortDirection.Descending;

        int start = -1;
        int end = -1;
        for (int i = 0; i < partitionRows.Count; i++)
        {
            DbValue candidateCell = partitionRows[i][key.ColumnIndex];
            if (candidateCell.IsNull)
            {
                continue;
            }
            double candidateVal = WindowValueComparer.ExtractNumericDouble(candidateCell);
            if (IsInNumericRange(candidateVal, currentVal, descending))
            {
                if (start < 0)
                {
                    start = i;
                }
                end = i;
            }
        }

        return start < 0 ? (0, -1) : (start, end);
    }

    private (int Start, int End) ResolveNullPeerRangeBounds(PeerGroupRange currentGroup)
    {
        bool startCoversCurrent = Start.Kind is WindowBoundaryKind.UnboundedPreceding or WindowBoundaryKind.Preceding or WindowBoundaryKind.CurrentRow;
        bool endCoversCurrent = End.Kind is WindowBoundaryKind.CurrentRow or WindowBoundaryKind.Following or WindowBoundaryKind.UnboundedFollowing;
        if (!startCoversCurrent || !endCoversCurrent)
        {
            return (0, -1);
        }
        return (currentGroup.StartInclusive, currentGroup.EndInclusive);
    }

    private bool IsInNumericRange(double candidateVal, double currentVal, bool descending)
    {
        bool passesStart = Start.Kind switch
        {
            WindowBoundaryKind.UnboundedPreceding => true,
            WindowBoundaryKind.CurrentRow => descending ? candidateVal <= currentVal : candidateVal >= currentVal,
            WindowBoundaryKind.Preceding => descending
                ? candidateVal <= currentVal + Start.NumericOffset!.Value
                : candidateVal >= currentVal - Start.NumericOffset!.Value,
            WindowBoundaryKind.Following => descending
                ? candidateVal <= currentVal - Start.NumericOffset!.Value
                : candidateVal >= currentVal + Start.NumericOffset!.Value,
            _ => false
        };

        if (!passesStart)
        {
            return false;
        }

        return End.Kind switch
        {
            WindowBoundaryKind.UnboundedFollowing => true,
            WindowBoundaryKind.CurrentRow => descending ? candidateVal >= currentVal : candidateVal <= currentVal,
            WindowBoundaryKind.Preceding => descending
                ? candidateVal >= currentVal + End.NumericOffset!.Value
                : candidateVal <= currentVal - End.NumericOffset!.Value,
            WindowBoundaryKind.Following => descending
                ? candidateVal >= currentVal - End.NumericOffset!.Value
                : candidateVal <= currentVal + End.NumericOffset!.Value,
            _ => false
        };
    }

    private List<int> ApplyExclusion(
        int startIdx,
        int endIdx,
        int currentRowIndex,
        PeerGroupRange currentGroup)
    {
        List<int> indices = new(System.Math.Max(0, endIdx - startIdx + 1));
        for (int i = startIdx; i <= endIdx; i++)
        {
            bool exclude = Exclusion switch
            {
                WindowFrameExclusion.NoOthers => false,
                WindowFrameExclusion.CurrentRow => i == currentRowIndex,
                WindowFrameExclusion.Group => i >= currentGroup.StartInclusive && i <= currentGroup.EndInclusive,
                WindowFrameExclusion.Ties => i >= currentGroup.StartInclusive && i <= currentGroup.EndInclusive && i != currentRowIndex,
                _ => false
            };
            if (!exclude)
            {
                indices.Add(i);
            }
        }
        return indices;
    }
}
