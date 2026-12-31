using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Programmability.Triggers;

public sealed record TriggerFrame(
    string TriggerName,
    string TableName,
    TriggerDmlOperation Operation,
    int Depth,
    DateTimeOffset EnteredAt);

public sealed class TriggerRecursionException : InvalidOperationException
{
    public TriggerRecursionException(
        string message,
        string triggerName,
        int currentDepth,
        int maxDepth,
        string cyclePath)
        : base(message)
    {
        TriggerName = triggerName;
        CurrentDepth = currentDepth;
        MaxDepth = maxDepth;
        CyclePath = cyclePath;
    }

    public string TriggerName { get; }

    public int CurrentDepth { get; }

    public int MaxDepth { get; }

    public string CyclePath { get; }
}

public sealed class RecursiveTriggerDepthGuard
{
    private readonly List<TriggerFrame> _stack = new();

    public RecursiveTriggerDepthGuard(
        int maxDepth = 32,
        bool allowSelfRecursion = true,
        bool allowIndirectCycles = true)
    {
        if (maxDepth <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxDepth), "Max recursion depth must be greater than zero.");
        }

        MaxDepth = maxDepth;
        AllowSelfRecursion = allowSelfRecursion;
        AllowIndirectCycles = allowIndirectCycles;
    }

    public int MaxDepth { get; }

    public bool AllowSelfRecursion { get; }

    public bool AllowIndirectCycles { get; }

    public int CurrentDepth => _stack.Count;

    public int PeakDepth { get; private set; }

    public long TotalEntries { get; private set; }

    public long RejectedEntries { get; private set; }

    public bool CanEnter(string triggerName, string tableName, out string? reason)
    {
        ValidateNames(triggerName, tableName);

        if (_stack.Count >= MaxDepth)
        {
            reason = $"Maximum trigger recursion depth ({MaxDepth}) exceeded when entering '{tableName}.{triggerName}'.";
            return false;
        }

        if (_stack.Count > 0)
        {
            TriggerFrame top = _stack[^1];
            bool isSelfRecursion = IsSameTrigger(top, triggerName, tableName);
            if (isSelfRecursion && !AllowSelfRecursion)
            {
                reason = $"Direct self-recursion is disabled for trigger '{tableName}.{triggerName}'.";
                return false;
            }

            if (!AllowIndirectCycles)
            {
                for (int i = 0; i < _stack.Count - 1; i++)
                {
                    if (IsSameTrigger(_stack[i], triggerName, tableName))
                    {
                        reason = $"Indirect trigger cycle detected when re-entering '{tableName}.{triggerName}'.";
                        return false;
                    }
                }

                if (isSelfRecursion && !AllowSelfRecursion)
                {
                    reason = $"Trigger cycle detected for '{tableName}.{triggerName}'.";
                    return false;
                }
            }
        }

        reason = null;
        return true;
    }

    public IDisposable Enter(string triggerName, string tableName, TriggerDmlOperation operation)
    {
        ValidateNames(triggerName, tableName);

        if (!CanEnter(triggerName, tableName, out string? reason))
        {
            RejectedEntries++;
            string path = BuildCandidatePath(triggerName, tableName);
            throw new TriggerRecursionException(
                reason ?? $"Trigger recursion rejected for '{tableName}.{triggerName}'.",
                triggerName,
                _stack.Count,
                MaxDepth,
                path);
        }

        var frame = new TriggerFrame(
            triggerName,
            tableName,
            operation,
            _stack.Count + 1,
            DateTimeOffset.UtcNow);

        _stack.Add(frame);
        TotalEntries++;
        if (_stack.Count > PeakDepth)
        {
            PeakDepth = _stack.Count;
        }

        return new ScopeGuard(this, frame);
    }

    public bool IsTriggerActive(string triggerName, string tableName)
    {
        ValidateNames(triggerName, tableName);
        foreach (TriggerFrame frame in _stack)
        {
            if (IsSameTrigger(frame, triggerName, tableName))
            {
                return true;
            }
        }

        return false;
    }

    public IReadOnlyList<TriggerFrame> GetStackSnapshot()
    {
        return _stack.ToArray();
    }

    public string FormatCallPath()
    {
        if (_stack.Count == 0)
        {
            return string.Empty;
        }

        return string.Join(" -> ", _stack.Select(frame => $"{frame.TableName}.{frame.TriggerName}"));
    }

    public void Reset(bool force = false)
    {
        if (_stack.Count > 0 && !force)
        {
            throw new InvalidOperationException(
                $"Cannot reset guard while {_stack.Count} trigger frame(s) are active without force=true.");
        }

        _stack.Clear();
    }

    private void Exit(TriggerFrame expectedFrame)
    {
        if (_stack.Count == 0)
        {
            throw new InvalidOperationException("Cannot exit trigger frame because the guard stack is empty.");
        }

        TriggerFrame top = _stack[^1];
        if (!ReferenceEquals(top, expectedFrame))
        {
            throw new InvalidOperationException(
                $"Out-of-order trigger frame exit detected. Expected '{expectedFrame.TableName}.{expectedFrame.TriggerName}' at depth {expectedFrame.Depth}, found '{top.TableName}.{top.TriggerName}' at depth {top.Depth}.");
        }

        _stack.RemoveAt(_stack.Count - 1);
    }

    private string BuildCandidatePath(string triggerName, string tableName)
    {
        string current = FormatCallPath();
        string next = $"{tableName}.{triggerName}";
        return string.IsNullOrEmpty(current) ? next : $"{current} -> {next}";
    }

    private static bool IsSameTrigger(TriggerFrame frame, string triggerName, string tableName)
    {
        return string.Equals(frame.TriggerName, triggerName, StringComparison.OrdinalIgnoreCase)
               && string.Equals(frame.TableName, tableName, StringComparison.OrdinalIgnoreCase);
    }

    private static void ValidateNames(string triggerName, string tableName)
    {
        if (string.IsNullOrWhiteSpace(triggerName))
        {
            throw new ArgumentException("Trigger name cannot be null or whitespace.", nameof(triggerName));
        }

        if (string.IsNullOrWhiteSpace(tableName))
        {
            throw new ArgumentException("Table name cannot be null or whitespace.", nameof(tableName));
        }
    }

    private sealed class ScopeGuard : IDisposable
    {
        private readonly RecursiveTriggerDepthGuard _owner;
        private readonly TriggerFrame _frame;
        private bool _disposed;

        public ScopeGuard(RecursiveTriggerDepthGuard owner, TriggerFrame frame)
        {
            _owner = owner;
            _frame = frame;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _owner.Exit(_frame);
        }
    }
}
