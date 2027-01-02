using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Distributed.Hashing;
using Xunit;

namespace Strata.Core.Tests.Distributed.Hashing;

public sealed class ConsistentHashingTests
{
    [Fact]
    public void Ring_RoutesDeterministicallyAndHandlesNodeLifecycle()
    {
        ConsistentHashRing ring = new(defaultVirtualNodesPerUnitWeight: 32);
        ring.AddNode("node-a", weight: 1, zone: "us-east-1a", rack: "r1");
        ring.AddNode("node-b", weight: 2, zone: "us-east-1b", rack: "r2");
        ring.AddNode("node-c", weight: 1, zone: "us-east-1c", rack: "r3");

        Assert.Equal(3, ring.NodeCount);
        Assert.Equal(128, ring.RingSize);
        Assert.True(ring.ContainsNode("node-b"));
        Assert.Throws<InvalidOperationException>(() => ring.AddNode("node-a"));

        string first = ring.GetNode("tenant:42:order:9001");
        string second = ring.GetNode("tenant:42:order:9001");
        Assert.Equal(first, second);

        IReadOnlyList<string> replicas = ring.GetReplicaNodes("tenant:42:order:9001", 3);
        Assert.Equal(3, replicas.Count);
        Assert.Equal(3, replicas.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(first, replicas[0]);

        ring.UpdateWeight("node-a", 3);
        Assert.Equal(96, ring.GetNodeInfo("node-a").VirtualNodeCount);
        Assert.Equal(192, ring.RingSize);

        Assert.NotEmpty(ring.GetTokenRanges("node-a"));
        Assert.True(ring.RemoveNode("node-c"));
        Assert.False(ring.RemoveNode("node-c"));
        Assert.Equal(2, ring.NodeCount);
        Assert.Throws<KeyNotFoundException>(() => ring.GetNodeInfo("node-c"));
    }

    [Fact]
    public void Ring_ThrowsOnEmptyOrInvalidArguments()
    {
        ConsistentHashRing empty = new();
        Assert.Throws<ArgumentOutOfRangeException>(() => new ConsistentHashRing(0));
        Assert.Throws<InvalidOperationException>(() => empty.GetNode("k"));
        Assert.Throws<InvalidOperationException>(() => empty.GetReplicaNodes("k", 2));
        Assert.Throws<ArgumentException>(() => empty.AddNode("   "));
        Assert.Throws<ArgumentOutOfRangeException>(() => empty.AddNode("n1", weight: 0));
    }

    [Fact]
    public void Balancer_EvaluatesRingAndKeyDistributionAndAppliesAdjustments()
    {
        ConsistentHashRing ring = new(defaultVirtualNodesPerUnitWeight: 48);
        ring.AddNode("n1", weight: 1);
        ring.AddNode("n2", weight: 1);
        ring.AddNode("n3", weight: 2);

        VirtualNodeBalancer balancer = new();
        BalanceReport arcReport = balancer.EvaluateRing(ring, tolerance: 0.35);
        Assert.Equal(3, arcReport.Nodes.Count);
        Assert.InRange(arcReport.JainFairnessIndex, 0.5, 1.0);
        Assert.InRange(arcReport.Nodes.Sum(static n => n.OwnedArcFraction), 0.99, 1.01);

        string[] keys = Enumerable.Range(0, 600).Select(i => $"row:{i}").ToArray();
        BalanceReport keyReport = balancer.EvaluateKeyDistribution(ring, keys, tolerance: 0.30);
        Assert.Equal(600L, keyReport.Nodes.Sum(static n => n.AssignedKeyCount));

        ring.UpdateVirtualNodeCount("n1", 8);
        ring.UpdateVirtualNodeCount("n2", 256);
        BalanceReport skewed = balancer.EvaluateRing(ring, tolerance: 0.10);
        Assert.False(skewed.IsBalanced);

        IReadOnlyList<VirtualNodeAdjustment> adjustments = balancer.RecommendAdjustments(ring, skewed, minVirtualNodes: 8, maxVirtualNodes: 512);
        Assert.NotEmpty(adjustments);

        ConsistentHashRing clone = ring.Clone();
        int applied = balancer.ApplyAdjustments(clone, adjustments);
        Assert.Equal(adjustments.Count, applied);

        double migrated = balancer.ComputeEstimatedMigrationFraction(ring, clone, keys);
        Assert.InRange(migrated, 0.0, 1.0);
    }

    [Fact]
    public void ShardKeyExtractor_NormalizesEscapesAndEncodesBinaryCollisionFree()
    {
        ShardKeySpec delimitedSpec = new(new[] { "tenant_id", "region" }, ShardKeyFormat.DelimiterSeparated, "|", caseInsensitiveStrings: true);
        ShardKeyExtractor delimited = new(delimitedSpec);

        Dictionary<string, object?> rowA = new() { ["tenant_id"] = "a|b", ["region"] = "US" };
        Dictionary<string, object?> rowB = new() { ["tenant_id"] = "a", ["region"] = "b|us" };
        Assert.NotEqual(delimited.ExtractKey(rowA), delimited.ExtractKey(rowB));

        Dictionary<string, object?> rowUpper = new() { ["tenant_id"] = "acme", ["region"] = "EU-WEST" };
        Dictionary<string, object?> rowLower = new() { ["tenant_id"] = "ACME", ["region"] = "eu-west" };
        Assert.Equal(delimited.ExtractKey(rowUpper), delimited.ExtractKey(rowLower));

        ShardKeySpec binarySpec = new(new[] { "id", "flag", "amount", "ts", "guid", "note" }, ShardKeyFormat.LengthPrefixedBinary);
        ShardKeyExtractor binary = new(binarySpec);
        Guid g = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");
        DateTime dt = new(2026, 5, 1, 12, 30, 0, DateTimeKind.Utc);
        byte[] bytes1 = binary.ExtractBytesFromValues(42L, true, 12.50m, dt, g, null);
        byte[] bytes2 = binary.ExtractBytesFromValues(42, true, 12.5m, dt, g, null);
        Assert.Equal(bytes1, bytes2);

        Assert.Throws<ArgumentException>(() => new ShardKeySpec(Array.Empty<string>()));
        Assert.Throws<ArgumentException>(() => new ShardKeySpec(new[] { "id", "ID" }));
        Assert.Throws<NotSupportedException>(() => binary.ExtractBytesFromValues(1, true, 1m, dt, g, new object()));
    }

    [Fact]
    public void RebalancePlanner_PlansMinimalMovesSplitsAndBatches()
    {
        ConsistentHashRing source = new(defaultVirtualNodesPerUnitWeight: 16);
        source.AddNode("s1");
        source.AddNode("s2");

        ConsistentHashRing target = source.Clone();
        target.AddNode("s3");

        PartitionRebalancePlanner planner = new();
        RebalanceConstraints constraints = new(TotalDatasetBytes: 1_000_000L, MaxBytesPerMove: 100_000L, MaxConcurrentMovesPerNode: 1);
        RebalancePlan plan = planner.CreatePlan(source, target, constraints);

        Assert.True(plan.RequiresMigration);
        Assert.All(plan.Moves, move => Assert.Equal("s3", move.TargetNodeId));
        Assert.All(plan.Moves, move => Assert.True(move.EstimatedBytes <= 100_000L));
        Assert.Equal(plan.TotalMovedBytes, plan.Moves.Sum(static m => m.EstimatedBytes));
        Assert.NotEmpty(planner.FilterByNode(plan, "s1"));

        IReadOnlyList<IReadOnlyList<PartitionMove>> batches = planner.CreateBatches(plan, maxConcurrentMovesPerNode: 1);
        Assert.NotEmpty(batches);
        foreach (IReadOnlyList<PartitionMove> batch in batches)
        {
            Assert.Equal(batch.Count, batch.Select(static m => m.SourceNodeId).Distinct(StringComparer.Ordinal).Count());
        }

        double seconds = planner.EstimateCompletionSeconds(plan, bytesPerSecondPerNode: 50_000L, maxConcurrentMovesPerNode: 1);
        Assert.True(seconds > 0.0);

        RebalancePlan noop = planner.CreatePlan(source, source.Clone());
        Assert.False(noop.RequiresMigration);
        Assert.Empty(noop.Moves);
    }

    [Fact]
    public void ReplicaPlacementPolicy_EnforcesFailureDomainsExclusionsAndLocalPreference()
    {
        ConsistentHashRing ring = new(defaultVirtualNodesPerUnitWeight: 24);
        ring.AddNode("z1-r1", zone: "z1", rack: "r1");
        ring.AddNode("z1-r2", zone: "z1", rack: "r2");
        ring.AddNode("z2-r1", zone: "z2", rack: "r3");
        ring.AddNode("z3-r1", zone: "z3", rack: "r4");

        ReplicaPlacementPolicy policy = new();
        ReplicaPlacementOptions strictZone = new(
            ReplicationFactor: 3,
            DomainLevel: FailureDomainLevel.Zone,
            StrictDomainIsolation: true,
            PreferLocalZone: true,
            LocalZone: "z2");

        PlacementResult result = policy.SelectReplicas(ring, "order:777", strictZone);
        Assert.True(result.IsFullySatisfied);
        Assert.Equal(3, result.DistinctZones);
        Assert.Equal("z2-r1", result.PrimaryNodeId);
        Assert.Empty(policy.ValidatePlacement(ring, result, strictZone));

        ReplicaPlacementOptions excludedStrict = new(
            ReplicationFactor: 3,
            DomainLevel: FailureDomainLevel.Zone,
            StrictDomainIsolation: true,
            ExcludedNodes: new[] { "z3-r1" });

        PlacementResult degraded = policy.SelectReplicas(ring, "order:777", excludedStrict);
        Assert.False(degraded.IsFullySatisfied);
        Assert.Equal(2, degraded.ReplicaNodeIds.Count);
        Assert.NotEmpty(policy.ValidatePlacement(ring, degraded, excludedStrict));

        ReplicaPlacementOptions bestEffort = excludedStrict with { StrictDomainIsolation = false };
        PlacementResult fallback = policy.SelectReplicas(ring, "order:777", bestEffort);
        Assert.Equal(3, fallback.ReplicaNodeIds.Count);
        Assert.NotEmpty(fallback.Warnings);
        Assert.InRange(policy.ComputeAvailabilityScore(ring, strictZone), 0.99, 1.0);
    }
}
