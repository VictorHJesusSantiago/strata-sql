using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Spatial.Ranges;

public sealed record BitemporalRecord<T>(
    long RecordId,
    string EntityId,
    TemporalRange ValidPeriod,
    long SystemFrom,
    long? SystemTo,
    T Payload)
{
    public bool IsActiveAtSystemTime(long systemTime) =>
        systemTime >= SystemFrom && (SystemTo is null || systemTime < SystemTo.Value);

    public bool IsCurrent => SystemTo is null;
}

public sealed record BitemporalDiffEntry<T>(
    string EntityId,
    TemporalRange ValidPeriod,
    T? Before,
    T? After,
    string ChangeType);

public sealed class BitemporalSnapshotResolver<T>
{
    private readonly Dictionary<string, List<BitemporalRecord<T>>> _recordsByEntity = new(StringComparer.Ordinal);
    private long _nextRecordId = 1;
    private long _lastTransactionTime = long.MinValue;
    private int _totalRecordCount;

    public int EntityCount => _recordsByEntity.Count;
    public int TotalRecordCount => _totalRecordCount;
    public long? LastTransactionTime => _lastTransactionTime == long.MinValue ? null : _lastTransactionTime;

    public BitemporalRecord<T> Assert(string entityId, TemporalRange validPeriod, T payload, long transactionTime)
    {
        ValidateEntityAndPeriod(entityId, validPeriod);
        AdvanceTransactionTime(transactionTime);

        List<BitemporalRecord<T>> records = GetOrCreateRecords(entityId);
        CloseAndSplitOverlaps(records, validPeriod, transactionTime);

        var created = new BitemporalRecord<T>(
            _nextRecordId++,
            entityId,
            validPeriod,
            transactionTime,
            SystemTo: null,
            payload);
        records.Add(created);
        _totalRecordCount++;
        return created;
    }

    public int Retract(string entityId, TemporalRange validPeriod, long transactionTime)
    {
        ValidateEntityAndPeriod(entityId, validPeriod);
        AdvanceTransactionTime(transactionTime);

        if (!_recordsByEntity.TryGetValue(entityId, out List<BitemporalRecord<T>>? records))
        {
            return 0;
        }

        return CloseAndSplitOverlaps(records, validPeriod, transactionTime);
    }

    public BitemporalRecord<T>? ResolveAt(string entityId, long validTime, long systemTime)
    {
        ArgumentNullException.ThrowIfNull(entityId);
        if (!_recordsByEntity.TryGetValue(entityId, out List<BitemporalRecord<T>>? records))
        {
            return null;
        }

        BitemporalRecord<T>? match = null;
        foreach (BitemporalRecord<T> record in records)
        {
            if (record.IsActiveAtSystemTime(systemTime) && record.ValidPeriod.Contains(validTime))
            {
                match = record;
            }
        }

        return match;
    }

    public IReadOnlyList<BitemporalRecord<T>> ResolveSnapshot(long validTime, long systemTime)
    {
        var results = new List<BitemporalRecord<T>>();
        foreach (string entityId in _recordsByEntity.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            BitemporalRecord<T>? record = ResolveAt(entityId, validTime, systemTime);
            if (record is not null)
            {
                results.Add(record);
            }
        }

        return results;
    }

    public IReadOnlyList<BitemporalRecord<T>> ResolveValidTimeline(string entityId, long systemTime)
    {
        ArgumentNullException.ThrowIfNull(entityId);
        if (!_recordsByEntity.TryGetValue(entityId, out List<BitemporalRecord<T>>? records))
        {
            return Array.Empty<BitemporalRecord<T>>();
        }

        return records
            .Where(r => r.IsActiveAtSystemTime(systemTime))
            .OrderBy(r => r.ValidPeriod.Start)
            .ThenBy(r => r.ValidPeriod.End)
            .ToList();
    }

    public IReadOnlyList<BitemporalRecord<T>> ResolveAuditTrail(string entityId)
    {
        ArgumentNullException.ThrowIfNull(entityId);
        if (!_recordsByEntity.TryGetValue(entityId, out List<BitemporalRecord<T>>? records))
        {
            return Array.Empty<BitemporalRecord<T>>();
        }

        return records
            .OrderBy(r => r.SystemFrom)
            .ThenBy(r => r.RecordId)
            .ToList();
    }

    public IReadOnlyList<BitemporalDiffEntry<T>> DiffSystemTimes(
        string entityId,
        long fromSystemTime,
        long toSystemTime,
        TemporalRange window,
        IEqualityComparer<T>? comparer = null)
    {
        ValidateEntityAndPeriod(entityId, window);
        IEqualityComparer<T> eq = comparer ?? EqualityComparer<T>.Default;

        var beforeRecords = ResolveValidTimeline(entityId, fromSystemTime)
            .Where(r => r.ValidPeriod.Overlaps(window))
            .ToList();
        var afterRecords = ResolveValidTimeline(entityId, toSystemTime)
            .Where(r => r.ValidPeriod.Overlaps(window))
            .ToList();

        var boundaries = new SortedSet<long> { window.Start, window.End };
        foreach (BitemporalRecord<T> rec in beforeRecords.Concat(afterRecords))
        {
            boundaries.Add(Math.Max(window.Start, rec.ValidPeriod.Start));
            boundaries.Add(Math.Min(window.End, rec.ValidPeriod.End));
        }

        var points = boundaries.ToList();
        var diffs = new List<BitemporalDiffEntry<T>>();
        for (int i = 0; i < points.Count - 1; i++)
        {
            long segStart = points[i];
            long segEnd = points[i + 1];
            if (segEnd <= segStart)
            {
                continue;
            }

            var segment = new TemporalRange(segStart, segEnd);
            BitemporalRecord<T>? before = beforeRecords.FirstOrDefault(r => r.ValidPeriod.Contains(segStart));
            BitemporalRecord<T>? after = afterRecords.FirstOrDefault(r => r.ValidPeriod.Contains(segStart));

            if (before is null && after is not null)
            {
                diffs.Add(new BitemporalDiffEntry<T>(entityId, segment, default, after.Payload, "Added"));
            }
            else if (before is not null && after is null)
            {
                diffs.Add(new BitemporalDiffEntry<T>(entityId, segment, before.Payload, default, "Removed"));
            }
            else if (before is not null && after is not null && !eq.Equals(before.Payload, after.Payload))
            {
                diffs.Add(new BitemporalDiffEntry<T>(entityId, segment, before.Payload, after.Payload, "Modified"));
            }
        }

        return diffs;
    }

    private int CloseAndSplitOverlaps(List<BitemporalRecord<T>> records, TemporalRange validPeriod, long transactionTime)
    {
        var additions = new List<BitemporalRecord<T>>();
        int closedCount = 0;

        for (int i = 0; i < records.Count; i++)
        {
            BitemporalRecord<T> existing = records[i];
            if (!existing.IsCurrent || !existing.ValidPeriod.Overlaps(validPeriod))
            {
                continue;
            }

            records[i] = existing with { SystemTo = transactionTime };
            closedCount++;

            if (existing.ValidPeriod.Start < validPeriod.Start)
            {
                var leftRange = new TemporalRange(existing.ValidPeriod.Start, validPeriod.Start);
                additions.Add(new BitemporalRecord<T>(
                    _nextRecordId++,
                    existing.EntityId,
                    leftRange,
                    transactionTime,
                    SystemTo: null,
                    existing.Payload));
            }

            if (existing.ValidPeriod.End > validPeriod.End)
            {
                var rightRange = new TemporalRange(validPeriod.End, existing.ValidPeriod.End);
                additions.Add(new BitemporalRecord<T>(
                    _nextRecordId++,
                    existing.EntityId,
                    rightRange,
                    transactionTime,
                    SystemTo: null,
                    existing.Payload));
            }
        }

        if (additions.Count > 0)
        {
            records.AddRange(additions);
            _totalRecordCount += additions.Count;
        }

        return closedCount;
    }

    private void AdvanceTransactionTime(long transactionTime)
    {
        if (transactionTime < _lastTransactionTime)
        {
            throw new InvalidOperationException(
                $"Transaction time ({transactionTime}) cannot move backwards from {_lastTransactionTime}.");
        }

        _lastTransactionTime = transactionTime;
    }

    private static void ValidateEntityAndPeriod(string entityId, TemporalRange validPeriod)
    {
        if (string.IsNullOrWhiteSpace(entityId))
        {
            throw new ArgumentException("Entity ID cannot be null or whitespace.", nameof(entityId));
        }

        ArgumentNullException.ThrowIfNull(validPeriod);
    }

    private List<BitemporalRecord<T>> GetOrCreateRecords(string entityId)
    {
        if (!_recordsByEntity.TryGetValue(entityId, out List<BitemporalRecord<T>>? records))
        {
            records = new List<BitemporalRecord<T>>();
            _recordsByEntity[entityId] = records;
        }

        return records;
    }
}
