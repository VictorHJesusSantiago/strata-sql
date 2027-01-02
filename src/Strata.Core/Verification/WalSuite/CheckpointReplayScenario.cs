using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Verification.WalSuite;

public enum ReplayRecordKind
{
    Begin,
    Write,
    Commit,
    Abort,
    CheckpointBegin,
    CheckpointEnd
}

public sealed record ReplayWalRecord(
    long Lsn,
    long TxId,
    ReplayRecordKind Kind,
    string? Key = null,
    string? BeforeImage = null,
    string? AfterImage = null,
    long? RedoLsn = null,
    IReadOnlyList<long>? ActiveTxIds = null);

public sealed record CheckpointReplayReport(
    long CheckpointBeginLsn,
    long CheckpointEndLsn,
    long RedoStartLsn,
    int RedoAppliedCount,
    int UndoAppliedCount,
    IReadOnlySet<long> CommittedTxIds,
    IReadOnlySet<long> AbortedTxIds,
    IReadOnlySet<long> RolledBackActiveTxIds,
    IReadOnlyDictionary<string, string?> FinalState,
    bool MatchesExpected,
    IReadOnlyList<string> Mismatches);

public sealed class CheckpointReplayScenario
{
    private readonly List<ReplayWalRecord> _log = [];
    private readonly Dictionary<string, string?> _liveState = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _dirtyKeyRecLsn = new(StringComparer.Ordinal);
    private readonly HashSet<long> _activeTxIds = [];
    private readonly HashSet<long> _committedTxIds = [];
    private readonly HashSet<long> _abortedTxIds = [];
    private long _nextLsn = 1;
    private long _nextTxId = 1;

    public IReadOnlyList<ReplayWalRecord> Log => _log;

    public long BeginTx()
    {
        long txId = _nextTxId++;
        _activeTxIds.Add(txId);
        AppendRecord(new ReplayWalRecord(_nextLsn++, txId, ReplayRecordKind.Begin));
        return txId;
    }

    public long Write(long txId, string key, string? value)
    {
        EnsureActiveTx(txId);
        ArgumentException.ThrowIfNullOrEmpty(key);

        string? before = _liveState.GetValueOrDefault(key);
        long lsn = _nextLsn++;
        _liveState[key] = value;
        _dirtyKeyRecLsn.TryAdd(key, lsn);

        AppendRecord(new ReplayWalRecord(lsn, txId, ReplayRecordKind.Write, key, before, value));
        return lsn;
    }

    public long CommitTx(long txId)
    {
        EnsureActiveTx(txId);
        _activeTxIds.Remove(txId);
        _committedTxIds.Add(txId);
        long lsn = _nextLsn++;
        AppendRecord(new ReplayWalRecord(lsn, txId, ReplayRecordKind.Commit));
        return lsn;
    }

    public long AbortTx(long txId)
    {
        EnsureActiveTx(txId);
        List<ReplayWalRecord> txWrites = _log
            .Where(r => r.TxId == txId && r.Kind == ReplayRecordKind.Write && r.Key is not null)
            .OrderByDescending(r => r.Lsn)
            .ToList();

        foreach (ReplayWalRecord write in txWrites)
        {
            if (write.BeforeImage is null)
            {
                _liveState.Remove(write.Key!);
            }
            else
            {
                _liveState[write.Key!] = write.BeforeImage;
            }
        }

        _activeTxIds.Remove(txId);
        _abortedTxIds.Add(txId);
        long lsn = _nextLsn++;
        AppendRecord(new ReplayWalRecord(lsn, txId, ReplayRecordKind.Abort));
        return lsn;
    }

    public (long BeginLsn, long EndLsn, long RedoLsn) WriteFuzzyCheckpoint()
    {
        long[] activeSnapshot = [.. _activeTxIds.Order()];
        long beginLsn = _nextLsn++;
        long redoLsn = _dirtyKeyRecLsn.Count > 0 ? _dirtyKeyRecLsn.Values.Min() : beginLsn;
        AppendRecord(new ReplayWalRecord(beginLsn, 0, ReplayRecordKind.CheckpointBegin, RedoLsn: redoLsn));

        long endLsn = _nextLsn++;
        AppendRecord(new ReplayWalRecord(
            endLsn,
            0,
            ReplayRecordKind.CheckpointEnd,
            RedoLsn: redoLsn,
            ActiveTxIds: activeSnapshot));

        _dirtyKeyRecLsn.Clear();
        return (beginLsn, endLsn, redoLsn);
    }

    public int TruncateLogBefore(long minLsn)
    {
        int removed = _log.RemoveAll(r => r.Lsn < minLsn);
        return removed;
    }

    public IReadOnlyDictionary<string, string?> ComputeExpectedState()
    {
        HashSet<long> committed = _log
            .Where(r => r.Kind == ReplayRecordKind.Commit)
            .Select(r => r.TxId)
            .ToHashSet();

        Dictionary<string, string?> expected = new(StringComparer.Ordinal);
        foreach (ReplayWalRecord record in _log.OrderBy(r => r.Lsn))
        {
            if (record.Kind != ReplayRecordKind.Write || record.Key is null)
            {
                continue;
            }

            if (!committed.Contains(record.TxId))
            {
                continue;
            }

            if (record.AfterImage is null)
            {
                expected.Remove(record.Key);
            }
            else
            {
                expected[record.Key] = record.AfterImage;
            }
        }

        return expected;
    }

    public CheckpointReplayReport SimulateCrashAndReplay(IReadOnlyDictionary<string, string?>? flushedBaseState = null)
    {
        Dictionary<string, string?> state = flushedBaseState is null
            ? new Dictionary<string, string?>(StringComparer.Ordinal)
            : new Dictionary<string, string?>(flushedBaseState, StringComparer.Ordinal);

        ReplayWalRecord? checkpointEnd = _log.LastOrDefault(r => r.Kind == ReplayRecordKind.CheckpointEnd);
        ReplayWalRecord? checkpointBegin = checkpointEnd is null
            ? null
            : _log.LastOrDefault(r => r.Kind == ReplayRecordKind.CheckpointBegin && r.Lsn < checkpointEnd.Lsn);

        long ckptBeginLsn = checkpointBegin?.Lsn ?? 0;
        long ckptEndLsn = checkpointEnd?.Lsn ?? 0;
        long redoStartLsn = checkpointEnd?.RedoLsn ?? (_log.Count > 0 ? _log[0].Lsn : 0);

        HashSet<long> activeAtCrash = checkpointEnd?.ActiveTxIds is { } snap
            ? [.. snap]
            : [];
        HashSet<long> committed = [];
        HashSet<long> aborted = [];

        foreach (ReplayWalRecord rec in _log.Where(r => r.Lsn >= Math.Min(ckptBeginLsn, redoStartLsn)).OrderBy(r => r.Lsn))
        {
            switch (rec.Kind)
            {
                case ReplayRecordKind.Begin:
                    activeAtCrash.Add(rec.TxId);
                    break;
                case ReplayRecordKind.Commit:
                    activeAtCrash.Remove(rec.TxId);
                    committed.Add(rec.TxId);
                    break;
                case ReplayRecordKind.Abort:
                    activeAtCrash.Remove(rec.TxId);
                    aborted.Add(rec.TxId);
                    break;
            }
        }

        int redoCount = 0;
        foreach (ReplayWalRecord rec in _log.Where(r => r.Lsn >= redoStartLsn).OrderBy(r => r.Lsn))
        {
            if (rec.Kind != ReplayRecordKind.Write || rec.Key is null)
            {
                continue;
            }

            if (rec.AfterImage is null)
            {
                state.Remove(rec.Key);
            }
            else
            {
                state[rec.Key] = rec.AfterImage;
            }

            redoCount++;
        }

        int undoCount = 0;
        HashSet<long> txsToUndo = [.. activeAtCrash, .. aborted];
        foreach (ReplayWalRecord rec in _log.OrderByDescending(r => r.Lsn))
        {
            if (rec.Kind != ReplayRecordKind.Write || rec.Key is null || !txsToUndo.Contains(rec.TxId))
            {
                continue;
            }

            if (rec.BeforeImage is null)
            {
                state.Remove(rec.Key);
            }
            else
            {
                state[rec.Key] = rec.BeforeImage;
            }

            undoCount++;
        }

        IReadOnlyDictionary<string, string?> expected = ComputeExpectedState();
        List<string> mismatches = CompareStates(expected, state);

        return new CheckpointReplayReport(
            ckptBeginLsn,
            ckptEndLsn,
            redoStartLsn,
            redoCount,
            undoCount,
            committed,
            aborted,
            activeAtCrash,
            state,
            mismatches.Count == 0,
            mismatches);
    }

    private void AppendRecord(ReplayWalRecord record)
    {
        _log.Add(record);
    }

    private void EnsureActiveTx(long txId)
    {
        if (_committedTxIds.Contains(txId))
        {
            throw new InvalidOperationException($"Transaction {txId} is already committed.");
        }

        if (_abortedTxIds.Contains(txId))
        {
            throw new InvalidOperationException($"Transaction {txId} is already aborted.");
        }

        if (!_activeTxIds.Contains(txId))
        {
            throw new InvalidOperationException($"Transaction {txId} is not active.");
        }
    }

    private static List<string> CompareStates(
        IReadOnlyDictionary<string, string?> expected,
        IReadOnlyDictionary<string, string?> actual)
    {
        List<string> mismatches = [];
        HashSet<string> allKeys = new(expected.Keys, StringComparer.Ordinal);
        allKeys.UnionWith(actual.Keys);

        foreach (string key in allKeys.Order(StringComparer.Ordinal))
        {
            bool hasExp = expected.TryGetValue(key, out string? expVal);
            bool hasAct = actual.TryGetValue(key, out string? actVal);
            if (hasExp != hasAct || !string.Equals(expVal, actVal, StringComparison.Ordinal))
            {
                mismatches.Add($"key '{key}': expected={expVal ?? "<missing>"}, actual={actVal ?? "<missing>"}");
            }
        }

        return mismatches;
    }
}
