using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Verification.WalSuite;

public enum InterleaveOpKind
{
    Begin,
    Read,
    Write,
    Commit,
    Abort
}

public sealed record InterleaveStep(
    int TxId,
    InterleaveOpKind Kind,
    string? Key = null,
    string? Value = null,
    string? Label = null);

public sealed record StepExecutionRecord(
    int StepIndex,
    InterleaveStep Step,
    bool Succeeded,
    string? ObservedValue,
    bool BlockedOrConflict,
    string? Message);

public sealed record InterleaveRunResult(
    IReadOnlyList<StepExecutionRecord> Trace,
    IReadOnlyDictionary<string, string> FinalState,
    IReadOnlySet<int> CommittedTxIds,
    IReadOnlySet<int> AbortedTxIds,
    IReadOnlyList<int> DeadlockedTxIds,
    IReadOnlyList<string> Anomalies);

public sealed class MultiTxInterleaveRunner
{
    private readonly bool _strictTwoPhaseLocking;

    public MultiTxInterleaveRunner(bool strictTwoPhaseLocking = true)
    {
        _strictTwoPhaseLocking = strictTwoPhaseLocking;
    }

    public static IReadOnlyList<InterleaveStep> GenerateRoundRobinSchedule(
        IReadOnlyList<IReadOnlyList<InterleaveStep>> perTxPrograms)
    {
        ArgumentNullException.ThrowIfNull(perTxPrograms);
        List<InterleaveStep> schedule = [];
        int maxLen = perTxPrograms.Count == 0 ? 0 : perTxPrograms.Max(p => p.Count);

        for (int index = 0; index < maxLen; index++)
        {
            foreach (IReadOnlyList<InterleaveStep> program in perTxPrograms)
            {
                if (index < program.Count)
                {
                    schedule.Add(program[index]);
                }
            }
        }

        return schedule;
    }

    public InterleaveRunResult Run(
        IReadOnlyList<InterleaveStep> schedule,
        IReadOnlyDictionary<string, string>? initialState = null)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        Dictionary<string, string> store = initialState is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(initialState, StringComparer.Ordinal);

        Dictionary<string, int> keyLocks = new(StringComparer.Ordinal);
        Dictionary<int, HashSet<int>> waitFor = new();
        Dictionary<int, List<(string Key, string? PreviousValue)>> undoLogs = new();
        Dictionary<int, HashSet<(int WriterTx, string Key)>> dirtyReads = new();
        Dictionary<string, int> uncommittedWriters = new(StringComparer.Ordinal);

        HashSet<int> active = [];
        HashSet<int> committed = [];
        HashSet<int> aborted = [];
        List<int> deadlocked = [];
        List<string> anomalies = [];
        List<StepExecutionRecord> trace = [];

        for (int i = 0; i < schedule.Count; i++)
        {
            InterleaveStep step = schedule[i];
            ValidateStep(step);

            if (aborted.Contains(step.TxId))
            {
                trace.Add(new StepExecutionRecord(i, step, false, null, false, "tx_already_aborted"));
                continue;
            }

            if (committed.Contains(step.TxId))
            {
                trace.Add(new StepExecutionRecord(i, step, false, null, false, "tx_already_committed"));
                continue;
            }

            switch (step.Kind)
            {
                case InterleaveOpKind.Begin:
                    active.Add(step.TxId);
                    undoLogs[step.TxId] = [];
                    trace.Add(new StepExecutionRecord(i, step, true, null, false, "begun"));
                    break;

                case InterleaveOpKind.Read:
                    HandleRead(i, step, store, keyLocks, waitFor, active, uncommittedWriters, dirtyReads, trace);
                    break;

                case InterleaveOpKind.Write:
                    HandleWrite(i, step, store, keyLocks, waitFor, undoLogs, uncommittedWriters, active, aborted, deadlocked, anomalies, dirtyReads, trace);
                    break;

                case InterleaveOpKind.Commit:
                    if (!active.Remove(step.TxId))
                    {
                        trace.Add(new StepExecutionRecord(i, step, false, null, false, "tx_not_active"));
                        break;
                    }

                    committed.Add(step.TxId);
                    ReleaseTxState(step.TxId, keyLocks, waitFor, uncommittedWriters);
                    trace.Add(new StepExecutionRecord(i, step, true, null, false, "committed"));
                    break;

                case InterleaveOpKind.Abort:
                    if (!active.Remove(step.TxId))
                    {
                        trace.Add(new StepExecutionRecord(i, step, false, null, false, "tx_not_active"));
                        break;
                    }

                    AbortTransaction(step.TxId, store, undoLogs, keyLocks, waitFor, uncommittedWriters, aborted, dirtyReads, anomalies);
                    trace.Add(new StepExecutionRecord(i, step, true, null, false, "aborted"));
                    break;
            }
        }

        return new InterleaveRunResult(trace, store, committed, aborted, deadlocked, anomalies);
    }

    private void HandleRead(
        int stepIndex,
        InterleaveStep step,
        Dictionary<string, string> store,
        Dictionary<string, int> keyLocks,
        Dictionary<int, HashSet<int>> waitFor,
        HashSet<int> active,
        Dictionary<string, int> uncommittedWriters,
        Dictionary<int, HashSet<(int WriterTx, string Key)>> dirtyReads,
        List<StepExecutionRecord> trace)
    {
        if (!active.Contains(step.TxId))
        {
            trace.Add(new StepExecutionRecord(stepIndex, step, false, null, false, "tx_not_active"));
            return;
        }

        string key = step.Key!;
        if (_strictTwoPhaseLocking && keyLocks.TryGetValue(key, out int owner) && owner != step.TxId)
        {
            AddWaitEdge(waitFor, step.TxId, owner);
            trace.Add(new StepExecutionRecord(stepIndex, step, false, null, true, $"blocked_by_tx_{owner}"));
            return;
        }

        string? value = store.GetValueOrDefault(key);
        if (uncommittedWriters.TryGetValue(key, out int writerTx) && writerTx != step.TxId)
        {
            if (!dirtyReads.TryGetValue(step.TxId, out HashSet<(int, string)>? list))
            {
                list = [];
                dirtyReads[step.TxId] = list;
            }

            list.Add((writerTx, key));
        }

        trace.Add(new StepExecutionRecord(stepIndex, step, true, value, false, "read_ok"));
    }

    private void HandleWrite(
        int stepIndex,
        InterleaveStep step,
        Dictionary<string, string> store,
        Dictionary<string, int> keyLocks,
        Dictionary<int, HashSet<int>> waitFor,
        Dictionary<int, List<(string Key, string? PreviousValue)>> undoLogs,
        Dictionary<string, int> uncommittedWriters,
        HashSet<int> active,
        HashSet<int> aborted,
        List<int> deadlocked,
        List<string> anomalies,
        Dictionary<int, HashSet<(int WriterTx, string Key)>> dirtyReads,
        List<StepExecutionRecord> trace)
    {
        if (!active.Contains(step.TxId))
        {
            trace.Add(new StepExecutionRecord(stepIndex, step, false, null, false, "tx_not_active"));
            return;
        }

        string key = step.Key!;
        if (_strictTwoPhaseLocking && keyLocks.TryGetValue(key, out int owner) && owner != step.TxId)
        {
            AddWaitEdge(waitFor, step.TxId, owner);
            if (HasDeadlockCycle(waitFor, step.TxId))
            {
                active.Remove(step.TxId);
                deadlocked.Add(step.TxId);
                anomalies.Add($"deadlock_cycle_aborted_tx_{step.TxId}_on_key_{key}");
                AbortTransaction(step.TxId, store, undoLogs, keyLocks, waitFor, uncommittedWriters, aborted, dirtyReads, anomalies);
                trace.Add(new StepExecutionRecord(stepIndex, step, false, null, true, $"deadlock_aborted_tx_{step.TxId}"));
                return;
            }

            trace.Add(new StepExecutionRecord(stepIndex, step, false, null, true, $"lock_conflict_with_tx_{owner}"));
            return;
        }

        string? prev = store.GetValueOrDefault(key);
        undoLogs[step.TxId].Add((key, prev));
        store[key] = step.Value ?? string.Empty;
        uncommittedWriters[key] = step.TxId;

        if (_strictTwoPhaseLocking)
        {
            keyLocks[key] = step.TxId;
        }

        trace.Add(new StepExecutionRecord(stepIndex, step, true, store[key], false, "write_ok"));
    }

    private static void AbortTransaction(
        int txId,
        Dictionary<string, string> store,
        Dictionary<int, List<(string Key, string? PreviousValue)>> undoLogs,
        Dictionary<string, int> keyLocks,
        Dictionary<int, HashSet<int>> waitFor,
        Dictionary<string, int> uncommittedWriters,
        HashSet<int> aborted,
        Dictionary<int, HashSet<(int WriterTx, string Key)>> dirtyReads,
        List<string> anomalies)
    {
        if (undoLogs.TryGetValue(txId, out List<(string Key, string? PreviousValue)>? log))
        {
            for (int i = log.Count - 1; i >= 0; i--)
            {
                (string key, string? previous) = log[i];
                if (previous is null)
                {
                    store.Remove(key);
                }
                else
                {
                    store[key] = previous;
                }
            }
        }

        foreach ((int readerTx, HashSet<(int WriterTx, string Key)> reads) in dirtyReads)
        {
            foreach ((int writerTx, string key) in reads)
            {
                if (writerTx == txId)
                {
                    anomalies.Add($"dirty_read_tx_{readerTx}_from_aborted_tx_{txId}_on_key_{key}");
                }
            }
        }

        aborted.Add(txId);
        ReleaseTxState(txId, keyLocks, waitFor, uncommittedWriters);
    }

    private static void ReleaseTxState(
        int txId,
        Dictionary<string, int> keyLocks,
        Dictionary<int, HashSet<int>> waitFor,
        Dictionary<string, int> uncommittedWriters)
    {
        foreach (string key in keyLocks.Where(kv => kv.Value == txId).Select(kv => kv.Key).ToList())
        {
            keyLocks.Remove(key);
        }

        foreach (string key in uncommittedWriters.Where(kv => kv.Value == txId).Select(kv => kv.Key).ToList())
        {
            uncommittedWriters.Remove(key);
        }

        waitFor.Remove(txId);
        foreach (HashSet<int> targets in waitFor.Values)
        {
            targets.Remove(txId);
        }
    }

    private static void AddWaitEdge(Dictionary<int, HashSet<int>> waitFor, int waiter, int holder)
    {
        if (!waitFor.TryGetValue(waiter, out HashSet<int>? edges))
        {
            edges = [];
            waitFor[waiter] = edges;
        }

        edges.Add(holder);
    }

    private static bool HasDeadlockCycle(Dictionary<int, HashSet<int>> waitFor, int startTx)
    {
        HashSet<int> visited = [];
        Stack<int> stack = new();
        stack.Push(startTx);

        while (stack.Count > 0)
        {
            int current = stack.Pop();
            if (!waitFor.TryGetValue(current, out HashSet<int>? neighbors))
            {
                continue;
            }

            foreach (int next in neighbors)
            {
                if (next == startTx)
                {
                    return true;
                }

                if (visited.Add(next))
                {
                    stack.Push(next);
                }
            }
        }

        return false;
    }

    private static void ValidateStep(InterleaveStep step)
    {
        ArgumentNullException.ThrowIfNull(step);
        if (step.TxId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(step), "TxId must be positive.");
        }

        if (step.Kind is InterleaveOpKind.Read or InterleaveOpKind.Write && string.IsNullOrEmpty(step.Key))
        {
            throw new ArgumentException($"Step kind {step.Kind} requires a non-empty Key.", nameof(step));
        }
    }
}
