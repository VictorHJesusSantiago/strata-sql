using System;
using System.Collections.Generic;
using Strata.Core.TimeSeries.Storage;
using Xunit;

namespace Strata.Core.Tests.TimeSeries.Storage;

public sealed class TsStorageTests
{
    [Fact]
    public void TimeBucketChunkStore_AppendsSortsAndQueriesAcrossBuckets()
    {
        TimeBucketChunkStore store = new TimeBucketChunkStore(100);

        Assert.Equal(-100, store.BucketStartFor(-1));
        Assert.Equal(-100, store.BucketStartFor(-100));
        Assert.Equal(0, store.BucketStartFor(99));

        store.Append("cpu", 150, 4.0);
        store.Append("cpu", 110, 2.0);
        store.Append("cpu", 50, 1.0);
        store.Append("cpu", 205, 8.0);

        IReadOnlyList<TimeSeriesSample> slice = store.QueryRange("cpu", 50, 160);
        Assert.Equal(3, slice.Count);
        Assert.Equal(50, slice[0].TimestampTicks);
        Assert.Equal(110, slice[1].TimestampTicks);
        Assert.Equal(150, slice[2].TimestampTicks);

        Assert.True(store.TryGetChunkDescriptor("cpu", 100, out ChunkDescriptor? descriptor));
        Assert.NotNull(descriptor);
        Assert.Equal(2, descriptor.SampleCount);
        Assert.Equal(2.0, descriptor.MinValue);
        Assert.Equal(4.0, descriptor.MaxValue);
        Assert.Equal(6.0, descriptor.SumValue);
        Assert.False(descriptor.IsSealed);
    }

    [Fact]
    public void TimeBucketChunkStore_RejectsWritesToSealedChunksAndInvalidArgs()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new TimeBucketChunkStore(0));
        TimeBucketChunkStore store = new TimeBucketChunkStore(TimeSpan.FromSeconds(10));

        Assert.Throws<ArgumentException>(() => store.Append(" ", 10, 1.0));
        Assert.Throws<ArgumentOutOfRangeException>(() => store.Append("mem", 10, double.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => store.QueryRange("mem", 50, 10));

        store.Append("mem", 10, 5.0);
        Assert.True(store.SealChunk("mem", 0));
        Assert.False(store.SealChunk("mem", 0));
        Assert.Throws<InvalidOperationException>(() => store.Append("mem", 15, 6.0));
        Assert.True(store.RemoveChunk("mem", 0));
        Assert.Empty(store.ListSeriesKeys());
    }

    [Fact]
    public void OutOfOrderWriteBuffer_DrainsOrderedAndHandlesLateWrites()
    {
        OutOfOrderWriteBuffer buffer = new OutOfOrderWriteBuffer(maxBufferPerSeries: 5, maxLatenessTicks: 20);

        Assert.True(buffer.Write("s1", 100, 1.0).Accepted);
        Assert.True(buffer.Write("s1", 85, 2.0).Accepted);
        BufferedWriteResult replaced = buffer.Write("s1", 85, 3.0);
        Assert.True(replaced.Accepted);
        Assert.True(replaced.ReplacedExisting);

        BufferedWriteResult late = buffer.Write("s1", 70, 9.0);
        Assert.False(late.Accepted);
        Assert.True(late.RejectedAsTooLate);
        Assert.Equal(1, buffer.TotalRejectedLate);

        buffer.Write("s1", 120, 4.0);
        FlushBatch ready = buffer.DrainReady("s1");
        Assert.Equal(120, ready.HighWatermarkTicks);
        Assert.Equal(2, ready.Samples.Count);
        Assert.Equal(85, ready.Samples[0].TimestampTicks);
        Assert.Equal(3.0, ready.Samples[0].Value);
        Assert.Equal(100, ready.Samples[1].TimestampTicks);
        Assert.Equal(1, buffer.GetBufferedCount("s1"));

        FlushBatch remaining = buffer.FlushAll("s1");
        Assert.Single(remaining.Samples);
        Assert.Equal(120, remaining.Samples[0].TimestampTicks);
        Assert.Equal(0, buffer.TotalBufferedCount);
    }

    [Fact]
    public void OutOfOrderWriteBuffer_EnforcesDuplicatePoliciesAndCapacity()
    {
        OutOfOrderWriteBuffer keepFirst = new OutOfOrderWriteBuffer(2, 10, DuplicateTimestampPolicy.KeepFirst);
        keepFirst.Write("s", 10, 1.0);
        Assert.False(keepFirst.Write("s", 10, 2.0).Accepted);
        Assert.Equal(1.0, keepFirst.FlushAll("s").Samples[0].Value);

        OutOfOrderWriteBuffer rejectDup = new OutOfOrderWriteBuffer(2, 10, DuplicateTimestampPolicy.RejectDuplicate);
        rejectDup.Write("s", 10, 1.0);
        Assert.Throws<InvalidOperationException>(() => rejectDup.Write("s", 10, 2.0));
        rejectDup.Write("s", 11, 2.0);
        Assert.Throws<InvalidOperationException>(() => rejectDup.Write("s", 12, 3.0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new OutOfOrderWriteBuffer(0, 10));
        Assert.Throws<ArgumentOutOfRangeException>(() => new OutOfOrderWriteBuffer(5, -1));
    }

    [Fact]
    public void RetentionWindowPurger_RespectsLongestPrefixPinsSealedAndMinKeep()
    {
        TimeBucketChunkStore store = new TimeBucketChunkStore(100);
        store.Append("prod.cpu", 10, 1.0);
        store.Append("prod.cpu", 110, 2.0);
        store.Append("prod.cpu", 210, 3.0);
        store.SealChunk("prod.cpu", 0);

        store.Append("dev.cpu", 10, 1.0);
        store.Append("dev.cpu", 110, 2.0);

        RetentionWindowPurger purger = new RetentionWindowPurger(store, defaultRetentionTicks: 500);
        purger.SetSeriesPolicy("prod.", retentionTicks: 100, requireSealed: true, minChunksToKeep: 1);
        purger.SetSeriesPolicy("dev.", retentionTicks: 200, requireSealed: false, minChunksToKeep: 1);
        purger.PinBucket("prod.cpu", 0);

        PurgeReport dryRun = purger.Evaluate(asOfTicks: 500);
        Assert.True(dryRun.DryRun);
        Assert.Equal(0, dryRun.PurgedChunks);
        Assert.Single(dryRun.Candidates);
        Assert.Equal("dev.cpu", dryRun.Candidates[0].SeriesKey);

        purger.UnpinBucket("prod.cpu", 0);
        PurgeReport executed = purger.Purge(asOfTicks: 500);
        Assert.False(executed.DryRun);
        Assert.Equal(2, executed.PurgedChunks);
        Assert.Equal(2, executed.PurgedSamples);
        Assert.Equal(2, store.ListChunks("prod.cpu").Count);
        Assert.Single(store.ListChunks("dev.cpu"));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RetentionWindowPurger(store, 0));
    }

    [Fact]
    public void ChunkSealCoordinator_EvaluatesTriggersHandlesFailuresAndRetries()
    {
        TimeBucketChunkStore store = new TimeBucketChunkStore(100);
        SealPolicy policy = new SealPolicy(BucketGraceTicks: 50, IdleTimeoutTicks: 30, MaxSamplesPerChunk: 2);
        ChunkSealCoordinator coordinator = new ChunkSealCoordinator(store, policy);

        store.Append("s1", 10, 1.0);
        store.Append("s1", 20, 2.0);
        coordinator.RecordWrite("s1", 0, 20);

        store.Append("s2", 10, 1.0);
        coordinator.RecordWrite("s2", 0, 10);

        IReadOnlyList<SealCandidate> eligible = coordinator.FindEligibleChunks(nowTicks: 45);
        Assert.Equal(2, eligible.Count);
        Assert.Contains(eligible, item => item.SeriesKey == "s1" && item.Reason == "max_samples");
        Assert.Contains(eligible, item => item.SeriesKey == "s2" && item.Reason == "idle_timeout");

        bool failOnce = true;
        SealOperationResult failed = coordinator.SealChunk("s1", 0, _ =>
        {
            if (failOnce)
            {
                failOnce = false;
                throw new InvalidOperationException("simulated IO failure");
            }
        });

        Assert.Equal(ChunkSealState.Failed, failed.State);
        Assert.Equal("simulated IO failure", coordinator.GetLastError("s1", 0));

        IReadOnlyList<SealOperationResult> retried = coordinator.RetryFailed();
        Assert.Single(retried);
        Assert.Equal(ChunkSealState.Sealed, retried[0].State);
        Assert.Null(coordinator.GetLastError("s1", 0));
        Assert.Throws<InvalidOperationException>(() => coordinator.RecordWrite("s1", 0, 50));
    }

    [Fact]
    public void TagSetInvertedMapper_FormatsParsesIndexesAndFiltersSeries()
    {
        Dictionary<string, string> originalTags = new Dictionary<string, string>
        {
            ["host"] = "web=1,us",
            ["env"] = "prod",
            ["region"] = "us-east"
        };

        string canonical = TagSetInvertedMapper.FormatCanonicalSeriesKey("http.req", originalTags);
        (string metricName, IReadOnlyDictionary<string, string> parsed) =
            TagSetInvertedMapper.ParseCanonicalSeriesKey(canonical);
        Assert.Equal("http.req", metricName);
        Assert.Equal("web=1,us", parsed["host"]);
        Assert.Equal("prod", parsed["env"]);
        Assert.Throws<FormatException>(() => TagSetInvertedMapper.ParseCanonicalSeriesKey("metric,badsegment"));

        TagSetInvertedMapper mapper = new TagSetInvertedMapper();
        mapper.IndexSeries("s1", new Dictionary<string, string> { ["env"] = "prod", ["region"] = "us", ["tier"] = "web" });
        mapper.IndexSeries("s2", new Dictionary<string, string> { ["env"] = "prod", ["region"] = "eu" });
        mapper.IndexSeries("s3", new Dictionary<string, string> { ["env"] = "stage", ["region"] = "us", ["tier"] = "web" });

        IReadOnlyList<string> matches = mapper.Query(new TagFilter(
            IncludeAny: new Dictionary<string, IReadOnlyList<string>> { ["region"] = new[] { "us", "eu" } },
            ExcludeExact: new Dictionary<string, string> { ["env"] = "stage" },
            RequiredKeys: new[] { "tier" }));
        Assert.Equal(new[] { "s1" }, matches);

        mapper.IndexSeries("s1", new Dictionary<string, string> { ["env"] = "canary" });
        Assert.Empty(mapper.QueryExact(new Dictionary<string, string> { ["env"] = "prod", ["region"] = "us" }));
        Assert.True(mapper.RemoveSeries("s1"));
        Assert.Equal(2, mapper.SeriesCount);
    }
}
