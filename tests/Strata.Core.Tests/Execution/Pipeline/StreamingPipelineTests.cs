using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Strata.Core.Execution.Pipeline;
using Xunit;

namespace Strata.Core.Tests.Execution.Pipeline;

public sealed class StreamingPipelineTests
{
    [Fact]
    public void PipelineTaskGraph_TopologicalOrderAndCriticalPath_AreDeterministic()
    {
        var graph = new PipelineTaskGraph();
        graph.AddTask("scan_a", "TableScan", estimatedCost: 10);
        graph.AddTask("scan_b", "TableScan", estimatedCost: 25);
        graph.AddTask("join", "HashJoin", estimatedCost: 40);
        graph.AddTask("agg", "HashAggregate", estimatedCost: 15);
        graph.AddTask("sink", "ResultSink", estimatedCost: 5);

        graph.AddDependency("scan_a", "join", PipelineEdgeKind.BuildBarrier);
        graph.AddDependency("scan_b", "join", PipelineEdgeKind.DataStream);
        graph.AddDependency("join", "agg", PipelineEdgeKind.DataStream);
        graph.AddDependency("agg", "sink", PipelineEdgeKind.DataStream);

        IReadOnlyList<PipelineTaskNode> topo = graph.GetTopologicalOrder();
        Assert.Equal(5, topo.Count);
        Assert.Equal("scan_b", topo[0].TaskId);
        Assert.Equal("scan_a", topo[1].TaskId);
        Assert.Equal("join", topo[2].TaskId);
        Assert.Equal("agg", topo[3].TaskId);
        Assert.Equal("sink", topo[4].TaskId);

        CriticalPathResult critical = graph.ComputeCriticalPath();
        Assert.Equal(85, critical.TotalCost);
        Assert.Equal(new[] { "scan_b", "join", "agg", "sink" }, critical.TaskIds);

        GraphValidationResult validation = graph.Validate();
        Assert.True(validation.IsValid);
        Assert.Equal(1, validation.ConnectedComponentCount);
    }

    [Fact]
    public void PipelineTaskGraph_RejectsCyclesDuplicatesAndSelfLoops()
    {
        var graph = new PipelineTaskGraph();
        graph.AddTask("a", "Scan", 5);
        graph.AddTask("b", "Filter", 5);
        graph.AddDependency("a", "b");

        Assert.Throws<InvalidOperationException>(() => graph.AddTask("a", "Dup", 1));
        Assert.Throws<InvalidOperationException>(() => graph.AddDependency("a", "a"));
        Assert.Throws<InvalidOperationException>(() => graph.AddDependency("a", "b"));
        Assert.Throws<InvalidOperationException>(() => graph.AddDependency("b", "a"));
        Assert.Throws<KeyNotFoundException>(() => graph.GetTask("missing"));
    }

    [Fact]
    public void PipelineTaskGraph_ValidateReportsDisconnectedComponents()
    {
        var graph = new PipelineTaskGraph();
        graph.AddTask("a", "Scan", 1);
        graph.AddTask("b", "Scan", 1);

        GraphValidationResult validation = graph.Validate();
        Assert.False(validation.IsValid);
        Assert.Equal(2, validation.ConnectedComponentCount);
        Assert.Single(validation.Errors);
    }

    [Fact]
    public void OperatorDependencyScheduler_RespectsConcurrencyAndCriticalPath()
    {
        var graph = new PipelineTaskGraph();
        graph.AddTask("low", "Scan", 5);
        graph.AddTask("high", "Scan", 50);
        graph.AddTask("sink", "Sink", 10);
        graph.AddDependency("high", "sink", PipelineEdgeKind.BuildBarrier);

        var scheduler = new OperatorDependencyScheduler(
            graph,
            maxConcurrentTasks: 1,
            SchedulerPriorityPolicy.CriticalPathFirst);

        Assert.True(scheduler.TryDequeueNext(out PipelineTaskNode? first));
        Assert.Equal("high", first!.TaskId);
        Assert.False(scheduler.TryDequeueNext(out _));

        scheduler.MarkCompleted("high", 100);
        Assert.True(scheduler.TryDequeueNext(out PipelineTaskNode? second));
        Assert.Equal("sink", second!.TaskId);

        scheduler.MarkCompleted("sink", 20);
        Assert.True(scheduler.TryDequeueNext(out PipelineTaskNode? third));
        Assert.Equal("low", third!.TaskId);

        scheduler.MarkCompleted("low", 10);
        Assert.True(scheduler.IsFinished);

        SchedulerSummary summary = scheduler.GetSummary();
        Assert.Equal(3, summary.CompletedCount);
        Assert.Equal(130, summary.TotalElapsedTicks);
    }

    [Fact]
    public void OperatorDependencyScheduler_StreamingOverlapAndFailureCascade()
    {
        var graph = new PipelineTaskGraph();
        graph.AddTask("scan", "TableScan", 10);
        graph.AddTask("filter", "Filter", 5);
        graph.AddTask("sink", "Sink", 5);
        graph.AddDependency("scan", "filter", PipelineEdgeKind.DataStream);
        graph.AddDependency("filter", "sink", PipelineEdgeKind.BuildBarrier);

        var scheduler = new OperatorDependencyScheduler(
            graph,
            maxConcurrentTasks: 2,
            SchedulerPriorityPolicy.Fifo,
            allowStreamingOverlap: true);

        Assert.True(scheduler.TryDequeueNext(out PipelineTaskNode? t1));
        Assert.Equal("scan", t1!.TaskId);
        Assert.True(scheduler.TryDequeueNext(out PipelineTaskNode? t2));
        Assert.Equal("filter", t2!.TaskId);

        scheduler.MarkFailed("filter", "OOM", 55);
        Assert.Equal(PipelineTaskState.Failed, scheduler.GetState("filter"));
        Assert.Equal(PipelineTaskState.Blocked, scheduler.GetState("sink"));
        Assert.Throws<InvalidOperationException>(() => scheduler.MarkCompleted("filter"));

        scheduler.MarkCompleted("scan", 80);
        Assert.True(scheduler.IsFinished);
        Assert.Equal(1, scheduler.GetSummary().BlockedCount);
    }

    [Fact]
    public void BackpressureTokenBucket_RefillHysteresisPauseAndRelease()
    {
        long nowTicks = 0;
        var bucket = new BackpressureTokenBucket(
            capacity: 100,
            refillRatePerSecond: 50,
            highWatermarkRatio: 0.8,
            lowWatermarkRatio: 0.4,
            clockTicks: () => nowTicks);

        TokenAcquireResult first = bucket.TryAcquire(85);
        Assert.True(first.Granted);
        Assert.Equal(15, first.RemainingTokens);
        Assert.Equal(BackpressureState.Throttled, first.State);

        TokenAcquireResult rejected = bucket.TryAcquire(40);
        Assert.False(rejected.Granted);
        Assert.Equal(25, rejected.Deficit);
        Assert.Equal(500.0, rejected.RecommendedDelayMs, 3);

        nowTicks += Stopwatch.Frequency;
        double released = bucket.Release(200);
        Assert.Equal(35, released);
        Assert.Equal(BackpressureState.Flowing, bucket.State);

        bucket.ForcePause();
        Assert.Equal(BackpressureState.Paused, bucket.State);
        Assert.False(bucket.TryAcquire(1).Granted);
        Assert.True(double.IsPositiveInfinity(bucket.EstimateWaitTimeMs(1)));

        bucket.Resume();
        Assert.Equal(BackpressureState.Flowing, bucket.State);
        Assert.True(bucket.TryAcquire(10).Granted);
    }

    [Fact]
    public void BackpressureTokenBucket_RejectsInvalidArguments()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new BackpressureTokenBucket(0, 10));
        Assert.Throws<ArgumentOutOfRangeException>(() => new BackpressureTokenBucket(10, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new BackpressureTokenBucket(10, 5, 0.5, 0.6));

        var bucket = new BackpressureTokenBucket(10, 5);
        Assert.Throws<ArgumentOutOfRangeException>(() => bucket.TryAcquire(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => bucket.Release(double.NaN));
    }

    [Fact]
    public void VectorChunkMaterializer_MergesSplitsAndFiltersWithNulls()
    {
        var schema = new[]
        {
            new VectorColumnSchema("id", VectorColumnType.Int64),
            new VectorColumnSchema("name", VectorColumnType.String)
        };
        var materializer = new VectorChunkMaterializer(schema);

        var chunk1 = new VectorChunk(new[]
        {
            VectorColumn.FromInt64("id", new long?[] { 1, 2, null }),
            VectorColumn.FromString("name", new string?[] { "a", "b", "c" })
        });
        var chunk2 = new VectorChunk(new[]
        {
            VectorColumn.FromInt64("id", new long?[] { 4, 5 }),
            VectorColumn.FromString("name", new string?[] { null, "e" })
        });

        materializer.AppendChunk(chunk1);
        materializer.AppendChunk(chunk2);
        Assert.Equal(5, materializer.BufferedRows);

        VectorChunk? out1 = materializer.FlushNext(4);
        Assert.NotNull(out1);
        Assert.Equal(4, out1!.RowCount);
        Assert.Null(out1.GetColumn(0).GetValue(2));
        Assert.Null(out1.GetColumn(1).GetValue(3));

        VectorChunk filtered = VectorChunkMaterializer.Filter(out1, new[] { 0, 2, 3 });
        Assert.Equal(3, filtered.RowCount);
        Assert.Equal(1L, filtered.GetColumn(0).GetValue(0));
        Assert.True(filtered.GetColumn(0).IsNull(1));
        Assert.Equal(4L, filtered.GetColumn(0).GetValue(2));

        IReadOnlyList<VectorChunk> remaining = materializer.FlushAll(10);
        Assert.Single(remaining);
        Assert.Equal(5L, remaining[0].GetColumn(0).GetValue(0));

        MaterializerStats stats = materializer.GetStats();
        Assert.Equal(2, stats.ChunksIngested);
        Assert.Equal(5, stats.RowsMaterialized);
        Assert.Equal(2, stats.NullValuesMaterialized);
        Assert.Equal(0, stats.BufferedRows);
    }

    [Fact]
    public void VectorChunkMaterializer_RejectsSchemaMismatchAndBadSelection()
    {
        var schema = new[] { new VectorColumnSchema("id", VectorColumnType.Int64) };
        var materializer = new VectorChunkMaterializer(schema);
        var wrongType = new VectorChunk(new[] { VectorColumn.FromDouble("id", new double?[] { 1.5 }) });

        Assert.Throws<ArgumentException>(() => materializer.AppendChunk(wrongType));
        Assert.Throws<ArgumentOutOfRangeException>(() => VectorChunkMaterializer.Filter(wrongType, new[] { 5 }));
    }

    [Fact]
    public void ExecutionTraceSink_RingBufferEvictionSummaryAndTimeline()
    {
        var sink = new ExecutionTraceSink(maxCapacity: 4);
        sink.Record(TraceEventKind.TaskStarted, "t1", "Scan", 10);
        sink.Record(TraceEventKind.ChunkProduced, "t1", "Scan", 20, rowCount: 100, bytes: 800);
        sink.Record(TraceEventKind.BackpressureEntered, "t1", "Scan", 25, detail: "high-watermark");
        sink.Record(TraceEventKind.TaskCompleted, "t1", "Scan", 60, rowCount: 100, bytes: 800);
        sink.Record(TraceEventKind.TaskStarted, "t2", "Join", 70);

        Assert.Equal(4, sink.Count);
        Assert.Equal(1, sink.DroppedCount);
        Assert.Equal(5, sink.LastSequence);
        Assert.Null(sink.GetDurationTicks("t1"));

        IReadOnlyList<ExecutionTraceEvent> scanEvents = sink.GetEvents(taskId: "t1");
        Assert.Equal(3, scanEvents.Count);
        Assert.Equal(2, scanEvents[0].Sequence);

        IReadOnlyList<TraceOperatorSummary> summaries = sink.SummarizeByOperator();
        Assert.Equal(2, summaries.Count);
        TraceOperatorSummary scanSummary = summaries.Single(s => s.OperatorName == "Scan");
        Assert.Equal(200, scanSummary.TotalRows);
        Assert.Equal(1, scanSummary.BackpressureEvents);

        string timeline = sink.FormatTimeline(2);
        Assert.Contains("task=t1", timeline);
        Assert.Contains("task=t2", timeline);

        sink.Clear();
        Assert.Equal(0, sink.Count);
        Assert.Equal(0, sink.DroppedCount);
        Assert.Equal(string.Empty, sink.FormatTimeline());
    }
}
