using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Spatial.Ranges;
using Xunit;

namespace Strata.Core.Tests.Spatial.Ranges;

public sealed class TemporalRangesTests
{
    [Fact]
    public void TemporalIntervalIndex_SupportsInsertQueryAndRemove()
    {
        var index = new TemporalIntervalIndex<string>();
        long id1 = index.Insert(10, 30, "a");
        long id2 = index.Insert(20, 50, "b");
        long id3 = index.Insert(50, 70, "c");

        Assert.Equal(3, index.Count);
        Assert.Equal((10L, 70L), index.GetSpan());

        IReadOnlyList<TemporalIntervalEntry<string>> at25 = index.QueryInstant(25);
        Assert.Equal(new[] { id1, id2 }, at25.Select(e => e.Id).ToArray());

        IReadOnlyList<TemporalIntervalEntry<string>> at50 = index.QueryInstant(50);
        Assert.Single(at50);
        Assert.Equal("c", at50[0].Value);

        IReadOnlyList<TemporalIntervalEntry<string>> overlap = index.QueryOverlap(25, 55);
        Assert.Equal(new[] { id1, id2, id3 }, overlap.Select(e => e.Id).ToArray());

        IReadOnlyList<TemporalIntervalEntry<string>> contained = index.QueryContainedIn(15, 75);
        Assert.Equal(new[] { id2, id3 }, contained.Select(e => e.Id).ToArray());

        Assert.True(index.Remove(id2));
        Assert.False(index.Remove(id2));
        Assert.Null(index.GetById(id2));
        Assert.Equal(2, index.Count);
        Assert.Equal(new[] { "a" }, index.QueryInstant(25).Select(e => e.Value).ToArray());

        index.Clear();
        Assert.Equal(0, index.Count);
        Assert.Null(index.GetSpan());
    }

    [Fact]
    public void TemporalIntervalIndex_FindNearestAndValidationErrors()
    {
        var index = new TemporalIntervalIndex<string>();
        Assert.Null(index.FindNearest(100));

        index.Insert(1, 10, 20, "early");
        index.Insert(2, 40, 60, "mid");
        index.Insert(3, 100, 120, "late");

        Assert.Equal("early", index.FindNearest(5)?.Value);
        Assert.Equal("mid", index.FindNearest(45)?.Value);
        Assert.Equal("mid", index.FindNearest(70)?.Value);
        Assert.Equal("late", index.FindNearest(95)?.Value);

        Assert.Throws<ArgumentException>(() => index.Insert(10, 10, "empty"));
        Assert.Throws<ArgumentException>(() => index.Insert(20, 10, "reversed"));
        Assert.Throws<InvalidOperationException>(() => index.Insert(1, 5, 8, "dup"));
        Assert.Throws<ArgumentException>(() => index.QueryOverlap(50, 50));
        Assert.Throws<ArgumentException>(() => index.QueryContainedIn(60, 40));
    }

    [Fact]
    public void AllenIntervalRelations_ClassifiesAllThirteenRelationsAndInverses()
    {
        var reference = new TemporalRange(10, 20);
        var cases = new (TemporalRange Other, AllenRelation Expected)[]
        {
            (new TemporalRange(25, 30), AllenRelation.Precedes),
            (new TemporalRange(20, 30), AllenRelation.Meets),
            (new TemporalRange(15, 25), AllenRelation.Overlaps),
            (new TemporalRange(12, 20), AllenRelation.FinishedBy),
            (new TemporalRange(12, 18), AllenRelation.Contains),
            (new TemporalRange(10, 25), AllenRelation.Starts),
            (new TemporalRange(10, 20), AllenRelation.Equals),
            (new TemporalRange(10, 15), AllenRelation.StartedBy),
            (new TemporalRange(5, 25), AllenRelation.During),
            (new TemporalRange(5, 20), AllenRelation.Finishes),
            (new TemporalRange(5, 15), AllenRelation.OverlappedBy),
            (new TemporalRange(0, 10), AllenRelation.MetBy),
            (new TemporalRange(0, 5), AllenRelation.PrecededBy)
        };

        foreach ((TemporalRange other, AllenRelation expected) in cases)
        {
            AllenRelation actual = AllenIntervalRelations.Classify(reference, other);
            Assert.Equal(expected, actual);
            Assert.True(AllenIntervalRelations.Matches(reference, other, expected));
            Assert.Equal(
                AllenIntervalRelations.Inverse(expected),
                AllenIntervalRelations.Classify(other, reference));
        }

        Assert.True(AllenIntervalRelations.IsDisjoint(AllenRelation.Precedes));
        Assert.True(AllenIntervalRelations.IsAdjacent(AllenRelation.Meets));
        Assert.True(AllenIntervalRelations.IsIntersecting(AllenRelation.Overlaps));
        Assert.True(AllenIntervalRelations.IsContainment(AllenRelation.During));
    }

    [Fact]
    public void AllenIntervalRelations_CoalesceSubtractAndCompose()
    {
        var input = new[]
        {
            new TemporalRange(20, 30),
            new TemporalRange(5, 10),
            new TemporalRange(10, 15),
            new TemporalRange(12, 18),
            new TemporalRange(40, 50)
        };

        IReadOnlyList<TemporalRange> coalesced = AllenIntervalRelations.Coalesce(input, mergeAdjacent: true);
        Assert.Equal(3, coalesced.Count);
        Assert.Equal(new TemporalRange(5, 18), coalesced[0]);
        Assert.Equal(new TemporalRange(20, 30), coalesced[1]);
        Assert.Equal(new TemporalRange(40, 50), coalesced[2]);

        IReadOnlyList<TemporalRange> remaining = AllenIntervalRelations.Subtract(new TemporalRange(0, 50), coalesced);
        Assert.Equal(
            new[] { new TemporalRange(0, 5), new TemporalRange(18, 20), new TemporalRange(30, 40) },
            remaining);

        Assert.Equal(5, AllenIntervalRelations.GapBetween(new TemporalRange(10, 15), new TemporalRange(20, 25)));
        Assert.Equal(0, AllenIntervalRelations.GapBetween(new TemporalRange(10, 20), new TemporalRange(20, 25)));
        Assert.Equal(new TemporalRange(15, 20), AllenIntervalRelations.Intersect(new TemporalRange(10, 20), new TemporalRange(15, 25)));
        Assert.Null(AllenIntervalRelations.MergeIfConnected(new TemporalRange(10, 20), new TemporalRange(20, 30), allowAdjacent: false));

        IReadOnlyList<AllenRelation> composed = AllenIntervalRelations.Compose(AllenRelation.Precedes, AllenRelation.Precedes);
        Assert.Single(composed);
        Assert.Equal(AllenRelation.Precedes, composed[0]);

        Assert.Throws<ArgumentException>(() => new TemporalRange(10, 10));
        Assert.Throws<ArgumentOutOfRangeException>(() => AllenIntervalRelations.Inverse((AllenRelation)99));
    }

    [Fact]
    public void RangeOverlapExclusionRule_EnforcesScopeGapAndSlots()
    {
        var rule = new RangeOverlapExclusionRule(minimumGap: 5, allowSameKeySelfUpdate: true);
        var e1 = new ExclusionEntry("r1", "room-a", new TemporalRange(10, 20));
        var e2 = new ExclusionEntry("r2", "room-a", new TemporalRange(25, 40));
        var otherRoom = new ExclusionEntry("r3", "room-b", new TemporalRange(10, 20));

        rule.Add(e1);
        Assert.True(rule.TryAdd(e2, out ExclusionViolation? v2));
        Assert.Null(v2);
        Assert.True(rule.TryAdd(otherRoom, out _));

        var gapViolation = new ExclusionEntry("r4", "room-a", new TemporalRange(22, 24));
        Assert.False(rule.TryAdd(gapViolation, out ExclusionViolation? violation));
        Assert.NotNull(violation);
        Assert.Contains("r1", violation.Reason);
        Assert.Contains("r2", violation.Reason);
        Assert.True(rule.HasAnyConflict("room-a", new TemporalRange(22, 24)));

        var selfUpdate = new ExclusionEntry("r1", "room-a", new TemporalRange(8, 20), "extended");
        Assert.Null(rule.Validate(selfUpdate));
        rule.Replace(selfUpdate);
        Assert.Equal("extended", rule.GetByKey("r1")?.Metadata);

        IReadOnlyList<TemporalRange> slots = rule.FindAvailableSlots("room-a", new TemporalRange(0, 80), 10);
        Assert.Equal(new[] { new TemporalRange(45, 80) }, slots);

        Assert.True(rule.Remove("r1"));
        Assert.Equal(2, rule.TotalEntryCount);
        Assert.Equal(2, rule.ScopeCount);
        Assert.Throws<ArgumentOutOfRangeException>(() => new RangeOverlapExclusionRule(-1));
        Assert.Throws<KeyNotFoundException>(() => rule.Replace(new ExclusionEntry("missing", "room-a", new TemporalRange(100, 110))));
    }

    [Fact]
    public void ValidTimeHistoryTracker_HandlesUpsertDeleteCompactAndGaps()
    {
        var tracker = new ValidTimeHistoryTracker<string>();
        tracker.Insert("emp-1", new TemporalRange(0, 100), "junior");
        Assert.Throws<InvalidOperationException>(() =>
            tracker.Insert("emp-1", new TemporalRange(50, 120), "conflict"));

        tracker.Upsert("emp-1", new TemporalRange(30, 60), "mid");
        IReadOnlyList<ValidTimeVersion<string>> afterSplit = tracker.GetHistory("emp-1");
        Assert.Equal(3, afterSplit.Count);
        Assert.Equal("junior", tracker.GetAt("emp-1", 10)?.Payload);
        Assert.Equal("mid", tracker.GetAt("emp-1", 40)?.Payload);
        Assert.Equal("junior", tracker.GetAt("emp-1", 80)?.Payload);

        int deleted = tracker.DeletePortion("emp-1", new TemporalRange(40, 50));
        Assert.Equal(1, deleted);
        IReadOnlyList<TemporalRange> gaps = tracker.GetGaps("emp-1", new TemporalRange(0, 100));
        Assert.Equal(new[] { new TemporalRange(40, 50) }, gaps);

        tracker.Upsert("emp-1", new TemporalRange(40, 50), "mid");
        int merged = tracker.Compact("emp-1");
        Assert.Equal(2, merged);
        Assert.Equal(3, tracker.GetHistory("emp-1").Count);
        Assert.Single(tracker.GetAllAt(45));
        Assert.Equal(1, tracker.EntityCount);
        Assert.Throws<ArgumentException>(() => tracker.Insert("  ", new TemporalRange(0, 10), "bad"));
    }

    [Fact]
    public void BitemporalSnapshotResolver_ResolvesTimeTravelAndDiffs()
    {
        var resolver = new BitemporalSnapshotResolver<decimal>();
        resolver.Assert("sku-1", new TemporalRange(0, 100), 10.0m, transactionTime: 1);
        resolver.Assert("sku-1", new TemporalRange(20, 80), 12.5m, transactionTime: 5);
        resolver.Retract("sku-1", new TemporalRange(40, 60), transactionTime: 8);

        Assert.Equal(10.0m, resolver.ResolveAt("sku-1", validTime: 50, systemTime: 2)?.Payload);
        Assert.Equal(12.5m, resolver.ResolveAt("sku-1", validTime: 50, systemTime: 6)?.Payload);
        Assert.Null(resolver.ResolveAt("sku-1", validTime: 50, systemTime: 10));
        Assert.Equal(12.5m, resolver.ResolveAt("sku-1", validTime: 25, systemTime: 10)?.Payload);
        Assert.Equal(10.0m, resolver.ResolveAt("sku-1", validTime: 10, systemTime: 10)?.Payload);

        IReadOnlyList<BitemporalDiffEntry<decimal>> diffs = resolver.DiffSystemTimes(
            "sku-1",
            fromSystemTime: 2,
            toSystemTime: 10,
            window: new TemporalRange(0, 100));

        Assert.Equal(3, diffs.Count);
        Assert.Equal("Modified", diffs[0].ChangeType);
        Assert.Equal(new TemporalRange(20, 40), diffs[0].ValidPeriod);
        Assert.Equal("Removed", diffs[1].ChangeType);
        Assert.Equal(new TemporalRange(40, 60), diffs[1].ValidPeriod);
        Assert.Equal("Modified", diffs[2].ChangeType);
        Assert.Equal(new TemporalRange(60, 80), diffs[2].ValidPeriod);

        Assert.Single(resolver.ResolveSnapshot(validTime: 25, systemTime: 10));
        Assert.True(resolver.ResolveAuditTrail("sku-1").Count >= 5);
        Assert.Equal(8L, resolver.LastTransactionTime);
        Assert.Throws<InvalidOperationException>(() =>
            resolver.Assert("sku-1", new TemporalRange(10, 20), 9.0m, transactionTime: 7));
    }
}
