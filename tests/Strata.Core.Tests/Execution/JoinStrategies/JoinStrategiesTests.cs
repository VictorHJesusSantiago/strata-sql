using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Execution.JoinStrategies;
using Xunit;

namespace Strata.Core.Tests.Execution.JoinStrategies;

public sealed class JoinStrategiesTests
{
    private sealed record RowEntry(string? Key, int Value);

    [Fact]
    public void BroadcastSmallTableJoin_InnerAndOuterPartitions_ProducesExpectedRowsAndStats()
    {
        var options = new BroadcastJoinOptions(
            MaxBuildRows: 10,
            MaxEstimatedBuildBytes: 1024,
            EmitUnmatchedProbe: true,
            EmitUnmatchedBuild: true,
            MatchNullKeys: false);

        var join = new BroadcastSmallTableJoin<string, RowEntry, RowEntry>(
            b => b.Key,
            p => p.Key,
            options);

        Assert.True(join.CanBroadcast(3, 192));
        Assert.False(join.CanBroadcast(11, 100));
        Assert.False(join.CanBroadcast(-1, 100));

        var build = new[]
        {
            new RowEntry("A", 1),
            new RowEntry("A", 2),
            new RowEntry("C", 3),
            new RowEntry(null, 99)
        };
        join.Build(build, _ => 32);

        var partitions = new IEnumerable<RowEntry>[]
        {
            [new RowEntry("A", 10), new RowEntry("B", 20)],
            [new RowEntry(null, 30)]
        };

        List<string> results = join.ProbeAllPartitions(
            partitions,
            (probe, matched) => $"{probe?.Key ?? "NULL"}:{probe?.Value ?? -1}|{matched?.Key ?? "NULL"}:{matched?.Value ?? -1}");

        Assert.Equal(6, results.Count);
        Assert.Contains("A:10|A:1", results);
        Assert.Contains("A:10|A:2", results);
        Assert.Contains("B:20|NULL:-1", results);
        Assert.Contains("NULL:30|NULL:-1", results);
        Assert.Contains("NULL:-1|C:3", results);
        Assert.Contains("NULL:-1|NULL:99", results);

        BroadcastJoinStats stats = join.GetStats();
        Assert.Equal(4, stats.BuildRows);
        Assert.Equal(128, stats.EstimatedBuildBytes);
        Assert.Equal(3, stats.ProbeRows);
        Assert.Equal(2, stats.MatchedRows);
        Assert.Equal(2, stats.UnmatchedProbeRows);
        Assert.Equal(2, stats.PartitionsServed);
        Assert.Equal(2.0, stats.PartitionSkewRatio);
    }

    [Fact]
    public void BroadcastSmallTableJoin_ThrowsOnInvalidStateAndThresholdOverflow()
    {
        var join = new BroadcastSmallTableJoin<string, RowEntry, RowEntry>(
            b => b.Key,
            p => p.Key,
            new BroadcastJoinOptions(MaxBuildRows: 2, MaxEstimatedBuildBytes: 100));

        Assert.Throws<InvalidOperationException>(() =>
            join.ProbePartition([new RowEntry("A", 1)], (_, _) => 1));

        Assert.Throws<InvalidOperationException>(() =>
            join.Build([new RowEntry("A", 1), new RowEntry("B", 2), new RowEntry("C", 3)]));

        Assert.Throws<InvalidOperationException>(() =>
            join.Build([new RowEntry("A", 1), new RowEntry("B", 2)], _ => 60));

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new BroadcastJoinOptions(MaxBuildRows: 0).Validate());
    }

    [Fact]
    public void ZigZagMergeIndexJoin_GallopsDuplicatesAndSkipsSparseRanges()
    {
        var join = new ZigZagMergeIndexJoin<int, int, int>(k => k, k => k);
        int[] left = [1, 2, 3, 5, 5, 50, 100, 101, 102, 1000];
        int[] right = [5, 5, 40, 41, 42, 43, 100, 999, 1000];

        IReadOnlyList<ZigZagMatch<int, int>> matches = join.Intersect(left, right);
        Assert.Equal(6, matches.Count);
        Assert.Equal(4, matches.Count(m => m.Left == 5 && m.Right == 5));
        Assert.Contains(new ZigZagMatch<int, int>(100, 100), matches);
        Assert.Contains(new ZigZagMatch<int, int>(1000, 1000), matches);

        Assert.NotNull(join.LastStats);
        Assert.Equal(6, join.LastStats.MatchedPairs);
        Assert.Equal(3, join.LastStats.DistinctMatchedKeys);
        Assert.True(join.LastStats.SkippedLeft > 0);
        Assert.True(join.LastStats.SkippedRight > 0);

        IReadOnlyList<int> distinctKeys = join.IntersectKeys(left, right);
        Assert.Equal(new[] { 5, 100, 1000 }, distinctKeys);
        Assert.Equal(6, join.CountMatches(left, right));
    }

    [Fact]
    public void ZigZagMergeIndexJoin_ThrowsWhenInputUnsorted()
    {
        var join = new ZigZagMergeIndexJoin<int, int, int>(k => k, k => k);
        Assert.Throws<InvalidOperationException>(() =>
            join.Intersect([1, 5, 3], [1, 3, 5]));
    }

    [Fact]
    public void HashSemiJoinDeduplicator_SupportsSemiAntiAndNullAwareAnti()
    {
        var semi = new HashSemiJoinDeduplicator<string, RowEntry>(StringComparer.OrdinalIgnoreCase);
        semi.Build(["alpha", "beta", "alpha"]);

        var probe = new[]
        {
            new RowEntry("ALPHA", 1),
            new RowEntry("alpha", 2),
            new RowEntry("gamma", 3),
            new RowEntry(null, 4),
            new RowEntry(null, 5)
        };

        List<RowEntry> semiRows = semi.Execute(probe, r => r.Key, SemiJoinMode.Semi, deduplicateProbe: true);
        Assert.Single(semiRows);
        Assert.Equal(1, semiRows[0].Value);
        Assert.True(semi.ContainsMatch("BETA"));
        Assert.False(semi.ContainsMatch(null));

        List<RowEntry> antiRows = semi.Execute(probe, r => r.Key, SemiJoinMode.Anti, deduplicateProbe: true);
        Assert.Equal(2, antiRows.Count);
        Assert.Contains(antiRows, r => r.Key == "gamma");
        Assert.Contains(antiRows, r => r.Key is null && r.Value == 4);

        semi.TryAddBuildKey(null);
        Assert.True(semi.HasBuildNullKeys);
        List<string?> nullAware = semi.FilterMatchingKeys(["alpha", "gamma", null], SemiJoinMode.NullAwareAnti);
        Assert.Empty(nullAware);

        SemiJoinStats stats = semi.GetStats();
        Assert.Equal(4, stats.BuildRows);
        Assert.Equal(1, stats.BuildNullKeys);
        Assert.Equal(2, stats.BuildDistinctKeys);
        Assert.Equal(3, stats.SuppressedByNullAwareAnti);
    }

    [Fact]
    public void OuterJoinNullPadder_PadsLeftRightAndFullOuterWithMatchIndicator()
    {
        var padder = new OuterJoinNullPadder(
            leftWidth: 2,
            rightWidth: 2,
            OuterJoinKind.FullOuter,
            includeMatchIndicator: true,
            rightDefaults: ["MISSING", -1]);

        Assert.Equal(5, padder.OutputWidth);
        var leftRows = new object?[][] { [1, "L1"], [2, "L2"] };
        var rightRows = new object?[][] { ["R1", 10], ["R3", 30] };
        var matchedPairs = new[] { (0, 0) };

        List<object?[]> projected = padder.ProjectWithPadding(leftRows, rightRows, matchedPairs);
        Assert.Equal(3, projected.Count);
        Assert.Equal(new object?[] { 1, "L1", "R1", 10, true }, projected[0]);
        Assert.Equal(new object?[] { 2, "L2", "MISSING", -1, false }, projected[1]);
        Assert.Equal(new object?[] { null, null, "R3", 30, false }, projected[2]);

        OuterJoinPaddingStats stats = padder.GetStats();
        Assert.Equal(1, stats.InnerMatches);
        Assert.Equal(1, stats.LeftNullPadded);
        Assert.Equal(1, stats.RightNullPadded);
        Assert.Equal(3, stats.TotalOutputRows);

        Assert.Throws<ArgumentException>(() => padder.CombineMatch([1], ["R1", 10]));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            padder.ProjectWithPadding(leftRows, rightRows, [(5, 0)]));
    }

    [Fact]
    public void OuterJoinNullPadder_InnerJoinSuppressesUnmatchedRows()
    {
        var inner = new OuterJoinNullPadder(1, 1, OuterJoinKind.Inner);
        Assert.Null(inner.TryPadUnmatchedLeft(["L"]));
        Assert.Null(inner.TryPadUnmatchedRight(["R"]));
        Assert.Empty(inner.PadAllUnmatchedRight([["R"]], new HashSet<int>()));
    }

    [Fact]
    public void AsymmetricHashJoinDriver_SwapsRolesAndSpillsCorrectly()
    {
        var swapDriver = new AsymmetricHashJoinDriver<int, int, int>(
            l => l,
            r => r,
            new AsymmetricHashJoinOptions(
                MaxBuildRowsBeforeSwap: 3,
                MaxBuildMemoryBytes: 100_000,
                AllowRoleSwap: true));

        List<(int Left, int Right)> swappedMatches = swapDriver.Execute(
            [1, 2, 3, 4, 5, 6],
            [2, 4, 4]);
        Assert.Equal(3, swappedMatches.Count);
        AsymmetricHashJoinStats swapStats = swapDriver.GetStats();
        Assert.Equal(AsymmetricJoinState.Completed, swapStats.State);
        Assert.Equal(1, swapStats.RoleSwaps);
        Assert.Equal(0, swapStats.SpillPartitionsUsed);

        var spillDriver = new AsymmetricHashJoinDriver<int, int, int>(
            l => l,
            r => r,
            new AsymmetricHashJoinOptions(
                MaxBuildRowsBeforeSwap: 100,
                MaxBuildMemoryBytes: 128,
                SpillPartitionCount: 4,
                AllowRoleSwap: true));

        List<(int Left, int Right)> spilledMatches = spillDriver.Execute(
            [1, 2, 3, 4],
            [2, 4, 6],
            _ => 32,
            _ => 32);
        Assert.Equal(2, spilledMatches.Count);
        AsymmetricHashJoinStats spillStats = spillDriver.GetStats();
        Assert.True(spillStats.SpillPartitionsUsed > 0);
        Assert.Equal(7, spillStats.SpilledRows);
        Assert.InRange(spillDriver.ComputePartition(42, 4), 0, 3);
        Assert.Throws<ArgumentOutOfRangeException>(() => spillDriver.ComputePartition(42, 0));
    }
}
