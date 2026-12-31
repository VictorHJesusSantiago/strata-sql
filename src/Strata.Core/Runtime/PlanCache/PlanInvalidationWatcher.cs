using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace Strata.Core.Runtime.PlanCache;

public enum InvalidationReason
{
    SchemaChanged,
    IndexChanged,
    StatisticsUpdated,
    ExplicitDrop,
    Manual
}

public sealed record InvalidationEvent(
    string ObjectName,
    InvalidationReason Reason,
    long NewEpoch,
    DateTimeOffset TimestampUtc);

public sealed record InvalidationReport(
    string TriggerObject,
    InvalidationReason Reason,
    IReadOnlyList<string> InvalidatedPlanKeys,
    long ElapsedTicks);

public sealed class PlanInvalidationWatcher
{
    private readonly object _sync = new object();
    private readonly Dictionary<string, long> _objectEpochs = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<string>> _objectToPlans = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<string>> _planToObjects = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
    private readonly List<Action<InvalidationEvent>> _subscribers = new List<Action<InvalidationEvent>>();
    private readonly Queue<InvalidationEvent> _history = new Queue<InvalidationEvent>();
    private readonly int _maxHistorySize;

    public PlanInvalidationWatcher(int maxHistorySize = 256)
    {
        if (maxHistorySize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxHistorySize), "History size must be positive.");
        }

        _maxHistorySize = maxHistorySize;
    }

    public IReadOnlyDictionary<string, long> RegisterPlan(string planKey, IEnumerable<string> dependentObjects)
    {
        if (string.IsNullOrWhiteSpace(planKey))
        {
            throw new ArgumentException("Plan key must not be null or whitespace.", nameof(planKey));
        }

        if (dependentObjects is null)
        {
            throw new ArgumentNullException(nameof(dependentObjects));
        }

        string[] cleaned = dependentObjects
            .Where(static obj => !string.IsNullOrWhiteSpace(obj))
            .Select(static obj => obj.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        Dictionary<string, long> capturedEpochs = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

        lock (_sync)
        {
            UnregisterPlanLocked(planKey);

            HashSet<string> objSet = new HashSet<string>(cleaned, StringComparer.OrdinalIgnoreCase);
            _planToObjects[planKey] = objSet;

            for (int i = 0; i < cleaned.Length; i++)
            {
                string objName = cleaned[i];
                if (!_objectEpochs.TryGetValue(objName, out long epoch))
                {
                    epoch = 1;
                    _objectEpochs[objName] = epoch;
                }

                capturedEpochs[objName] = epoch;

                if (!_objectToPlans.TryGetValue(objName, out HashSet<string>? plans))
                {
                    plans = new HashSet<string>(StringComparer.Ordinal);
                    _objectToPlans[objName] = plans;
                }

                plans.Add(planKey);
            }
        }

        return capturedEpochs;
    }

    public bool UnregisterPlan(string planKey)
    {
        if (string.IsNullOrWhiteSpace(planKey))
        {
            return false;
        }

        lock (_sync)
        {
            return UnregisterPlanLocked(planKey);
        }
    }

    public InvalidationReport NotifyChange(string objectName, InvalidationReason reason)
    {
        if (string.IsNullOrWhiteSpace(objectName))
        {
            throw new ArgumentException("Object name must not be null or whitespace.", nameof(objectName));
        }

        string normalized = objectName.Trim();
        long startTicks = Stopwatch.GetTimestamp();
        List<string> invalidated = new List<string>();
        InvalidationEvent evt;
        Action<InvalidationEvent>[] snapshotSubscribers;

        lock (_sync)
        {
            long newEpoch = _objectEpochs.TryGetValue(normalized, out long current) ? current + 1 : 2;
            _objectEpochs[normalized] = newEpoch;

            if (_objectToPlans.TryGetValue(normalized, out HashSet<string>? affected))
            {
                invalidated.AddRange(affected);
                for (int i = 0; i < invalidated.Count; i++)
                {
                    UnregisterPlanLocked(invalidated[i]);
                }
            }

            evt = new InvalidationEvent(normalized, reason, newEpoch, DateTimeOffset.UtcNow);
            _history.Enqueue(evt);
            while (_history.Count > _maxHistorySize)
            {
                _history.Dequeue();
            }

            snapshotSubscribers = _subscribers.ToArray();
        }

        for (int i = 0; i < snapshotSubscribers.Length; i++)
        {
            snapshotSubscribers[i](evt);
        }

        long elapsedTicks = Stopwatch.GetTimestamp() - startTicks;
        return new InvalidationReport(normalized, reason, invalidated, elapsedTicks);
    }

    public InvalidationReport ApplyInvalidation<TPlan>(
        LruPlanCacheStore<TPlan> cache,
        string objectName,
        InvalidationReason reason)
    {
        if (cache is null)
        {
            throw new ArgumentNullException(nameof(cache));
        }

        InvalidationReport report = NotifyChange(objectName, reason);
        for (int i = 0; i < report.InvalidatedPlanKeys.Count; i++)
        {
            cache.Remove(report.InvalidatedPlanKeys[i]);
        }

        return report;
    }

    public bool IsStale(IReadOnlyDictionary<string, long> capturedEpochs)
    {
        if (capturedEpochs is null)
        {
            throw new ArgumentNullException(nameof(capturedEpochs));
        }

        lock (_sync)
        {
            foreach (KeyValuePair<string, long> pair in capturedEpochs)
            {
                if (_objectEpochs.TryGetValue(pair.Key, out long currentEpoch) && currentEpoch > pair.Value)
                {
                    return true;
                }
            }

            return false;
        }
    }

    public long GetCurrentEpoch(string objectName)
    {
        if (string.IsNullOrWhiteSpace(objectName))
        {
            return 0;
        }

        lock (_sync)
        {
            return _objectEpochs.TryGetValue(objectName.Trim(), out long epoch) ? epoch : 0;
        }
    }

    public IReadOnlyList<string> GetDependentPlans(string objectName)
    {
        if (string.IsNullOrWhiteSpace(objectName))
        {
            return Array.Empty<string>();
        }

        lock (_sync)
        {
            return _objectToPlans.TryGetValue(objectName.Trim(), out HashSet<string>? plans)
                ? plans.ToList()
                : Array.Empty<string>();
        }
    }

    public IReadOnlyList<InvalidationEvent> GetRecentEvents(int maxCount = 50)
    {
        if (maxCount <= 0)
        {
            return Array.Empty<InvalidationEvent>();
        }

        lock (_sync)
        {
            return _history.Reverse().Take(maxCount).ToList();
        }
    }

    public void Subscribe(Action<InvalidationEvent> handler)
    {
        if (handler is null)
        {
            throw new ArgumentNullException(nameof(handler));
        }

        lock (_sync)
        {
            if (!_subscribers.Contains(handler))
            {
                _subscribers.Add(handler);
            }
        }
    }

    public bool Unsubscribe(Action<InvalidationEvent> handler)
    {
        if (handler is null)
        {
            return false;
        }

        lock (_sync)
        {
            return _subscribers.Remove(handler);
        }
    }

    private bool UnregisterPlanLocked(string planKey)
    {
        if (!_planToObjects.TryGetValue(planKey, out HashSet<string>? objects))
        {
            return false;
        }

        foreach (string objName in objects)
        {
            if (_objectToPlans.TryGetValue(objName, out HashSet<string>? plans))
            {
                plans.Remove(planKey);
                if (plans.Count == 0)
                {
                    _objectToPlans.Remove(objName);
                }
            }
        }

        _planToObjects.Remove(planKey);
        return true;
    }
}
