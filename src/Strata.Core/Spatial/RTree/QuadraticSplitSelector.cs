using System;
using System.Collections.Generic;

namespace Strata.Core.Spatial.RTree
{
    public sealed record QuadraticSplitResult(
        IReadOnlyList<RTreeEntry> GroupA,
        IReadOnlyList<RTreeEntry> GroupB,
        RTreeMbr BoundsA,
        RTreeMbr BoundsB,
        int SeedAIndex,
        int SeedBIndex)
    {
        public double OverlapArea => BoundsA.IntersectionArea(BoundsB);
        public double CombinedArea => BoundsA.Area + BoundsB.Area;
        public double CombinedMargin => BoundsA.Margin + BoundsB.Margin;
    }

    public sealed class QuadraticSplitSelector
    {
        public QuadraticSplitResult Split(IReadOnlyList<RTreeEntry> entries, int minEntries)
        {
            ArgumentNullException.ThrowIfNull(entries);
            if (entries.Count < 2)
            {
                throw new ArgumentException("At least 2 entries are required to perform a split.", nameof(entries));
            }
            if (minEntries < 1 || minEntries > entries.Count / 2)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(minEntries),
                    $"minEntries must be between 1 and {entries.Count / 2} for {entries.Count} entries.");
            }

            for (int i = 0; i < entries.Count; i++)
            {
                entries[i].Bounds.Validate();
            }

            (int seedA, int seedB) = SelectSeeds(entries);
            bool[] assigned = new bool[entries.Count];
            assigned[seedA] = true;
            assigned[seedB] = true;

            List<RTreeEntry> groupA = new(entries.Count) { entries[seedA] };
            List<RTreeEntry> groupB = new(entries.Count) { entries[seedB] };
            RTreeMbr boundsA = entries[seedA].Bounds;
            RTreeMbr boundsB = entries[seedB].Bounds;
            int remaining = entries.Count - 2;

            while (remaining > 0)
            {
                if (groupA.Count + remaining == minEntries)
                {
                    AssignRemaining(entries, assigned, groupA, ref boundsA);
                    break;
                }
                if (groupB.Count + remaining == minEntries)
                {
                    AssignRemaining(entries, assigned, groupB, ref boundsB);
                    break;
                }

                int nextIndex = PickNext(entries, assigned, boundsA, boundsB);
                assigned[nextIndex] = true;
                remaining--;

                RTreeEntry candidate = entries[nextIndex];
                if (ShouldAssignToGroupA(candidate.Bounds, boundsA, boundsB, groupA.Count, groupB.Count))
                {
                    groupA.Add(candidate);
                    boundsA = boundsA.Union(candidate.Bounds);
                }
                else
                {
                    groupB.Add(candidate);
                    boundsB = boundsB.Union(candidate.Bounds);
                }
            }

            return new QuadraticSplitResult(groupA, groupB, boundsA, boundsB, seedA, seedB);
        }

        public (int SeedA, int SeedB) SelectSeeds(IReadOnlyList<RTreeEntry> entries)
        {
            ArgumentNullException.ThrowIfNull(entries);
            if (entries.Count < 2)
            {
                throw new ArgumentException("At least 2 entries are required to select split seeds.", nameof(entries));
            }

            int bestA = 0;
            int bestB = 1;
            double maxWaste = double.NegativeInfinity;

            for (int i = 0; i < entries.Count - 1; i++)
            {
                RTreeMbr first = entries[i].Bounds;
                double firstArea = first.Area;
                for (int j = i + 1; j < entries.Count; j++)
                {
                    RTreeMbr second = entries[j].Bounds;
                    RTreeMbr combined = first.Union(second);
                    double waste = combined.Area - firstArea - second.Area;

                    if (waste > maxWaste)
                    {
                        maxWaste = waste;
                        bestA = i;
                        bestB = j;
                    }
                    else if (Math.Abs(waste - maxWaste) <= 1e-12)
                    {
                        double currentBestCombined = entries[bestA].Bounds.Union(entries[bestB].Bounds).Area;
                        if (combined.Area > currentBestCombined)
                        {
                            bestA = i;
                            bestB = j;
                        }
                    }
                }
            }

            return (bestA, bestB);
        }

        public int PickNext(
            IReadOnlyList<RTreeEntry> entries,
            bool[] assigned,
            RTreeMbr boundsA,
            RTreeMbr boundsB)
        {
            ArgumentNullException.ThrowIfNull(entries);
            ArgumentNullException.ThrowIfNull(assigned);
            if (assigned.Length != entries.Count)
            {
                throw new ArgumentException("Assigned flag array length must match entry count.", nameof(assigned));
            }

            int bestIndex = -1;
            double maxPreference = double.NegativeInfinity;

            for (int i = 0; i < entries.Count; i++)
            {
                if (assigned[i])
                {
                    continue;
                }

                double dA = boundsA.EnlargementNeeded(entries[i].Bounds);
                double dB = boundsB.EnlargementNeeded(entries[i].Bounds);
                double preference = Math.Abs(dA - dB);

                if (preference > maxPreference || bestIndex == -1)
                {
                    maxPreference = preference;
                    bestIndex = i;
                }
            }

            if (bestIndex == -1)
            {
                throw new InvalidOperationException("No unassigned entries remain to pick.");
            }

            return bestIndex;
        }

        public double ComputeSplitWaste(RTreeMbr a, RTreeMbr b)
        {
            a.Validate();
            b.Validate();
            return a.Union(b).Area - a.Area - b.Area;
        }

        public RTreeNode ApplySplitToAllocator(RTreeNodeAllocator allocator, int nodeId)
        {
            ArgumentNullException.ThrowIfNull(allocator);
            RTreeNode original = allocator.GetNode(nodeId);
            if (original.Count < 2)
            {
                throw new InvalidOperationException($"Node {nodeId} has fewer than 2 entries and cannot be split.");
            }

            QuadraticSplitResult result = Split(original.Entries, allocator.MinEntries);
            allocator.ReplaceEntries(nodeId, result.GroupA);

            RTreeNode sibling = allocator.AllocateNode(original.IsLeaf, original.Level);
            allocator.ReplaceEntries(sibling.NodeId, result.GroupB);
            return sibling;
        }

        private static bool ShouldAssignToGroupA(
            RTreeMbr entryBounds,
            RTreeMbr boundsA,
            RTreeMbr boundsB,
            int countA,
            int countB)
        {
            double enlargeA = boundsA.EnlargementNeeded(entryBounds);
            double enlargeB = boundsB.EnlargementNeeded(entryBounds);

            if (Math.Abs(enlargeA - enlargeB) > 1e-12)
            {
                return enlargeA < enlargeB;
            }

            double areaA = boundsA.Area;
            double areaB = boundsB.Area;
            if (Math.Abs(areaA - areaB) > 1e-12)
            {
                return areaA < areaB;
            }

            return countA <= countB;
        }

        private static void AssignRemaining(
            IReadOnlyList<RTreeEntry> entries,
            bool[] assigned,
            List<RTreeEntry> target,
            ref RTreeMbr bounds)
        {
            for (int i = 0; i < entries.Count; i++)
            {
                if (!assigned[i])
                {
                    assigned[i] = true;
                    target.Add(entries[i]);
                    bounds = bounds.Union(entries[i].Bounds);
                }
            }
        }
    }
}
