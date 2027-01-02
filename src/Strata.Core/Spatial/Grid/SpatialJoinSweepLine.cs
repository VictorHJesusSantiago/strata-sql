using System;
using System.Collections.Generic;

namespace Strata.Core.Spatial.Grid;

public readonly record struct SpatialEnvelope(long Id, double MinX, double MinY, double MaxX, double MaxY)
{
    public double Width => MaxX - MinX;
    public double Height => MaxY - MinY;
    public double Area => Width * Height;

    public bool IsValid =>
        !double.IsNaN(MinX) && !double.IsNaN(MinY) &&
        !double.IsNaN(MaxX) && !double.IsNaN(MaxY) &&
        MinX <= MaxX && MinY <= MaxY;

    public bool Intersects(SpatialEnvelope other, double tolerance = 0.0) =>
        MinX <= other.MaxX + tolerance && MaxX + tolerance >= other.MinX &&
        MinY <= other.MaxY + tolerance && MaxY + tolerance >= other.MinY;

    public bool Contains(SpatialEnvelope other) =>
        other.MinX >= MinX && other.MaxX <= MaxX &&
        other.MinY >= MinY && other.MaxY <= MaxY;

    public double ComputeIntersectionArea(SpatialEnvelope other)
    {
        double overlapX = Math.Min(MaxX, other.MaxX) - Math.Max(MinX, other.MinX);
        if (overlapX <= 0.0)
        {
            return 0.0;
        }

        double overlapY = Math.Min(MaxY, other.MaxY) - Math.Max(MinY, other.MinY);
        if (overlapY <= 0.0)
        {
            return 0.0;
        }

        return overlapX * overlapY;
    }

    public double ComputeMinDistance(SpatialEnvelope other)
    {
        double dx = 0.0;
        if (MaxX < other.MinX)
        {
            dx = other.MinX - MaxX;
        }
        else if (other.MaxX < MinX)
        {
            dx = MinX - other.MaxX;
        }

        double dy = 0.0;
        if (MaxY < other.MinY)
        {
            dy = other.MinY - MaxY;
        }
        else if (other.MaxY < MinY)
        {
            dy = MinY - other.MaxY;
        }

        return Math.Sqrt(dx * dx + dy * dy);
    }
}

public readonly record struct SpatialJoinPair(long LeftId, long RightId, double IntersectionArea);

public sealed class SpatialJoinSweepLine
{
    public List<SpatialJoinPair> SelfJoin(IReadOnlyList<SpatialEnvelope> envelopes, double tolerance = 0.0)
    {
        ArgumentNullException.ThrowIfNull(envelopes);
        ValidateNonNegative(tolerance, nameof(tolerance));

        var results = new List<SpatialJoinPair>();
        if (envelopes.Count < 2)
        {
            return results;
        }

        SpatialEnvelope[] sorted = SortAndValidate(envelopes, nameof(envelopes));
        var active = new List<SpatialEnvelope>();

        for (int i = 0; i < sorted.Length; i++)
        {
            SpatialEnvelope current = sorted[i];
            double cutoff = current.MinX - tolerance;
            PruneActive(active, cutoff);

            for (int j = 0; j < active.Count; j++)
            {
                SpatialEnvelope candidate = active[j];
                if (candidate.Intersects(current, tolerance))
                {
                    long firstId = candidate.Id <= current.Id ? candidate.Id : current.Id;
                    long secondId = candidate.Id <= current.Id ? current.Id : candidate.Id;
                    double area = candidate.ComputeIntersectionArea(current);
                    results.Add(new SpatialJoinPair(firstId, secondId, area));
                }
            }

            active.Add(current);
        }

        return results;
    }

    public List<SpatialJoinPair> Join(
        IReadOnlyList<SpatialEnvelope> left,
        IReadOnlyList<SpatialEnvelope> right,
        double tolerance = 0.0)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        ValidateNonNegative(tolerance, nameof(tolerance));

        var results = new List<SpatialJoinPair>();
        if (left.Count == 0 || right.Count == 0)
        {
            return results;
        }

        SpatialEnvelope[] sortedLeft = SortAndValidate(left, nameof(left));
        SpatialEnvelope[] sortedRight = SortAndValidate(right, nameof(right));
        var activeLeft = new List<SpatialEnvelope>();
        var activeRight = new List<SpatialEnvelope>();

        int li = 0;
        int ri = 0;

        while (li < sortedLeft.Length && ri < sortedRight.Length)
        {
            if (sortedLeft[li].MinX <= sortedRight[ri].MinX)
            {
                SpatialEnvelope current = sortedLeft[li++];
                PruneActive(activeRight, current.MinX - tolerance);

                for (int j = 0; j < activeRight.Count; j++)
                {
                    SpatialEnvelope candidate = activeRight[j];
                    if (current.Intersects(candidate, tolerance))
                    {
                        results.Add(new SpatialJoinPair(current.Id, candidate.Id, current.ComputeIntersectionArea(candidate)));
                    }
                }

                activeLeft.Add(current);
            }
            else
            {
                SpatialEnvelope current = sortedRight[ri++];
                PruneActive(activeLeft, current.MinX - tolerance);

                for (int j = 0; j < activeLeft.Count; j++)
                {
                    SpatialEnvelope candidate = activeLeft[j];
                    if (candidate.Intersects(current, tolerance))
                    {
                        results.Add(new SpatialJoinPair(candidate.Id, current.Id, candidate.ComputeIntersectionArea(current)));
                    }
                }

                activeRight.Add(current);
            }
        }

        while (li < sortedLeft.Length)
        {
            SpatialEnvelope current = sortedLeft[li++];
            PruneActive(activeRight, current.MinX - tolerance);
            for (int j = 0; j < activeRight.Count; j++)
            {
                SpatialEnvelope candidate = activeRight[j];
                if (current.Intersects(candidate, tolerance))
                {
                    results.Add(new SpatialJoinPair(current.Id, candidate.Id, current.ComputeIntersectionArea(candidate)));
                }
            }
        }

        while (ri < sortedRight.Length)
        {
            SpatialEnvelope current = sortedRight[ri++];
            PruneActive(activeLeft, current.MinX - tolerance);
            for (int j = 0; j < activeLeft.Count; j++)
            {
                SpatialEnvelope candidate = activeLeft[j];
                if (candidate.Intersects(current, tolerance))
                {
                    results.Add(new SpatialJoinPair(candidate.Id, current.Id, candidate.ComputeIntersectionArea(current)));
                }
            }
        }

        return results;
    }

    public List<(long ContainerId, long TargetId)> FindContainingPairs(
        IReadOnlyList<SpatialEnvelope> containers,
        IReadOnlyList<SpatialEnvelope> targets)
    {
        ArgumentNullException.ThrowIfNull(containers);
        ArgumentNullException.ThrowIfNull(targets);

        var results = new List<(long ContainerId, long TargetId)>();
        if (containers.Count == 0 || targets.Count == 0)
        {
            return results;
        }

        SpatialEnvelope[] sortedContainers = SortAndValidate(containers, nameof(containers));
        SpatialEnvelope[] sortedTargets = SortAndValidate(targets, nameof(targets));
        var activeContainers = new List<SpatialEnvelope>();
        int ci = 0;

        for (int ti = 0; ti < sortedTargets.Length; ti++)
        {
            SpatialEnvelope target = sortedTargets[ti];
            while (ci < sortedContainers.Length && sortedContainers[ci].MinX <= target.MinX)
            {
                activeContainers.Add(sortedContainers[ci++]);
            }

            PruneActive(activeContainers, target.MaxX);

            for (int j = 0; j < activeContainers.Count; j++)
            {
                SpatialEnvelope container = activeContainers[j];
                if (container.Contains(target))
                {
                    results.Add((container.Id, target.Id));
                }
            }
        }

        return results;
    }

    public List<(long LeftId, long RightId, double MinDistance)> FindWithinDistance(
        IReadOnlyList<SpatialEnvelope> left,
        IReadOnlyList<SpatialEnvelope> right,
        double maxDistance)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        ValidateNonNegative(maxDistance, nameof(maxDistance));

        var results = new List<(long LeftId, long RightId, double MinDistance)>();
        if (left.Count == 0 || right.Count == 0)
        {
            return results;
        }

        List<SpatialJoinPair> candidates = Join(left, right, maxDistance);
        var leftLookup = BuildLookup(left);
        var rightLookup = BuildLookup(right);

        for (int i = 0; i < candidates.Count; i++)
        {
            SpatialJoinPair pair = candidates[i];
            SpatialEnvelope l = leftLookup[pair.LeftId];
            SpatialEnvelope r = rightLookup[pair.RightId];
            double distance = l.ComputeMinDistance(r);
            if (distance <= maxDistance)
            {
                results.Add((pair.LeftId, pair.RightId, distance));
            }
        }

        return results;
    }

    public long CountOverlaps(
        IReadOnlyList<SpatialEnvelope> left,
        IReadOnlyList<SpatialEnvelope> right,
        double tolerance = 0.0)
    {
        return Join(left, right, tolerance).Count;
    }

    private static SpatialEnvelope[] SortAndValidate(IReadOnlyList<SpatialEnvelope> envelopes, string paramName)
    {
        var copy = new SpatialEnvelope[envelopes.Count];
        for (int i = 0; i < envelopes.Count; i++)
        {
            SpatialEnvelope env = envelopes[i];
            if (!env.IsValid)
            {
                throw new ArgumentException($"Envelope with id {env.Id} has invalid bounds.", paramName);
            }

            copy[i] = env;
        }

        Array.Sort(copy, static (a, b) =>
        {
            int cmp = a.MinX.CompareTo(b.MinX);
            if (cmp != 0)
            {
                return cmp;
            }

            cmp = a.MinY.CompareTo(b.MinY);
            return cmp != 0 ? cmp : a.Id.CompareTo(b.Id);
        });

        return copy;
    }

    private static void PruneActive(List<SpatialEnvelope> active, double minRequiredMaxX)
    {
        int write = 0;
        for (int i = 0; i < active.Count; i++)
        {
            if (active[i].MaxX >= minRequiredMaxX)
            {
                active[write++] = active[i];
            }
        }

        if (write < active.Count)
        {
            active.RemoveRange(write, active.Count - write);
        }
    }

    private static Dictionary<long, SpatialEnvelope> BuildLookup(IReadOnlyList<SpatialEnvelope> envelopes)
    {
        var map = new Dictionary<long, SpatialEnvelope>(envelopes.Count);
        for (int i = 0; i < envelopes.Count; i++)
        {
            map[envelopes[i].Id] = envelopes[i];
        }

        return map;
    }

    private static void ValidateNonNegative(double value, string paramName)
    {
        if (double.IsNaN(value) || value < 0.0)
        {
            throw new ArgumentOutOfRangeException(paramName, value, "Value must be non-negative.");
        }
    }
}
