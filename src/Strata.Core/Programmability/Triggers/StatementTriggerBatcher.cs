using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Programmability.Triggers;

public enum TriggerTiming
{
    Before,
    After,
    InsteadOf
}

public sealed record TriggerBatchItem(
    string StatementId,
    string TriggerName,
    string TableName,
    TriggerDmlOperation Operation,
    TriggerTiming Timing,
    int Priority,
    long Sequence,
    int AffectedRowCount,
    string? SavepointName);

public sealed class StatementTriggerBatcher
{
    private readonly List<TriggerBatchItem> _pending = new();
    private readonly Stack<SavepointMarker> _savepoints = new();
    private long _nextSequence = 1;
    private int _statementDepth;

    private sealed record SavepointMarker(string Name, int ItemCount);

    public StatementTriggerBatcher(int maxBatchSize = 10_000)
    {
        if (maxBatchSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxBatchSize), "Max batch size must be greater than zero.");
        }

        MaxBatchSize = maxBatchSize;
    }

    public int MaxBatchSize { get; }

    public int PendingCount => _pending.Count;

    public string? ActiveStatementId { get; private set; }

    public string? ActiveSavepoint => _savepoints.Count > 0 ? _savepoints.Peek().Name : null;

    public long TotalEnqueuedCount { get; private set; }

    public long TotalFlushedCount { get; private set; }

    public void BeginStatement(string statementId)
    {
        if (string.IsNullOrWhiteSpace(statementId))
        {
            throw new ArgumentException("Statement ID cannot be null or whitespace.", nameof(statementId));
        }

        if (_statementDepth == 0)
        {
            ActiveStatementId = statementId;
        }

        _statementDepth++;
    }

    public void EndStatement()
    {
        if (_statementDepth == 0)
        {
            throw new InvalidOperationException("No active statement to end.");
        }

        _statementDepth--;
        if (_statementDepth == 0)
        {
            ActiveStatementId = null;
        }
    }

    public void PushSavepoint(string savepointName)
    {
        if (string.IsNullOrWhiteSpace(savepointName))
        {
            throw new ArgumentException("Savepoint name cannot be null or whitespace.", nameof(savepointName));
        }

        if (_savepoints.Any(sp => string.Equals(sp.Name, savepointName, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException($"Savepoint '{savepointName}' already exists in the active stack.");
        }

        _savepoints.Push(new SavepointMarker(savepointName, _pending.Count));
    }

    public int RollbackToSavepoint(string savepointName)
    {
        if (string.IsNullOrWhiteSpace(savepointName))
        {
            throw new ArgumentException("Savepoint name cannot be null or whitespace.", nameof(savepointName));
        }

        SavepointMarker? target = FindSavepoint(savepointName);
        if (target is null)
        {
            throw new InvalidOperationException($"Savepoint '{savepointName}' was not found.");
        }

        while (!string.Equals(_savepoints.Peek().Name, savepointName, StringComparison.OrdinalIgnoreCase))
        {
            _savepoints.Pop();
        }

        int removed = _pending.Count - target.ItemCount;
        if (removed > 0)
        {
            _pending.RemoveRange(target.ItemCount, removed);
        }

        return removed;
    }

    public void ReleaseSavepoint(string savepointName)
    {
        if (string.IsNullOrWhiteSpace(savepointName))
        {
            throw new ArgumentException("Savepoint name cannot be null or whitespace.", nameof(savepointName));
        }

        if (FindSavepoint(savepointName) is null)
        {
            throw new InvalidOperationException($"Savepoint '{savepointName}' was not found.");
        }

        while (_savepoints.Count > 0)
        {
            SavepointMarker popped = _savepoints.Pop();
            if (string.Equals(popped.Name, savepointName, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }
        }
    }

    public TriggerBatchItem Enqueue(
        string triggerName,
        string tableName,
        TriggerDmlOperation operation,
        TriggerTiming timing,
        int priority = 0,
        int affectedRowCount = 1)
    {
        if (string.IsNullOrWhiteSpace(triggerName))
        {
            throw new ArgumentException("Trigger name cannot be null or whitespace.", nameof(triggerName));
        }

        if (string.IsNullOrWhiteSpace(tableName))
        {
            throw new ArgumentException("Table name cannot be null or whitespace.", nameof(tableName));
        }

        if (affectedRowCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(affectedRowCount), "Affected row count cannot be negative.");
        }

        string statementId = ActiveStatementId ?? "implicit";
        string? currentSavepoint = ActiveSavepoint;
        int mergeFloor = _savepoints.Count > 0 ? _savepoints.Peek().ItemCount : 0;

        for (int i = mergeFloor; i < _pending.Count; i++)
        {
            TriggerBatchItem existing = _pending[i];
            if (CanCoalesce(existing, statementId, triggerName, tableName, operation, timing, currentSavepoint))
            {
                var merged = existing with
                {
                    AffectedRowCount = existing.AffectedRowCount + affectedRowCount,
                    Priority = Math.Min(existing.Priority, priority)
                };
                _pending[i] = merged;
                TotalEnqueuedCount++;
                return merged;
            }
        }

        if (_pending.Count >= MaxBatchSize)
        {
            throw new InvalidOperationException(
                $"Statement trigger batch exceeded maximum capacity of {MaxBatchSize} items.");
        }

        var item = new TriggerBatchItem(
            statementId,
            triggerName,
            tableName,
            operation,
            timing,
            priority,
            _nextSequence++,
            affectedRowCount,
            currentSavepoint);

        _pending.Add(item);
        TotalEnqueuedCount++;
        return item;
    }

    public IReadOnlyList<TriggerBatchItem> Flush(TriggerTiming? timingFilter = null)
    {
        List<TriggerBatchItem> toFlush;
        if (timingFilter is null)
        {
            toFlush = new List<TriggerBatchItem>(_pending);
            _pending.Clear();
            _savepoints.Clear();
        }
        else
        {
            toFlush = new List<TriggerBatchItem>();
            for (int i = _pending.Count - 1; i >= 0; i--)
            {
                if (_pending[i].Timing == timingFilter.Value)
                {
                    toFlush.Add(_pending[i]);
                    _pending.RemoveAt(i);
                }
            }
        }

        List<TriggerBatchItem> ordered = toFlush
            .OrderBy(item => GetTimingOrder(item.Timing))
            .ThenBy(item => item.Priority)
            .ThenBy(item => item.Sequence)
            .ToList();

        TotalFlushedCount += ordered.Count;
        return ordered;
    }

    public IReadOnlyList<TriggerBatchItem> PeekPending(string? tableName = null)
    {
        IEnumerable<TriggerBatchItem> query = _pending;
        if (!string.IsNullOrWhiteSpace(tableName))
        {
            query = query.Where(item => string.Equals(item.TableName, tableName, StringComparison.OrdinalIgnoreCase));
        }

        return query
            .OrderBy(item => GetTimingOrder(item.Timing))
            .ThenBy(item => item.Priority)
            .ThenBy(item => item.Sequence)
            .ToArray();
    }

    public void Clear()
    {
        _pending.Clear();
        _savepoints.Clear();
        ActiveStatementId = null;
        _statementDepth = 0;
    }

    private SavepointMarker? FindSavepoint(string savepointName)
    {
        foreach (SavepointMarker marker in _savepoints)
        {
            if (string.Equals(marker.Name, savepointName, StringComparison.OrdinalIgnoreCase))
            {
                return marker;
            }
        }

        return null;
    }

    private static bool CanCoalesce(
        TriggerBatchItem existing,
        string statementId,
        string triggerName,
        string tableName,
        TriggerDmlOperation operation,
        TriggerTiming timing,
        string? savepointName)
    {
        return string.Equals(existing.StatementId, statementId, StringComparison.Ordinal)
               && string.Equals(existing.TriggerName, triggerName, StringComparison.OrdinalIgnoreCase)
               && string.Equals(existing.TableName, tableName, StringComparison.OrdinalIgnoreCase)
               && existing.Operation == operation
               && existing.Timing == timing
               && string.Equals(existing.SavepointName, savepointName, StringComparison.OrdinalIgnoreCase);
    }

    private static int GetTimingOrder(TriggerTiming timing) => timing switch
    {
        TriggerTiming.Before => 0,
        TriggerTiming.InsteadOf => 1,
        TriggerTiming.After => 2,
        _ => 3
    };
}
