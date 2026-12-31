using System;
using System.Collections.Generic;
using System.Numerics;

namespace Strata.Core.Optimizer.JoinEnum
{
    public sealed class ConnectedSubgraphIterator
    {
        public int RelationCount { get; }
        public ulong FullMask { get; }
        public int MaxEnumeratedSubgraphs { get; }
        public IReadOnlyList<QueryGraphHyperEdge> HyperEdges => _hyperEdges;

        private readonly QueryGraphHyperEdge[] _hyperEdges;
        private readonly ulong[] _simpleAdjacency;

        public ConnectedSubgraphIterator(
            int relationCount,
            IReadOnlyList<QueryGraphHyperEdge> hyperEdges,
            int maxEnumeratedSubgraphs = 100_000)
        {
            if (relationCount <= 0 || relationCount > 62)
            {
                throw new ArgumentOutOfRangeException(nameof(relationCount), "Relation count must be between 1 and 62.");
            }
            if (hyperEdges is null)
            {
                throw new ArgumentNullException(nameof(hyperEdges));
            }
            if (maxEnumeratedSubgraphs <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxEnumeratedSubgraphs), "Limit must be positive.");
            }

            RelationCount = relationCount;
            FullMask = (1UL << relationCount) - 1UL;
            MaxEnumeratedSubgraphs = maxEnumeratedSubgraphs;
            _hyperEdges = new QueryGraphHyperEdge[hyperEdges.Count];
            _simpleAdjacency = new ulong[relationCount];

            for (int i = 0; i < hyperEdges.Count; i++)
            {
                QueryGraphHyperEdge edge = hyperEdges[i]
                    ?? throw new ArgumentException($"Hyperedge at index {i} is null.", nameof(hyperEdges));
                if ((edge.CombinedMask & ~FullMask) != 0UL)
                {
                    throw new ArgumentException(
                        $"Hyperedge '{edge.PredicateId}' references relation index >= {relationCount}.",
                        nameof(hyperEdges));
                }

                _hyperEdges[i] = edge;
                if (edge.IsSimpleEdge)
                {
                    int leftIdx = BitOperations.TrailingZeroCount(edge.LeftMask);
                    int rightIdx = BitOperations.TrailingZeroCount(edge.RightMask);
                    _simpleAdjacency[leftIdx] |= edge.RightMask;
                    _simpleAdjacency[rightIdx] |= edge.LeftMask;
                }
            }
        }

        public ulong GetAdjacentVertices(ulong subset)
        {
            ulong adj = 0UL;
            ulong remaining = subset & FullMask;
            while (remaining != 0UL)
            {
                int idx = BitOperations.TrailingZeroCount(remaining);
                adj |= _simpleAdjacency[idx];
                remaining &= remaining - 1UL;
            }

            for (int i = 0; i < _hyperEdges.Length; i++)
            {
                QueryGraphHyperEdge edge = _hyperEdges[i];
                if (!edge.IsSimpleEdge)
                {
                    adj |= edge.GetNeighborMask(subset);
                }
            }

            return adj & ~subset & FullMask;
        }

        public ulong ComputeHyperNeighborhood(ulong subset, ulong excluded)
        {
            ulong forbidden = subset | excluded;
            ulong neighborhood = 0UL;

            for (int i = 0; i < _hyperEdges.Length; i++)
            {
                QueryGraphHyperEdge edge = _hyperEdges[i];
                if (edge.IsSimpleEdge)
                {
                    if ((edge.LeftMask & subset) != 0UL && (edge.RightMask & forbidden) == 0UL)
                    {
                        neighborhood |= edge.RightMask;
                    }
                    else if ((edge.RightMask & subset) != 0UL && (edge.LeftMask & forbidden) == 0UL)
                    {
                        neighborhood |= edge.LeftMask;
                    }
                    continue;
                }

                ulong target = 0UL;
                if ((edge.LeftMask & subset) != 0UL && (edge.RightMask & forbidden) == 0UL)
                {
                    target = edge.RightMask;
                }
                else if ((edge.RightMask & subset) != 0UL && (edge.LeftMask & forbidden) == 0UL)
                {
                    target = edge.LeftMask;
                }

                if (target != 0UL && (target & neighborhood) == 0UL)
                {
                    int lowest = BitOperations.TrailingZeroCount(target);
                    neighborhood |= 1UL << lowest;
                }
            }

            return neighborhood & FullMask;
        }

        public IReadOnlyList<ulong> EnumerateConnectedSubgraphs()
        {
            var results = new List<ulong>();
            for (int i = RelationCount - 1; i >= 0; i--)
            {
                ulong startNode = 1UL << i;
                ulong excluded = startNode - 1UL;
                EmitCsg(startNode, results);
                EnumerateCsgRec(startNode, excluded | startNode, results);
            }
            return results;
        }

        public IReadOnlyList<ulong> EnumerateComplements(ulong subgraph)
        {
            if (subgraph == 0UL || (subgraph & ~FullMask) != 0UL)
            {
                throw new ArgumentOutOfRangeException(nameof(subgraph), "Subgraph mask must be non-empty and within graph bounds.");
            }

            var complements = new List<ulong>();
            int minVertex = BitOperations.TrailingZeroCount(subgraph);
            ulong lowerExcluded = ((1UL << minVertex) - 1UL) | (1UL << minVertex);
            ulong excluded = lowerExcluded | subgraph;
            ulong neighborhood = ComputeHyperNeighborhood(subgraph, excluded);

            ulong remaining = neighborhood;
            while (remaining != 0UL)
            {
                int highestBit = 63 - BitOperations.LeadingZeroCount(remaining);
                ulong seed = 1UL << highestBit;
                remaining &= ~seed;
                ulong nextExcluded = excluded | (neighborhood & (seed - 1UL));
                EmitComplement(seed, complements);
                EnumerateCsgRec(seed, nextExcluded | seed, complements);
            }

            return complements;
        }

        public IEnumerable<(ulong Left, ulong Right)> EnumerateConnectedComplementPairs()
        {
            var subgraphs = EnumerateConnectedSubgraphs();
            for (int i = 0; i < subgraphs.Count; i++)
            {
                ulong left = subgraphs[i];
                var complements = EnumerateComplements(left);
                for (int j = 0; j < complements.Count; j++)
                {
                    ulong right = complements[j];
                    if (HasConnectingHyperEdge(left, right))
                    {
                        yield return (left, right);
                    }
                }
            }
        }

        public bool HasConnectingHyperEdge(ulong left, ulong right)
        {
            for (int i = 0; i < _hyperEdges.Length; i++)
            {
                if (_hyperEdges[i].Connects(left, right) || _hyperEdges[i].Connects(right, left))
                {
                    return true;
                }
            }
            return false;
        }

        public bool IsConnected(ulong subset)
        {
            ulong masked = subset & FullMask;
            if (masked == 0UL)
            {
                return false;
            }
            if (BitOperations.PopCount(masked) == 1)
            {
                return true;
            }
            return CountConnectedComponents(masked) == 1;
        }

        public int CountConnectedComponents(ulong subset)
        {
            ulong unvisited = subset & FullMask;
            int components = 0;

            while (unvisited != 0UL)
            {
                components++;
                int start = BitOperations.TrailingZeroCount(unvisited);
                ulong frontier = 1UL << start;
                ulong visitedComponent = frontier;
                unvisited &= ~frontier;

                while (frontier != 0UL)
                {
                    ulong expanded = GetAdjacentVertices(visitedComponent) & unvisited;
                    if (expanded == 0UL)
                    {
                        break;
                    }
                    visitedComponent |= expanded;
                    unvisited &= ~expanded;
                    frontier = expanded;
                }
            }

            return components;
        }

        private void EmitCsg(ulong subgraph, List<ulong> output)
        {
            if (output.Count >= MaxEnumeratedSubgraphs)
            {
                throw new InvalidOperationException(
                    $"Connected subgraph enumeration exceeded configured limit of {MaxEnumeratedSubgraphs}.");
            }
            output.Add(subgraph);
        }

        private void EmitComplement(ulong complement, List<ulong> output)
        {
            if (output.Count >= MaxEnumeratedSubgraphs)
            {
                throw new InvalidOperationException(
                    $"Complement enumeration exceeded configured limit of {MaxEnumeratedSubgraphs}.");
            }
            output.Add(complement);
        }

        private void EnumerateCsgRec(ulong subgraph, ulong excluded, List<ulong> output)
        {
            ulong neighborhood = ComputeHyperNeighborhood(subgraph, excluded);
            if (neighborhood == 0UL)
            {
                return;
            }

            var subsetList = new List<ulong>();
            ulong sub = neighborhood;
            while (sub != 0UL)
            {
                subsetList.Add(sub);
                sub = (sub - 1UL) & neighborhood;
            }

            for (int i = subsetList.Count - 1; i >= 0; i--)
            {
                ulong addition = subsetList[i];
                ulong combined = subgraph | addition;
                EmitCsg(combined, output);
            }

            ulong nextExcluded = excluded | neighborhood;
            for (int i = subsetList.Count - 1; i >= 0; i--)
            {
                ulong addition = subsetList[i];
                EnumerateCsgRec(subgraph | addition, nextExcluded, output);
            }
        }
    }
}
