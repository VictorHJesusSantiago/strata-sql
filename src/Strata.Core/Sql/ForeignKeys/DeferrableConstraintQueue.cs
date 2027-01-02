using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Sql.ForeignKeys;

public enum ConstraintTiming
{
    Immediate,
    Deferred
}

public sealed record DeferrableConstraintConfig(
    string ConstraintName,
    bool IsDeferrable,
    ConstraintTiming Initially);

public sealed record QueuedConstraintCheck(
    long SequenceId,
    string ConstraintName,
    string TableName,
    string RowIdentifier,
    Func<string?> Validator);

public sealed record DeferredCheckFailure(
    string ConstraintName,
    string TableName,
    string RowIdentifier,
    string Message);

public sealed class DeferrableConstraintQueue
{
    private readonly Dictionary<string, DeferrableConstraintConfig> _configs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ConstraintTiming> _timings = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<QueuedConstraintCheck> _pending = new();
    private readonly List<(string Name, int QueueCount, Dictionary<string, ConstraintTiming> Timings)> _savepoints = new();
    private long _nextSequenceId = 1;

    public int PendingCount => _pending.Count;

    public int SavepointCount => _savepoints.Count;

    public void RegisterConstraint(DeferrableConstraintConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (string.IsNullOrWhiteSpace(config.ConstraintName))
        {
            throw new ArgumentException("Constraint name cannot be null or whitespace.", nameof(config));
        }

        if (_configs.ContainsKey(config.ConstraintName))
        {
            throw new InvalidOperationException($"Constraint '{config.ConstraintName}' is already registered.");
        }

        if (!config.IsDeferrable && config.Initially == ConstraintTiming.Deferred)
        {
            throw new InvalidOperationException(
                $"Non-deferrable constraint '{config.ConstraintName}' cannot be INITIALLY DEFERRED.");
        }

        _configs[config.ConstraintName] = config;
        _timings[config.ConstraintName] = config.Initially;
    }

    public ConstraintTiming GetEffectiveTiming(string constraintName)
    {
        RequireConfig(constraintName);
        return _timings[constraintName];
    }

    public IReadOnlyList<DeferredCheckFailure> SetConstraintTiming(string constraintName, ConstraintTiming timing)
    {
        DeferrableConstraintConfig config = RequireConfig(constraintName);
        if (!config.IsDeferrable && timing == ConstraintTiming.Deferred)
        {
            throw new InvalidOperationException(
                $"Constraint '{constraintName}' is NOT DEFERRABLE and cannot be set to DEFERRED.");
        }

        _timings[constraintName] = timing;
        if (timing == ConstraintTiming.Immediate)
        {
            return EvaluatePendingForConstraint(constraintName);
        }

        return Array.Empty<DeferredCheckFailure>();
    }

    public IReadOnlyList<DeferredCheckFailure> SetAllConstraintsTiming(ConstraintTiming timing)
    {
        List<DeferredCheckFailure> failures = new();
        foreach (DeferrableConstraintConfig config in _configs.Values)
        {
            if (!config.IsDeferrable)
            {
                continue;
            }

            _timings[config.ConstraintName] = timing;
        }

        if (timing == ConstraintTiming.Immediate)
        {
            failures.AddRange(FlushAndVerifyAll());
        }

        return failures;
    }

    public DeferredCheckFailure? EnqueueOrVerify(
        string constraintName,
        string tableName,
        string rowIdentifier,
        Func<string?> validator)
    {
        ArgumentNullException.ThrowIfNull(validator);
        if (string.IsNullOrWhiteSpace(tableName))
        {
            throw new ArgumentException("Table name cannot be null or whitespace.", nameof(tableName));
        }

        if (string.IsNullOrWhiteSpace(rowIdentifier))
        {
            throw new ArgumentException("Row identifier cannot be null or whitespace.", nameof(rowIdentifier));
        }

        RequireConfig(constraintName);
        if (_timings[constraintName] == ConstraintTiming.Immediate)
        {
            string? message = validator();
            return message is null
                ? null
                : new DeferredCheckFailure(constraintName, tableName, rowIdentifier, message);
        }

        QueuedConstraintCheck entry = new(_nextSequenceId++, constraintName, tableName, rowIdentifier, validator);
        _pending.Add(entry);
        return null;
    }

    public void CreateSavepoint(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Savepoint name cannot be null or whitespace.", nameof(name));
        }

        Dictionary<string, ConstraintTiming> snapshot = new(_timings, StringComparer.OrdinalIgnoreCase);
        _savepoints.Add((name, _pending.Count, snapshot));
    }

    public void RollbackToSavepoint(string name)
    {
        int index = FindSavepointIndex(name);
        (_, int queueCount, Dictionary<string, ConstraintTiming> snapshot) = _savepoints[index];

        if (_pending.Count > queueCount)
        {
            _pending.RemoveRange(queueCount, _pending.Count - queueCount);
        }

        _timings.Clear();
        foreach (KeyValuePair<string, ConstraintTiming> kvp in snapshot)
        {
            _timings[kvp.Key] = kvp.Value;
        }

        _savepoints.RemoveRange(index, _savepoints.Count - index);
    }

    public void ReleaseSavepoint(string name)
    {
        int index = FindSavepointIndex(name);
        _savepoints.RemoveRange(index, _savepoints.Count - index);
    }

    public IReadOnlyList<DeferredCheckFailure> FlushAndVerifyAll()
    {
        List<QueuedConstraintCheck> toCheck = _pending.OrderBy(static e => e.SequenceId).ToList();
        _pending.Clear();

        List<DeferredCheckFailure> failures = new();
        foreach (QueuedConstraintCheck entry in toCheck)
        {
            string? message = entry.Validator();
            if (message is not null)
            {
                failures.Add(new DeferredCheckFailure(entry.ConstraintName, entry.TableName, entry.RowIdentifier, message));
            }
        }

        return failures;
    }

    public void Clear()
    {
        _pending.Clear();
        _savepoints.Clear();
        foreach (DeferrableConstraintConfig config in _configs.Values)
        {
            _timings[config.ConstraintName] = config.Initially;
        }
    }

    private IReadOnlyList<DeferredCheckFailure> EvaluatePendingForConstraint(string constraintName)
    {
        List<QueuedConstraintCheck> matching = _pending
            .Where(e => string.Equals(e.ConstraintName, constraintName, StringComparison.OrdinalIgnoreCase))
            .OrderBy(static e => e.SequenceId)
            .ToList();

        _pending.RemoveAll(e => string.Equals(e.ConstraintName, constraintName, StringComparison.OrdinalIgnoreCase));

        List<DeferredCheckFailure> failures = new();
        foreach (QueuedConstraintCheck entry in matching)
        {
            string? message = entry.Validator();
            if (message is not null)
            {
                failures.Add(new DeferredCheckFailure(entry.ConstraintName, entry.TableName, entry.RowIdentifier, message));
            }
        }

        return failures;
    }

    private DeferrableConstraintConfig RequireConfig(string constraintName)
    {
        if (!_configs.TryGetValue(constraintName, out DeferrableConstraintConfig? config))
        {
            throw new KeyNotFoundException($"Constraint '{constraintName}' is not registered.");
        }

        return config;
    }

    private int FindSavepointIndex(string name)
    {
        for (int i = _savepoints.Count - 1; i >= 0; i--)
        {
            if (string.Equals(_savepoints[i].Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        throw new KeyNotFoundException($"Savepoint '{name}' does not exist.");
    }
}
