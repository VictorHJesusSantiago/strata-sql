using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Strata.Core.Connectors.Etl;
using Xunit;

namespace Strata.Core.Tests.Connectors.Etl;

public sealed class EtlBatchTests
{
    private sealed class RecordingSink : IBulkCopySink
    {
        public List<IReadOnlyDictionary<string, object?>> Written { get; } = new();
        public int CallCount { get; private set; }
        public Func<IReadOnlyDictionary<string, object?>, bool>? FailPredicate { get; init; }

        public void WriteBatch(string targetName, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, CancellationToken cancellationToken)
        {
            CallCount++;
            if (FailPredicate is not null)
            {
                for (int i = 0; i < rows.Count; i++)
                {
                    if (FailPredicate(rows[i]))
                    {
                        throw new InvalidOperationException("Simulated sink rejection.");
                    }
                }
            }

            for (int i = 0; i < rows.Count; i++)
            {
                Written.Add(rows[i]);
            }
        }
    }

    [Fact]
    public void BulkCopyPipeline_BatchesFiltersAndTransformsRows()
    {
        var sink = new RecordingSink();
        var options = new BulkCopyOptions { TargetName = "orders", BatchSize = 2 };
        var pipeline = new BulkCopyPipeline(
            options,
            sink,
            filter: r => (int)r["qty"]! > 0,
            transform: r => new Dictionary<string, object?>
            {
                ["id"] = r["id"],
                ["qty"] = (int)r["qty"]! * 10
            });

        var source = new IReadOnlyDictionary<string, object?>?[]
        {
            new Dictionary<string, object?> { ["id"] = 1, ["qty"] = 2 },
            null,
            new Dictionary<string, object?> { ["id"] = 2, ["qty"] = 0 },
            new Dictionary<string, object?> { ["id"] = 3, ["qty"] = 4 },
            new Dictionary<string, object?> { ["id"] = 4, ["qty"] = 5 }
        };

        var summary = pipeline.Execute(source);

        Assert.Equal(5, summary.RowsRead);
        Assert.Equal(2, summary.RowsFiltered);
        Assert.Equal(3, summary.RowsInserted);
        Assert.Equal(0, summary.RowsFailed);
        Assert.Equal(2, summary.BatchesAttempted);
        Assert.False(summary.Aborted);
        Assert.Equal(new[] { 20, 40, 50 }, sink.Written.Select(r => (int)r["qty"]!).ToArray());
    }

    [Fact]
    public void BulkCopyPipeline_FallsBackToRowByRowAndIsolatesBadRows()
    {
        var sink = new RecordingSink { FailPredicate = r => (bool)r["bad"]! };
        var options = new BulkCopyOptions
        {
            TargetName = "events",
            BatchSize = 3,
            FallbackToRowByRowOnBatchFailure = true
        };
        var pipeline = new BulkCopyPipeline(options, sink);

        var source = new[]
        {
            new Dictionary<string, object?> { ["id"] = 1, ["bad"] = false },
            new Dictionary<string, object?> { ["id"] = 2, ["bad"] = true },
            new Dictionary<string, object?> { ["id"] = 3, ["bad"] = false }
        };

        var summary = pipeline.Execute(source);

        Assert.Equal(2, summary.RowsInserted);
        Assert.Equal(1, summary.RowsFailed);
        Assert.Single(summary.Errors);
        Assert.True(summary.BatchResults[0].UsedRowFallback);
    }

    [Fact]
    public void BulkCopyPipeline_AbortsOnFirstErrorWhenConfigured()
    {
        var sink = new RecordingSink();
        var options = new BulkCopyOptions
        {
            TargetName = "strict",
            BatchSize = 5,
            AbortOnFirstError = true
        };
        var pipeline = new BulkCopyPipeline(
            options,
            sink,
            transform: _ => throw new FormatException("bad row"));

        var source = new[]
        {
            new Dictionary<string, object?> { ["id"] = 1 },
            new Dictionary<string, object?> { ["id"] = 2 }
        };

        var summary = pipeline.Execute(source);

        Assert.True(summary.Aborted);
        Assert.Equal(1, summary.RowsRead);
        Assert.Equal(1, summary.RowsFailed);
        Assert.Equal(0, summary.RowsInserted);
    }

    [Fact]
    public void UpsertMergeExecutor_HandlesInsertUpdateDeleteAndVersionWins()
    {
        var target = new List<Dictionary<string, object?>>
        {
            new() { ["id"] = 1, ["name"] = "Alpha", ["ver"] = 2 },
            new() { ["id"] = 2, ["name"] = "Beta", ["ver"] = 5 },
            new() { ["id"] = 3, ["name"] = "Gamma", ["ver"] = 1 }
        };

        var source = new[]
        {
            new Dictionary<string, object?> { ["id"] = 1, ["name"] = "Alpha v3", ["ver"] = 3 },
            new Dictionary<string, object?> { ["id"] = 2, ["name"] = "Beta stale", ["ver"] = 4 },
            new Dictionary<string, object?> { ["id"] = 3, ["_deleted"] = true, ["ver"] = 2 },
            new Dictionary<string, object?> { ["id"] = 4, ["name"] = "Delta", ["ver"] = 1 }
        };

        var executor = new UpsertMergeExecutor(new UpsertMergeOptions
        {
            KeyColumns = ["id"],
            ConflictStrategy = ConflictStrategy.VersionWins,
            VersionColumn = "ver",
            DeleteFlagColumn = "_deleted"
        });

        var result = executor.Merge(target, source);

        Assert.Equal(1, result.InsertedCount);
        Assert.Equal(1, result.UpdatedCount);
        Assert.Equal(1, result.SkippedCount);
        Assert.Equal(1, result.DeletedCount);
        Assert.Equal(3, target.Count);
        Assert.Equal("Alpha v3", target.Single(r => (int)r["id"]! == 1)["name"]);
        Assert.Equal("Beta", target.Single(r => (int)r["id"]! == 2)["name"]);
        Assert.DoesNotContain(target, r => (int)r["id"]! == 3);
    }

    [Fact]
    public void UpsertMergeExecutor_CompositeKeyAvoidsDelimiterCollision()
    {
        var target = new List<Dictionary<string, object?>>
        {
            new() { ["a"] = "x;y", ["b"] = "z", ["val"] = 1 }
        };
        var source = new[]
        {
            new Dictionary<string, object?> { ["a"] = "x", ["b"] = "y;z", ["val"] = 2 }
        };

        var executor = new UpsertMergeExecutor(new UpsertMergeOptions { KeyColumns = ["a", "b"] });
        var result = executor.Merge(target, source);

        Assert.Equal(1, result.InsertedCount);
        Assert.Equal(0, result.UpdatedCount);
        Assert.Equal(2, target.Count);
    }

    [Fact]
    public void DeduplicationWindowFilter_KeepFirstDropsDuplicatesAndLateEvents()
    {
        var baseTime = new DateTimeOffset(2026, 5, 1, 12, 0, 0, TimeSpan.Zero);
        var filter = new DeduplicationWindowFilter(new DeduplicationOptions
        {
            KeyColumns = ["event_id"],
            WindowDuration = TimeSpan.FromMinutes(5),
            Policy = DeduplicationPolicy.KeepFirst
        });

        var row = new Dictionary<string, object?> { ["event_id"] = "E1" };
        Assert.True(filter.Evaluate(row, baseTime).Accepted);
        Assert.False(filter.Evaluate(row, baseTime.AddMinutes(1)).Accepted);

        var lateRow = new Dictionary<string, object?> { ["event_id"] = "E2" };
        var advanceRow = new Dictionary<string, object?> { ["event_id"] = "E3" };
        Assert.True(filter.Evaluate(advanceRow, baseTime.AddMinutes(10)).Accepted);

        var lateDecision = filter.Evaluate(lateRow, baseTime.AddMinutes(2));
        Assert.False(lateDecision.Accepted);
        Assert.True(lateDecision.DroppedAsLate);

        var stats = filter.GetStats();
        Assert.Equal(4, stats.TotalEvaluated);
        Assert.Equal(1, stats.DuplicateDroppedCount);
        Assert.Equal(1, stats.LateDroppedCount);
        Assert.Equal(1, stats.ExpiredEvictedCount);
    }

    [Fact]
    public void DeduplicationWindowFilter_KeepHighestPriorityReplacesAndRespectsCapacity()
    {
        var baseTime = new DateTimeOffset(2026, 5, 1, 12, 0, 0, TimeSpan.Zero);
        var filter = new DeduplicationWindowFilter(new DeduplicationOptions
        {
            KeyColumns = ["id"],
            WindowDuration = TimeSpan.FromMinutes(10),
            Policy = DeduplicationPolicy.KeepHighestPriority,
            PriorityColumn = "prio",
            MaxEntries = 2
        });

        Assert.True(filter.Evaluate(new Dictionary<string, object?> { ["id"] = "A", ["prio"] = 1 }, baseTime).Accepted);
        Assert.False(filter.Evaluate(new Dictionary<string, object?> { ["id"] = "A", ["prio"] = 0 }, baseTime.AddSeconds(1)).Accepted);
        var replaced = filter.Evaluate(new Dictionary<string, object?> { ["id"] = "A", ["prio"] = 5 }, baseTime.AddSeconds(2));
        Assert.True(replaced.Accepted);
        Assert.True(replaced.ReplacedExisting);

        filter.Evaluate(new Dictionary<string, object?> { ["id"] = "B", ["prio"] = 1 }, baseTime.AddSeconds(3));
        filter.Evaluate(new Dictionary<string, object?> { ["id"] = "C", ["prio"] = 1 }, baseTime.AddSeconds(4));

        var stats = filter.GetStats();
        Assert.Equal(2, stats.ActiveEntryCount);
        Assert.Equal(1, stats.CapacityEvictedCount);
    }

    [Fact]
    public void TransformRuleMapper_AppliesRulesAndReportsMissingRequiredValues()
    {
        var mapper = new TransformRuleMapper(keepUnmappedColumns: true)
            .AddRule(new TransformRule { TargetColumn = "name", SourceColumn = "raw_name", Operation = TransformOp.Trim })
            .AddRule(new TransformRule { TargetColumn = "code", SourceColumn = "raw_code", Operation = TransformOp.Upper })
            .AddRule(new TransformRule { TargetColumn = "amount", Operation = TransformOp.CastDecimal, SourceColumn = "raw_amount" })
            .AddRule(new TransformRule { TargetColumn = "active", Operation = TransformOp.CastBool, SourceColumn = "raw_active" })
            .AddRule(new TransformRule { TargetColumn = "full", Operation = TransformOp.Concat, SourceColumns = ["raw_code", "raw_name"], Argument = "-" })
            .AddRule(new TransformRule { TargetColumn = "email", Operation = TransformOp.Coalesce, SourceColumns = ["primary_email", "backup_email"], Required = true });

        var goodInput = new Dictionary<string, object?>
        {
            ["raw_name"] = "  Widget  ",
            ["raw_code"] = "ab12",
            ["raw_amount"] = "19.95",
            ["raw_active"] = "yes",
            ["primary_email"] = " ",
            ["backup_email"] = "ops@example.com",
            ["extra"] = 42
        };

        var goodResult = mapper.Transform(goodInput);
        Assert.True(goodResult.Succeeded);
        Assert.Equal("Widget", goodResult.OutputRow["name"]);
        Assert.Equal("AB12", goodResult.OutputRow["code"]);
        Assert.Equal(19.95m, goodResult.OutputRow["amount"]);
        Assert.Equal(true, goodResult.OutputRow["active"]);
        Assert.Equal("ops@example.com", goodResult.OutputRow["email"]);
        Assert.Equal(42, goodResult.OutputRow["extra"]);

        var badInput = new Dictionary<string, object?> { ["raw_active"] = "maybe" };
        var badResult = mapper.Transform(badInput);
        Assert.False(badResult.Succeeded);
        Assert.True(badResult.Errors.Count >= 2);
    }

    [Fact]
    public void EtlRunMetricsCollector_RecordsStagesPercentilesAndReport()
    {
        var collector = new EtlRunMetricsCollector("run-42");

        using (var extract = collector.BeginStage("extract"))
        {
            extract.RecordRows(read: 100, written: 98, rejected: 2);
            for (int i = 1; i <= 100; i++)
            {
                extract.RecordLatencyMs(i);
            }
        }

        var load = collector.BeginStage("load");
        load.RecordRows(read: 98, written: 90, rejected: 8).RecordError("timeout");
        load.Fail("connection lost");

        collector.IncrementCounter("retries", 3);
        collector.SetGauge("memory_mb", 128.5);

        var snap = collector.BuildSnapshot();
        Assert.Equal(StageStatus.Failed, snap.OverallStatus);
        Assert.Equal(198, snap.TotalRowsRead);
        Assert.Equal(188, snap.TotalRowsWritten);
        Assert.Equal(10, snap.TotalRowsRejected);
        Assert.Equal(1, snap.TotalErrors);
        Assert.Equal(50d, snap.Stages[0].P50LatencyMs);
        Assert.Equal(95d, snap.Stages[0].P95LatencyMs);
        Assert.Equal(99d, snap.Stages[0].P99LatencyMs);
        Assert.Equal(3, snap.Counters["retries"]);
        Assert.Equal(128.5, snap.Gauges["memory_mb"]);
        Assert.Contains("run-42", collector.FormatReport(), StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(() => collector.BeginStage("extract"));
    }
}
