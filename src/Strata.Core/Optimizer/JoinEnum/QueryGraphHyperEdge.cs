using System;
using System.Numerics;

namespace Strata.Core.Optimizer.JoinEnum
{
    public enum HyperEdgeJoinKind
    {
        Inner,
        LeftOuter,
        RightOuter,
        FullOuter,
        Semi,
        Anti,
        Cross
    }

    public sealed class QueryGraphHyperEdge : IEquatable<QueryGraphHyperEdge>
    {
        public string PredicateId { get; }
        public ulong LeftMask { get; }
        public ulong RightMask { get; }
        public HyperEdgeJoinKind Kind { get; }
        public double Selectivity { get; }
        public bool IsAssociative { get; }
        public bool IsCommutative { get; }
        public ulong CombinedMask => LeftMask | RightMask;
        public int RelationCount => BitOperations.PopCount(CombinedMask);
        public bool IsSimpleEdge =>
            BitOperations.PopCount(LeftMask) == 1 && BitOperations.PopCount(RightMask) == 1;

        public QueryGraphHyperEdge(
            string predicateId,
            ulong leftMask,
            ulong rightMask,
            double selectivity,
            HyperEdgeJoinKind kind = HyperEdgeJoinKind.Inner,
            bool? isAssociative = null,
            bool? isCommutative = null)
        {
            if (string.IsNullOrWhiteSpace(predicateId))
            {
                throw new ArgumentException("Predicate identifier must be non-empty.", nameof(predicateId));
            }
            if (leftMask == 0UL)
            {
                throw new ArgumentOutOfRangeException(nameof(leftMask), "Left mask must reference at least one relation.");
            }
            if (rightMask == 0UL)
            {
                throw new ArgumentOutOfRangeException(nameof(rightMask), "Right mask must reference at least one relation.");
            }
            if ((leftMask & rightMask) != 0UL)
            {
                throw new ArgumentException("Left and right hyperedge masks must be disjoint.");
            }
            if (double.IsNaN(selectivity) || double.IsInfinity(selectivity) || selectivity < 0.0 || selectivity > 1.0)
            {
                throw new ArgumentOutOfRangeException(nameof(selectivity), "Selectivity must be a finite value in [0.0, 1.0].");
            }

            PredicateId = predicateId;
            LeftMask = leftMask;
            RightMask = rightMask;
            Kind = kind;
            Selectivity = selectivity;
            IsCommutative = isCommutative ?? DefaultCommutative(kind);
            IsAssociative = isAssociative ?? DefaultAssociative(kind);
        }

        public static QueryGraphHyperEdge CreateSimple(
            string predicateId,
            int leftRelationIndex,
            int rightRelationIndex,
            double selectivity,
            HyperEdgeJoinKind kind = HyperEdgeJoinKind.Inner)
        {
            ValidateRelationIndex(leftRelationIndex, nameof(leftRelationIndex));
            ValidateRelationIndex(rightRelationIndex, nameof(rightRelationIndex));
            if (leftRelationIndex == rightRelationIndex)
            {
                throw new ArgumentException("Simple edge endpoints must refer to distinct relations.");
            }

            return new QueryGraphHyperEdge(
                predicateId,
                1UL << leftRelationIndex,
                1UL << rightRelationIndex,
                selectivity,
                kind);
        }

        public static bool AreDisjoint(ulong left, ulong right) => (left & right) == 0UL;

        public bool IsSatisfiedBy(ulong leftSet, ulong rightSet)
        {
            if (leftSet == 0UL || rightSet == 0UL || (leftSet & rightSet) != 0UL)
            {
                return false;
            }

            bool forward = (LeftMask & leftSet) == LeftMask && (RightMask & rightSet) == RightMask;
            if (forward)
            {
                return true;
            }

            if (!IsCommutative)
            {
                return false;
            }

            return (LeftMask & rightSet) == LeftMask && (RightMask & leftSet) == RightMask;
        }

        public bool Overlaps(ulong subset) => (CombinedMask & subset) != 0UL;

        public bool IsContainedIn(ulong subset) => (CombinedMask & subset) == CombinedMask;

        public bool Connects(ulong leftSet, ulong rightSet)
        {
            if ((leftSet & rightSet) != 0UL)
            {
                return false;
            }
            return IsSatisfiedBy(leftSet, rightSet);
        }

        public ulong GetNeighborMask(ulong subset)
        {
            bool touchesLeft = (LeftMask & subset) != 0UL;
            bool touchesRight = (RightMask & subset) != 0UL;
            if (touchesLeft && !touchesRight)
            {
                return RightMask & ~subset;
            }
            if (touchesRight && !touchesLeft)
            {
                return LeftMask & ~subset;
            }
            return 0UL;
        }

        public QueryGraphHyperEdge Flip()
        {
            HyperEdgeJoinKind flippedKind = Kind switch
            {
                HyperEdgeJoinKind.Inner => HyperEdgeJoinKind.Inner,
                HyperEdgeJoinKind.FullOuter => HyperEdgeJoinKind.FullOuter,
                HyperEdgeJoinKind.Cross => HyperEdgeJoinKind.Cross,
                HyperEdgeJoinKind.LeftOuter => HyperEdgeJoinKind.RightOuter,
                HyperEdgeJoinKind.RightOuter => HyperEdgeJoinKind.LeftOuter,
                _ => throw new InvalidOperationException($"Join kind '{Kind}' cannot be flipped.")
            };

            return new QueryGraphHyperEdge(
                PredicateId,
                RightMask,
                LeftMask,
                Selectivity,
                flippedKind,
                IsAssociative,
                IsCommutative);
        }

        public QueryGraphHyperEdge ExpandEligibility(ulong extraLeft, ulong extraRight)
        {
            ulong newLeft = LeftMask | extraLeft;
            ulong newRight = RightMask | extraRight;
            if ((newLeft & newRight) != 0UL)
            {
                throw new ArgumentException("Expanded eligibility sets must remain disjoint.");
            }

            return new QueryGraphHyperEdge(
                PredicateId,
                newLeft,
                newRight,
                Selectivity,
                Kind,
                IsAssociative,
                IsCommutative);
        }

        public bool Equals(QueryGraphHyperEdge? other)
        {
            if (other is null)
            {
                return false;
            }
            if (ReferenceEquals(this, other))
            {
                return true;
            }

            return string.Equals(PredicateId, other.PredicateId, StringComparison.Ordinal)
                && LeftMask == other.LeftMask
                && RightMask == other.RightMask
                && Kind == other.Kind;
        }

        public override bool Equals(object? obj) => Equals(obj as QueryGraphHyperEdge);

        public override int GetHashCode() =>
            HashCode.Combine(PredicateId, LeftMask, RightMask, Kind);

        public override string ToString() =>
            $"{PredicateId}: 0x{LeftMask:X} {Kind} 0x{RightMask:X} (sel={Selectivity:G4})";

        private static bool DefaultCommutative(HyperEdgeJoinKind kind) => kind switch
        {
            HyperEdgeJoinKind.Inner => true,
            HyperEdgeJoinKind.FullOuter => true,
            HyperEdgeJoinKind.Cross => true,
            _ => false
        };

        private static bool DefaultAssociative(HyperEdgeJoinKind kind) => kind switch
        {
            HyperEdgeJoinKind.Inner => true,
            HyperEdgeJoinKind.Cross => true,
            _ => false
        };

        private static void ValidateRelationIndex(int index, string paramName)
        {
            if (index < 0 || index >= 63)
            {
                throw new ArgumentOutOfRangeException(paramName, "Relation index must be between 0 and 62.");
            }
        }
    }
}
