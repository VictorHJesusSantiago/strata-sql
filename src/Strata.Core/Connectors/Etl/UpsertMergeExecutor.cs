using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Strata.Core.Connectors.Etl;

public enum UpsertAction
{
    Insert,
    Update,
    Skip,
    Delete
}

public enum ConflictStrategy
{
    Overwrite,
    KeepExisting,
    FillMissing,
    VersionWins
}

public sealed record UpsertMergeOptions
{
    public required IReadOnlyList<string> KeyColumns { get; init; }
    public ConflictStrategy ConflictStrategy { get; init; } = ConflictStrategy.Overwrite;
    public IReadOnlyList<string>? UpdateColumns { get; init; }
    public string? VersionColumn { get; init; }
    public string? DeleteFlagColumn { get; init; }
    public bool CaseInsensitiveKeys { get; init; } = true;
    public bool ThrowOnDuplicateSourceKey { get; init; }
    public bool DryRun { get; init; }

    public void Validate()
    {
        if (KeyColumns is null || KeyColumns.Count == 0)
        {
            throw new ArgumentException("At least one key column is required.", nameof(KeyColumns));
        }

        for (int i = 0; i < KeyColumns.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(KeyColumns[i]))
            {
                throw new ArgumentException("Key column names must be non-empty.", nameof(KeyColumns));
            }
        }

        if (ConflictStrategy == ConflictStrategy.VersionWins && string.IsNullOrWhiteSpace(VersionColumn))
        {
            throw new ArgumentException("VersionColumn is required when ConflictStrategy is VersionWins.", nameof(VersionColumn));
        }
    }
}

public sealed record UpsertRowOutcome(string CompositeKey, UpsertAction Action, string? Reason = null);

public sealed record UpsertMergeResult(
    int InsertedCount,
    int UpdatedCount,
    int SkippedCount,
    int DeletedCount,
    int SourceDuplicatesCollapsed,
    IReadOnlyList<UpsertRowOutcome> Outcomes);

public sealed class UpsertMergeExecutor
{
    private readonly UpsertMergeOptions _options;
    private readonly StringComparer _keyComparer;

    public UpsertMergeExecutor(UpsertMergeOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        _options = options;
        _keyComparer = options.CaseInsensitiveKeys ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    }

    public UpsertMergeResult Merge(
        List<Dictionary<string, object?>> targetRows,
        IEnumerable<IReadOnlyDictionary<string, object?>> sourceRows)
    {
        ArgumentNullException.ThrowIfNull(targetRows);
        ArgumentNullException.ThrowIfNull(sourceRows);

        var targetIndex = new Dictionary<string, int>(_keyComparer);
        for (int i = 0; i < targetRows.Count; i++)
        {
            string key = BuildCompositeKey(targetRows[i]);
            if (!targetIndex.TryAdd(key, i))
            {
                throw new InvalidOperationException($"Duplicate key found in target dataset: {key}");
            }
        }

        var collapsedSource = new List<(string Key, Dictionary<string, object?> Row)>();
        var sourcePositions = new Dictionary<string, int>(_keyComparer);
        int duplicatesCollapsed = 0;

        foreach (var raw in sourceRows)
        {
            ArgumentNullException.ThrowIfNull(raw);
            string key = BuildCompositeKey(raw);
            var copy = CloneRow(raw);

            if (sourcePositions.TryGetValue(key, out int existingPos))
            {
                if (_options.ThrowOnDuplicateSourceKey)
                {
                    throw new InvalidOperationException($"Duplicate key found in source batch: {key}");
                }

                collapsedSource[existingPos] = (key, copy);
                duplicatesCollapsed++;
            }
            else
            {
                sourcePositions[key] = collapsedSource.Count;
                collapsedSource.Add((key, copy));
            }
        }

        var outcomes = new List<UpsertRowOutcome>(collapsedSource.Count);
        var indicesToDelete = new List<int>();
        int inserted = 0;
        int updated = 0;
        int skipped = 0;
        int deleted = 0;

        for (int i = 0; i < collapsedSource.Count; i++)
        {
            var (key, sourceRow) = collapsedSource[i];
            bool isDelete = IsMarkedForDelete(sourceRow);

            if (!targetIndex.TryGetValue(key, out int targetIdx))
            {
                if (isDelete)
                {
                    skipped++;
                    outcomes.Add(new UpsertRowOutcome(key, UpsertAction.Skip, "Delete flag on missing target row."));
                    continue;
                }

                inserted++;
                outcomes.Add(new UpsertRowOutcome(key, UpsertAction.Insert));
                if (!_options.DryRun)
                {
                    targetIndex[key] = targetRows.Count;
                    targetRows.Add(sourceRow);
                }

                continue;
            }

            if (isDelete)
            {
                deleted++;
                outcomes.Add(new UpsertRowOutcome(key, UpsertAction.Delete));
                if (!_options.DryRun)
                {
                    indicesToDelete.Add(targetIdx);
                }

                continue;
            }

            var existingRow = targetRows[targetIdx];
            var (changed, merged, skipReason) = ComputeMergedRow(existingRow, sourceRow);

            if (!changed)
            {
                skipped++;
                outcomes.Add(new UpsertRowOutcome(key, UpsertAction.Skip, skipReason));
                continue;
            }

            updated++;
            outcomes.Add(new UpsertRowOutcome(key, UpsertAction.Update));
            if (!_options.DryRun)
            {
                targetRows[targetIdx] = merged;
            }
        }

        if (!_options.DryRun && indicesToDelete.Count > 0)
        {
            indicesToDelete.Sort();
            for (int i = indicesToDelete.Count - 1; i >= 0; i--)
            {
                targetRows.RemoveAt(indicesToDelete[i]);
            }
        }

        return new UpsertMergeResult(inserted, updated, skipped, deleted, duplicatesCollapsed, outcomes);
    }

    private (bool Changed, Dictionary<string, object?> Merged, string? SkipReason) ComputeMergedRow(
        Dictionary<string, object?> existing,
        Dictionary<string, object?> incoming)
    {
        if (_options.ConflictStrategy == ConflictStrategy.KeepExisting)
        {
            return (false, existing, "KeepExisting strategy.");
        }

        if (_options.ConflictStrategy == ConflictStrategy.VersionWins)
        {
            string versionCol = _options.VersionColumn!;
            existing.TryGetValue(versionCol, out object? existingVer);
            incoming.TryGetValue(versionCol, out object? incomingVer);
            int cmp = CompareVersions(incomingVer, existingVer);
            if (cmp <= 0)
            {
                return (false, existing, "Incoming version is not newer than existing.");
            }
        }

        var merged = new Dictionary<string, object?>(existing, _keyComparer);
        var columns = _options.UpdateColumns is { Count: > 0 }
            ? _options.UpdateColumns
            : new List<string>(incoming.Keys);

        bool changed = false;
        for (int i = 0; i < columns.Count; i++)
        {
            string col = columns[i];
            if (!incoming.TryGetValue(col, out object? incomingVal))
            {
                continue;
            }

            existing.TryGetValue(col, out object? existingVal);

            if (_options.ConflictStrategy == ConflictStrategy.FillMissing && !IsNullOrEmptyString(existingVal))
            {
                continue;
            }

            if (!ValuesEqual(existingVal, incomingVal))
            {
                merged[col] = incomingVal;
                changed = true;
            }
        }

        return changed
            ? (true, merged, null)
            : (false, existing, "No column values changed.");
    }

    private bool IsMarkedForDelete(IReadOnlyDictionary<string, object?> row)
    {
        if (string.IsNullOrWhiteSpace(_options.DeleteFlagColumn))
        {
            return false;
        }

        if (!row.TryGetValue(_options.DeleteFlagColumn, out object? value) || value is null)
        {
            return false;
        }

        return value switch
        {
            bool b => b,
            int i => i != 0,
            long l => l != 0,
            string s => s.Equals("true", StringComparison.OrdinalIgnoreCase)
                        || s.Equals("1", StringComparison.Ordinal)
                        || s.Equals("yes", StringComparison.OrdinalIgnoreCase)
                        || s.Equals("d", StringComparison.OrdinalIgnoreCase),
            _ => false
        };
    }

    private string BuildCompositeKey(IReadOnlyDictionary<string, object?> row)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < _options.KeyColumns.Count; i++)
        {
            string col = _options.KeyColumns[i];
            if (!row.TryGetValue(col, out object? val))
            {
                throw new KeyNotFoundException($"Missing key column '{col}' in row.");
            }

            if (val is null)
            {
                sb.Append("N;");
                continue;
            }

            string text = Convert.ToString(val, CultureInfo.InvariantCulture) ?? string.Empty;
            if (_options.CaseInsensitiveKeys)
            {
                text = text.ToUpperInvariant();
            }

            sb.Append('V').Append(text.Length).Append(':').Append(text).Append(';');
        }

        return sb.ToString();
    }

    private static int CompareVersions(object? incoming, object? existing)
    {
        if (incoming is null && existing is null)
        {
            return 0;
        }

        if (incoming is null)
        {
            return -1;
        }

        if (existing is null)
        {
            return 1;
        }

        if (incoming is DateTimeOffset dtoIn && existing is DateTimeOffset dtoEx)
        {
            return dtoIn.CompareTo(dtoEx);
        }

        if (incoming is IComparable comparable && incoming.GetType() == existing.GetType())
        {
            return comparable.CompareTo(existing);
        }

        if (decimal.TryParse(Convert.ToString(incoming, CultureInfo.InvariantCulture), NumberStyles.Any, CultureInfo.InvariantCulture, out decimal dIn)
            && decimal.TryParse(Convert.ToString(existing, CultureInfo.InvariantCulture), NumberStyles.Any, CultureInfo.InvariantCulture, out decimal dEx))
        {
            return dIn.CompareTo(dEx);
        }

        return string.Compare(
            Convert.ToString(incoming, CultureInfo.InvariantCulture),
            Convert.ToString(existing, CultureInfo.InvariantCulture),
            StringComparison.Ordinal);
    }

    private Dictionary<string, object?> CloneRow(IReadOnlyDictionary<string, object?> source)
    {
        var copy = new Dictionary<string, object?>(_keyComparer);
        foreach (var pair in source)
        {
            copy[pair.Key] = pair.Value;
        }

        return copy;
    }

    private static bool IsNullOrEmptyString(object? value) =>
        value is null || (value is string s && s.Length == 0);

    private static bool ValuesEqual(object? left, object? right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }

        if (left is null || right is null)
        {
            return false;
        }

        if (left is string ls && right is string rs)
        {
            return string.Equals(ls, rs, StringComparison.Ordinal);
        }

        return Equals(left, right);
    }
}
