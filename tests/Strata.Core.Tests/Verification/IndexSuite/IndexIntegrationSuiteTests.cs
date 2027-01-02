using System;
using System.Collections.Generic;
using Strata.Core.Index;
using Strata.Core.Verification.IndexSuite;
using Xunit;

namespace Strata.Core.Tests.Verification.IndexSuite;

public sealed class IndexIntegrationSuiteTests
{
    [Fact]
    public void BulkChurnVerifier_WithOverwritesAndPersistence_Succeeds()
    {
        BTreeBulkChurnVerifier verifier = new();
        BulkChurnOptions options = new(Order: 6, KeyCount: 240, OverwritePasses: 3, Seed: 101, VerifyPersistence: true);

        BulkChurnReport report = verifier.Verify(options);

        Assert.True(report.Succeeded, string.Join(" | ", report.Failures));
        Assert.Equal(240, report.ExpectedCount);
        Assert.Equal(240, report.ActualCount);
        Assert.Equal(360, report.OverwriteOperations);
        Assert.True(report.Height >= 2);
        Assert.True(report.MaxNodesVisited <= report.Height);
        Assert.True(report.AverageNodesVisited > 0.0);
        Assert.True(report.PersistenceVerified);
    }

    [Fact]
    public void BulkChurnVerifier_SequentialAndReverse_MatchReference()
    {
        BTreeBulkChurnVerifier verifier = new();

        BulkChurnReport report = verifier.VerifySequentialAndReverse(order: 5, keyCount: 180);

        Assert.True(report.Succeeded, string.Join(" | ", report.Failures));
        Assert.Equal(180, report.ExpectedCount);
        Assert.Equal(180, report.ActualCount);
        Assert.True(report.Height >= 2);
    }

    [Fact]
    public void BulkChurnVerifier_InvalidOptions_ThrowsExpectedExceptions()
    {
        BTreeBulkChurnVerifier verifier = new();

        Assert.Throws<ArgumentNullException>(() => verifier.Verify(null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => verifier.Verify(new BulkChurnOptions(Order: 3)));
        Assert.Throws<ArgumentOutOfRangeException>(() => verifier.Verify(new BulkChurnOptions(KeyCount: 0)));
        Assert.Throws<ArgumentOutOfRangeException>(() => verifier.Verify(new BulkChurnOptions(OverwritePasses: -1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => verifier.VerifySequentialAndReverse(order: 2, keyCount: 10));
        Assert.Throws<ArgumentOutOfRangeException>(() => verifier.VerifySequentialAndReverse(order: 4, keyCount: 0));
    }

    [Fact]
    public void SkewedKeySplitDriver_AllPatternsPassBoundsAndParity()
    {
        SkewedKeySplitDriver driver = new();

        IReadOnlyList<SkewSplitResult> results = driver.RunAllPatterns(order: 6, keyCount: 300, seed: 19);

        Assert.Equal(4, results.Count);
        foreach (SkewSplitResult result in results)
        {
            Assert.True(result.Passed, $"{result.Pattern}: {string.Join(" | ", result.Violations)}");
            Assert.True(result.InsertedCount > 0);
            Assert.True(result.FinalHeight <= result.ExpectedMaxHeight);
            Assert.True(result.MaxVisitedDepth <= result.FinalHeight);
            Assert.NotEmpty(result.SampleKeys);
        }
    }

    [Fact]
    public void SkewedKeySplitDriver_MultiClusterHotspotsAndValidation()
    {
        SkewedKeySplitDriver driver = new();

        SkewSplitResult hotspot = driver.VerifyMultiClusterHotspots(order: 6, clusterCount: 4, keysPerCluster: 50, gapStride: 10_000);

        Assert.True(hotspot.Passed, string.Join(" | ", hotspot.Violations));
        Assert.Equal(200, hotspot.InsertedCount);
        Assert.Throws<ArgumentOutOfRangeException>(() => driver.RunPattern(SkewPattern.AscendingRun, order: 3, keyCount: 20));
        Assert.Throws<ArgumentOutOfRangeException>(() => driver.RunPattern(SkewPattern.AscendingRun, order: 4, keyCount: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => driver.VerifyMultiClusterHotspots(4, 0, 10, 100));
        Assert.Throws<ArgumentOutOfRangeException>(() => driver.VerifyMultiClusterHotspots(4, 2, 10, 5));
    }

    [Fact]
    public void RangeBoundaryMatrixProbe_FullMatrixAndSlidingWindowsPass()
    {
        BPlusTreeIndex tree = new(order: 5);
        Dictionary<long, RecordPointer> oracle = new();
        for (int i = 0; i < 120; i++)
        {
            long key = i * 5L - 200L;
            RecordPointer ptr = new(i / 20, i % 20);
            tree.Insert(key, ptr);
            oracle[key] = ptr;
        }

        RangeBoundaryMatrixProbe probe = new();
        RangeMatrixReport matrix = probe.RunMatrix(tree, oracle);
        RangeMatrixReport windows = probe.VerifySlidingWindows(tree, oracle, windowWidth: 16);

        Assert.True(matrix.AllPassed, $"Failed {matrix.FailedCases} range cases.");
        Assert.True(matrix.TotalCases >= 10);
        Assert.True(windows.AllPassed);
        Assert.True(windows.TotalCases >= 5);
    }

    [Fact]
    public void RangeBoundaryMatrixProbe_EmptyTreeAndInvalidArguments()
    {
        BPlusTreeIndex empty = new(order: 4);
        RangeBoundaryMatrixProbe probe = new();

        RangeMatrixReport report = probe.RunMatrix(empty, new Dictionary<long, RecordPointer>());

        Assert.True(report.AllPassed);
        Assert.Equal(3, report.TotalCases);
        Assert.Throws<ArgumentNullException>(() => probe.RunMatrix(null!, new Dictionary<long, RecordPointer>()));
        Assert.Throws<ArgumentNullException>(() => probe.RunMatrix(empty, null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => probe.VerifySlidingWindows(empty, new Dictionary<long, RecordPointer>(), 0));
    }

    [Fact]
    public void SecondaryPrefixIntegrityProbe_StandardCorpusSucceeds()
    {
        SecondaryPrefixIntegrityProbe probe = new();

        PrefixProbeReport report = probe.RunStandardCorpus();

        Assert.True(report.Succeeded, string.Join(" | ", report.Failures));
        Assert.True(report.DistinctKeys > 0);
        Assert.True(report.TotalEntries > 0);
        Assert.True(report.PrefixQueriesVerified > 0);
        Assert.True(report.RadixQueriesVerified > 0);
        Assert.Equal(6, report.DeleteOperationsVerified);
    }

    [Fact]
    public void SecondaryPrefixIntegrityProbe_NullArgumentsThrow()
    {
        SecondaryPrefixIntegrityProbe probe = new();
        (string, RecordPointer)[] emptySec = Array.Empty<(string, RecordPointer)>();
        (string, long)[] emptyRadix = Array.Empty<(string, long)>();
        string[] emptyStrings = Array.Empty<string>();

        Assert.Throws<ArgumentNullException>(() => probe.VerifySecondaryIndex(null!, emptyStrings, emptySec));
        Assert.Throws<ArgumentNullException>(() => probe.VerifySecondaryIndex(emptySec, null!, emptySec));
        Assert.Throws<ArgumentNullException>(() => probe.VerifyRadixPrefixTree(null!, emptyStrings, emptyStrings, emptyRadix));
    }

    [Fact]
    public void CompositeKeyOrderingProbe_OrderingSlicesAndRoundTripsPass()
    {
        CompositeKeyOrderingProbe probe = new();
        CompositeKey[] keys =
        {
            new(-100, 50, "zebra"),
            new(-100, 50, "alpha"),
            new(-100, 100, "beta"),
            new(0, 0, "origin"),
            new(0, 42, "mid"),
            new(12, 5, "a"),
            new(12, 5, "b"),
            new(12, 999_999, "high"),
            new(32_767, 1, "max_part")
        };

        CompositeOrderingReport report = probe.VerifyOrdering(keys, btreeOrder: 5);

        Assert.True(report.Passed, string.Join(" | ", report.Violations));
        Assert.Equal(keys.Length, report.TestedCount);
        Assert.Equal(4, report.PartitionSliceChecks);
        Assert.True(report.PairwiseChecks > 0);
        Assert.Equal(7, report.EncodingRoundTrips);
    }

    [Fact]
    public void CompositeKeyOrderingProbe_BoundaryValidationThrows()
    {
        CompositeKeyOrderingProbe probe = new();

        Assert.Throws<ArgumentOutOfRangeException>(() => probe.EncodeOrderPreservingKey(-40_000, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => probe.EncodeOrderPreservingKey(40_000, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => probe.EncodeOrderPreservingKey(0, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => probe.DecodeOrderPreservingKey(-1));
        Assert.Throws<ArgumentNullException>(() => probe.VerifyOrdering(null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => probe.VerifyOrdering(Array.Empty<CompositeKey>(), btreeOrder: 2));
    }
}
