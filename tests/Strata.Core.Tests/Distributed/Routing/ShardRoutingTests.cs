using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Strata.Core.Distributed.Routing;
using Xunit;

namespace Strata.Core.Tests.Distributed.Routing;

public sealed class ShardRoutingTests
{
    private static List<ShardRouteDescriptor> CreateSampleRoutes() =>
    [
        new("s1", "node1:5432", "a", "h", IsPrimary: true, IsWritable: true, Epoch: 1),
        new("s1-r1", "node1r:5432", "a", "h", IsPrimary: false, IsWritable: false, Epoch: 1),
        new("s2", "node2:5432", "h", "p", IsPrimary: true, IsWritable: true, Epoch: 1),
        new("s3", "node3:5432", "p", null, IsPrimary: true, IsWritable: false, Epoch: 1)
    ];

    [Fact]
    public void Router_PointLookupAndRangePruning_RouteOnlyMatchingShards()
    {
        DistributedQueryRouter router = new();
        router.RegisterTableRoutes("orders", CreateSampleRoutes(), catalogVersion: 3);

        QueryRoutingPlan point = router.Route(new RoutedQueryRequest("orders", PartitionKey: "k123"));
        Assert.Equal(QueryRoutingKind.PointLookup, point.RoutingKind);
        Assert.True(point.IsSingleShard);
        Assert.Equal("s2", point.TargetShards[0].ShardId);
        Assert.Equal(2, point.PrunedShardCount);

        QueryRoutingPlan range = router.Route(new RoutedQueryRequest("orders", RangeStartKey: "g", RangeEndKey: "m"));
        Assert.Equal(QueryRoutingKind.RangeScan, range.RoutingKind);
        Assert.Equal(["s1", "s2"], range.TargetShards.Select(s => s.ShardId).ToArray());
        Assert.Equal(1, range.PrunedShardCount);

        QueryRoutingPlan scatter = router.Route(new RoutedQueryRequest("orders"));
        Assert.Equal(QueryRoutingKind.ScatterGather, scatter.RoutingKind);
        Assert.Equal(3, scatter.TargetShards.Count);
        Assert.Equal(0, scatter.PrunedShardCount);
    }

    [Fact]
    public void Router_ReplicaSelectionAndErrorPaths_EnforceHealthAndWritability()
    {
        HashSet<string> healthy = new(StringComparer.Ordinal) { "s1", "s1-r1", "s2", "s3" };
        DistributedQueryRouter router = new(id => healthy.Contains(id));
        router.RegisterTableRoutes("orders", CreateSampleRoutes(), catalogVersion: 5);

        QueryRoutingPlan replicaRead = router.Route(
            new RoutedQueryRequest("orders", PartitionKey: "c10", PreferReplica: true));
        Assert.Equal("s1-r1", replicaRead.TargetShards[0].ShardId);

        healthy.Remove("s1-r1");
        QueryRoutingPlan fallbackRead = router.Route(
            new RoutedQueryRequest("orders", PartitionKey: "c10", PreferReplica: true));
        Assert.Equal("s1", fallbackRead.TargetShards[0].ShardId);

        Assert.Throws<InvalidOperationException>(() =>
            router.Route(new RoutedQueryRequest("orders", PartitionKey: "z99", IsWrite: true)));
        Assert.Throws<InvalidOperationException>(() =>
            router.Route(new RoutedQueryRequest("orders", PartitionKey: "c10", RequiredEpoch: 99)));
        Assert.Throws<ArgumentException>(() =>
            router.RegisterTableRoutes("bad", [
                new("a", "n1", "a", "m", true, true, 1),
                new("b", "n2", "k", "z", true, true, 1)
            ], 1));
    }

    [Fact]
    public void ScatterGatherMerger_KWayMergeDistinctOffsetLimit_WorksCorrectly()
    {
        ScatterGatherMerger merger = new();
        ShardResultBatch b1 = new("s1", [
            Row(("id", 10), ("name", "alpha")),
            Row(("id", 30), ("name", "gamma")),
            Row(("id", 30), ("name", "gamma"))
        ]);
        ShardResultBatch b2 = new("s2", [
            Row(("id", 20), ("name", "beta")),
            Row(("id", 40), ("name", "delta")),
            Row(("id", 50), ("name", null))
        ], IsPartial: true);

        MergeOptions options = new(
            OrderBy: [new SortSpecification("name", Descending: false, NullsLast: true)],
            Offset: 1,
            Limit: 3,
            Distinct: true,
            AssumePreSorted: false);

        MergedQueryResult result = merger.Merge([b1, b2], options);
        Assert.True(result.HasPartialResults);
        Assert.Equal(2, result.ContributingShardCount);
        Assert.Equal(new string?[] { "beta", "delta", "gamma" }, result.Rows.Select(r => (string?)r.GetValue("name")));
        Assert.Equal(0, result.DuplicatesRemoved);
    }

    [Fact]
    public void ScatterGatherMerger_MergeAggregatesAndValidation_ComputesExactAverage()
    {
        ScatterGatherMerger merger = new();
        IReadOnlyList<FinalAggregate> merged = merger.MergeAggregates([
            new PartialAggregate("us", Count: 2, Sum: 20, Min: 5, Max: 15),
            new PartialAggregate("us", Count: 8, Sum: 180, Min: 10, Max: 40),
            new PartialAggregate("eu", Count: 0, Sum: 0, Min: null, Max: null)
        ]);

        Assert.Single(merged);
        Assert.Equal("us", merged[0].GroupKey);
        Assert.Equal(10, merged[0].Count);
        Assert.Equal(200, merged[0].Sum);
        Assert.Equal(20, merged[0].Average);
        Assert.Equal(5, merged[0].Min);
        Assert.Equal(40, merged[0].Max);

        Assert.Throws<ArgumentException>(() =>
            merger.Merge([new ShardResultBatch("s1", []), new ShardResultBatch("s1", [])], new MergeOptions([])));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            merger.Merge([], new MergeOptions([], Offset: -1)));
    }

    [Fact]
    public void ShardHealthHeartbeat_TransitionsWithHysteresisDrainAndPhiSuspicion()
    {
        HeartbeatPolicy policy = new(
            SuspectTimeoutMs: 1_000,
            UnreachableTimeoutMs: 3_000,
            MaxConsecutiveFailures: 2,
            RecoverySuccessThreshold: 2,
            DegradedRttThresholdMs: 100.0);
        ShardHealthHeartbeat hb = new(policy);
        hb.RegisterShard("s1", initialTimestampMs: 0);
        hb.RegisterShard("s2", initialTimestampMs: 0);

        hb.RecordHeartbeat(new HeartbeatSample("s1", 100, 12.0, true));
        hb.RecordHeartbeat(new HeartbeatSample("s1", 200, 15.0, false));
        Assert.Equal(ShardHealthState.Suspect, hb.GetStatus("s1").State);

        hb.RecordHeartbeat(new HeartbeatSample("s1", 300, 0.0, false));
        Assert.Equal(ShardHealthState.Unreachable, hb.GetStatus("s1").State);
        Assert.False(hb.IsRoutable("s1"));

        hb.RecordHeartbeat(new HeartbeatSample("s1", 400, 10.0, true));
        Assert.Equal(ShardHealthState.Suspect, hb.GetStatus("s1").State);
        hb.RecordHeartbeat(new HeartbeatSample("s1", 500, 10.0, true));
        Assert.Equal(ShardHealthState.Healthy, hb.GetStatus("s1").State);

        hb.BeginDrain("s2", 600);
        Assert.Equal(ShardHealthState.Draining, hb.GetStatus("s2").State);

        IReadOnlyList<ShardHealthStatus> eval = hb.EvaluateCluster(nowMs: 4_000);
        ShardHealthStatus s1Eval = eval.Single(s => s.ShardId == "s1");
        Assert.Equal(ShardHealthState.Unreachable, s1Eval.State);
        Assert.True(s1Eval.SuspicionPhi > 0.0);
        Assert.Equal(1, hb.GetClusterSummary().DrainingCount);
    }

    [Fact]
    public void PartitionSplitExecutor_FullLifecycleAndRollback_EnforcesPhaseInvariants()
    {
        PartitionSplitExecutor executor = new();
        PartitionKeyRange range = new("a", "z");
        string splitKey = executor.ChooseSplitKey(["a", "d", "m", "t", "z"], range);
        Assert.Equal("m", splitKey);

        SplitOperationSnapshot planned = executor.PlanSplit("op1", "orders", "s1", "s1a", "s1b", range, splitKey, 100);
        Assert.Equal(SplitPhase.Planned, planned.Phase);

        executor.BeginCopy("op1");
        executor.RecordCopyProgress("op1", 60);
        SplitResultBatch split = executor.PartitionRows("op1", [
            new KeyValuePair<string, byte[]>("b", Encoding.UTF8.GetBytes("1")),
            new KeyValuePair<string, byte[]>("m", Encoding.UTF8.GetBytes("2")),
            new KeyValuePair<string, byte[]>("y", Encoding.UTF8.GetBytes("3"))
        ]);
        Assert.Single(split.LeftRows);
        Assert.Equal(2, split.RightRows.Count);

        executor.BeginCatchUp("op1");
        executor.RecordCatchUpDelta("op1", 5);
        SplitOperationSnapshot done = executor.CommitSwitch("op1", currentEpoch: 7);
        Assert.Equal(SplitPhase.Completed, done.Phase);
        Assert.Equal(8, done.NewEpoch);
        Assert.Throws<InvalidOperationException>(() => executor.Rollback("op1", "too late"));

        executor.PlanSplit("op2", "orders", "s1", "s1c", "s1d", range, "k", 50);
        SplitOperationSnapshot rolledBack = executor.Rollback("op2", "cancelled");
        Assert.Equal(SplitPhase.RolledBack, rolledBack.Phase);
        Assert.Empty(executor.GetActiveSplits());
    }

    [Fact]
    public void GlobalCatalogSync_DeltaReplicationTamperDetectionAndSnapshotInstall()
    {
        GlobalCatalogSync primary = new("node-a", maxRetainedDeltas: 5);
        GlobalCatalogSync replica = new("node-b", maxRetainedDeltas: 5);

        CatalogDeltaEntry e1 = primary.AppendChange(CatalogChangeKind.TableCreated, "users", null, "{}", 100);
        CatalogDeltaEntry e2 = primary.AppendChange(CatalogChangeKind.ShardAdded, "users", "s1", "host1:5432", 110);

        CatalogDeltaBatch batch = primary.BuildDeltaSince(0);
        Assert.False(batch.RequiresFullSnapshot);
        Assert.Equal(2, batch.Entries.Count);

        SyncAckResult ack = replica.ApplyDelta(primary.CurrentVersion, batch.Entries, "node-a");
        Assert.False(ack.ConflictDetected);
        Assert.Equal(2, ack.AppliedCount);
        Assert.Equal("host1:5432", replica.GetShardPayload("users", "s1"));

        SyncAckResult dupAck = replica.ApplyDelta(primary.CurrentVersion, [e1, e2], "node-a");
        Assert.Equal(0, dupAck.AppliedCount);
        Assert.Equal(2, dupAck.SkippedDuplicateCount);

        CatalogDeltaEntry tampered = e2 with { Payload = "evil:9999" };
        Assert.Throws<InvalidOperationException>(() =>
            replica.ApplyDelta(3, [tampered], "node-a"));

        CatalogSnapshot snapshot = primary.CreateSnapshot(200);
        Assert.True(GlobalCatalogSync.VerifySnapshotChecksum(snapshot));
        GlobalCatalogSync fresh = new("node-c");
        fresh.InstallSnapshot(snapshot);
        Assert.Equal(primary.CurrentVersion, fresh.CurrentVersion);
        Assert.Equal("host1:5432", fresh.GetShardPayload("users", "s1"));
        Assert.Equal(2, primary.GetQuorumVersion(quorumSize: 1));
    }

    private static ShardRow Row(params (string Key, IComparable? Value)[] cols)
    {
        Dictionary<string, IComparable?> dict = new(StringComparer.Ordinal);
        foreach ((string key, IComparable? value) in cols)
        {
            dict[key] = value;
        }
        return new ShardRow(dict);
    }
}
