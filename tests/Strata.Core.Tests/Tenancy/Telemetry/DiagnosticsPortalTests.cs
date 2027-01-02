using System;
using System.Collections.Generic;
using Strata.Core.Tenancy.Telemetry;
using Xunit;

namespace Strata.Core.Tests.Tenancy.Telemetry;

public sealed class DiagnosticsPortalTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 6, 15, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void WaitEventCounter_TracksSnapshotsSharesAndDeltas()
    {
        TenantWaitEventCounter counter = new();
        counter.RecordWait("tenant-a", WaitEventCategory.Lock, 120);
        counter.RecordWait("tenant-a", WaitEventCategory.Lock, 280);
        counter.RecordWait("tenant-a", WaitEventCategory.Io, 600);
        counter.RecordBatch("tenant-b", new[]
        {
            (WaitEventCategory.Lock, 900L),
            (WaitEventCategory.Cpu, 100L)
        });

        WaitEventSnapshot lockSnap = counter.GetSnapshot("tenant-a", WaitEventCategory.Lock);
        Assert.Equal(2, lockSnap.EventCount);
        Assert.Equal(400, lockSnap.TotalDurationMicroseconds);
        Assert.Equal(120, lockSnap.MinDurationMicroseconds);
        Assert.Equal(280, lockSnap.MaxDurationMicroseconds);
        Assert.Equal(200.0, lockSnap.AverageDurationMicroseconds);
        Assert.Equal(WaitEventCategory.Io, counter.GetDominantWaitCategory("tenant-a"));

        IReadOnlyDictionary<WaitEventCategory, double> shares = counter.ComputeWaitShare("tenant-a");
        Assert.Equal(0.4, shares[WaitEventCategory.Lock], 6);
        Assert.Equal(0.6, shares[WaitEventCategory.Io], 6);

        counter.RecordWait("tenant-a", WaitEventCategory.Lock, 100);
        WaitEventSnapshot delta = counter.ComputeDelta("tenant-a", WaitEventCategory.Lock, lockSnap);
        Assert.Equal(1, delta.EventCount);
        Assert.Equal(100, delta.TotalDurationMicroseconds);

        IReadOnlyList<WaitEventSnapshot> topLock = counter.GetTopWaitingTenants(WaitEventCategory.Lock, 2);
        Assert.Equal("tenant-b", topLock[0].TenantId);
        Assert.Equal("tenant-a", topLock[1].TenantId);
        Assert.Equal(1400, counter.GetGlobalTotalDuration(WaitEventCategory.Lock));
    }

    [Fact]
    public void WaitEventCounter_ValidatesInvalidArgumentsAndResets()
    {
        TenantWaitEventCounter counter = new();
        Assert.Throws<ArgumentException>(() => counter.RecordWait(" ", WaitEventCategory.Cpu, 10));
        Assert.Throws<ArgumentOutOfRangeException>(() => counter.RecordWait("tenant-a", WaitEventCategory.Cpu, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => counter.GetTopWaitingTenants(WaitEventCategory.Cpu, 0));

        counter.RecordWait("tenant-a", WaitEventCategory.Network, 50);
        WaitEventSnapshot wrongBaseline = counter.GetSnapshot("tenant-b", WaitEventCategory.Network);
        Assert.Throws<ArgumentException>(() => counter.ComputeDelta("tenant-a", WaitEventCategory.Network, wrongBaseline));

        Assert.True(counter.ResetTenant("tenant-a"));
        Assert.False(counter.ResetTenant("tenant-a"));
        Assert.Empty(counter.GetTrackedTenants());
        Assert.Null(counter.GetDominantWaitCategory("tenant-a"));
    }

    [Fact]
    public void QueryChargebackLedger_CalculatesCostsStatementsAndReversals()
    {
        ChargebackRates rates = new(0.10m, 0.02m, 0.0005m, 0.05m);
        QueryChargebackLedger ledger = new(rates, "usd");

        QueryResourceUsage q1 = new("q-1", "t-1", BaseTime, 12.5, 50.0, 1000, 10.0, "analytics");
        QueryResourceUsage q2 = new("q-2", "t-1", BaseTime.AddMinutes(5), 2.0, 10.0, 200, 2.0, null);
        ChargebackEntry e1 = ledger.RecordQuery(q1);
        ChargebackEntry e2 = ledger.RecordQuery(q2);

        Assert.Equal("USD", ledger.CurrencyCode);
        Assert.Equal(1.25m, e1.CpuCost);
        Assert.Equal(1.00m, e1.MemoryCost);
        Assert.Equal(0.50m, e1.IoCost);
        Assert.Equal(0.50m, e1.EgressCost);
        Assert.Equal(3.25m, e1.TotalCost);
        Assert.Equal(ledger.EstimateCost(q2), e2.TotalCost);
        Assert.Equal(QueryChargebackLedger.DefaultPoolName, e2.PoolName);

        ChargebackEntry rev = ledger.RecordReversal("q-1", "System retry", BaseTime.AddMinutes(10));
        Assert.True(rev.IsReversal);
        Assert.Equal(-3.25m, rev.TotalCost);

        TenantChargebackStatement statement = ledger.GetStatement("t-1", BaseTime.AddMinutes(-1), BaseTime.AddMinutes(15));
        Assert.Equal(3, statement.EntryCount);
        Assert.Equal(e2.TotalCost, statement.TotalCost);
        Assert.Equal(e2.TotalCost, ledger.GetTotalOutstanding());
        Assert.Equal(0m, ledger.GetTotalByPool("t-1")["analytics"]);
    }

    [Fact]
    public void QueryChargebackLedger_RejectsDuplicatesAndInvalidInputs()
    {
        ChargebackRates badRates = new(-1m, 0m, 0m, 0m);
        Assert.Throws<ArgumentOutOfRangeException>(() => new QueryChargebackLedger(badRates));

        QueryChargebackLedger ledger = new(new ChargebackRates(0.1m, 0.1m, 0.1m, 0.1m));
        QueryResourceUsage q1 = new("q-dup", "t-1", BaseTime, 1.0, 1.0, 1, 1.0);
        ledger.RecordQuery(q1);

        Assert.Throws<InvalidOperationException>(() => ledger.RecordQuery(q1));
        Assert.Throws<KeyNotFoundException>(() => ledger.RecordReversal("missing", "bad", BaseTime));
        ledger.RecordReversal("q-dup", "duplicate charge", BaseTime.AddMinutes(1));
        Assert.Throws<InvalidOperationException>(() => ledger.RecordReversal("q-dup", "again", BaseTime.AddMinutes(2)));
        Assert.Throws<ArgumentOutOfRangeException>(() => ledger.RecordQuery(new QueryResourceUsage("q-neg", "t-1", BaseTime, -0.5, 0, 0, 0)));
    }

    [Fact]
    public void ResourceSaturationAlert_HandlesHysteresisEscalationAckAndRecovery()
    {
        ResourceSaturationAlert alerts = new();
        alerts.RegisterThreshold(new SaturationThreshold(ResourceKind.Cpu, 0.70, 0.85, 0.95, ConsecutiveBreachesRequired: 2));

        Assert.Null(alerts.Evaluate("t-1", ResourceKind.Cpu, 0.75, BaseTime));
        SaturationAlertEvent? warn = alerts.Evaluate("t-1", ResourceKind.Cpu, 0.78, BaseTime.AddSeconds(10));
        Assert.NotNull(warn);
        Assert.Equal(SaturationSeverity.Warning, warn.Severity);
        Assert.Equal(SaturationSeverity.Normal, warn.PreviousSeverity);

        Assert.True(alerts.Acknowledge("t-1", ResourceKind.Cpu));
        IReadOnlyList<ActiveAlertState> active = alerts.GetActiveAlerts("t-1", SaturationSeverity.Warning);
        Assert.Single(active);
        Assert.True(active[0].IsAcknowledged);

        Assert.Null(alerts.Evaluate("t-1", ResourceKind.Cpu, 0.97, BaseTime.AddSeconds(20)));
        SaturationAlertEvent? emergency = alerts.Evaluate("t-1", ResourceKind.Cpu, 0.98, BaseTime.AddSeconds(30));
        Assert.NotNull(emergency);
        Assert.Equal(SaturationSeverity.Emergency, emergency.Severity);
        Assert.False(alerts.GetActiveAlerts("t-1")[0].IsAcknowledged);

        SaturationAlertEvent? recovery = alerts.Evaluate("t-1", ResourceKind.Cpu, 0.30, BaseTime.AddSeconds(40));
        Assert.NotNull(recovery);
        Assert.Equal(SaturationSeverity.Normal, recovery.Severity);
        Assert.Empty(alerts.GetActiveAlerts("t-1"));
        Assert.Equal(3, alerts.GetAlertHistory("t-1").Count);
    }

    [Fact]
    public void ResourceSaturationAlert_ValidatesThresholdsAndUnregisteredResources()
    {
        ResourceSaturationAlert alerts = new();
        Assert.Throws<ArgumentOutOfRangeException>(() => alerts.RegisterThreshold(new SaturationThreshold(ResourceKind.Memory, 0.9, 0.8, 0.95)));
        Assert.Throws<InvalidOperationException>(() => alerts.Evaluate("t-1", ResourceKind.Memory, 0.5, BaseTime));
        Assert.False(alerts.Acknowledge("t-1", ResourceKind.Memory));
        Assert.False(alerts.ClearTenant("t-1"));
    }

    [Fact]
    public void TopConsumerRanker_RanksBreaksTiesFiltersWindowAndPrunes()
    {
        TopConsumerRanker ranker = new();
        ranker.RecordSample(ConsumptionMetric.CpuTime, new TenantConsumptionSample("tenant-b", 30.0, BaseTime, "pool-1"));
        ranker.RecordSample(ConsumptionMetric.CpuTime, new TenantConsumptionSample("tenant-a", 30.0, BaseTime, "pool-2"));
        ranker.RecordSample(ConsumptionMetric.CpuTime, new TenantConsumptionSample("tenant-c", 40.0, BaseTime.AddMinutes(5), "pool-1"));

        IReadOnlyList<RankedConsumer> ranked = ranker.RankTop(ConsumptionMetric.CpuTime, 3);
        Assert.Equal("tenant-c", ranked[0].TenantId);
        Assert.Equal(0.4, ranked[0].ShareOfTotal, 6);
        Assert.Equal("tenant-a", ranked[1].TenantId);
        Assert.Equal("tenant-b", ranked[2].TenantId);

        RankedConsumer? tenantARank = ranker.GetRankForTenant(ConsumptionMetric.CpuTime, "tenant-a");
        Assert.NotNull(tenantARank);
        Assert.Equal(2, tenantARank.Rank);

        IReadOnlyList<RankedConsumer> heavy = ranker.GetHeavyHitters(ConsumptionMetric.CpuTime, 0.35);
        Assert.Single(heavy);
        Assert.Equal("tenant-c", heavy[0].TenantId);

        int pruned = ranker.PruneBefore(BaseTime.AddMinutes(1));
        Assert.Equal(2, pruned);
        Assert.Single(ranker.RankTop(ConsumptionMetric.CpuTime, 5));
        Assert.Equal(1, ranker.ClearMetric(ConsumptionMetric.CpuTime));
    }

    [Fact]
    public void PeriodUsageAggregator_AggregatesComparesRollsUpAndPrunes()
    {
        PeriodUsageAggregator aggregator = new();
        aggregator.IngestMany(new[]
        {
            new UsageDataPoint("t-1", BaseTime.AddSeconds(10), 4.0, 200.0, 60, 1000),
            new UsageDataPoint("t-1", BaseTime.AddSeconds(40), 6.0, 400.0, 60, 3000),
            new UsageDataPoint("t-1", BaseTime.AddHours(1).AddSeconds(5), 20.0, 500.0, 240, 8000)
        });

        IReadOnlyList<PeriodBucket> hours = aggregator.GetBuckets("t-1", AggregationPeriod.Hour, BaseTime, BaseTime.AddHours(2));
        Assert.Equal(2, hours.Count);
        Assert.Equal(10.0, hours[0].TotalCpuSeconds, 6);
        Assert.Equal(400.0, hours[0].PeakMemoryMb, 6);
        Assert.Equal(300.0, hours[0].AverageMemoryMb, 6);

        PeriodComparison? comparison = aggregator.ComparePeriods("t-1", AggregationPeriod.Hour, BaseTime.AddHours(1));
        Assert.NotNull(comparison);
        Assert.Equal(100.0, comparison.CpuDeltaPercent, 6);
        Assert.Equal(100.0, comparison.QueryDeltaPercent, 6);
        Assert.Equal(100.0, comparison.BytesDeltaPercent, 6);

        PeriodBucket? peak = aggregator.GetPeakBucket("t-1", AggregationPeriod.Hour, BaseTime, BaseTime.AddHours(2));
        Assert.NotNull(peak);
        Assert.Equal(20.0, peak.TotalCpuSeconds, 6);

        IReadOnlyList<PeriodBucket> rolled = aggregator.Rollup("t-1", AggregationPeriod.Hour, AggregationPeriod.Day, BaseTime, BaseTime.AddHours(2));
        Assert.Single(rolled);
        Assert.Equal(30.0, rolled[0].TotalCpuSeconds, 6);
        Assert.Equal(360, rolled[0].TotalQueriesExecuted);

        Assert.Throws<ArgumentException>(() => aggregator.Rollup("t-1", AggregationPeriod.Day, AggregationPeriod.Minute, BaseTime, BaseTime.AddDays(1)));
        int pruned = aggregator.PruneOlderThan(BaseTime.AddMinutes(30));
        Assert.Equal(1, pruned);
    }
}
