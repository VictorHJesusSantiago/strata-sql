using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Runtime.PlanCache;
using Xunit;

namespace Strata.Core.Tests.Runtime.PlanCache;

public sealed class PlanCacheTests
{
    [Fact]
    public void Fingerprinter_NormalizesCommentsLiteralsAndIdentifiers()
    {
        NormalizedSqlFingerprinter fp = new NormalizedSqlFingerprinter();
        string sql1 = "/* outer /* nested */ comment */ SELECT \"Id\", name FROM Users -- filter\nWHERE id = 42 AND status = 'active'";
        string sql2 = "select \"Id\", NAME from users where id = 999 and status = 'pending'";

        SqlFingerprintResult r1 = fp.Fingerprint(sql1);
        SqlFingerprintResult r2 = fp.Fingerprint(sql2);

        Assert.Equal(r1.NormalizedSql, r2.NormalizedSql);
        Assert.Equal(r1.Hash, r2.Hash);
        Assert.Equal(2, r1.LiteralCount);
        Assert.True(fp.AreEquivalent(sql1, sql2));
        Assert.Equal(16, r1.HexHash.Length);
    }

    [Fact]
    public void Fingerprinter_CollapsesHomogeneousInListsAndHandlesEscapedQuotes()
    {
        NormalizedSqlFingerprinter fp = new NormalizedSqlFingerprinter();
        string a = "SELECT * FROM orders WHERE note = 'it''s ok' AND id IN (1, 2, 3)";
        string b = "SELECT * FROM orders WHERE note = 'other' AND id IN (10, 20, 30, 40, 50)";

        SqlFingerprintResult collapsedA = fp.Fingerprint(a, collapseInLists: true);
        SqlFingerprintResult collapsedB = fp.Fingerprint(b, collapseInLists: true);
        Assert.True(collapsedA.HasDynamicInList);
        Assert.Equal(collapsedA.Hash, collapsedB.Hash);

        SqlFingerprintResult rawA = fp.Fingerprint(a, collapseInLists: false);
        SqlFingerprintResult rawB = fp.Fingerprint(b, collapseInLists: false);
        Assert.False(rawA.HasDynamicInList);
        Assert.NotEqual(rawA.Hash, rawB.Hash);
        Assert.Throws<ArgumentException>(() => fp.Fingerprint("   "));
    }

    [Fact]
    public void LruPlanCacheStore_EnforcesLruAndByteBudgetEviction()
    {
        LruPlanCacheStore<string> cache = new LruPlanCacheStore<string>(maxEntries: 2, maxMemoryBytes: 100);
        cache.Put("p1", "plan1", estimatedBytes: 40);
        cache.Put("p2", "plan2", estimatedBytes: 40);

        Assert.True(cache.TryGet("p1", out string? hit1));
        Assert.Equal("plan1", hit1);

        cache.Put("p3", "plan3", estimatedBytes: 40);
        Assert.False(cache.TryGet("p2", out _));
        Assert.True(cache.TryGet("p1", out _));
        Assert.True(cache.TryGet("p3", out _));

        Assert.False(cache.TryPut("huge", "nope", estimatedBytes: 101));
        Assert.Throws<ArgumentException>(() => cache.Put("huge", "nope", estimatedBytes: 101));

        PlanCacheStats stats = cache.GetStats();
        Assert.Equal(2, stats.Count);
        Assert.Equal(80, stats.CurrentMemoryBytes);
        Assert.True(stats.Evictions >= 1);
        Assert.True(stats.HitRatio > 0.0);
    }

    [Fact]
    public void LruPlanCacheStore_SupportsPredicateRemovalAndValidation()
    {
        LruPlanCacheStore<int> cache = new LruPlanCacheStore<int>(maxEntries: 5);
        cache.Put("a", 1, dependencies: new[] { "users" });
        cache.Put("b", 2, dependencies: new[] { "orders" });
        cache.Put("c", 3, dependencies: new[] { "users", "orders" });

        int removed = cache.RemoveByPredicate(e => e.Dependencies.Contains("users", StringComparer.OrdinalIgnoreCase));
        Assert.Equal(2, removed);
        Assert.Equal(1, cache.Count);
        Assert.True(cache.TryGet("b", out int val));
        Assert.Equal(2, val);
        Assert.Throws<ArgumentOutOfRangeException>(() => new LruPlanCacheStore<int>(0));
    }

    [Fact]
    public void PlanInvalidationWatcher_InvalidatesDependentsTracksEpochsAndNotifies()
    {
        PlanInvalidationWatcher watcher = new PlanInvalidationWatcher(maxHistorySize: 10);
        LruPlanCacheStore<string> cache = new LruPlanCacheStore<string>(maxEntries: 10);
        List<InvalidationEvent> received = new List<InvalidationEvent>();
        watcher.Subscribe(received.Add);

        cache.Put("planA", "A");
        cache.Put("planB", "B");
        IReadOnlyDictionary<string, long> epochsA = watcher.RegisterPlan("planA", new[] { "orders", "customers" });
        watcher.RegisterPlan("planB", new[] { "inventory" });

        Assert.False(watcher.IsStale(epochsA));
        InvalidationReport report = watcher.ApplyInvalidation(cache, "orders", InvalidationReason.IndexChanged);

        Assert.Single(report.InvalidatedPlanKeys);
        Assert.Equal("planA", report.InvalidatedPlanKeys[0]);
        Assert.False(cache.TryGet("planA", out _));
        Assert.True(cache.TryGet("planB", out _));
        Assert.True(watcher.IsStale(epochsA));
        Assert.Single(received);
        Assert.Equal(2, watcher.GetCurrentEpoch("orders"));
    }

    [Fact]
    public void ParameterSniffingGuard_DetectsSkewNullFlipAndBuckets()
    {
        ParameterSniffingGuard guard = new ParameterSniffingGuard(skewRatioThreshold: 10.0, minRowCountDifference: 500);
        guard.RecordBaseline("q1", new[]
        {
            new ParameterProfile("@tenant_id", 0.001, 10, IsNull: false),
            new ParameterProfile("@created_at", 0.01, 100, IsNull: false, IsRangeBound: true)
        });

        SniffingVerdict reuse = guard.Evaluate("q1", new[]
        {
            new ParameterProfile("@tenant_id", 0.002, 20, IsNull: false),
            new ParameterProfile("@created_at", 0.015, 150, IsNull: false, IsRangeBound: true)
        });
        Assert.False(reuse.IsSkewed);
        Assert.Equal(SniffingAction.ReusePlan, reuse.RecommendedAction);

        SniffingVerdict skewed = guard.Evaluate("q1", new[]
        {
            new ParameterProfile("@tenant_id", 0.001, 10, IsNull: false),
            new ParameterProfile("@created_at", 0.50, 50000, IsNull: false, IsRangeBound: true)
        });
        Assert.True(skewed.IsSkewed);
        Assert.Equal(SniffingAction.RecompileWithLiteral, skewed.RecommendedAction);
        Assert.Contains("@created_at", skewed.OffendingParameters);

        SniffingVerdict nullFlip = guard.Evaluate("q1", new[]
        {
            new ParameterProfile("@tenant_id", 0.0, 0, IsNull: true)
        });
        Assert.True(nullFlip.IsSkewed);

        string sig = ParameterSniffingGuard.BuildBucketSignature(new[]
        {
            new ParameterProfile("@a", 0.0005, 1, false),
            new ParameterProfile("@b", 0.90, 9000, false)
        });
        Assert.Equal("@a:Point|@b:Full", sig);
    }

    [Fact]
    public void AdaptiveRecompileTrigger_TriggersAfterConsecutiveBreachesAndRespectsCooldown()
    {
        RecompilePolicy policy = new RecompilePolicy(
            WindowSize: 6,
            MinSamplesBeforeTrigger: 3,
            RowEstimateErrorThreshold: 5.0,
            LatencyRegressionFactor: 3.0,
            ConsecutiveBreachesRequired: 2,
            CooldownSamples: 2,
            MaxRecompilesPerPlan: 2,
            SpillRateThreshold: 0.5);

        AdaptiveRecompileTrigger trigger = new AdaptiveRecompileTrigger(policy);
        DateTimeOffset now = DateTimeOffset.UtcNow;

        Assert.False(trigger.RecordExecution("p1", new ExecutionSample(100, 100, 10, false, 1024, now)).ShouldRecompile);
        Assert.False(trigger.RecordExecution("p1", new ExecutionSample(100, 110, 12, false, 1024, now)).ShouldRecompile);
        Assert.False(trigger.RecordExecution("p1", new ExecutionSample(100, 90, 11, false, 1024, now)).ShouldRecompile);

        Assert.False(trigger.RecordExecution("p1", new ExecutionSample(10, 500, 50, true, 4096, now)).ShouldRecompile);
        Assert.False(trigger.RecordExecution("p1", new ExecutionSample(10, 600, 60, true, 4096, now)).ShouldRecompile);

        RecompileDecision firstBreach = trigger.RecordExecution("p1", new ExecutionSample(10, 700, 70, true, 4096, now));
        Assert.False(firstBreach.ShouldRecompile);
        Assert.Contains("Pending", firstBreach.Reason);

        RecompileDecision fire = trigger.RecordExecution("p1", new ExecutionSample(10, 800, 80, true, 4096, now));
        Assert.True(fire.ShouldRecompile);
        Assert.Equal(2, fire.RemainingCooldown);

        RecompileDecision cooling = trigger.RecordExecution("p1", new ExecutionSample(10, 700, 70, true, 4096, now));
        Assert.False(cooling.ShouldRecompile);
        Assert.Equal("Cooldown active", cooling.Reason);

        trigger.MarkRecompiled("p1", newBaselineDurationMs: 15.0);
        PlanHealthSnapshot? snapshot = trigger.GetPlanHealthSnapshot("p1");
        Assert.NotNull(snapshot);
        Assert.Equal(1, snapshot.TotalRecompiles);
        Assert.Equal(0, snapshot.SampleCount);
    }
}
