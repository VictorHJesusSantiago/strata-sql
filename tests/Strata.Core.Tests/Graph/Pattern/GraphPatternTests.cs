using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Graph.Pattern;
using Xunit;

namespace Strata.Core.Tests.Graph.Pattern;

public sealed class GraphPatternTests
{
    private static EdgeLabelIndexLookup CreateSocialGraph()
    {
        var index = new EdgeLabelIndexLookup();
        index.AddRange(new[]
        {
            new IndexedEdge("e1", "alice", "bob", "KNOWS", new Dictionary<string, string> { ["since"] = "2020" }),
            new IndexedEdge("e2", "bob", "carol", "KNOWS", new Dictionary<string, string> { ["since"] = "2021" }),
            new IndexedEdge("e3", "carol", "dave", "WORKS_WITH"),
            new IndexedEdge("e4", "alice", "carol", "MENTORS"),
            new IndexedEdge("e5", "carol", "alice", "KNOWS")
        });
        return index;
    }

    [Fact]
    public void EdgeLabelIndexLookup_IndexesQueriesAndRemovesEdges()
    {
        var index = CreateSocialGraph();

        Assert.Equal(5, index.TotalEdgeCount);
        Assert.Equal(3, index.CountByLabel("KNOWS"));
        Assert.Equal(new[] { "KNOWS", "MENTORS", "WORKS_WITH" }, index.GetLabels());
        Assert.Equal(2, index.GetOutgoing("alice").Count);
        Assert.Single(index.GetOutgoing("alice", "KNOWS"));
        Assert.Single(index.GetIncoming("alice", "KNOWS"));
        Assert.True(index.TryGetEdge("e1", out var edge));
        Assert.Equal("bob", edge?.TargetId);

        var filtered = index.FilterByProperty("KNOWS", "since", "2021");
        Assert.Single(filtered);
        Assert.Equal("e2", filtered[0].EdgeId);

        Assert.True(index.Remove("e1"));
        Assert.False(index.Remove("e1"));
        Assert.Equal(4, index.TotalEdgeCount);
        Assert.Empty(index.GetOutgoing("alice", "KNOWS"));

        index.Clear();
        Assert.Equal(0, index.TotalEdgeCount);
    }

    [Fact]
    public void EdgeLabelIndexLookup_RejectsDuplicatesAndInvalidInputs()
    {
        var index = new EdgeLabelIndexLookup();
        index.Add(new IndexedEdge("e1", "a", "b", "REL"));

        Assert.Throws<InvalidOperationException>(() => index.Add(new IndexedEdge("e1", "b", "c", "REL")));
        Assert.Throws<ArgumentException>(() => index.Add(new IndexedEdge(" ", "a", "b", "REL")));
        Assert.Throws<ArgumentException>(() => index.GetByLabel(""));
    }

    [Fact]
    public void VariableLengthHopMatcher_FindsBoundedPathsAndReachableNodes()
    {
        var index = CreateSocialGraph();
        var matcher = new VariableLengthHopMatcher();

        var paths = matcher.FindPaths(index, "alice", "dave", new HopMatchOptions(MinHops: 2, MaxHops: 3));
        Assert.Equal(2, paths.Count);
        Assert.All(paths, p => Assert.Equal("dave", p.EndNodeId));

        var knowsOnly = new HashSet<string>(StringComparer.Ordinal) { "KNOWS" };
        Assert.False(matcher.HasPath(index, "alice", "dave", new HopMatchOptions(MinHops: 1, MaxHops: 4, AllowedLabels: knowsOnly)));

        var reachable = matcher.FindReachableNodes(index, "alice", new HopMatchOptions(MinHops: 1, MaxHops: 2));
        Assert.Equal(1, reachable["bob"]);
        Assert.Equal(1, reachable["carol"]);
        Assert.Equal(2, reachable["dave"]);
        Assert.False(reachable.ContainsKey("alice"));
    }

    [Fact]
    public void VariableLengthHopMatcher_SupportsUndirectedAndCycleControls()
    {
        var index = new EdgeLabelIndexLookup();
        index.Add(new IndexedEdge("e1", "n1", "n2", "LINK"));
        index.Add(new IndexedEdge("e2", "n2", "n1", "LINK"));
        var matcher = new VariableLengthHopMatcher();

        var simplePaths = matcher.FindPaths(index, "n1", "n1", new HopMatchOptions(MinHops: 1, MaxHops: 3, AllowCycles: false));
        Assert.Empty(simplePaths);

        var cyclicPaths = matcher.FindPaths(index, "n1", "n1", new HopMatchOptions(MinHops: 2, MaxHops: 2, AllowCycles: true));
        Assert.Single(cyclicPaths);

        var undirected = matcher.FindPaths(index, "n2", "n1", new HopMatchOptions(MinHops: 1, MaxHops: 1, Undirected: true));
        Assert.Equal(2, undirected.Count);

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            matcher.FindPaths(index, "n1", null, new HopMatchOptions(MinHops: 3, MaxHops: 1)));
    }

    [Fact]
    public void CypherMatchTranslatorLite_ParsesAndTranslatesPatternsToSql()
    {
        var translator = new CypherMatchTranslatorLite();

        var simple = translator.Parse("MATCH (a:Person)-[r:KNOWS]->(b:Person) WHERE a.name = 'Alice' RETURN a, b");
        Assert.Equal(2, simple.Nodes.Count);
        Assert.Single(simple.Relationships);
        Assert.Single(simple.Predicates);
        var simpleSql = translator.ToSqlQuery(simple);
        Assert.Contains("INNER JOIN graph_edges AS r ON r.source_id = a.id AND r.label = 'KNOWS'", simpleSql);
        Assert.Contains("a.name = 'Alice'", simpleSql);

        var varLen = translator.Parse("MATCH (a:Person)-[:KNOWS*1..3]->(b:Person) RETURN a, b");
        var cteSql = translator.ToSqlQuery(varLen);
        Assert.Contains("WITH RECURSIVE path_cte AS", cteSql);
        Assert.Contains("p.depth < 3", cteSql);
        Assert.Contains("p.depth >= 1", cteSql);

        var chain = translator.Parse("MATCH (a)-[:R1]->(b)<-[:R2]-(c)");
        Assert.Equal(3, chain.Nodes.Count);
        Assert.Equal(RelationshipDirection.Outgoing, chain.Relationships[0].Direction);
        Assert.Equal(RelationshipDirection.Incoming, chain.Relationships[1].Direction);
    }

    [Fact]
    public void CypherMatchTranslatorLite_RejectsMalformedQueries()
    {
        var translator = new CypherMatchTranslatorLite();

        Assert.Throws<FormatException>(() => translator.Parse("SELECT * FROM nodes"));
        Assert.Throws<FormatException>(() => translator.Parse("MATCH (a:Person-[:KNOWS]->(b)"));
        Assert.Throws<FormatException>(() => translator.Parse("MATCH (a)-[:KNOWS*3..1]->(b)"));
        Assert.Throws<FormatException>(() => translator.Parse("MATCH (a)<-[:KNOWS]->(b)"));
    }

    [Fact]
    public void SubgraphIsomorphismFilter_MatchesTrianglesAndInducedSubgraphs()
    {
        var target = CreateSocialGraph();
        var nodeLabels = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["alice"] = "Person",
            ["bob"] = "Person",
            ["carol"] = "Person",
            ["dave"] = "Person"
        };

        var triangle = new PatternGraph(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["p1"] = "Person",
                ["p2"] = "Person",
                ["p3"] = "Person"
            },
            new[]
            {
                new PatternEdge("p1", "p2", "KNOWS"),
                new PatternEdge("p2", "p3", "KNOWS"),
                new PatternEdge("p3", "p1", "KNOWS")
            });

        var filter = new SubgraphIsomorphismFilter();
        Assert.True(filter.IsIsomorphicSubgraph(target, nodeLabels, triangle));

        var nonInduced = filter.FindMappings(target, nodeLabels, triangle, maxMappings: 10, inducedOnly: false);
        Assert.NotEmpty(nonInduced);

        var induced = filter.FindMappings(target, nodeLabels, triangle, maxMappings: 10, inducedOnly: true);
        Assert.Empty(induced);

        var anchors = filter.FilterMatchingCandidates(target, nodeLabels, triangle, nodeLabels.Keys, "p1");
        Assert.Contains("alice", anchors);
        Assert.DoesNotContain("dave", anchors);
    }

    [Fact]
    public void GraphPathSerializer_RoundTripsJsonWireFormatAndCypher()
    {
        var serializer = new GraphPathSerializer();
        var path = new MatchedPath(
            new[] { "n|1", "n:2", "n\\3" },
            new[]
            {
                new IndexedEdge("e:1", "n|1", "n:2", "KNOWS", new Dictionary<string, string> { ["weight"] = "1.5" }),
                new IndexedEdge("e|2", "n:2", "n\\3", "LIKES")
            });

        var json = serializer.ToJson(path);
        var fromJson = serializer.FromJson(json);
        Assert.Equal(path.NodeIds, fromJson.NodeIds);
        Assert.Equal(path.Edges[0].EdgeId, fromJson.Edges[0].EdgeId);
        Assert.Equal("1.5", fromJson.Edges[0].Properties?["weight"]);

        var wire = serializer.ToWireFormat(path);
        var fromWire = serializer.FromWireFormat(wire);
        Assert.Equal(path.NodeIds, fromWire.NodeIds);
        Assert.Equal(path.Edges.Select(e => e.Label), fromWire.Edges.Select(e => e.Label));

        var cypher = serializer.ToCypherNotation(path);
        Assert.StartsWith("(n|1)-[:KNOWS {id:\"e:1\"}]->", cypher);
        Assert.Equal("Paths: 1, MinHops: 2, MaxHops: 2, AvgHops: 2.00", serializer.FormatSummary(new[] { path }));

        Assert.Throws<FormatException>(() => serializer.FromJson("{bad json"));
        Assert.Throws<FormatException>(() => serializer.FromWireFormat("N:a|E:bad"));
    }
}
