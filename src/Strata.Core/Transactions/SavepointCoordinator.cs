using System;
using System.Collections.Generic;
using Strata.Core.Storage;
using Strata.Core.Wal;

namespace Strata.Core.Transactions;

public sealed record SavepointEntry(string Name, int UndoBufferOffset, long WalLsn);

/// <summary>
/// Pilha de pontos de salvamento (SAVEPOINT / ROLLBACK TO / RELEASE) para reversão
/// parcial dentro de transações longas sem abortar o trabalho anterior confirmado até o ponto.
/// </summary>
public sealed class SavepointCoordinator
{
    private readonly List<SavepointEntry> _stack = new();
    private readonly List<WalRecord> _undoOperations = new();

    public int SavepointCount => _stack.Count;
    public int TrackedOperationsCount => _undoOperations.Count;

    public void RecordOperation(WalRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        _undoOperations.Add(record);
    }

    public SavepointEntry CreateSavepoint(string name, long currentWalLsn)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new StrataStorageException("ST1601", "Nome do savepoint não pode ser vazio.");
        }
        string normalized = name.Trim();
        for (int i = _stack.Count - 1; i >= 0; i--)
        {
            if (string.Equals(_stack[i].Name, normalized, StringComparison.OrdinalIgnoreCase))
            {
                _stack.RemoveAt(i);
            }
        }

        SavepointEntry entry = new(normalized, _undoOperations.Count, currentWalLsn);
        _stack.Add(entry);
        return entry;
    }

    public IReadOnlyList<WalRecord> RollbackToSavepoint(string name)
    {
        int idx = FindSavepointIndex(name);
        if (idx < 0)
        {
            throw new StrataStorageException("ST1602", $"Savepoint '{name}' não encontrado na pilha.");
        }

        SavepointEntry target = _stack[idx];
        int removeSp = _stack.Count - (idx + 1);
        if (removeSp > 0)
        {
            _stack.RemoveRange(idx + 1, removeSp);
        }

        int opsToUndo = _undoOperations.Count - target.UndoBufferOffset;
        if (opsToUndo <= 0)
        {
            return Array.Empty<WalRecord>();
        }

        List<WalRecord> undone = _undoOperations.GetRange(target.UndoBufferOffset, opsToUndo);
        _undoOperations.RemoveRange(target.UndoBufferOffset, opsToUndo);
        undone.Reverse();
        return undone;
    }

    public void ReleaseSavepoint(string name)
    {
        int idx = FindSavepointIndex(name);
        if (idx < 0)
        {
            throw new StrataStorageException("ST1602", $"Savepoint '{name}' não encontrado para liberação.");
        }
        _stack.RemoveRange(idx, _stack.Count - idx);
    }

    public void ClearAll()
    {
        _stack.Clear();
        _undoOperations.Clear();
    }

    private int FindSavepointIndex(string name)
    {
        for (int i = _stack.Count - 1; i >= 0; i--)
        {
            if (string.Equals(_stack[i].Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }
        return -1;
    }

    public IReadOnlyList<string> ListActiveSavepointNames()
    {
        List<string> names = new(_stack.Count);
        foreach (SavepointEntry sp in _stack)
        {
            names.Add(sp.Name);
        }
        return names;
    }

    public bool ContainsSavepoint(string name) => FindSavepointIndex(name) >= 0;

    public SavepointEntry? PeekLatestSavepoint()
    {
        return _stack.Count == 0 ? null : _stack[^1];
    }

    public int CountOperationsSince(string savepointName)
    {
        int idx = FindSavepointIndex(savepointName);
        if (idx < 0)
        {
            return 0;
        }
        return _undoOperations.Count - _stack[idx].UndoBufferOffset;
    }
}
