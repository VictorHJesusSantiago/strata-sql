using System;
using System.Collections.Generic;
using Strata.Core.Graph.Traversal;
using Xunit;

namespace Strata.Core.Tests.Graph.Traversal;

public sealed class GraphTraversalTests
{
    [Fact]
    public void BfsFindsShortestPathAndAllShortestPaths()
    {
        var edges = new[]
        {
            ("A", "B"),
            ("A", "C"),
            ("B", "D"),
            ("C", "D"),
            ("D", "E"),
            ("A", "E"),
        };

        var bfs = new BreadthFirstPathFinder(edges, directed: true);
        Assert.Equal(5, bfs.VertexCount);
        Assert.Equal(6, bfs.EdgeCount);
        Assert.True(bfs.IsDirected);

        var direct = bfs.FindShortestPath("A", "E");
        Assert.True(direct.Found);
        Assert.Equal(1, direct.Hops);
        Assert.Equal(new[] { "A", "E" }, direct.Path);

        var twoHop = bfs.FindShortestPath("A", "D");
        Assert.True(twoHop.Found);
        Assert.Equal(2, twoHop.Hops);

        var allPaths = bfs.FindAllShortestPaths("A", "D");
        Assert.Equal(2, allPaths.Count);
        Assert.Equal(new[] { "A", "B", "D" }, allPaths[0]);
        Assert.Equal(new[] { "A", "C", "D" }, allPaths[1]);

        var depthLimited = bfs.FindShortestPath("A", "D", maxDepth: 1);
        Assert.False(depthLimited.Found);
        Assert.Equal(-1, depthLimited.Hops);
    }

    [Fact]
    public void BfsHandlesMissingVerticesDistancesAndUndirectedMode()
    {
        var edges = new[] { ("N1", "N2"), ("N2", "N3"), ("N3", "N4") };
        var undirected = new BreadthFirstPathFinder(edges, directed: false);

        var reverse = undirected.FindShortestPath("N4", "N1");
        Assert.True(reverse.Found);
        Assert.Equal(3, reverse.Hops);
        Assert.Equal(new[] { "N4", "N3", "N2", "N1" }, reverse.Path);

        var distances = undirected.ComputeDistances("N2", maxDepth: 1);
        Assert.Equal(3, distances.Count);
        Assert.Equal(0, distances["N2"]);
        Assert.Equal(1, distances["N1"]);
        Assert.Equal(1, distances["N3"]);

        var reachable = undirected.ReachableWithinHops("N2", 1);
        Assert.Equal(new[] { "N1", "N2", "N3" }, reachable);

        Assert.False(undirected.FindShortestPath("N1", "UNKNOWN").Found);
        Assert.Throws<KeyNotFoundException>(() => undirected.GetNeighbors("UNKNOWN"));
        Assert.Throws<ArgumentException>(() => undirected.ContainsVertex("  "));
        Assert.Throws<ArgumentOutOfRangeException>(() => undirected.FindShortestPath("N1", "N2", maxDepth: -1));
    }

    [Fact]
    public void CycleScannerDetectsCyclesAndStronglyConnectedComponents()
    {
        var cyclicEdges = new[]
        {
            ("A", "B"),
            ("B", "C"),
            ("C", "A"),
            ("C", "D"),
            ("D", "E"),
        };

        var scanner = new DepthFirstCycleScanner(cyclicEdges, directed: true);
        Assert.True(scanner.HasCycle());

        var result = scanner.Scan();
        Assert.True(result.HasCycle);
        Assert.NotEmpty(result.Cycles);
        Assert.Equal(new[] { "A", "B", "C" }, result.Cycles[0]);
        Assert.Empty(result.TopologicalOrder);
        Assert.False(scanner.TryGetTopologicalOrder(out _));

        var localCycles = scanner.FindCyclesFrom("B");
        Assert.Single(localCycles);
        Assert.Equal(new[] { "A", "B", "C" }, localCycles[0]);

        var sccs = scanner.FindStronglyConnectedComponents();
        Assert.Equal(3, sccs.Count);
    }

    [Fact]
    public void CycleScannerComputesTopologicalOrderForDagAndDetectsUndirectedCycle()
    {
        var dag = new DepthFirstCycleScanner(
            new[] { ("A", "C"), ("B", "C"), ("C", "D") },
            directed: true);

        Assert.False(dag.HasCycle());
        Assert.True(dag.TryGetTopologicalOrder(out var order));
        Assert.Equal(4, order.Count);

        int idxA = new List<string>(order).IndexOf("A");
        int idxB = new List<string>(order).IndexOf("B");
        int idxC = new List<string>(order).IndexOf("C");
        int idxD = new List<string>(order).IndexOf("D");
        Assert.True(idxA < idxC && idxB < idxC && idxC < idxD);

        var undirected = new DepthFirstCycleScanner(
            new[] { ("X", "Y"), ("Y", "Z"), ("Z", "X") },
            directed: false);
        Assert.True(undirected.HasCycle());
        Assert.False(undirected.TryGetTopologicalOrder(out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => undirected.Scan(0));
    }

    [Fact]
    public void DijkstraFindsLowestCostPathAndNearestTarget()
    {
        var edges = new[]
        {
            ("A", "B", 2.0),
            ("B", "C", 2.0),
            ("C", "D", 2.0),
            ("A", "D", 10.0),
            ("B", "E", 1.5),
            ("E", "D", 1.0),
        };

        var dijkstra = new DijkstraShortestPath(edges, directed: true);
        var best = dijkstra.FindShortestPath("A", "D");
        Assert.True(best.Found);
        Assert.Equal(4.5, best.TotalCost, precision: 6);
        Assert.Equal(new[] { "A", "B", "E", "D" }, best.Path);

        var capped = dijkstra.FindShortestPath("A", "D", maxCost: 4.0);
        Assert.False(capped.Found);

        var nearest = dijkstra.FindMultiTargetNearest("A", new[] { "D", "E" });
        Assert.True(nearest.Found);
        Assert.Equal("E", nearest.Path[^1]);
        Assert.Equal(3.5, nearest.TotalCost, precision: 6);

        var (distances, predecessors) = dijkstra.ComputeSingleSourceDistances("A");
        Assert.Equal(0.0, distances["A"]);
        Assert.Equal(4.5, distances["D"], precision: 6);
        Assert.Equal(new[] { "A", "B", "E", "D" }, DijkstraShortestPath.ReconstructPath("A", "D", predecessors));
    }

    [Fact]
    public void DijkstraRejectsInvalidWeightsAndLimits()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new DijkstraShortestPath(new[] { ("A", "B", -1.0) }));

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new DijkstraShortestPath(new[] { ("A", "B", double.NaN) }));

        var graph = new DijkstraShortestPath(new[] { ("A", "B", 1.0) });
        Assert.Throws<ArgumentOutOfRangeException>(() => graph.FindShortestPath("A", "B", maxCost: -0.5));
        Assert.False(graph.FindShortestPath("A", "Z").Found);
        Assert.Equal(0.0, graph.FindShortestPath("A", "A").TotalCost);
    }

    [Fact]
    public void AStarFindsOptimalPathWithMultipleHeuristicsAndChecksConsistency()
    {
        var coords = new Dictionary<string, AStarCoordinate>(StringComparer.Ordinal)
        {
            ["S"] = new AStarCoordinate(0, 0),
            ["A"] = new AStarCoordinate(1, 0),
            ["B"] = new AStarCoordinate(2, 0),
            ["G"] = new AStarCoordinate(3, 0),
            ["Detour"] = new AStarCoordinate(0, 5),
        };

        var edges = new[]
        {
            ("S", "A", 1.0),
            ("A", "B", 1.0),
            ("B", "G", 1.0),
            ("S", "Detour", 5.0),
            ("Detour", "G", 6.0),
        };

        var astar = new AStarGraphHeuristic(edges, directed: true);
        var euclidean = astar.FindPathWithCoordinates("S", "G", coords, AStarGraphHeuristic.Euclidean);
        Assert.True(euclidean.Found);
        Assert.Equal(3.0, euclidean.TotalCost, precision: 6);
        Assert.Equal(new[] { "S", "A", "B", "G" }, euclidean.Path);
        Assert.True(astar.IsConsistent("G", coords, AStarGraphHeuristic.Euclidean));

        var manhattan = astar.FindPathWithCoordinates("S", "G", coords, AStarGraphHeuristic.Manhattan);
        Assert.True(manhattan.Found);
        Assert.Equal(3.0, manhattan.TotalCost, precision: 6);

        var chebyshev = astar.FindPathWithCoordinates("S", "G", coords, AStarGraphHeuristic.Chebyshev);
        Assert.True(chebyshev.Found);
        Assert.Equal(3.0, chebyshev.TotalCost, precision: 6);

        var zero = astar.FindPath("S", "G", AStarGraphHeuristic.Zero);
        Assert.True(zero.Found);
        Assert.Equal(3.0, zero.TotalCost, precision: 6);
    }

    [Fact]
    public void AStarValidatesHeuristicWeightAndValues()
    {
        var astar = new AStarGraphHeuristic(new[] { ("A", "B", 1.0), ("B", "C", 1.0) });

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            astar.FindPath("A", "C", AStarGraphHeuristic.Zero, heuristicWeight: -1.0));

        Assert.Throws<InvalidOperationException>(() =>
            astar.FindPath("A", "C", (_, _) => -5.0));

        var missing = astar.FindPath("A", "UNKNOWN", AStarGraphHeuristic.Zero);
        Assert.False(missing.Found);
        Assert.True(double.IsPositiveInfinity(missing.TotalCost));
    }

    [Fact]
    public void UnionFindMergesComponentsAndSelectsSpanningForestEdges()
    {
        var dsu = ConnectedComponentsUnionFind.BuildFromEdges(
            new[] { ("A", "B"), ("B", "C"), ("D", "E") },
            isolatedVertices: new[] { "F" });

        Assert.Equal(6, dsu.VertexCount);
        Assert.Equal(3, dsu.ComponentCount);
        Assert.True(dsu.AreConnected("A", "C"));
        Assert.False(dsu.AreConnected("A", "D"));
        Assert.False(dsu.AreConnected("A", "MISSING"));

        Assert.Equal(3, dsu.GetComponentSize("B"));
        Assert.Equal(new[] { "A", "B", "C" }, dsu.GetComponentMembers("C"));

        var components = dsu.GetAllComponents();
        Assert.Equal(3, components.Count);
        Assert.Equal(3, components[0].Size);
        Assert.Equal(2, components[1].Size);
        Assert.Equal(1, components[2].Size);

        var bridges = dsu.SelectSpanningForestEdges(
            new[] { ("A", "C"), ("C", "D"), ("E", "F"), ("A", "F") });
        Assert.Equal(2, bridges.Count);
        Assert.Equal(("C", "D"), bridges[0]);
        Assert.Equal(("E", "F"), bridges[1]);

        var partition = dsu.ExportPartitionMap();
        Assert.Equal(6, partition.Count);
        Assert.Equal(dsu.Find("A"), partition["C"]);

        Assert.False(dsu.TryFind("MISSING", out string? root));
        Assert.Null(root);
        Assert.Throws<KeyNotFoundException>(() => dsu.Find("MISSING"));
    }
}
