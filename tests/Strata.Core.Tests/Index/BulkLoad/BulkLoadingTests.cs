using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Strata.Core.Index.BulkLoad;
using Xunit;

namespace Strata.Core.Tests.Index.BulkLoad;

public sealed class BulkLoadingTests
{
    [Fact]
    public void PresortedRunValidator_AcceptsSortedAndDetectsDuplicatesAndInversions()
    {
        PresortedRunValidator<int> allowValidator = new(duplicatePolicy: DuplicatePolicy.Allow);
        RunValidationResult<int> ok = allowValidator.Validate(new[] { 1, 2, 2, 5, 9 });
        Assert.True(ok.IsValid);
        Assert.Equal(5, ok.TotalCount);
        Assert.Equal(1, ok.DuplicateCount);
        Assert.Equal(0, ok.InversionCount);
        Assert.Equal(1, ok.RunCount);
        Assert.Equal(1, ok.MinKey);
        Assert.Equal(9, ok.MaxKey);

        PresortedRunValidator<int> rejectValidator = new(duplicatePolicy: DuplicatePolicy.Reject);
        RunValidationResult<int> dupFail = rejectValidator.Validate(new[] { 1, 2, 2, 3 });
        Assert.False(dupFail.IsValid);
        Assert.Equal(1, dupFail.DuplicateCount);
        Assert.Single(dupFail.Violations);
        Assert.Equal(2, dupFail.Violations[0].Index);

        Assert.Throws<InvalidOperationException>(() => rejectValidator.ThrowIfInvalid(new[] { 10, 5, 20 }));
        Assert.False(allowValidator.IsStrictlySorted(new[] { 1, 2, 2 }));
        Assert.True(allowValidator.IsStrictlySorted(new[] { 1, 2, 3 }));
    }

    [Fact]
    public void PresortedRunValidator_DetectsRunBoundariesAndCapsViolations()
    {
        PresortedRunValidator<int> validator = new(maxViolationsToRecord: 2);
        int[] data = { 1, 3, 5, 2, 4, 4, 9, 0, 7, 1, 0 };

        IReadOnlyList<(int Start, int Length)> runs = validator.DetectRunBoundaries(data);
        Assert.Equal(5, runs.Count);
        Assert.Equal((0, 3), runs[0]);
        Assert.Equal((3, 4), runs[1]);
        Assert.Equal((7, 2), runs[2]);
        Assert.Equal((9, 1), runs[3]);
        Assert.Equal((10, 1), runs[4]);

        RunValidationResult<int> result = validator.Validate(data);
        Assert.False(result.IsValid);
        Assert.Equal(4, result.InversionCount);
        Assert.Equal(2, result.Violations.Count);
        Assert.Equal(0, result.MinKey);
        Assert.Equal(9, result.MaxKey);
        Assert.Empty(validator.DetectRunBoundaries(Array.Empty<int>()));
    }

    [Fact]
    public void PresortedRunValidator_RejectsInvalidArguments()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new PresortedRunValidator<int>(maxViolationsToRecord: -1));
        PresortedRunValidator<int> validator = new();
        Assert.Throws<ArgumentNullException>(() => validator.Validate(null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => validator.ValidatePairwise(1, 2, -1, out _));
    }

    [Fact]
    public void FillFactorPagePacker_PacksAndRebalancesTailPage()
    {
        PagePackerOptions options = new(
            PageSizeBytes: 256,
            PageHeaderBytes: 32,
            EntryOverheadBytes: 8,
            FillFactor: 0.75,
            RebalanceLastPage: true);

        FillFactorPagePacker<int, string> packer = new(options, (_, _) => 16);
        List<KeyValuePair<int, string>> entries = Enumerable.Range(0, 15)
            .Select(i => new KeyValuePair<int, string>(i, $"v{i}"))
            .ToList();

        IReadOnlyList<PackedPage<int, string>> pages = packer.Pack(entries);
        Assert.True(pages.Count >= 2);
        Assert.Equal(15, pages.Sum(p => p.Entries.Count));
        Assert.Equal(0, pages[0].MinKey);
        Assert.Equal(14, pages[^1].MaxKey);
        Assert.True(pages[^1].Entries.Count >= 2);

        PackingSummary summary = packer.Summarize(pages);
        Assert.Equal(pages.Count, summary.PageCount);
        Assert.Equal(15, summary.TotalEntries);
        Assert.True(summary.AverageFillRatio > 0.0 && summary.AverageFillRatio <= 1.0);
        Assert.True(packer.EstimatePageCount(15, 16) >= 2);
        Assert.Equal(0, packer.EstimatePageCount(0, 16));
    }

    [Fact]
    public void FillFactorPagePacker_ThrowsForOversizedEntryAndBadOptions()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new FillFactorPagePacker<int, string>(new PagePackerOptions(PageSizeBytes: 32)));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new FillFactorPagePacker<int, string>(new PagePackerOptions(FillFactor: 0.1)));

        FillFactorPagePacker<int, byte[]> packer = new(
            new PagePackerOptions(PageSizeBytes: 128, PageHeaderBytes: 32, EntryOverheadBytes: 8),
            (_, v) => v.Length);

        KeyValuePair<int, byte[]>[] oversized =
        {
            new(1, new byte[100])
        };

        Assert.Throws<InvalidOperationException>(() => packer.Pack(oversized));
        Assert.Empty(packer.Pack(Array.Empty<KeyValuePair<int, byte[]>>()));
    }

    [Fact]
    public void BottomUpBTreeLoader_BuildsBalancedTreeSupportsLookupAndRangeScan()
    {
        BottomUpBTreeLoader<int, string> loader = new(order: 6, fillFactor: 0.85, allowDuplicates: false);
        List<KeyValuePair<int, string>> entries = Enumerable.Range(0, 120)
            .Select(i => new KeyValuePair<int, string>(i * 2, $"row-{i}"))
            .ToList();

        BulkBTree<int, string> tree = loader.Load(entries);
        Assert.Equal(120, tree.EntryCount);
        Assert.True(tree.Height >= 3);
        Assert.True(tree.VerifyInvariants(out string? error), error);

        Assert.True(tree.TryFind(40, out string? found, out int levels));
        Assert.Equal("row-20", found);
        Assert.Equal(tree.Height, levels);
        Assert.False(tree.TryFind(41, out _, out _));

        IReadOnlyList<KeyValuePair<int, string>> range = tree.RangeScan(20, 30);
        Assert.Equal(6, range.Count);
        Assert.Equal(20, range[0].Key);
        Assert.Equal(30, range[^1].Key);
        Assert.Empty(tree.RangeScan(50, 10));
    }

    [Fact]
    public void BottomUpBTreeLoader_HandlesEmptyAndRejectsUnsortedOrDuplicates()
    {
        BottomUpBTreeLoader<int, int> loader = new(order: 5, fillFactor: 0.8, allowDuplicates: false);
        BulkBTree<int, int> empty = loader.Load(Array.Empty<KeyValuePair<int, int>>());
        Assert.Equal(0, empty.EntryCount);
        Assert.Equal(1, empty.Height);
        Assert.True(empty.VerifyInvariants(out string? error), error);
        Assert.False(empty.TryFind(1, out _, out _));

        KeyValuePair<int, int>[] unsorted = { new(10, 1), new(5, 2) };
        Assert.Throws<InvalidOperationException>(() => loader.Load(unsorted));

        KeyValuePair<int, int>[] duplicate = { new(10, 1), new(10, 2) };
        Assert.Throws<InvalidOperationException>(() => loader.Load(duplicate));

        Assert.Throws<ArgumentOutOfRangeException>(() => new BottomUpBTreeLoader<int, int>(order: 3));
        Assert.Throws<ArgumentOutOfRangeException>(() => new BottomUpBTreeLoader<int, int>(fillFactor: 1.5));
    }

    [Fact]
    public void ParallelSortMergeLoader_SortsUnsortedInputAndAppliesDuplicateStrategies()
    {
        KeyValuePair<int, string>[] input =
        {
            new(5, "a"), new(1, "b"), new(3, "c"), new(5, "d"),
            new(2, "e"), new(3, "f"), new(4, "g"), new(1, "h")
        };

        BulkIndexProgressTracker tracker = new();
        ParallelSortMergeLoader<int, string> keepFirst = new(
            new ParallelSortMergeOptions(RunSize: 3, MaxDegreeOfParallelism: 2, DuplicateStrategy: MergeDuplicateStrategy.KeepFirst, BTreeOrder: 6));

        (BulkBTree<int, string> tree, SortMergeStats stats) = keepFirst.BuildIndex(input, tracker);
        Assert.Equal(8, stats.TotalInputEntries);
        Assert.Equal(5, stats.OutputEntries);
        Assert.Equal(3, stats.RunsCreated);
        Assert.Equal(3, stats.DuplicatesResolved);
        Assert.True(tree.VerifyInvariants(out string? error), error);
        Assert.True(tree.TryFind(5, out string? v5, out _));
        Assert.Equal("a", v5);

        ParallelSortMergeLoader<int, string> keepLast = new(
            new ParallelSortMergeOptions(RunSize: 3, DuplicateStrategy: MergeDuplicateStrategy.KeepLast));
        (IReadOnlyList<KeyValuePair<int, string>> lastSorted, _) = keepLast.SortAndMerge(input);
        Assert.Equal("d", lastSorted.Single(p => p.Key == 5).Value);

        ParallelSortMergeLoader<int, string> reject = new(
            new ParallelSortMergeOptions(RunSize: 2, DuplicateStrategy: MergeDuplicateStrategy.Reject));
        Assert.Throws<InvalidOperationException>(() => reject.SortAndMerge(input));
    }

    [Fact]
    public void ParallelSortMergeLoader_ValidatesOptionsAndMergesExplicitRuns()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ParallelSortMergeLoader<int, int>(new ParallelSortMergeOptions(RunSize: 0)));

        ParallelSortMergeLoader<int, int> loader = new(
            new ParallelSortMergeOptions(RunSize: 4, DuplicateStrategy: MergeDuplicateStrategy.KeepAll));

        IReadOnlyList<KeyValuePair<int, int>>[] runs =
        {
            new[] { new KeyValuePair<int, int>(1, 10), new KeyValuePair<int, int>(4, 40) },
            new[] { new KeyValuePair<int, int>(2, 20), new KeyValuePair<int, int>(4, 41) }
        };

        IReadOnlyList<KeyValuePair<int, int>> merged = loader.MergeSortedRuns(runs, out int dups);
        Assert.Equal(0, dups);
        Assert.Equal(new[] { 1, 2, 4, 4 }, merged.Select(p => p.Key).ToArray());
    }

    [Fact]
    public void BulkIndexProgressTracker_TracksPhasesThroughputEtaAndConcurrency()
    {
        DateTimeOffset now = new(2026, 12, 30, 10, 0, 0, TimeSpan.Zero);
        BulkIndexProgressTracker tracker = new(() => now);
        List<BulkIndexProgressSnapshot> seen = new();
        tracker.Subscribe(seen.Add);

        tracker.Start(expectedItems: 100, totalRuns: 4);
        tracker.EnterPhase(BulkLoadPhase.Reading);
        now = now.AddSeconds(2);
        tracker.ReportProgress(50, 1000);

        BulkIndexProgressSnapshot mid = tracker.GetSnapshot();
        Assert.Equal(BulkLoadPhase.Reading, mid.CurrentPhase);
        Assert.Equal(50.0, mid.OverallPercent, 1);
        Assert.Equal(25.0, mid.ItemsPerSecond, 1);
        Assert.Equal(500.0, mid.BytesPerSecond, 1);
        Assert.NotNull(mid.EstimatedRemaining);
        Assert.Equal(2.0, mid.EstimatedRemaining.Value.TotalSeconds, 1);

        Parallel.For(0, 10, _ => tracker.ReportProgress(5, 100));
        tracker.Complete();
        BulkIndexProgressSnapshot done = tracker.GetSnapshot();
        Assert.True(done.IsTerminal);
        Assert.Equal(100.0, done.OverallPercent);
        Assert.Equal(100, done.ItemsProcessed);
        Assert.True(seen.Count >= 5);

        tracker.Reset();
        tracker.Start();
        tracker.Fail("disk full");
        Assert.Equal(BulkLoadPhase.Failed, tracker.GetSnapshot().CurrentPhase);
        Assert.Equal("disk full", tracker.GetSnapshot().LastError);
        Assert.Throws<ArgumentException>(() => tracker.EnterPhase(BulkLoadPhase.Completed));
    }
}
