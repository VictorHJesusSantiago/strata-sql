using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Programmability.Triggers;

public enum TriggerExecutionStatus
{
    Succeeded,
    Failed,
    Skipped,
    AbortedByGuard
}

public sealed record TriggerExecutionEntry(
    long LogId,
    string TriggerName,
    string TableName,
    TriggerDmlOperation Operation,
    TriggerTiming Timing,
    TriggerExecutionStatus Status,
    int Depth,
    int AffectedRows,
    double DurationMs,
    DateTimeOffset Timestamp,
    string? CorrelationId,
    string? ErrorMessage);

public sealed record TriggerExecutionStats(
    string TriggerName,
    int TotalExecutions,
    int SucceededCount,
    int FailedCount,
    int SkippedCount,
    int AbortedCount,
    long TotalAffectedRows,
    double TotalDurationMs,
    double AverageDurationMs,
    double MaxDurationMs,
    double P95DurationMs);

public sealed class TriggerExecutionLog
{
    private readonly TriggerExecutionEntry?[] _ring;
    private int _writeIndex;
    private int _count;
    private long _nextLogId = 1;

    public TriggerExecutionLog(int maxEntries = 4096)
    {
        if (maxEntries <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxEntries), "Max log entries must be greater than zero.");
        }

        MaxEntries = maxEntries;
        _ring = new TriggerExecutionEntry?[maxEntries];
    }

    public int MaxEntries { get; }

    public int Count => _count;

    public long TotalRecordedCount { get; private set; }

    public long EvictedCount { get; private set; }

    public TriggerExecutionEntry Record(
        string triggerName,
        string tableName,
        TriggerDmlOperation operation,
        TriggerTiming timing,
        TriggerExecutionStatus status,
        int depth,
        int affectedRows,
        double durationMs,
        string? correlationId = null,
        string? errorMessage = null,
        DateTimeOffset? timestamp = null)
    {
        if (string.IsNullOrWhiteSpace(triggerName))
        {
            throw new ArgumentException("Trigger name cannot be null or whitespace.", nameof(triggerName));
        }

        if (string.IsNullOrWhiteSpace(tableName))
        {
            throw new ArgumentException("Table name cannot be null or whitespace.", nameof(tableName));
        }

        if (depth < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(depth), "Depth cannot be negative.");
        }

        if (affectedRows < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(affectedRows), "Affected rows cannot be negative.");
        }

        if (durationMs < 0 || double.IsNaN(durationMs) || double.IsInfinity(durationMs))
        {
            throw new ArgumentOutOfRangeException(nameof(durationMs), "Duration must be a finite non-negative number.");
        }

        var entry = new TriggerExecutionEntry(
            _nextLogId++,
            triggerName,
            tableName,
            operation,
            timing,
            status,
            depth,
            affectedRows,
            durationMs,
            timestamp ?? DateTimeOffset.UtcNow,
            correlationId,
            errorMessage);

        if (_count == MaxEntries)
        {
            EvictedCount++;
        }
        else
        {
            _count++;
        }

        _ring[_writeIndex] = entry;
        _writeIndex = (_writeIndex + 1) % MaxEntries;
        TotalRecordedCount++;
        return entry;
    }

    public TriggerExecutionEntry RecordSuccess(
        string triggerName,
        string tableName,
        TriggerDmlOperation operation,
        TriggerTiming timing,
        int depth,
        int affectedRows,
        double durationMs,
        string? correlationId = null)
    {
        return Record(
            triggerName,
            tableName,
            operation,
            timing,
            TriggerExecutionStatus.Succeeded,
            depth,
            affectedRows,
            durationMs,
            correlationId);
    }

    public TriggerExecutionEntry RecordFailure(
        string triggerName,
        string tableName,
        TriggerDmlOperation operation,
        TriggerTiming timing,
        int depth,
        double durationMs,
        string errorMessage,
        string? correlationId = null)
    {
        return Record(
            triggerName,
            tableName,
            operation,
            timing,
            TriggerExecutionStatus.Failed,
            depth,
            affectedRows: 0,
            durationMs,
            correlationId,
            errorMessage);
    }

    public TriggerExecutionEntry RecordAborted(
        string triggerName,
        string tableName,
        TriggerDmlOperation operation,
        TriggerTiming timing,
        int depth,
        string reason,
        string? correlationId = null)
    {
        return Record(
            triggerName,
            tableName,
            operation,
            timing,
            TriggerExecutionStatus.AbortedByGuard,
            depth,
            affectedRows: 0,
            durationMs: 0,
            correlationId,
            reason);
    }

    public IReadOnlyList<TriggerExecutionEntry> GetEntries()
    {
        var result = new TriggerExecutionEntry[_count];
        int startIndex = _count == MaxEntries ? _writeIndex : 0;
        for (int i = 0; i < _count; i++)
        {
            result[i] = _ring[(startIndex + i) % MaxEntries]!;
        }

        return result;
    }

    public IReadOnlyList<TriggerExecutionEntry> Query(
        string? triggerName = null,
        string? tableName = null,
        TriggerExecutionStatus? status = null,
        double? minDurationMs = null,
        DateTimeOffset? since = null,
        DateTimeOffset? until = null,
        string? correlationId = null)
    {
        IEnumerable<TriggerExecutionEntry> query = GetEntries();

        if (!string.IsNullOrWhiteSpace(triggerName))
        {
            query = query.Where(e => string.Equals(e.TriggerName, triggerName, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(tableName))
        {
            query = query.Where(e => string.Equals(e.TableName, tableName, StringComparison.OrdinalIgnoreCase));
        }

        if (status is not null)
        {
            query = query.Where(e => e.Status == status.Value);
        }

        if (minDurationMs is not null)
        {
            query = query.Where(e => e.DurationMs >= minDurationMs.Value);
        }

        if (since is not null)
        {
            query = query.Where(e => e.Timestamp >= since.Value);
        }

        if (until is not null)
        {
            query = query.Where(e => e.Timestamp <= until.Value);
        }

        if (!string.IsNullOrWhiteSpace(correlationId))
        {
            query = query.Where(e => string.Equals(e.CorrelationId, correlationId, StringComparison.Ordinal));
        }

        return query.ToList();
    }

    public IReadOnlyList<TriggerExecutionEntry> GetRecentFailures(int limit = 20)
    {
        if (limit <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), "Limit must be greater than zero.");
        }

        return GetEntries()
            .Where(e => e.Status is TriggerExecutionStatus.Failed or TriggerExecutionStatus.AbortedByGuard)
            .Reverse()
            .Take(limit)
            .ToList();
    }

    public TriggerExecutionStats? GetStats(string triggerName)
    {
        if (string.IsNullOrWhiteSpace(triggerName))
        {
            throw new ArgumentException("Trigger name cannot be null or whitespace.", nameof(triggerName));
        }

        List<TriggerExecutionEntry> entries = GetEntries()
            .Where(e => string.Equals(e.TriggerName, triggerName, StringComparison.OrdinalIgnoreCase))
            .ToList();

        return entries.Count == 0 ? null : ComputeStats(triggerName, entries);
    }

    public IReadOnlyList<TriggerExecutionStats> GetAllStats()
    {
        return GetEntries()
            .GroupBy(e => e.TriggerName, StringComparer.OrdinalIgnoreCase)
            .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
            .Select(group => ComputeStats(group.Key, group.ToList()))
            .ToList();
    }

    public void Clear()
    {
        Array.Clear(_ring, 0, _ring.Length);
        _writeIndex = 0;
        _count = 0;
    }

    private static TriggerExecutionStats ComputeStats(string triggerName, List<TriggerExecutionEntry> entries)
    {
        int succeeded = 0;
        int failed = 0;
        int skipped = 0;
        int aborted = 0;
        long totalRows = 0;
        double totalDuration = 0;
        double[] durations = new double[entries.Count];

        for (int i = 0; i < entries.Count; i++)
        {
            TriggerExecutionEntry entry = entries[i];
            switch (entry.Status)
            {
                case TriggerExecutionStatus.Succeeded:
                    succeeded++;
                    break;
                case TriggerExecutionStatus.Failed:
                    failed++;
                    break;
                case TriggerExecutionStatus.Skipped:
                    skipped++;
                    break;
                case TriggerExecutionStatus.AbortedByGuard:
                    aborted++;
                    break;
            }

            totalRows += entry.AffectedRows;
            totalDuration += entry.DurationMs;
            durations[i] = entry.DurationMs;
        }

        Array.Sort(durations);
        int p95Index = (int)Math.Ceiling(durations.Length * 0.95) - 1;
        p95Index = Math.Clamp(p95Index, 0, durations.Length - 1);

        return new TriggerExecutionStats(
            triggerName,
            entries.Count,
            succeeded,
            failed,
            skipped,
            aborted,
            totalRows,
            totalDuration,
            totalDuration / entries.Count,
            durations[^1],
            durations[p95Index]);
    }
}
