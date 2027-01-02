using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Graph.Model;
using Xunit;

namespace Strata.Core.Tests.Graph.Model;

public sealed class GraphModelTests
{
    private static PropertyGraphSchema BuildSocialSchema()
    {
        var schema = new PropertyGraphSchema("social");
        schema.RegisterVertexTable(new VertexTableSchema(
            "Person",
            "people",
            "person_id",
            [
                new PropertyDefinition("name", PropertyValueKind.String, IsNullable: false),
                new PropertyDefinition("age", PropertyValueKind.Int64, IsNullable: true)
            ]));
        schema.RegisterVertexTable(new VertexTableSchema(
            "City",
            "cities",
            "city_id",
            [
                new PropertyDefinition("title", PropertyValueKind.String, IsNullable: false)
            ]));
        schema.RegisterEdgeTable(new EdgeTableSchema(
            "KNOWS",
            "knows_edges",
            "Person",
            "src_id",
            "Person",
            "dst_id",
            isDirected: true,
            edgeIdColumn: "edge_id",
            weightProperty: "strength",
            properties:
            [
                new PropertyDefinition("strength", PropertyValueKind.Double, IsNullable: false),
                new PropertyDefinition("note", PropertyValueKind.String, IsNullable: true)
            ]));
        schema.RegisterEdgeTable(new EdgeTableSchema(
            "LOCATED_IN",
            "person_city",
            "Person",
            "person_id",
            "City",
            "city_id",
            isDirected: false));
        return schema;
    }

    [Fact]
    public void PropertyGraphSchema_RegistersAndQueriesConnections()
    {
        PropertyGraphSchema schema = BuildSocialSchema();

        Assert.Equal("social: 2 vertex tables, 2 edge tables", schema.BuildSummary());
        Assert.True(schema.CanConnect("Person", "KNOWS", "Person"));
        Assert.True(schema.CanConnect("Person", "LOCATED_IN", "City"));
        Assert.True(schema.CanConnect("City", "LOCATED_IN", "Person"));
        Assert.False(schema.CanConnect("City", "KNOWS", "Person"));

        IReadOnlyList<EdgeTableSchema> outgoing = schema.GetOutgoingEdgeSchemas("Person");
        Assert.Equal(2, outgoing.Count);
        IReadOnlyList<EdgeTableSchema> incomingCity = schema.GetIncomingEdgeSchemas("City");
        Assert.Single(incomingCity);
        Assert.Equal("LOCATED_IN", incomingCity[0].Label);

        Assert.True(schema.ValidatePropertyValue("Person", false, "name", "Alice"));
        Assert.False(schema.ValidatePropertyValue("Person", false, "name", null));
        Assert.True(schema.ValidatePropertyValue("Person", false, "age", null));
        Assert.True(schema.ValidatePropertyValue("KNOWS", true, "strength", 2.5));
        Assert.False(schema.ValidatePropertyValue("KNOWS", true, "strength", "bad"));
    }

    [Fact]
    public void PropertyGraphSchema_RejectsInvalidDefinitions()
    {
        var schema = new PropertyGraphSchema("invalid_test");
        Assert.Throws<ArgumentException>(() => new PropertyGraphSchema("  "));
        Assert.Throws<InvalidOperationException>(() => schema.RegisterEdgeTable(new EdgeTableSchema(
            "BROKEN", "broken", "Missing", "src", "Missing", "dst")));

        schema.RegisterVertexTable(new VertexTableSchema("Node", "nodes", "id"));
        Assert.Throws<InvalidOperationException>(() => schema.RegisterVertexTable(new VertexTableSchema("Node", "nodes2", "id")));
        Assert.Throws<InvalidOperationException>(() => schema.RegisterEdgeTable(new EdgeTableSchema(
            "BAD_WEIGHT",
            "bad_weight",
            "Node",
            "s",
            "Node",
            "t",
            weightProperty: "label",
            properties: [new PropertyDefinition("label", PropertyValueKind.String)])));
        Assert.Throws<KeyNotFoundException>(() => schema.GetVertexTable("Unknown"));
        Assert.Throws<KeyNotFoundException>(() => schema.GetEdgeTable("Unknown"));
    }

    [Fact]
    public void AdjacencyCsrBuilder_BuildsSortedGraphAndTranspose()
    {
        var builder = new AdjacencyCsrBuilder { SortNeighborsByVertexIndex = true };
        builder.AddVertices([10, 20, 30, 40]);
        builder.AddEdge(10, 30, edgeId: 100, weight: 3.0);
        builder.AddEdge(10, 20, edgeId: 101, weight: 1.5);
        builder.AddEdge(20, 40, edgeId: 102, weight: 2.0);
        builder.AddEdge(30, 40, edgeId: 103, weight: 4.0);

        CsrGraph graph = builder.Build();
        Assert.Equal(4, graph.VertexCount);
        Assert.Equal(4, graph.EdgeCount);

        int idx10 = graph.GetVertexIndex(10);
        Assert.Equal(2, graph.GetOutDegree(idx10));
        Assert.Equal(new[] { 1, 2 }, graph.GetNeighborIndices(idx10).ToArray());
        Assert.Equal(new[] { 1.5, 3.0 }, graph.GetNeighborWeights(idx10).ToArray());
        Assert.Equal(new long[] { 101, 100 }, graph.GetNeighborEdgeIds(idx10).ToArray());

        CsrGraph reversed = graph.Transpose();
        int idx40 = reversed.GetVertexIndex(40);
        Assert.Equal(2, reversed.GetOutDegree(idx40));
        Assert.Equal(new[] { 1, 2 }, reversed.GetNeighborIndices(idx40).ToArray());
        Assert.Equal(new[] { 2.0, 4.0 }, reversed.GetNeighborWeights(idx40).ToArray());
    }

    [Fact]
    public void AdjacencyCsrBuilder_EnforcesConstraints()
    {
        var builder = new AdjacencyCsrBuilder
        {
            AllowParallelEdges = false,
            AllowSelfLoops = false,
            AutoRegisterVertices = false
        };
        builder.AddVertices([1, 2]);
        builder.AddEdge(1, 2, edgeId: 1, weight: 1.0);

        Assert.Throws<InvalidOperationException>(() => builder.AddEdge(1, 2, edgeId: 2, weight: 2.0));
        Assert.Throws<InvalidOperationException>(() => builder.AddEdge(1, 1, edgeId: 3, weight: 1.0));
        Assert.Throws<KeyNotFoundException>(() => builder.AddEdge(1, 99, edgeId: 4, weight: 1.0));
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.AddEdge(2, 1, edgeId: 5, weight: double.NaN));
    }

    [Fact]
    public void VertexEdgeTableAdapter_AdaptsRowsAndBuildsCsr()
    {
        PropertyGraphSchema schema = BuildSocialSchema();
        var adapter = new VertexEdgeTableAdapter(schema);

        TableAdaptationResult vResult = adapter.AdaptVertexRows("Person",
        [
            new Dictionary<string, object?> { ["person_id"] = 100, ["name"] = "Alice", ["age"] = 30L },
            new Dictionary<string, object?> { ["person_id"] = 200, ["name"] = "Bob", ["age"] = 25L },
            new Dictionary<string, object?> { ["person_id"] = 200, ["name"] = "Duplicate", ["age"] = 25L }
        ], skipInvalid: true);

        Assert.Equal(2, vResult.AcceptedCount);
        Assert.Equal(1, vResult.SkippedCount);
        Assert.Single(vResult.Diagnostics);

        adapter.AdaptVertexRows("City",
        [
            new Dictionary<string, object?> { ["city_id"] = "NYC", ["title"] = "New York" }
        ]);

        TableAdaptationResult eResult = adapter.AdaptEdgeRows("KNOWS",
        [
            new Dictionary<string, object?> { ["edge_id"] = 50L, ["src_id"] = 100, ["dst_id"] = 200, ["strength"] = 0.75 },
            new Dictionary<string, object?> { ["edge_id"] = 51L, ["src_id"] = 100, ["dst_id"] = 999, ["strength"] = 0.5 }
        ], skipDangling: true);

        Assert.Equal(1, eResult.AcceptedCount);
        Assert.Equal(1, eResult.SkippedCount);

        adapter.AdaptEdgeRows("LOCATED_IN",
        [
            new Dictionary<string, object?> { ["person_id"] = 100, ["city_id"] = "NYC" }
        ]);

        CsrGraph csr = adapter.BuildCsr();
        Assert.Equal(3, csr.VertexCount);
        Assert.Equal(3, csr.EdgeCount);
        Assert.True(adapter.TryResolveVertexId("Person", 100, out long aliceId));
        Assert.Equal(2, csr.GetOutDegree(csr.GetVertexIndex(aliceId)));
    }

    [Fact]
    public void EdgeWeightPropertyMap_ManagesLayersProjectionAndStats()
    {
        var map = new EdgeWeightPropertyMap(defaultWeight: 1.0, policy: WeightPolicy.NonNegative);
        map.SetWeight(10, 5.0);
        map.SetWeight(20, 0.0);
        map.SetWeight(10, 2.0, layer: "latency");
        map.SetWeight(20, 8.0, layer: "latency");

        Assert.Equal(5.0, map.GetWeight(10));
        Assert.Equal(1.0, map.GetWeight(999));
        Assert.True(map.HasLayer("latency"));
        Assert.False(map.HasNegativeWeights("latency"));
        Assert.Throws<ArgumentOutOfRangeException>(() => map.SetWeight(30, -1.0));
        Assert.Throws<InvalidOperationException>(() => map.RemoveLayer(EdgeWeightPropertyMap.DefaultLayerName));

        WeightStats stats = map.ComputeStats("latency");
        Assert.Equal(2, stats.Count);
        Assert.Equal(2.0, stats.Min);
        Assert.Equal(8.0, stats.Max);
        Assert.Equal(5.0, stats.Average);

        double combined = map.ComputeWeightedCombination(10, new Dictionary<string, double>
        {
            ["default"] = 0.5,
            ["latency"] = 2.0
        });
        Assert.Equal(6.5, combined, precision: 6);

        var graph = new AdjacencyCsrBuilder()
            .AddEdge(1, 2, edgeId: 10, weight: 99.0)
            .AddEdge(2, 3, edgeId: 20, weight: 88.0)
            .AddEdge(3, 4, edgeId: 30, weight: 7.0)
            .Build();
        double[] projected = map.ProjectOntoCsr(graph, layer: "latency");
        Assert.Equal(new[] { 2.0, 8.0, 7.0 }, projected);
    }

    [Fact]
    public void DirectedGraphValidator_DetectsCyclesLoopsParallelAndComponents()
    {
        var validator = new DirectedGraphValidator();
        CsrGraph dag = new AdjacencyCsrBuilder()
            .AddEdge(1, 2, edgeId: 1, weight: 1.0)
            .AddEdge(2, 3, edgeId: 2, weight: 2.0)
            .AddVertex(4)
            .Build();

        GraphValidationReport dagReport = validator.Validate(dag, requireAcyclic: true, allowSelfLoops: false, allowParallelEdges: false, requireNonNegativeWeights: true);
        Assert.True(dagReport.IsValid);
        Assert.False(dagReport.HasCycles);
        Assert.Equal(2, dagReport.WeaklyConnectedComponents);

        CsrGraph cyclic = new AdjacencyCsrBuilder()
            .AddEdge(1, 2, edgeId: 1, weight: 1.0)
            .AddEdge(2, 1, edgeId: 2, weight: -3.0)
            .AddEdge(1, 2, edgeId: 3, weight: 2.0)
            .AddEdge(3, 3, edgeId: 4, weight: 0.5)
            .Build();

        GraphValidationReport cyclicReport = validator.Validate(cyclic, requireAcyclic: true, allowSelfLoops: false, allowParallelEdges: false, requireNonNegativeWeights: true);
        Assert.False(cyclicReport.IsValid);
        Assert.True(cyclicReport.HasCycles);
        Assert.Equal(1, cyclicReport.SelfLoopCount);
        Assert.Equal(1, cyclicReport.ParallelEdgeCount);
        Assert.Equal(1, cyclicReport.NegativeWeightCount);
        Assert.Equal(2, cyclicReport.WeaklyConnectedComponents);
        Assert.Single(validator.FindSelfLoops(cyclic));

        var badWeightMap = new EdgeWeightPropertyMap();
        badWeightMap.SetWeight(1, -5.0);
        IReadOnlyList<GraphValidationIssue> weightIssues = validator.ValidateWeightMap(dag, badWeightMap, requireNonNegative: true);
        Assert.Single(weightIssues);
        Assert.Equal("NEGATIVE_WEIGHT", weightIssues[0].Code);
    }
}
