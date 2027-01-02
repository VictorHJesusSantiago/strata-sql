using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Graph.Analytics;
using Xunit;

namespace Strata.Core.Tests.Graph.Analytics;

public sealed class GraphAnalyticsTests
{
    [Fact]
    public void PageRank_SymmetricCycle_ProducesUniformDistribution()
    {
        var solver = new PageRankIterativeSolver();
        var vertices = new[] { "A", "B", "C", "D" };
        var edges = new[] { ("A", "B"), ("B", "C"), ("C", "D"), ("D", "A") };

        var result = solver.Solve(vertices, edges, new PageRankOptions(DampingFactor: 0.85, Tolerance: 1e-10));

        Assert.True(result.Converged);
        Assert.Equal(0, result.DanglingNodeCount);
        Assert.Equal(4, result.VertexCount);
        Assert.Equal(1.0, result.Scores.Values.Sum(), precision: 6);
        foreach (var score in result.Scores.Values)
        {
            Assert.Equal(0.25, score, precision: 6);
        }
    }

    [Fact]
    public void PageRank_DanglingNodeAndPersonalization_RedistributesMassCorrectly()
    {
        var solver = new PageRankIterativeSolver();
        var vertices = new[] { "Hub", "Leaf", "Anchor" };
        var edges = new[] { ("Hub", "Leaf"), ("Anchor", "Hub") };
        var personalization = new Dictionary<string, double> { ["Anchor"] = 1.0 };

        var result = solver.Solve(
            vertices,
            edges,
            new PageRankOptions(DampingFactor: 0.85, MaxIterations: 200, Tolerance: 1e-9, Personalization: personalization));

        Assert.True(result.Converged);
        Assert.Equal(1, result.DanglingNodeCount);
        Assert.Equal(1.0, result.Scores.Values.Sum(), precision: 6);
        Assert.True(result.Scores["Anchor"] > result.Scores["Leaf"]);
        var top = result.GetTopK(1);
        Assert.Single(top);
        Assert.Equal("Anchor", top[0].Key);
    }

    [Fact]
    public void PageRank_EmptyGraphAndInvalidOptions_HandledProperly()
    {
        var solver = new PageRankIterativeSolver();
        var empty = solver.Solve(Array.Empty<string>(), Array.Empty<(string, string)>());
        Assert.True(empty.Converged);
        Assert.Equal(0, empty.VertexCount);

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            solver.Solve(new[] { "A" }, Array.Empty<(string, string)>(), new PageRankOptions(DampingFactor: 1.0)));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            solver.Solve(new[] { "A" }, Array.Empty<(string, string)>(), new PageRankOptions(MaxIterations: 0)));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            solver.SolveWeighted(new[] { "A", "B" }, new[] { ("A", "B", -0.5) }));
        Assert.Throws<ArgumentException>(() =>
            solver.Solve(
                new[] { "A" },
                Array.Empty<(string, string)>(),
                new PageRankOptions(Personalization: new Dictionary<string, double> { ["Missing"] = 1.0 })));
    }

    [Fact]
    public void TriangleCount_CompleteGraphAndDeduplication_ComputesExactValues()
    {
        var estimator = new TriangleCountEstimator();
        var vertices = new[] { "A", "B", "C", "D" };
        var edges = new[]
        {
            ("A", "B"), ("B", "A"), ("A", "A"),
            ("A", "C"), ("A", "D"),
            ("B", "C"), ("B", "D"),
            ("C", "D")
        };

        var result = estimator.CountExact(vertices, edges);

        Assert.False(result.IsEstimate);
        Assert.Equal(4, result.VertexCount);
        Assert.Equal(6, result.EdgeCount);
        Assert.Equal(4.0, result.TotalTriangles, precision: 6);
        Assert.Equal(1.0, result.GlobalClusteringCoefficient, precision: 6);
        Assert.Equal(1.0, result.AverageLocalClusteringCoefficient, precision: 6);
        foreach (var tri in result.PerVertexTriangles.Values)
        {
            Assert.Equal(3, tri);
        }
    }

    [Fact]
    public void TriangleCount_WedgeSampling_ApproximatesTriangleCountDeterministically()
    {
        var estimator = new TriangleCountEstimator();
        var vertices = new[] { "A", "B", "C", "D", "E" };
        var edges = new[]
        {
            ("A", "B"), ("B", "C"), ("C", "A"),
            ("C", "D"), ("D", "E"), ("E", "C")
        };

        var exact = estimator.CountExact(vertices, edges);
        var estimate1 = estimator.EstimateByWedgeSampling(vertices, edges, sampleSize: 5000, seed: 123);
        var estimate2 = estimator.EstimateByWedgeSampling(vertices, edges, sampleSize: 5000, seed: 123);

        Assert.Equal(2.0, exact.TotalTriangles, precision: 6);
        Assert.True(estimate1.IsEstimate);
        Assert.Equal(estimate1.TotalTriangles, estimate2.TotalTriangles);
        Assert.InRange(estimate1.TotalTriangles, 1.5, 2.5);
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            estimator.EstimateByWedgeSampling(vertices, edges, sampleSize: 0));
    }

    [Fact]
    public void BetweennessCentrality_StarAndPathGraphs_MatchesAnalyticalScores()
    {
        var solver = new BetweennessCentralityLite();
        var starVertices = new[] { "C", "L1", "L2", "L3", "L4" };
        var starEdges = new[] { ("C", "L1"), ("C", "L2"), ("C", "L3"), ("C", "L4") };

        var starResult = solver.Compute(starVertices, starEdges, directed: false, normalize: true);
        Assert.False(starResult.IsApproximate);
        Assert.Equal(1.0, starResult.Scores["C"], precision: 6);
        Assert.Equal(0.0, starResult.Scores["L1"], precision: 6);

        var pathVertices = new[] { "A", "B", "C", "D" };
        var pathEdges = new[] { ("A", "B"), ("B", "C"), ("C", "D") };
        var pathUnnorm = solver.Compute(pathVertices, pathEdges, directed: true, normalize: false);
        Assert.Equal(0.0, pathUnnorm.Scores["A"], precision: 6);
        Assert.Equal(2.0, pathUnnorm.Scores["B"], precision: 6);
        Assert.Equal(2.0, pathUnnorm.Scores["C"], precision: 6);
        Assert.Equal(0.0, pathUnnorm.Scores["D"], precision: 6);

        var approx = solver.ComputeApproximate(starVertices, starEdges, maxSources: 2, directed: false, normalize: true, seed: 7);
        Assert.True(approx.IsApproximate);
        Assert.Equal(2, approx.SourcesEvaluated);
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            solver.ComputeApproximate(starVertices, starEdges, maxSources: 0));
    }

    [Fact]
    public void StronglyConnectedKosaraju_MixedGraphAndSelfLoop_BuildsCondensationDag()
    {
        var kosaraju = new StronglyConnectedKosaraju();
        var vertices = new[] { "A", "B", "C", "D", "E" };
        var edges = new[]
        {
            ("A", "B"), ("B", "A"),
            ("B", "C"),
            ("C", "D"), ("D", "E"), ("E", "C"),
            ("E", "E")
        };

        var result = kosaraju.Compute(vertices, edges);

        Assert.False(result.IsStronglyConnected);
        Assert.Equal(2, result.ComponentCount);
        Assert.True(result.AreInSameComponent("A", "B"));
        Assert.False(result.AreInSameComponent("A", "C"));
        Assert.Equal(new[] { "C", "D", "E" }, result.LargestComponent);
        Assert.Single(result.CondensationEdges);
        Assert.Equal((0, 1), result.CondensationEdges[0]);
        Assert.Equal(2, result.GetCyclicComponents().Count);
        Assert.Throws<KeyNotFoundException>(() => result.GetComponentOf("Unknown"));
    }

    [Fact]
    public void StronglyConnectedKosaraju_DeepChain_HandlesWithoutStackOverflow()
    {
        const int length = 5000;
        var vertices = Enumerable.Range(0, length).Select(i => $"N{i:D5}").ToArray();
        var edges = new (string, string)[length - 1];
        for (var i = 0; i < length - 1; i++)
        {
            edges[i] = (vertices[i], vertices[i + 1]);
        }

        var result = new StronglyConnectedKosaraju().Compute(vertices, edges);

        Assert.Equal(length, result.ComponentCount);
        Assert.Equal(length - 1, result.CondensationEdges.Count);
        Assert.Empty(result.GetCyclicComponents());
    }

    [Fact]
    public void TopologicalSortPlanner_DiamondDag_ProducesDeterministicOrderAndLayers()
    {
        var planner = new TopologicalSortPlanner();
        var vertices = new[] { "Root", "Left", "Right", "Join", "Isolated" };
        var edges = new[]
        {
            ("Root", "Right"),
            ("Root", "Left"),
            ("Root", "Left"),
            ("Left", "Join"),
            ("Right", "Join")
        };

        var result = planner.Plan(vertices, edges);

        Assert.True(result.IsAcyclic);
        Assert.Empty(result.CyclePath);
        Assert.Equal(4, result.EdgeCount);
        Assert.Equal(new[] { "Isolated", "Root", "Left", "Right", "Join" }, result.Order);
        Assert.Equal(3, result.Layers.Count);
        Assert.Equal(new[] { "Isolated", "Root" }, result.Layers[0]);
        Assert.Equal(new[] { "Left", "Right" }, result.Layers[1]);
        Assert.Equal(new[] { "Join" }, result.Layers[2]);
        Assert.Equal(2, result.MaxParallelism);
        Assert.Equal(2, result.GetLayerOf("Join"));
    }

    [Fact]
    public void TopologicalSortPlanner_CyclicAndSelfLoopGraphs_ReturnsCycleWitnessAndThrows()
    {
        var planner = new TopologicalSortPlanner();
        var cyclicEdges = new[] { ("A", "B"), ("B", "C"), ("C", "A"), ("X", "A") };

        var cyclic = planner.Plan(new[] { "A", "B", "C", "X" }, cyclicEdges);
        Assert.False(cyclic.IsAcyclic);
        Assert.True(cyclic.CyclePath.Count >= 4);
        Assert.Equal(cyclic.CyclePath[0], cyclic.CyclePath[^1]);
        Assert.Throws<InvalidOperationException>(() => planner.SortOrThrow(new[] { "A", "B", "C", "X" }, cyclicEdges));

        var selfLoop = planner.Plan(new[] { "S" }, new[] { ("S", "S") });
        Assert.False(selfLoop.IsAcyclic);
        Assert.Equal(new[] { "S", "S" }, selfLoop.CyclePath);
    }
}
