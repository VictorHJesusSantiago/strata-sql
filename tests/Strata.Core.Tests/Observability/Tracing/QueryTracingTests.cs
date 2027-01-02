using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Observability.Tracing;
using Xunit;

namespace Strata.Core.Tests.Observability.Tracing
{
    public sealed class QueryTracingTests
    {
        [Fact]
        public void TraceContextPropagator_CreatesRootChildAndRoundTripsHeaders()
        {
            byte seed = 1;
            var propagator = new TraceContextPropagator(buffer =>
            {
                for (var i = 0; i < buffer.Length; i++)
                {
                    buffer[i] = seed++;
                }
            });

            var root = propagator.CreateRoot(sampled: true, traceState: "strata=v1, vendor=abc");
            var child = propagator.CreateChild(root);

            Assert.True(root.IsSampled);
            Assert.Equal(root.TraceId, child.TraceId);
            Assert.NotEqual(root.SpanId, child.SpanId);
            Assert.Equal("strata=v1,vendor=abc", root.TraceState);

            var headers = new Dictionary<string, string>(StringComparer.Ordinal);
            propagator.Inject(child, headers);

            Assert.True(headers.ContainsKey(TraceContextPropagator.TraceParentHeader));
            Assert.Equal("strata=v1,vendor=abc", headers[TraceContextPropagator.TraceStateHeader]);

            var caseInsensitive = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["TRACEPARENT"] = headers[TraceContextPropagator.TraceParentHeader],
                ["TraceState"] = headers[TraceContextPropagator.TraceStateHeader]
            };

            var extracted = propagator.Extract(caseInsensitive);
            Assert.NotNull(extracted);
            Assert.Equal(child.TraceId, extracted!.TraceId);
            Assert.Equal(child.SpanId, extracted.SpanId);
            Assert.Equal(child.TraceFlags, extracted.TraceFlags);
            Assert.Equal("strata=v1,vendor=abc", extracted.TraceState);
        }

        [Fact]
        public void TraceContextPropagator_RejectsInvalidTraceParentAndHandlesBaggage()
        {
            var propagator = new TraceContextPropagator();

            Assert.False(propagator.TryParseTraceParent(null, out _));
            Assert.False(propagator.TryParseTraceParent("ff-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01", out _));
            Assert.False(propagator.TryParseTraceParent("00-00000000000000000000000000000000-00f067aa0ba902b7-01", out _));
            Assert.False(propagator.TryParseTraceParent("00-4bf92f3577b34da6a3ce929d0e0e4736-0000000000000000-01", out _));
            Assert.False(propagator.TryParseTraceParent("00-4BF92F3577B34DA6A3CE929D0E0E4736-00f067aa0ba902b7-01", out _));
            Assert.Throws<FormatException>(() => propagator.ParseTraceParent("invalid-header"));

            var headers = new Dictionary<string, string>(StringComparer.Ordinal);
            var baggage = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["tenant"] = "acme corp",
                ["region"] = "us-east"
            };

            propagator.InjectBaggage(baggage, headers);
            var extracted = propagator.ExtractBaggage(headers);
            Assert.Equal("acme corp", extracted["tenant"]);
            Assert.Equal("us-east", extracted["region"]);
        }

        [Fact]
        public void ExecutionSpanRecorder_RecordsTreeEventsAndEvictsOldest()
        {
            long now = 0;
            var recorder = new ExecutionSpanRecorder(
                maxCompletedSpans: 3,
                clock: () => now,
                clockFrequency: 1000);

            string traceId;
            using (var root = recorder.StartSpan("SELECT_QUERY", kind: SpanKind.Query))
            {
                traceId = root.Context.TraceId;
                root.SetTag("rows", "42");
                now = 10;

                using (var scan = recorder.StartSpan("SeqScan", root.Context, SpanKind.Operator))
                {
                    scan.SetTag("rows", "42");
                    scan.AddEvent("page_read");
                    now = 60;
                    scan.SetStatus(SpanStatus.Ok);
                }

                now = 70;
                using (var agg = recorder.StartSpan("HashAgg", root.Context, SpanKind.Operator))
                {
                    agg.RecordException(new InvalidOperationException("spill"));
                    now = 100;
                }

                now = 110;
                root.SetStatus(SpanStatus.Ok);
            }

            Assert.Equal(0, recorder.ActiveSpanCount);
            Assert.Equal(3, recorder.CompletedSpanCount);
            Assert.Equal(0, recorder.DroppedSpanCount);

            var tree = recorder.BuildSpanTree(traceId);
            Assert.Single(tree);
            Assert.Equal("SELECT_QUERY", tree[0].Span.OperationName);
            Assert.Equal(2, tree[0].Children.Count);
            Assert.Equal(SpanStatus.Error, tree[0].Children[1].Span.Status);
            Assert.Equal(TimeSpan.FromMilliseconds(110), recorder.GetTotalTraceDuration(traceId));

            var slowest = recorder.FindSlowestSpans(1);
            Assert.Equal("SELECT_QUERY", slowest[0].OperationName);

            using (var extra = recorder.StartSpan("Extra"))
            {
                now = 120;
            }

            Assert.Equal(3, recorder.CompletedSpanCount);
            Assert.Equal(1, recorder.DroppedSpanCount);
            Assert.Throws<ArgumentOutOfRangeException>(() => new ExecutionSpanRecorder(maxCompletedSpans: 0));
            Assert.Throws<ArgumentException>(() => recorder.StartSpan("   "));
        }

        [Fact]
        public void OperatorTimingFlameCollector_ComputesExclusiveTimeAndHotspots()
        {
            long now = 0;
            var collector = new OperatorTimingFlameCollector(clock: () => now, clockFrequency: 1000);

            using (var root = collector.BeginOperator("Query", 10))
            {
                now = 20;
                using (var scan = collector.BeginOperator("SeqScan", 100))
                {
                    scan.AddRows(50);
                    now = 70;
                }

                now = 80;
                using (var sort = collector.BeginOperator("Sort"))
                {
                    sort.AddRows(150);
                    now = 100;
                }

                now = 120;
            }

            Assert.Equal(0, collector.ActiveDepth);
            Assert.Equal(3, collector.SampleCount);
            Assert.Equal(TimeSpan.FromMilliseconds(120), collector.GetTotalElapsed());

            var tree = collector.BuildFlameTree();
            Assert.Single(tree);
            var queryFrame = tree[0];
            Assert.Equal(TimeSpan.FromMilliseconds(120), queryFrame.InclusiveDuration);
            Assert.Equal(TimeSpan.FromMilliseconds(50), queryFrame.ExclusiveDuration);
            Assert.Equal(2, queryFrame.Children.Count);

            var hotspots = collector.GetHotspots(2);
            Assert.Equal("Query", hotspots[0].Name);
            Assert.Equal("SeqScan", hotspots[1].Name);
            Assert.Equal(150, hotspots[1].TotalRows);

            Assert.Throws<InvalidOperationException>(() => collector.EndOperator());
            using (var mismatch = collector.BeginOperator("Filter"))
            {
                Assert.Throws<InvalidOperationException>(() => collector.EndOperator("Join"));
            }
        }

        [Fact]
        public void MemoryAllocSpanTracker_TracksPeakBudgetsAndErrors()
        {
            long threadBytes = 1000;
            var tracker = new MemoryAllocSpanTracker(defaultBudgetBytes: 500, threadAllocatedBytesProvider: () => threadBytes);

            tracker.BeginSpan("s1", "HashJoin");
            tracker.RecordAllocation("s1", 300);
            threadBytes += 400;
            tracker.RecordAllocation("s1", 350);
            tracker.RecordFree("s1", 400);

            var active = tracker.GetActiveSnapshot("s1");
            Assert.Equal(650, active.PeakBytes);
            Assert.Equal(250, active.NetBytes);
            Assert.True(active.ExceededBudget);
            Assert.Equal(400, active.ThreadAllocatedDeltaBytes);

            Assert.Throws<InvalidOperationException>(() => tracker.BeginSpan("s1", "Duplicate"));
            Assert.Throws<InvalidOperationException>(() => tracker.RecordFree("s1", 999));
            Assert.Throws<ArgumentOutOfRangeException>(() => tracker.RecordAllocation("s1", -5));
            Assert.Throws<KeyNotFoundException>(() => tracker.RecordAllocation("missing", 10));

            var snap1 = tracker.EndSpan("s1");
            Assert.Equal(650, tracker.GlobalPeakNetBytes);
            Assert.Single(tracker.GetBudgetViolations());
            Assert.Equal(snap1.SpanId, tracker.GetTopAllocators(1)[0].SpanId);

            tracker.Reset();
            Assert.Equal(0, tracker.ActiveSpanCount);
            Assert.Equal(0, tracker.GlobalPeakNetBytes);
            Assert.Empty(tracker.GetCompletedSnapshots());
        }

        [Fact]
        public void FlameSummaryFormatter_FormatsTreeFoldedTableAndTimeline()
        {
            long now = 0;
            var collector = new OperatorTimingFlameCollector(clock: () => now, clockFrequency: 1000);
            using (collector.BeginOperator("Root", 10))
            {
                now = 10;
                using (collector.BeginOperator("Scan", 100))
                {
                    now = 60;
                }

                now = 100;
            }

            var formatter = new FlameSummaryFormatter();
            var treeText = formatter.FormatTree(collector.BuildFlameTree());
            Assert.Contains("Flame Summary", treeText);
            Assert.Contains("Root", treeText);
            Assert.Contains("Scan", treeText);
            Assert.Contains("rows: 100", treeText);

            var folded = formatter.FormatFoldedStacks(collector.GetSamples());
            Assert.Contains("Root 50000", folded);
            Assert.Contains("Root;Scan 50000", folded);

            var table = formatter.FormatHotspotTable(collector.GetHotspots(2), collector.GetTotalElapsed());
            Assert.Contains("Operator", table);
            Assert.Contains("50.0%", table);

            var span1 = new RecordedSpan("t1", "s1", null, "Query", SpanKind.Query, 0, 100, TimeSpan.FromMilliseconds(100), SpanStatus.Ok, null, new Dictionary<string, string>(), Array.Empty<SpanEvent>());
            var span2 = new RecordedSpan("t1", "s2", "s1", "ErrOp", SpanKind.Operator, 50, 100, TimeSpan.FromMilliseconds(50), SpanStatus.Error, "boom", new Dictionary<string, string>(), Array.Empty<SpanEvent>());
            var timeline = formatter.FormatSpanTimeline(new[] { span1, span2 }, barWidth: 20);
            Assert.Contains("Query", timeline);
            Assert.Contains("#", timeline);
            Assert.Contains("!", timeline);

            Assert.Equal("(no operator timing frames)", formatter.FormatTree(Array.Empty<FlameFrame>()));
            Assert.Equal(string.Empty, formatter.FormatFoldedStacks(Array.Empty<OperatorTimingSample>()));
            Assert.Throws<ArgumentOutOfRangeException>(() => formatter.FormatSpanTimeline(new[] { span1 }, barWidth: 5));
        }
    }
}
