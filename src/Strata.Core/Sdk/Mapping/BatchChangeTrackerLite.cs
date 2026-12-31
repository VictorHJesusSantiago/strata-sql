using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace Strata.Core.Sdk.Mapping;

public enum TrackedEntityState
{
    Detached,
    Unchanged,
    Added,
    Modified,
    Deleted
}

public sealed record TrackedPropertyChange(
    string PropertyName,
    object? OriginalValue,
    object? CurrentValue);

public sealed record TrackedChangeEntry(
    object Key,
    string EntityType,
    TrackedEntityState State,
    IReadOnlyList<TrackedPropertyChange> Changes);

public sealed class BatchChangeTrackerLite
{
    private readonly Dictionary<object, TrackedEntry> _entries = new();
    private readonly Dictionary<Type, PropertyInfo[]> _propertyCache = new();
    private readonly int _maxBatchSize;

    public BatchChangeTrackerLite(int maxBatchSize = 10_000)
    {
        if (maxBatchSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxBatchSize), "Max batch size must be positive.");
        }

        _maxBatchSize = maxBatchSize;
    }

    public int MaxBatchSize => _maxBatchSize;

    public int TrackedCount => _entries.Count;

    public int PendingChangeCount
    {
        get
        {
            DetectChanges();
            return _entries.Values.Count(e => e.State is TrackedEntityState.Added or TrackedEntityState.Modified or TrackedEntityState.Deleted);
        }
    }

    public void TrackClean(object key, object entity)
    {
        ValidateKeyAndEntity(key, entity);
        EnsureNotAlreadyTracked(key);
        EnsureCapacity();

        PropertyInfo[] properties = GetProperties(entity.GetType());
        Dictionary<string, object?> snapshot = CaptureSnapshot(entity, properties);
        _entries[key] = new TrackedEntry(key, entity, TrackedEntityState.Unchanged, properties, snapshot);
    }

    public void TrackAdded(object key, object entity)
    {
        ValidateKeyAndEntity(key, entity);
        EnsureNotAlreadyTracked(key);
        EnsureCapacity();

        PropertyInfo[] properties = GetProperties(entity.GetType());
        var emptySnapshot = new Dictionary<string, object?>(StringComparer.Ordinal);
        _entries[key] = new TrackedEntry(key, entity, TrackedEntityState.Added, properties, emptySnapshot);
    }

    public void MarkDeleted(object key)
    {
        ArgumentNullException.ThrowIfNull(key);

        if (!_entries.TryGetValue(key, out TrackedEntry? entry))
        {
            throw new KeyNotFoundException($"Entity with key '{key}' is not tracked.");
        }

        if (entry.State == TrackedEntityState.Added)
        {
            _entries.Remove(key);
            return;
        }

        entry.State = TrackedEntityState.Deleted;
    }

    public TrackedEntityState GetState(object key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return _entries.TryGetValue(key, out TrackedEntry? entry)
            ? entry.State
            : TrackedEntityState.Detached;
    }

    public int DetectChanges()
    {
        int modifiedCount = 0;
        foreach (TrackedEntry entry in _entries.Values)
        {
            if (entry.State is TrackedEntityState.Added or TrackedEntityState.Deleted)
            {
                continue;
            }

            List<TrackedPropertyChange> changes = ComputePropertyChanges(entry);
            if (changes.Count > 0)
            {
                entry.State = TrackedEntityState.Modified;
                modifiedCount++;
            }
            else if (entry.State == TrackedEntityState.Modified)
            {
                entry.State = TrackedEntityState.Unchanged;
            }
        }

        return modifiedCount;
    }

    public IReadOnlyList<TrackedPropertyChange> GetPropertyChanges(object key)
    {
        ArgumentNullException.ThrowIfNull(key);

        if (!_entries.TryGetValue(key, out TrackedEntry? entry))
        {
            throw new KeyNotFoundException($"Entity with key '{key}' is not tracked.");
        }

        return ComputePropertyChanges(entry);
    }

    public IReadOnlyList<TrackedChangeEntry> GetChanges()
    {
        DetectChanges();

        var results = new List<TrackedChangeEntry>();
        foreach (TrackedEntry entry in _entries.Values)
        {
            if (entry.State == TrackedEntityState.Unchanged)
            {
                continue;
            }

            IReadOnlyList<TrackedPropertyChange> changes = entry.State == TrackedEntityState.Deleted
                ? []
                : ComputePropertyChanges(entry);

            results.Add(new TrackedChangeEntry(
                entry.Key,
                entry.Entity.GetType().Name,
                entry.State,
                changes));
        }

        return results;
    }

    public int AcceptChanges()
    {
        DetectChanges();

        int accepted = 0;
        var keysToRemove = new List<object>();

        foreach (TrackedEntry entry in _entries.Values)
        {
            switch (entry.State)
            {
                case TrackedEntityState.Added:
                case TrackedEntityState.Modified:
                    entry.OriginalSnapshot = CaptureSnapshot(entry.Entity, entry.Properties);
                    entry.State = TrackedEntityState.Unchanged;
                    accepted++;
                    break;
                case TrackedEntityState.Deleted:
                    keysToRemove.Add(entry.Key);
                    accepted++;
                    break;
            }
        }

        foreach (object key in keysToRemove)
        {
            _entries.Remove(key);
        }

        return accepted;
    }

    public int RejectChanges()
    {
        DetectChanges();

        int rejected = 0;
        var keysToRemove = new List<object>();

        foreach (TrackedEntry entry in _entries.Values)
        {
            switch (entry.State)
            {
                case TrackedEntityState.Added:
                    keysToRemove.Add(entry.Key);
                    rejected++;
                    break;
                case TrackedEntityState.Modified:
                    RestoreSnapshot(entry);
                    entry.State = TrackedEntityState.Unchanged;
                    rejected++;
                    break;
                case TrackedEntityState.Deleted:
                    RestoreSnapshot(entry);
                    entry.State = TrackedEntityState.Unchanged;
                    rejected++;
                    break;
            }
        }

        foreach (object key in keysToRemove)
        {
            _entries.Remove(key);
        }

        return rejected;
    }

    public bool Detach(object key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return _entries.Remove(key);
    }

    public void Clear()
    {
        _entries.Clear();
    }

    private PropertyInfo[] GetProperties(Type type)
    {
        if (_propertyCache.TryGetValue(type, out PropertyInfo[]? cached))
        {
            return cached;
        }

        PropertyInfo[] properties = type
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanRead && p.GetIndexParameters().Length == 0)
            .ToArray();

        _propertyCache[type] = properties;
        return properties;
    }

    private static Dictionary<string, object?> CaptureSnapshot(object entity, PropertyInfo[] properties)
    {
        var snapshot = new Dictionary<string, object?>(properties.Length, StringComparer.Ordinal);
        foreach (PropertyInfo property in properties)
        {
            object? value = property.GetValue(entity);
            snapshot[property.Name] = value is byte[] bytes ? bytes.ToArray() : value;
        }

        return snapshot;
    }

    private static void RestoreSnapshot(TrackedEntry entry)
    {
        foreach (PropertyInfo property in entry.Properties)
        {
            if (!property.CanWrite)
            {
                continue;
            }

            if (entry.OriginalSnapshot.TryGetValue(property.Name, out object? original))
            {
                object? restored = original is byte[] bytes ? bytes.ToArray() : original;
                property.SetValue(entry.Entity, restored);
            }
        }
    }

    private static List<TrackedPropertyChange> ComputePropertyChanges(TrackedEntry entry)
    {
        var changes = new List<TrackedPropertyChange>();
        foreach (PropertyInfo property in entry.Properties)
        {
            object? current = property.GetValue(entry.Entity);
            entry.OriginalSnapshot.TryGetValue(property.Name, out object? original);

            if (!RowDictionaryConverter.ValuesEqual(original, current))
            {
                changes.Add(new TrackedPropertyChange(property.Name, original, current));
            }
        }

        return changes;
    }

    private void EnsureNotAlreadyTracked(object key)
    {
        if (_entries.ContainsKey(key))
        {
            throw new InvalidOperationException($"Entity with key '{key}' is already tracked.");
        }
    }

    private void EnsureCapacity()
    {
        if (_entries.Count >= _maxBatchSize)
        {
            throw new InvalidOperationException(
                $"Batch change tracker capacity ({_maxBatchSize}) exceeded.");
        }
    }

    private static void ValidateKeyAndEntity(object key, object entity)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(entity);
    }

    private sealed class TrackedEntry
    {
        public TrackedEntry(
            object key,
            object entity,
            TrackedEntityState state,
            PropertyInfo[] properties,
            Dictionary<string, object?> originalSnapshot)
        {
            Key = key;
            Entity = entity;
            State = state;
            Properties = properties;
            OriginalSnapshot = originalSnapshot;
        }

        public object Key { get; }

        public object Entity { get; }

        public TrackedEntityState State { get; set; }

        public PropertyInfo[] Properties { get; }

        public Dictionary<string, object?> OriginalSnapshot { get; set; }
    }
}
