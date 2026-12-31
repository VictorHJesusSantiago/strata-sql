using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Strata.Core.Programmability.Udf;

public readonly record struct MemoizerStats(
    long Hits,
    long Misses,
    long Evictions,
    long Expirations,
    int CurrentEntries,
    int MaxEntries)
{
    public double HitRatio
    {
        get
        {
            long total = Hits + Misses;
            return total == 0 ? 0.0 : (double)Hits / total;
        }
    }
}

public sealed class DeterministicResultMemoizer
{
    private readonly object _gate = new();
    private readonly int _maxEntries;
    private readonly TimeSpan? _defaultTtl;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Dictionary<string, LinkedListNode<CacheRecord>> _map = new(StringComparer.Ordinal);
    private readonly LinkedList<CacheRecord> _lru = new();

    private long _hits;
    private long _misses;
    private long _evictions;
    private long _expirations;

    private sealed class CacheRecord
    {
        public required string CompositeKey { get; init; }
        public required string FunctionKey { get; init; }
        public required object? Value { get; init; }
        public required DateTimeOffset? ExpiresAtUtc { get; init; }
    }

    public DeterministicResultMemoizer(
        int maxEntries = 1024,
        TimeSpan? defaultTtl = null,
        Func<DateTimeOffset>? clock = null)
    {
        if (maxEntries <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxEntries), "Maximum entries must be positive.");
        }

        if (defaultTtl.HasValue && defaultTtl.Value <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(defaultTtl), "TTL must be positive when specified.");
        }

        _maxEntries = maxEntries;
        _defaultTtl = defaultTtl;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _map.Count;
            }
        }
    }

    public bool TryGet(string functionKey, IReadOnlyList<object?> arguments, out object? value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(functionKey);
        ArgumentNullException.ThrowIfNull(arguments);

        string compositeKey = BuildCompositeKey(functionKey, arguments);
        DateTimeOffset now = _clock();

        lock (_gate)
        {
            if (!_map.TryGetValue(compositeKey, out LinkedListNode<CacheRecord>? node))
            {
                _misses++;
                value = null;
                return false;
            }

            if (IsExpired(node.Value, now))
            {
                RemoveNode(node);
                _expirations++;
                _misses++;
                value = null;
                return false;
            }

            _lru.Remove(node);
            _lru.AddFirst(node);
            _hits++;
            value = node.Value.Value;
            return true;
        }
    }

    public object? GetOrAdd(
        string functionKey,
        IReadOnlyList<object?> arguments,
        bool isDeterministic,
        Func<object?> compute,
        TimeSpan? ttl = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(functionKey);
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(compute);

        if (ttl.HasValue && ttl.Value <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(ttl), "TTL must be positive when specified.");
        }

        if (!isDeterministic)
        {
            lock (_gate)
            {
                _misses++;
            }
            return compute();
        }

        string compositeKey = BuildCompositeKey(functionKey, arguments);
        DateTimeOffset now = _clock();

        lock (_gate)
        {
            if (_map.TryGetValue(compositeKey, out LinkedListNode<CacheRecord>? existing))
            {
                if (!IsExpired(existing.Value, now))
                {
                    _lru.Remove(existing);
                    _lru.AddFirst(existing);
                    _hits++;
                    return existing.Value.Value;
                }

                RemoveNode(existing);
                _expirations++;
            }

            _misses++;
        }

        object? computed = compute();
        TimeSpan? effectiveTtl = ttl ?? _defaultTtl;
        DateTimeOffset? expiresAt = effectiveTtl.HasValue ? _clock().Add(effectiveTtl.Value) : null;

        lock (_gate)
        {
            if (_map.TryGetValue(compositeKey, out LinkedListNode<CacheRecord>? raced))
            {
                RemoveNode(raced);
            }

            while (_map.Count >= _maxEntries && _lru.Last is not null)
            {
                RemoveNode(_lru.Last);
                _evictions++;
            }

            var record = new CacheRecord
            {
                CompositeKey = compositeKey,
                FunctionKey = functionKey.Trim().ToUpperInvariant(),
                Value = computed,
                ExpiresAtUtc = expiresAt
            };

            LinkedListNode<CacheRecord> newNode = _lru.AddFirst(record);
            _map[compositeKey] = newNode;
        }

        return computed;
    }

    public int InvalidateFunction(string functionKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(functionKey);
        string normalized = functionKey.Trim().ToUpperInvariant();
        int removed = 0;

        lock (_gate)
        {
            LinkedListNode<CacheRecord>? current = _lru.First;
            while (current is not null)
            {
                LinkedListNode<CacheRecord>? next = current.Next;
                if (string.Equals(current.Value.FunctionKey, normalized, StringComparison.Ordinal))
                {
                    RemoveNode(current);
                    removed++;
                }
                current = next;
            }
        }

        return removed;
    }

    public void Clear()
    {
        lock (_gate)
        {
            _map.Clear();
            _lru.Clear();
        }
    }

    public MemoizerStats GetStats()
    {
        lock (_gate)
        {
            return new MemoizerStats(_hits, _misses, _evictions, _expirations, _map.Count, _maxEntries);
        }
    }

    public static string BuildCompositeKey(string functionKey, IReadOnlyList<object?> arguments)
    {
        var sb = new StringBuilder();
        string normalizedFn = functionKey.Trim().ToUpperInvariant();
        AppendLengthPrefixed(sb, "FN", normalizedFn);
        sb.Append(';').Append(arguments.Count).Append(';');

        for (int i = 0; i < arguments.Count; i++)
        {
            object? arg = arguments[i];
            switch (arg)
            {
                case null:
                    AppendLengthPrefixed(sb, "N", string.Empty);
                    break;
                case bool b:
                    AppendLengthPrefixed(sb, "B", b ? "1" : "0");
                    break;
                case int iv:
                    AppendLengthPrefixed(sb, "I32", iv.ToString(CultureInfo.InvariantCulture));
                    break;
                case long lv:
                    AppendLengthPrefixed(sb, "I64", lv.ToString(CultureInfo.InvariantCulture));
                    break;
                case decimal mv:
                    AppendLengthPrefixed(sb, "DEC", mv.ToString(CultureInfo.InvariantCulture));
                    break;
                case double dv:
                    long bits = double.IsNaN(dv) ? BitConverter.DoubleToInt64Bits(double.NaN) : BitConverter.DoubleToInt64Bits(dv);
                    AppendLengthPrefixed(sb, "F64", bits.ToString("X16", CultureInfo.InvariantCulture));
                    break;
                case float fv:
                    int fbits = float.IsNaN(fv) ? BitConverter.SingleToInt32Bits(float.NaN) : BitConverter.SingleToInt32Bits(fv);
                    AppendLengthPrefixed(sb, "F32", fbits.ToString("X8", CultureInfo.InvariantCulture));
                    break;
                case string sv:
                    AppendLengthPrefixed(sb, "STR", sv);
                    break;
                default:
                    AppendLengthPrefixed(sb, arg.GetType().Name, Convert.ToString(arg, CultureInfo.InvariantCulture) ?? string.Empty);
                    break;
            }
            sb.Append('|');
        }

        return sb.ToString();
    }

    private static void AppendLengthPrefixed(StringBuilder sb, string tag, string payload)
    {
        sb.Append(tag).Append(':').Append(payload.Length).Append(':').Append(payload);
    }

    private static bool IsExpired(CacheRecord record, DateTimeOffset now) =>
        record.ExpiresAtUtc.HasValue && now >= record.ExpiresAtUtc.Value;

    private void RemoveNode(LinkedListNode<CacheRecord> node)
    {
        _lru.Remove(node);
        _map.Remove(node.Value.CompositeKey);
    }
}
