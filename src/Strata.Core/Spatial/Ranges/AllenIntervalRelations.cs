using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Spatial.Ranges;

public enum AllenRelation
{
    Precedes = 0,
    Meets = 1,
    Overlaps = 2,
    FinishedBy = 3,
    Contains = 4,
    Starts = 5,
    Equals = 6,
    StartedBy = 7,
    During = 8,
    Finishes = 9,
    OverlappedBy = 10,
    MetBy = 11,
    PrecededBy = 12
}

public sealed record TemporalRange
{
    public TemporalRange(long start, long end)
    {
        if (end <= start)
        {
            throw new ArgumentException($"TemporalRange end ({end}) must be strictly greater than start ({start}).");
        }

        Start = start;
        End = end;
    }

    public long Start { get; }
    public long End { get; }
    public long Duration => End - Start;

    public bool Contains(long instant) => instant >= Start && instant < End;

    public bool Overlaps(TemporalRange other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return Start < other.End && End > other.Start;
    }

    public override string ToString() => $"[{Start}, {End})";
}

public static class AllenIntervalRelations
{
    private const int RelationCount = 13;
    private static readonly Lazy<int[,]> CompositionTable = new(BuildCompositionTable);

    public static AllenRelation Classify(TemporalRange a, TemporalRange b)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);

        if (a.End < b.Start)
        {
            return AllenRelation.Precedes;
        }

        if (a.End == b.Start)
        {
            return AllenRelation.Meets;
        }

        if (b.End < a.Start)
        {
            return AllenRelation.PrecededBy;
        }

        if (b.End == a.Start)
        {
            return AllenRelation.MetBy;
        }

        if (a.Start == b.Start && a.End == b.End)
        {
            return AllenRelation.Equals;
        }

        if (a.Start == b.Start)
        {
            return a.End < b.End ? AllenRelation.Starts : AllenRelation.StartedBy;
        }

        if (a.End == b.End)
        {
            return a.Start > b.Start ? AllenRelation.Finishes : AllenRelation.FinishedBy;
        }

        if (a.Start < b.Start && a.End > b.End)
        {
            return AllenRelation.Contains;
        }

        if (a.Start > b.Start && a.End < b.End)
        {
            return AllenRelation.During;
        }

        return a.Start < b.Start ? AllenRelation.Overlaps : AllenRelation.OverlappedBy;
    }

    public static AllenRelation Inverse(AllenRelation relation)
    {
        return relation switch
        {
            AllenRelation.Precedes => AllenRelation.PrecededBy,
            AllenRelation.Meets => AllenRelation.MetBy,
            AllenRelation.Overlaps => AllenRelation.OverlappedBy,
            AllenRelation.FinishedBy => AllenRelation.Finishes,
            AllenRelation.Contains => AllenRelation.During,
            AllenRelation.Starts => AllenRelation.StartedBy,
            AllenRelation.Equals => AllenRelation.Equals,
            AllenRelation.StartedBy => AllenRelation.Starts,
            AllenRelation.During => AllenRelation.Contains,
            AllenRelation.Finishes => AllenRelation.FinishedBy,
            AllenRelation.OverlappedBy => AllenRelation.Overlaps,
            AllenRelation.MetBy => AllenRelation.Meets,
            AllenRelation.PrecededBy => AllenRelation.Precedes,
            _ => throw new ArgumentOutOfRangeException(nameof(relation), relation, "Unknown Allen relation.")
        };
    }

    public static bool IsDisjoint(AllenRelation relation) =>
        relation is AllenRelation.Precedes or AllenRelation.PrecededBy;

    public static bool IsAdjacent(AllenRelation relation) =>
        relation is AllenRelation.Meets or AllenRelation.MetBy;

    public static bool IsIntersecting(AllenRelation relation) =>
        !IsDisjoint(relation) && !IsAdjacent(relation);

    public static bool IsContainment(AllenRelation relation) =>
        relation is AllenRelation.Contains
            or AllenRelation.During
            or AllenRelation.Starts
            or AllenRelation.StartedBy
            or AllenRelation.Finishes
            or AllenRelation.FinishedBy
            or AllenRelation.Equals;

    public static bool Matches(TemporalRange a, TemporalRange b, AllenRelation expected) =>
        Classify(a, b) == expected;

    public static TemporalRange? Intersect(TemporalRange a, TemporalRange b)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);

        long start = Math.Max(a.Start, b.Start);
        long end = Math.Min(a.End, b.End);
        return start < end ? new TemporalRange(start, end) : null;
    }

    public static TemporalRange? MergeIfConnected(TemporalRange a, TemporalRange b, bool allowAdjacent = true)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);

        AllenRelation rel = Classify(a, b);
        if (IsDisjoint(rel) || (!allowAdjacent && IsAdjacent(rel)))
        {
            return null;
        }

        return new TemporalRange(Math.Min(a.Start, b.Start), Math.Max(a.End, b.End));
    }

    public static long GapBetween(TemporalRange a, TemporalRange b)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);

        if (a.End < b.Start)
        {
            return b.Start - a.End;
        }

        if (b.End < a.Start)
        {
            return a.Start - b.End;
        }

        return 0;
    }

    public static IReadOnlyList<TemporalRange> Coalesce(IEnumerable<TemporalRange> ranges, bool mergeAdjacent = true)
    {
        ArgumentNullException.ThrowIfNull(ranges);

        var sorted = ranges.OrderBy(r => r.Start).ThenBy(r => r.End).ToList();
        var merged = new List<TemporalRange>();
        foreach (TemporalRange current in sorted)
        {
            if (merged.Count == 0)
            {
                merged.Add(current);
                continue;
            }

            TemporalRange last = merged[^1];
            bool canMerge = mergeAdjacent ? current.Start <= last.End : current.Start < last.End;
            if (canMerge)
            {
                merged[^1] = new TemporalRange(last.Start, Math.Max(last.End, current.End));
            }
            else
            {
                merged.Add(current);
            }
        }

        return merged;
    }

    public static IReadOnlyList<TemporalRange> Subtract(TemporalRange target, IEnumerable<TemporalRange> exclusions)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(exclusions);

        var merged = Coalesce(exclusions, mergeAdjacent: true);
        var result = new List<TemporalRange>();
        long cursor = target.Start;

        foreach (TemporalRange excluded in merged)
        {
            if (excluded.End <= cursor)
            {
                continue;
            }

            if (excluded.Start >= target.End)
            {
                break;
            }

            if (excluded.Start > cursor)
            {
                result.Add(new TemporalRange(cursor, Math.Min(excluded.Start, target.End)));
            }

            cursor = Math.Max(cursor, excluded.End);
            if (cursor >= target.End)
            {
                break;
            }
        }

        if (cursor < target.End)
        {
            result.Add(new TemporalRange(cursor, target.End));
        }

        return result;
    }

    public static IReadOnlyList<TemporalRange> FilterByRelation(
        TemporalRange reference,
        IEnumerable<TemporalRange> candidates,
        AllenRelation relation)
    {
        ArgumentNullException.ThrowIfNull(reference);
        ArgumentNullException.ThrowIfNull(candidates);

        return candidates.Where(candidate => Classify(reference, candidate) == relation).ToList();
    }

    public static IReadOnlyList<AllenRelation> Compose(AllenRelation first, AllenRelation second)
    {
        int mask = CompositionTable.Value[(int)first, (int)second];
        var relations = new List<AllenRelation>();
        for (int i = 0; i < RelationCount; i++)
        {
            if ((mask & (1 << i)) != 0)
            {
                relations.Add((AllenRelation)i);
            }
        }

        return relations;
    }

    private static int[,] BuildCompositionTable()
    {
        var table = new int[RelationCount, RelationCount];
        var anchor = new TemporalRange(4, 9);
        var sampleRanges = new List<TemporalRange>();
        for (int start = 0; start < 14; start++)
        {
            for (int end = start + 1; end <= 14; end++)
            {
                sampleRanges.Add(new TemporalRange(start, end));
            }
        }

        foreach (TemporalRange middle in sampleRanges)
        {
            int r1 = (int)Classify(anchor, middle);
            foreach (TemporalRange target in sampleRanges)
            {
                int r2 = (int)Classify(middle, target);
                int r3 = (int)Classify(anchor, target);
                table[r1, r2] |= 1 << r3;
            }
        }

        return table;
    }
}
