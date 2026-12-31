using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Sdk.Mapping;

public enum DuplicateColumnPolicy
{
    Throw,
    KeepFirst,
    KeepLast,
    Suffix
}

public sealed class RowConversionOptions
{
    public StringComparer KeyComparer { get; set; } = StringComparer.OrdinalIgnoreCase;

    public DuplicateColumnPolicy DuplicatePolicy { get; set; } = DuplicateColumnPolicy.Throw;

    public bool NormalizeDbNullToNull { get; set; } = true;

    public bool TrimStringValues { get; set; }

    public Func<string, string>? KeyTransformer { get; set; }

    public IReadOnlyCollection<string>? ExcludedColumns { get; set; }
}

public sealed class RowDictionaryConverter
{
    private readonly RowConversionOptions _options;
    private readonly HashSet<string> _excludedSet;

    public RowDictionaryConverter(RowConversionOptions? options = null)
    {
        _options = options ?? new RowConversionOptions();
        _excludedSet = _options.ExcludedColumns is null
            ? new HashSet<string>(_options.KeyComparer)
            : new HashSet<string>(_options.ExcludedColumns, _options.KeyComparer);
    }

    public Dictionary<string, object?> ToDictionary(
        IReadOnlyList<string> columns,
        IReadOnlyList<object?> values)
    {
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(values);

        if (columns.Count != values.Count)
        {
            throw new ArgumentException(
                $"Column count ({columns.Count}) does not match value count ({values.Count}).");
        }

        var result = new Dictionary<string, object?>(columns.Count, _options.KeyComparer);

        for (int i = 0; i < columns.Count; i++)
        {
            string rawColumn = columns[i];
            if (string.IsNullOrWhiteSpace(rawColumn))
            {
                throw new ArgumentException($"Column name at index {i} cannot be null or whitespace.", nameof(columns));
            }

            if (_excludedSet.Contains(rawColumn))
            {
                continue;
            }

            string key = _options.KeyTransformer is null ? rawColumn : _options.KeyTransformer(rawColumn);
            if (_excludedSet.Contains(key))
            {
                continue;
            }

            object? normalizedValue = NormalizeValue(values[i]);
            if (!result.ContainsKey(key))
            {
                result[key] = normalizedValue;
                continue;
            }

            ApplyDuplicatePolicy(result, key, normalizedValue);
        }

        return result;
    }

    public List<Dictionary<string, object?>> ToDictionaries(
        IReadOnlyList<string> columns,
        IEnumerable<IReadOnlyList<object?>> rows)
    {
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(rows);

        var results = new List<Dictionary<string, object?>>();
        foreach (IReadOnlyList<object?> row in rows)
        {
            results.Add(ToDictionary(columns, row));
        }

        return results;
    }

    public object?[] ToRowArray(
        IReadOnlyDictionary<string, object?> row,
        IReadOnlyList<string> columns,
        bool strictMissingColumns = false)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(columns);

        var values = new object?[columns.Count];
        for (int i = 0; i < columns.Count; i++)
        {
            string column = columns[i];
            if (row.TryGetValue(column, out object? value))
            {
                values[i] = NormalizeValue(value);
                continue;
            }

            if (strictMissingColumns)
            {
                throw new KeyNotFoundException($"Missing required column '{column}' in row dictionary.");
            }

            values[i] = null;
        }

        return values;
    }

    public Dictionary<string, object?> Project(
        IReadOnlyDictionary<string, object?> row,
        IEnumerable<string> includeColumns,
        bool allowMissing = false)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(includeColumns);

        var projected = new Dictionary<string, object?>(_options.KeyComparer);
        foreach (string column in includeColumns)
        {
            if (row.TryGetValue(column, out object? value))
            {
                projected[column] = NormalizeValue(value);
            }
            else if (!allowMissing)
            {
                throw new KeyNotFoundException($"Cannot project missing column '{column}'.");
            }
        }

        return projected;
    }

    public Dictionary<string, object?> Merge(
        IReadOnlyDictionary<string, object?> baseRow,
        IReadOnlyDictionary<string, object?> overlay,
        bool overwriteWithNull = true)
    {
        ArgumentNullException.ThrowIfNull(baseRow);
        ArgumentNullException.ThrowIfNull(overlay);

        var merged = new Dictionary<string, object?>(_options.KeyComparer);
        foreach (KeyValuePair<string, object?> entry in baseRow)
        {
            merged[entry.Key] = NormalizeValue(entry.Value);
        }

        foreach (KeyValuePair<string, object?> entry in overlay)
        {
            object? value = NormalizeValue(entry.Value);
            if (!overwriteWithNull && value is null && merged.ContainsKey(entry.Key))
            {
                continue;
            }

            merged[entry.Key] = value;
        }

        return merged;
    }

    public Dictionary<string, (object? Before, object? After)> ComputeDiff(
        IReadOnlyDictionary<string, object?> before,
        IReadOnlyDictionary<string, object?> after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);

        var diffs = new Dictionary<string, (object? Before, object? After)>(_options.KeyComparer);
        var allKeys = new HashSet<string>(before.Keys.Concat(after.Keys), _options.KeyComparer);

        foreach (string key in allKeys)
        {
            bool inBefore = before.TryGetValue(key, out object? beforeRaw);
            bool inAfter = after.TryGetValue(key, out object? afterRaw);
            object? beforeVal = inBefore ? NormalizeValue(beforeRaw) : null;
            object? afterVal = inAfter ? NormalizeValue(afterRaw) : null;

            if (inBefore != inAfter || !ValuesEqual(beforeVal, afterVal))
            {
                diffs[key] = (beforeVal, afterVal);
            }
        }

        return diffs;
    }

    public static bool ValuesEqual(object? left, object? right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }

        if (left is null || right is null)
        {
            return false;
        }

        if (left is byte[] leftBytes && right is byte[] rightBytes)
        {
            return leftBytes.AsSpan().SequenceEqual(rightBytes);
        }

        return Equals(left, right);
    }

    private void ApplyDuplicatePolicy(
        Dictionary<string, object?> target,
        string key,
        object? value)
    {
        switch (_options.DuplicatePolicy)
        {
            case DuplicateColumnPolicy.Throw:
                throw new ArgumentException($"Duplicate column name '{key}' encountered during row conversion.");
            case DuplicateColumnPolicy.KeepFirst:
                break;
            case DuplicateColumnPolicy.KeepLast:
                target[key] = value;
                break;
            case DuplicateColumnPolicy.Suffix:
                int suffix = 2;
                string candidate;
                do
                {
                    candidate = $"{key}_{suffix}";
                    suffix++;
                }
                while (target.ContainsKey(candidate));
                target[candidate] = value;
                break;
            default:
                throw new ArgumentOutOfRangeException(
                    nameof(_options.DuplicatePolicy),
                    $"Unsupported duplicate column policy: {_options.DuplicatePolicy}.");
        }
    }

    private object? NormalizeValue(object? value)
    {
        if (_options.NormalizeDbNullToNull && value is DBNull)
        {
            return null;
        }

        if (_options.TrimStringValues && value is string str)
        {
            return str.Trim();
        }

        return value;
    }
}
