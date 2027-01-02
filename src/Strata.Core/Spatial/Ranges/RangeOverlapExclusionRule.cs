using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Spatial.Ranges;

public sealed record ExclusionEntry(string Key, string Scope, TemporalRange Period, string? Metadata = null);

public sealed record ExclusionViolation(
    ExclusionEntry Candidate,
    IReadOnlyList<ExclusionEntry> Conflicts,
    string Reason);

public sealed class RangeOverlapExclusionRule
{
    private readonly Dictionary<string, List<ExclusionEntry>> _byScope = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ExclusionEntry> _byKey = new(StringComparer.Ordinal);

    public RangeOverlapExclusionRule(long minimumGap = 0, bool allowSameKeySelfUpdate = true)
    {
        if (minimumGap < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(minimumGap), minimumGap, "Minimum gap cannot be negative.");
        }

        MinimumGap = minimumGap;
        AllowSameKeySelfUpdate = allowSameKeySelfUpdate;
    }

    public long MinimumGap { get; }
    public bool AllowSameKeySelfUpdate { get; }
    public int ScopeCount => _byScope.Count;
    public int TotalEntryCount => _byKey.Count;

    public void Add(ExclusionEntry entry)
    {
        ValidateEntryFields(entry);
        if (_byKey.ContainsKey(entry.Key))
        {
            throw new InvalidOperationException($"An exclusion entry with key '{entry.Key}' already exists.");
        }

        ExclusionViolation? violation = ValidateInternal(entry, ignoreKey: null);
        if (violation is not null)
        {
            throw new InvalidOperationException(violation.Reason);
        }

        InsertSorted(entry);
        _byKey[entry.Key] = entry;
    }

    public bool TryAdd(ExclusionEntry entry, out ExclusionViolation? violation)
    {
        ValidateEntryFields(entry);
        if (_byKey.ContainsKey(entry.Key))
        {
            violation = new ExclusionViolation(
                entry,
                Array.Empty<ExclusionEntry>(),
                $"Duplicate entry key '{entry.Key}'.");
            return false;
        }

        violation = ValidateInternal(entry, ignoreKey: null);
        if (violation is not null)
        {
            return false;
        }

        InsertSorted(entry);
        _byKey[entry.Key] = entry;
        return true;
    }

    public void Replace(ExclusionEntry entry)
    {
        ValidateEntryFields(entry);
        if (!_byKey.TryGetValue(entry.Key, out ExclusionEntry? existing))
        {
            throw new KeyNotFoundException($"No exclusion entry with key '{entry.Key}' was found.");
        }

        ExclusionViolation? violation = ValidateInternal(entry, ignoreKey: entry.Key);
        if (violation is not null)
        {
            throw new InvalidOperationException(violation.Reason);
        }

        RemoveFromScope(existing);
        InsertSorted(entry);
        _byKey[entry.Key] = entry;
    }

    public ExclusionViolation? Validate(ExclusionEntry candidate)
    {
        ValidateEntryFields(candidate);
        string? ignoreKey = AllowSameKeySelfUpdate && _byKey.ContainsKey(candidate.Key)
            ? candidate.Key
            : null;
        return ValidateInternal(candidate, ignoreKey);
    }

    public bool Remove(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new ArgumentException("Key cannot be null or whitespace.", nameof(key));
        }

        if (!_byKey.TryGetValue(key, out ExclusionEntry? existing))
        {
            return false;
        }

        RemoveFromScope(existing);
        _byKey.Remove(key);
        return true;
    }

    public ExclusionEntry? GetByKey(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return _byKey.TryGetValue(key, out ExclusionEntry? entry) ? entry : null;
    }

    public IReadOnlyList<ExclusionEntry> GetByScope(string scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return _byScope.TryGetValue(scope, out List<ExclusionEntry>? entries)
            ? entries.ToList()
            : Array.Empty<ExclusionEntry>();
    }

    public IReadOnlyList<TemporalRange> FindAvailableSlots(string scope, TemporalRange window, long minDuration)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(window);
        if (minDuration <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(minDuration), minDuration, "Minimum duration must be positive.");
        }

        if (!_byScope.TryGetValue(scope, out List<ExclusionEntry>? entries) || entries.Count == 0)
        {
            return window.Duration >= minDuration ? new[] { window } : Array.Empty<TemporalRange>();
        }

        var blocked = entries
            .Select(e => new TemporalRange(e.Period.Start - MinimumGap, e.Period.End + MinimumGap))
            .ToList();

        var free = AllenIntervalRelations.Subtract(window, blocked);
        return free.Where(slot => slot.Duration >= minDuration).ToList();
    }

    public bool HasAnyConflict(string scope, TemporalRange period, string? excludeKey = null)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(period);

        var candidate = new ExclusionEntry(excludeKey ?? "__probe__", scope, period);
        return ValidateInternal(candidate, excludeKey) is not null;
    }

    public void Clear()
    {
        _byScope.Clear();
        _byKey.Clear();
    }

    private static void ValidateEntryFields(ExclusionEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (string.IsNullOrWhiteSpace(entry.Key))
        {
            throw new ArgumentException("Entry key cannot be null or whitespace.", nameof(entry));
        }

        if (string.IsNullOrWhiteSpace(entry.Scope))
        {
            throw new ArgumentException("Entry scope cannot be null or whitespace.", nameof(entry));
        }

        ArgumentNullException.ThrowIfNull(entry.Period);
    }

    private ExclusionViolation? ValidateInternal(ExclusionEntry candidate, string? ignoreKey)
    {
        if (!_byScope.TryGetValue(candidate.Scope, out List<ExclusionEntry>? entries) || entries.Count == 0)
        {
            return null;
        }

        var conflicts = new List<ExclusionEntry>();
        foreach (ExclusionEntry existing in entries)
        {
            if (ignoreKey is not null && string.Equals(existing.Key, ignoreKey, StringComparison.Ordinal))
            {
                continue;
            }

            if (existing.Period.Start >= candidate.Period.End + MinimumGap)
            {
                break;
            }

            if (ConflictsWith(candidate.Period, existing.Period))
            {
                conflicts.Add(existing);
            }
        }

        if (conflicts.Count == 0)
        {
            return null;
        }

        string conflictKeys = string.Join(", ", conflicts.Select(c => c.Key));
        string reason = MinimumGap > 0
            ? $"Range {candidate.Period} in scope '{candidate.Scope}' violates overlap/gap exclusion (min gap {MinimumGap}) with: {conflictKeys}."
            : $"Range {candidate.Period} in scope '{candidate.Scope}' overlaps with: {conflictKeys}.";

        return new ExclusionViolation(candidate, conflicts, reason);
    }

    private bool ConflictsWith(TemporalRange a, TemporalRange b)
    {
        long expandedStart = a.Start - MinimumGap;
        long expandedEnd = a.End + MinimumGap;
        return expandedStart < b.End && expandedEnd > b.Start;
    }

    private void InsertSorted(ExclusionEntry entry)
    {
        if (!_byScope.TryGetValue(entry.Scope, out List<ExclusionEntry>? entries))
        {
            entries = new List<ExclusionEntry>();
            _byScope[entry.Scope] = entries;
        }

        int index = 0;
        while (index < entries.Count && entries[index].Period.Start <= entry.Period.Start)
        {
            index++;
        }

        entries.Insert(index, entry);
    }

    private void RemoveFromScope(ExclusionEntry entry)
    {
        if (!_byScope.TryGetValue(entry.Scope, out List<ExclusionEntry>? entries))
        {
            return;
        }

        entries.RemoveAll(e => string.Equals(e.Key, entry.Key, StringComparison.Ordinal));
        if (entries.Count == 0)
        {
            _byScope.Remove(entry.Scope);
        }
    }
}
