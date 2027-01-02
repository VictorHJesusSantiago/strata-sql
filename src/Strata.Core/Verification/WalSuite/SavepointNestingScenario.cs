using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Verification.WalSuite;

public enum SavepointLogKind
{
    Begin,
    Write,
    Savepoint,
    ReleaseSavepoint,
    RollbackToSavepoint,
    CompensationUndo,
    Commit,
    Abort
}

public sealed record SavepointLogEntry(
    long Lsn,
    long TxId,
    SavepointLogKind Kind,
    string? Name = null,
    string? Key = null,
    string? BeforeValue = null,
    string? AfterValue = null,
    long? UndoNextLsn = null);

public sealed record SavepointVerificationResult(
    bool IsValid,
    int MaxNestingDepth,
    int CompensationRecordCount,
    int RollbackCount,
    int ReleaseCount,
    IReadOnlyDictionary<string, string> FinalState,
    IReadOnlyList<SavepointLogEntry> WalEntries,
    IReadOnlyList<string> Errors);

public sealed class SavepointNestingScenario
{
    private readonly List<SavepointLogEntry> _wal = [];
    private readonly Dictionary<string, string> _state = new(StringComparer.Ordinal);
    private readonly List<SavepointMarker> _savepointStack = [];
    private readonly List<UndoRecord> _undoStack = [];
    private long _nextLsn = 1;
    private long _activeTxId;
    private bool _isActive;
    private int _maxNestingDepth;
    private int _compensationCount;
    private int _rollbackCount;
    private int _releaseCount;

    public IReadOnlyList<SavepointLogEntry> WalEntries => _wal;
    public int CurrentNestingDepth => _savepointStack.Count;

    public long Begin()
    {
        if (_isActive)
        {
            throw new InvalidOperationException($"Transaction {_activeTxId} is already active.");
        }

        _activeTxId++;
        _isActive = true;
        _savepointStack.Clear();
        _undoStack.Clear();
        _wal.Add(new SavepointLogEntry(_nextLsn++, _activeTxId, SavepointLogKind.Begin));
        return _activeTxId;
    }

    public long Write(string key, string value)
    {
        EnsureActive();
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentNullException.ThrowIfNull(value);

        string? before = _state.GetValueOrDefault(key);
        long lsn = _nextLsn++;
        _state[key] = value;
        _undoStack.Add(new UndoRecord(lsn, key, before));
        _wal.Add(new SavepointLogEntry(lsn, _activeTxId, SavepointLogKind.Write, Key: key, BeforeValue: before, AfterValue: value));
        return lsn;
    }

    public void CreateSavepoint(string name)
    {
        EnsureActive();
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        _savepointStack.Add(new SavepointMarker(name, _undoStack.Count, _nextLsn));
        if (_savepointStack.Count > _maxNestingDepth)
        {
            _maxNestingDepth = _savepointStack.Count;
        }

        _wal.Add(new SavepointLogEntry(_nextLsn++, _activeTxId, SavepointLogKind.Savepoint, Name: name));
    }

    public void ReleaseSavepoint(string name)
    {
        EnsureActive();
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        int idx = FindInnermostSavepoint(name);
        if (idx < 0)
        {
            throw new InvalidOperationException($"Savepoint '{name}' does not exist in active transaction {_activeTxId}.");
        }

        _savepointStack.RemoveRange(idx, _savepointStack.Count - idx);
        _releaseCount++;
        _wal.Add(new SavepointLogEntry(_nextLsn++, _activeTxId, SavepointLogKind.ReleaseSavepoint, Name: name));
    }

    public int RollbackToSavepoint(string name)
    {
        EnsureActive();
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        int idx = FindInnermostSavepoint(name);
        if (idx < 0)
        {
            throw new InvalidOperationException($"Savepoint '{name}' does not exist in active transaction {_activeTxId}.");
        }

        SavepointMarker marker = _savepointStack[idx];
        int rolledBack = 0;

        while (_undoStack.Count > marker.UndoDepth)
        {
            UndoRecord undo = _undoStack[^1];
            _undoStack.RemoveAt(_undoStack.Count - 1);

            if (undo.BeforeValue is null)
            {
                _state.Remove(undo.Key);
            }
            else
            {
                _state[undo.Key] = undo.BeforeValue;
            }

            long clrLsn = _nextLsn++;
            _compensationCount++;
            _wal.Add(new SavepointLogEntry(
                clrLsn,
                _activeTxId,
                SavepointLogKind.CompensationUndo,
                Name: name,
                Key: undo.Key,
                AfterValue: undo.BeforeValue,
                UndoNextLsn: marker.MarkerLsn));
            rolledBack++;
        }

        if (idx + 1 < _savepointStack.Count)
        {
            _savepointStack.RemoveRange(idx + 1, _savepointStack.Count - (idx + 1));
        }

        _rollbackCount++;
        _wal.Add(new SavepointLogEntry(_nextLsn++, _activeTxId, SavepointLogKind.RollbackToSavepoint, Name: name));
        return rolledBack;
    }

    public void Commit()
    {
        EnsureActive();
        _wal.Add(new SavepointLogEntry(_nextLsn++, _activeTxId, SavepointLogKind.Commit));
        _savepointStack.Clear();
        _undoStack.Clear();
        _isActive = false;
    }

    public void Abort()
    {
        EnsureActive();
        for (int i = _undoStack.Count - 1; i >= 0; i--)
        {
            UndoRecord undo = _undoStack[i];
            if (undo.BeforeValue is null)
            {
                _state.Remove(undo.Key);
            }
            else
            {
                _state[undo.Key] = undo.BeforeValue;
            }

            _compensationCount++;
            _wal.Add(new SavepointLogEntry(
                _nextLsn++,
                _activeTxId,
                SavepointLogKind.CompensationUndo,
                Key: undo.Key,
                AfterValue: undo.BeforeValue,
                UndoNextLsn: 0));
        }

        _wal.Add(new SavepointLogEntry(_nextLsn++, _activeTxId, SavepointLogKind.Abort));
        _savepointStack.Clear();
        _undoStack.Clear();
        _isActive = false;
    }

    public SavepointVerificationResult VerifyByReplay()
    {
        Dictionary<string, string> replayed = new(StringComparer.Ordinal);
        List<string> errors = [];

        foreach (SavepointLogEntry entry in _wal.OrderBy(e => e.Lsn))
        {
            switch (entry.Kind)
            {
                case SavepointLogKind.Write:
                    if (entry.Key is not null && entry.AfterValue is not null)
                    {
                        replayed[entry.Key] = entry.AfterValue;
                    }
                    break;

                case SavepointLogKind.CompensationUndo:
                    if (entry.Key is not null)
                    {
                        if (entry.AfterValue is null)
                        {
                            replayed.Remove(entry.Key);
                        }
                        else
                        {
                            replayed[entry.Key] = entry.AfterValue;
                        }
                    }
                    break;
            }
        }

        HashSet<string> keys = new(_state.Keys, StringComparer.Ordinal);
        keys.UnionWith(replayed.Keys);
        foreach (string key in keys.Order(StringComparer.Ordinal))
        {
            string? liveVal = _state.GetValueOrDefault(key);
            string? replayVal = replayed.GetValueOrDefault(key);
            if (!string.Equals(liveVal, replayVal, StringComparison.Ordinal))
            {
                errors.Add($"Mismatch on key '{key}': live='{liveVal ?? "<missing>"}', replayed='{replayVal ?? "<missing>"}'.");
            }
        }

        return new SavepointVerificationResult(
            errors.Count == 0,
            _maxNestingDepth,
            _compensationCount,
            _rollbackCount,
            _releaseCount,
            new Dictionary<string, string>(_state, StringComparer.Ordinal),
            _wal.ToArray(),
            errors);
    }

    private int FindInnermostSavepoint(string name)
    {
        for (int i = _savepointStack.Count - 1; i >= 0; i--)
        {
            if (string.Equals(_savepointStack[i].Name, name, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }

    private void EnsureActive()
    {
        if (!_isActive)
        {
            throw new InvalidOperationException("No active transaction.");
        }
    }

    private sealed record SavepointMarker(string Name, int UndoDepth, long MarkerLsn);
    private sealed record UndoRecord(long Lsn, string Key, string? BeforeValue);
}
