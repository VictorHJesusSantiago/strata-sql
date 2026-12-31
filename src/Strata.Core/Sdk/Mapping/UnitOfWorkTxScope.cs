using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;

namespace Strata.Core.Sdk.Mapping;

public enum TxScopeState
{
    Active,
    Committed,
    RolledBack,
    Disposed
}

public interface IUnitOfWorkBackend
{
    void BeginTransaction(IsolationLevel isolationLevel);

    void Commit();

    void Rollback();

    void CreateSavepoint(string name);

    void RollbackToSavepoint(string name);

    void ReleaseSavepoint(string name);
}

public sealed class UnitOfWorkTxScope : IDisposable
{
    private readonly IUnitOfWorkBackend _backend;
    private readonly Stack<string> _savepoints = new();
    private readonly HashSet<string> _savepointNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Action<IReadOnlyList<TrackedChangeEntry>>> _beforeCommitHooks = new();
    private readonly List<Action> _afterCommitHooks = new();
    private readonly List<Action> _afterRollbackHooks = new();
    private bool _disposed;

    public UnitOfWorkTxScope(
        IUnitOfWorkBackend backend,
        IsolationLevel isolationLevel = IsolationLevel.ReadCommitted,
        BatchChangeTrackerLite? changeTracker = null)
    {
        ArgumentNullException.ThrowIfNull(backend);

        _backend = backend;
        ScopeId = Guid.NewGuid();
        IsolationLevel = isolationLevel;
        Changes = changeTracker ?? new BatchChangeTrackerLite();
        State = TxScopeState.Active;

        _backend.BeginTransaction(isolationLevel);
    }

    public Guid ScopeId { get; }

    public IsolationLevel IsolationLevel { get; }

    public TxScopeState State { get; private set; }

    public BatchChangeTrackerLite Changes { get; }

    public bool IsCompleted => State is TxScopeState.Committed or TxScopeState.RolledBack;

    public int SavepointDepth => _savepoints.Count;

    public IReadOnlyList<string> ActiveSavepoints => _savepoints.Reverse().ToList();

    public void OnBeforeCommit(Action<IReadOnlyList<TrackedChangeEntry>> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        EnsureActive();
        _beforeCommitHooks.Add(callback);
    }

    public void OnAfterCommit(Action callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        EnsureActive();
        _afterCommitHooks.Add(callback);
    }

    public void OnAfterRollback(Action callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        EnsureActive();
        _afterRollbackHooks.Add(callback);
    }

    public void BeginSavepoint(string name)
    {
        EnsureActive();
        string normalized = ValidateSavepointName(name);

        if (!_savepointNames.Add(normalized))
        {
            throw new InvalidOperationException($"Savepoint '{normalized}' is already active in this scope.");
        }

        _backend.CreateSavepoint(normalized);
        _savepoints.Push(normalized);
    }

    public void RollbackToSavepoint(string name)
    {
        EnsureActive();
        string normalized = ValidateSavepointName(name);

        if (!_savepointNames.Contains(normalized))
        {
            throw new KeyNotFoundException($"Savepoint '{normalized}' does not exist in this scope.");
        }

        _backend.RollbackToSavepoint(normalized);

        while (_savepoints.Count > 0)
        {
            string top = _savepoints.Peek();
            if (string.Equals(top, normalized, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            _savepoints.Pop();
            _savepointNames.Remove(top);
        }
    }

    public void ReleaseSavepoint(string name)
    {
        EnsureActive();
        string normalized = ValidateSavepointName(name);

        if (!_savepointNames.Contains(normalized))
        {
            throw new KeyNotFoundException($"Savepoint '{normalized}' does not exist in this scope.");
        }

        _backend.ReleaseSavepoint(normalized);

        while (_savepoints.Count > 0)
        {
            string top = _savepoints.Pop();
            _savepointNames.Remove(top);
            if (string.Equals(top, normalized, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }
        }
    }

    public int Commit()
    {
        EnsureActive();

        IReadOnlyList<TrackedChangeEntry> pendingChanges = Changes.GetChanges();

        try
        {
            foreach (Action<IReadOnlyList<TrackedChangeEntry>> hook in _beforeCommitHooks)
            {
                hook(pendingChanges);
            }
        }
        catch
        {
            Rollback();
            throw;
        }

        _backend.Commit();
        int accepted = Changes.AcceptChanges();
        State = TxScopeState.Committed;
        ClearSavepoints();

        foreach (Action hook in _afterCommitHooks)
        {
            hook();
        }

        return accepted;
    }

    public void Rollback()
    {
        if (_disposed && State == TxScopeState.Disposed)
        {
            return;
        }

        if (State == TxScopeState.Committed)
        {
            throw new InvalidOperationException("Cannot roll back a transaction scope that has already been committed.");
        }

        if (State == TxScopeState.RolledBack)
        {
            return;
        }

        _backend.Rollback();
        Changes.RejectChanges();
        State = TxScopeState.RolledBack;
        ClearSavepoints();

        foreach (Action hook in _afterRollbackHooks)
        {
            hook();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        if (State == TxScopeState.Active)
        {
            Rollback();
        }

        _disposed = true;
        State = TxScopeState.Disposed;
    }

    public static T ExecuteInScope<T>(
        IUnitOfWorkBackend backend,
        Func<UnitOfWorkTxScope, T> work,
        IsolationLevel isolationLevel = IsolationLevel.ReadCommitted)
    {
        ArgumentNullException.ThrowIfNull(work);

        using var scope = new UnitOfWorkTxScope(backend, isolationLevel);
        T result = work(scope);
        if (scope.State == TxScopeState.Active)
        {
            scope.Commit();
        }

        return result;
    }

    private void EnsureActive()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(UnitOfWorkTxScope));
        }

        if (State != TxScopeState.Active)
        {
            throw new InvalidOperationException(
                $"Operation requires an active transaction scope, but current state is '{State}'.");
        }
    }

    private void ClearSavepoints()
    {
        _savepoints.Clear();
        _savepointNames.Clear();
    }

    private static string ValidateSavepointName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Savepoint name cannot be null or whitespace.", nameof(name));
        }

        return name.Trim();
    }
}
