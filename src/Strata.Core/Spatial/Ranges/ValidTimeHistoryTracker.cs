using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Spatial.Ranges;

public sealed record ValidTimeVersion<T>(
    string EntityId,
    TemporalRange Period,
    T Payload,
    int VersionNumber);

public sealed class ValidTimeHistoryTracker<T>
{
    private readonly Dictionary<string, List<ValidTimeVersion<T>>> _histories = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _nextVersionByEntity = new(StringComparer.Ordinal);

    public int EntityCount => _histories.Count;

    public ValidTimeVersion<T> Insert(string entityId, TemporalRange period, T payload)
    {
        ValidateEntityAndPeriod(entityId, period);
        List<ValidTimeVersion<T>> history = GetOrCreateHistory(entityId);

        foreach (ValidTimeVersion<T> existing in history)
        {
            if (existing.Period.Overlaps(period))
            {
                throw new InvalidOperationException(
                    $"Entity '{entityId}' already has a valid-time version overlapping {period} (version {existing.VersionNumber}: {existing.Period}).");
            }
        }

        var version = new ValidTimeVersion<T>(entityId, period, payload, AllocateVersion(entityId));
        InsertSorted(history, version);
        return version;
    }

    public ValidTimeVersion<T> Upsert(string entityId, TemporalRange period, T payload)
    {
        ValidateEntityAndPeriod(entityId, period);
        List<ValidTimeVersion<T>> history = GetOrCreateHistory(entityId);

        var updated = new List<ValidTimeVersion<T>>(history.Count + 2);
        foreach (ValidTimeVersion<T> existing in history)
        {
            if (!existing.Period.Overlaps(period))
            {
                updated.Add(existing);
                continue;
            }

            if (existing.Period.Start < period.Start)
            {
                var leftRange = new TemporalRange(existing.Period.Start, period.Start);
                updated.Add(existing with { Period = leftRange });
            }

            if (existing.Period.End > period.End)
            {
                var rightRange = new TemporalRange(period.End, existing.Period.End);
                updated.Add(existing with { Period = rightRange });
            }
        }

        var inserted = new ValidTimeVersion<T>(entityId, period, payload, AllocateVersion(entityId));
        InsertSorted(updated, inserted);
        _histories[entityId] = updated;
        return inserted;
    }

    public int DeletePortion(string entityId, TemporalRange period)
    {
        ValidateEntityAndPeriod(entityId, period);
        if (!_histories.TryGetValue(entityId, out List<ValidTimeVersion<T>>? history))
        {
            return 0;
        }

        int affected = 0;
        var remaining = new List<ValidTimeVersion<T>>(history.Count);
        foreach (ValidTimeVersion<T> existing in history)
        {
            if (!existing.Period.Overlaps(period))
            {
                remaining.Add(existing);
                continue;
            }

            affected++;
            if (existing.Period.Start < period.Start)
            {
                remaining.Add(existing with { Period = new TemporalRange(existing.Period.Start, period.Start) });
            }

            if (existing.Period.End > period.End)
            {
                remaining.Add(existing with { Period = new TemporalRange(period.End, existing.Period.End) });
            }
        }

        if (remaining.Count == 0)
        {
            _histories.Remove(entityId);
        }
        else
        {
            _histories[entityId] = remaining;
        }

        return affected;
    }

    public ValidTimeVersion<T>? GetAt(string entityId, long validTime)
    {
        ArgumentNullException.ThrowIfNull(entityId);
        if (!_histories.TryGetValue(entityId, out List<ValidTimeVersion<T>>? history))
        {
            return null;
        }

        int low = 0;
        int high = history.Count - 1;
        while (low <= high)
        {
            int mid = low + ((high - low) / 2);
            ValidTimeVersion<T> candidate = history[mid];
            if (candidate.Period.Contains(validTime))
            {
                return candidate;
            }

            if (validTime < candidate.Period.Start)
            {
                high = mid - 1;
            }
            else
            {
                low = mid + 1;
            }
        }

        return null;
    }

    public IReadOnlyList<ValidTimeVersion<T>> GetAllAt(long validTime)
    {
        var results = new List<ValidTimeVersion<T>>();
        foreach (string entityId in _histories.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            ValidTimeVersion<T>? active = GetAt(entityId, validTime);
            if (active is not null)
            {
                results.Add(active);
            }
        }

        return results;
    }

    public IReadOnlyList<ValidTimeVersion<T>> GetOverlapping(string entityId, TemporalRange window)
    {
        ValidateEntityAndPeriod(entityId, window);
        if (!_histories.TryGetValue(entityId, out List<ValidTimeVersion<T>>? history))
        {
            return Array.Empty<ValidTimeVersion<T>>();
        }

        return history.Where(v => v.Period.Overlaps(window)).ToList();
    }

    public IReadOnlyList<ValidTimeVersion<T>> GetHistory(string entityId)
    {
        ArgumentNullException.ThrowIfNull(entityId);
        return _histories.TryGetValue(entityId, out List<ValidTimeVersion<T>>? history)
            ? history.ToList()
            : Array.Empty<ValidTimeVersion<T>>();
    }

    public IReadOnlyList<TemporalRange> GetGaps(string entityId, TemporalRange window)
    {
        ValidateEntityAndPeriod(entityId, window);
        if (!_histories.TryGetValue(entityId, out List<ValidTimeVersion<T>>? history) || history.Count == 0)
        {
            return new[] { window };
        }

        return AllenIntervalRelations.Subtract(window, history.Select(v => v.Period));
    }

    public int Compact(string entityId, IEqualityComparer<T>? comparer = null)
    {
        ArgumentNullException.ThrowIfNull(entityId);
        if (!_histories.TryGetValue(entityId, out List<ValidTimeVersion<T>>? history) || history.Count < 2)
        {
            return 0;
        }

        IEqualityComparer<T> eq = comparer ?? EqualityComparer<T>.Default;
        var compacted = new List<ValidTimeVersion<T>> { history[0] };
        int mergedCount = 0;

        for (int i = 1; i < history.Count; i++)
        {
            ValidTimeVersion<T> last = compacted[^1];
            ValidTimeVersion<T> current = history[i];
            if (last.Period.End == current.Period.Start && eq.Equals(last.Payload, current.Payload))
            {
                compacted[^1] = last with
                {
                    Period = new TemporalRange(last.Period.Start, current.Period.End),
                    VersionNumber = Math.Max(last.VersionNumber, current.VersionNumber)
                };
                mergedCount++;
            }
            else
            {
                compacted.Add(current);
            }
        }

        _histories[entityId] = compacted;
        return mergedCount;
    }

    private static void ValidateEntityAndPeriod(string entityId, TemporalRange period)
    {
        if (string.IsNullOrWhiteSpace(entityId))
        {
            throw new ArgumentException("Entity ID cannot be null or whitespace.", nameof(entityId));
        }

        ArgumentNullException.ThrowIfNull(period);
    }

    private List<ValidTimeVersion<T>> GetOrCreateHistory(string entityId)
    {
        if (!_histories.TryGetValue(entityId, out List<ValidTimeVersion<T>>? history))
        {
            history = new List<ValidTimeVersion<T>>();
            _histories[entityId] = history;
        }

        return history;
    }

    private int AllocateVersion(string entityId)
    {
        int next = _nextVersionByEntity.TryGetValue(entityId, out int current) ? current + 1 : 1;
        _nextVersionByEntity[entityId] = next;
        return next;
    }

    private static void InsertSorted(List<ValidTimeVersion<T>> history, ValidTimeVersion<T> version)
    {
        int index = 0;
        while (index < history.Count && history[index].Period.Start < version.Period.Start)
        {
            index++;
        }

        history.Insert(index, version);
    }
}
