using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Strata.Core.Sql.Prepared;

public sealed record PreparedStatementEntry(
    string Name,
    string NormalizedSql,
    string RawSql,
    IReadOnlyList<string> ParameterNames,
    int ParameterCount,
    DateTimeOffset CompiledAtUtc,
    DateTimeOffset LastExecutedAtUtc,
    long ExecutionCount,
    long SchemaVersion);

public sealed record PreparedCacheStats(
    int Count,
    int Capacity,
    long Hits,
    long Misses,
    long Evictions,
    long Invalidations);

public sealed class PreparedStatementCache
{
    private readonly object _sync = new();
    private readonly int _capacity;
    private readonly Dictionary<string, LinkedListNode<CacheEntry>> _entries;
    private readonly LinkedList<CacheEntry> _lruOrder;
    private long _hits;
    private long _misses;
    private long _evictions;
    private long _invalidations;

    private sealed class CacheEntry
    {
        public required PreparedStatementEntry Statement { get; set; }
    }

    public PreparedStatementCache(int capacity = 256)
    {
        if (capacity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), "Cache capacity must be positive.");
        }

        _capacity = capacity;
        _entries = new Dictionary<string, LinkedListNode<CacheEntry>>(StringComparer.OrdinalIgnoreCase);
        _lruOrder = new LinkedList<CacheEntry>();
    }

    public int Capacity => _capacity;

    public int Count
    {
        get
        {
            lock (_sync)
            {
                return _entries.Count;
            }
        }
    }

    public PreparedStatementEntry Prepare(
        string name,
        string sql,
        IReadOnlyList<string>? parameterNames = null,
        long schemaVersion = 1)
    {
        ValidateNameAndSql(name, sql);
        if (schemaVersion < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(schemaVersion), "Schema version cannot be negative.");
        }

        lock (_sync)
        {
            if (_entries.ContainsKey(name))
            {
                throw new InvalidOperationException($"Prepared statement '{name}' already exists.");
            }

            return InsertInternal(name, sql, parameterNames, schemaVersion);
        }
    }

    public PreparedStatementEntry PrepareOrReplace(
        string name,
        string sql,
        IReadOnlyList<string>? parameterNames = null,
        long schemaVersion = 1)
    {
        ValidateNameAndSql(name, sql);
        if (schemaVersion < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(schemaVersion), "Schema version cannot be negative.");
        }

        lock (_sync)
        {
            if (_entries.TryGetValue(name, out LinkedListNode<CacheEntry>? existing))
            {
                _lruOrder.Remove(existing);
                _entries.Remove(name);
            }

            return InsertInternal(name, sql, parameterNames, schemaVersion);
        }
    }

    public PreparedStatementEntry Get(string name)
    {
        if (TryGet(name, out PreparedStatementEntry? entry) && entry is not null)
        {
            return entry;
        }

        throw new KeyNotFoundException($"Prepared statement '{name}' was not found.");
    }

    public bool TryGet(string name, out PreparedStatementEntry? entry)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            entry = null;
            return false;
        }

        lock (_sync)
        {
            if (_entries.TryGetValue(name, out LinkedListNode<CacheEntry>? node))
            {
                _hits++;
                _lruOrder.Remove(node);
                _lruOrder.AddFirst(node);
                entry = node.Value.Statement;
                return true;
            }

            _misses++;
            entry = null;
            return false;
        }
    }

    public PreparedStatementEntry RecordExecution(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Statement name cannot be null or empty.", nameof(name));
        }

        lock (_sync)
        {
            if (!_entries.TryGetValue(name, out LinkedListNode<CacheEntry>? node))
            {
                _misses++;
                throw new KeyNotFoundException($"Prepared statement '{name}' was not found.");
            }

            _hits++;
            _lruOrder.Remove(node);
            _lruOrder.AddFirst(node);
            PreparedStatementEntry updated = node.Value.Statement with
            {
                LastExecutedAtUtc = DateTimeOffset.UtcNow,
                ExecutionCount = node.Value.Statement.ExecutionCount + 1
            };
            node.Value.Statement = updated;
            return updated;
        }
    }

    public bool Deallocate(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        lock (_sync)
        {
            if (!_entries.TryGetValue(name, out LinkedListNode<CacheEntry>? node))
            {
                return false;
            }

            _lruOrder.Remove(node);
            _entries.Remove(name);
            return true;
        }
    }

    public int DeallocateAll()
    {
        lock (_sync)
        {
            int removed = _entries.Count;
            _entries.Clear();
            _lruOrder.Clear();
            _invalidations += removed;
            return removed;
        }
    }

    public int InvalidateBySchemaVersion(long minimumValidVersion)
    {
        lock (_sync)
        {
            List<string> toRemove = new();
            foreach (KeyValuePair<string, LinkedListNode<CacheEntry>> pair in _entries)
            {
                if (pair.Value.Value.Statement.SchemaVersion < minimumValidVersion)
                {
                    toRemove.Add(pair.Key);
                }
            }

            foreach (string key in toRemove)
            {
                LinkedListNode<CacheEntry> node = _entries[key];
                _lruOrder.Remove(node);
                _entries.Remove(key);
                _invalidations++;
            }

            return toRemove.Count;
        }
    }

    public IReadOnlyList<string> ListNames()
    {
        lock (_sync)
        {
            return _lruOrder.Select(item => item.Statement.Name).ToArray();
        }
    }

    public PreparedStatementEntry? FindByNormalizedSql(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            return null;
        }

        string target = NormalizeSql(sql);
        lock (_sync)
        {
            foreach (CacheEntry item in _lruOrder)
            {
                if (string.Equals(item.Statement.NormalizedSql, target, StringComparison.OrdinalIgnoreCase))
                {
                    return item.Statement;
                }
            }

            return null;
        }
    }

    public PreparedCacheStats GetStats()
    {
        lock (_sync)
        {
            return new PreparedCacheStats(_entries.Count, _capacity, _hits, _misses, _evictions, _invalidations);
        }
    }

    public static string NormalizeSql(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            return string.Empty;
        }

        StringBuilder sb = new(sql.Length);
        bool inSingle = false;
        bool inDouble = false;
        bool pendingSpace = false;

        for (int i = 0; i < sql.Length; i++)
        {
            char c = sql[i];
            char next = i + 1 < sql.Length ? sql[i + 1] : '\0';

            if (!inSingle && !inDouble)
            {
                if (c == '-' && next == '-')
                {
                    while (i < sql.Length && sql[i] != '\n')
                    {
                        i++;
                    }
                    pendingSpace = sb.Length > 0;
                    continue;
                }

                if (c == '/' && next == '*')
                {
                    i += 2;
                    while (i + 1 < sql.Length && !(sql[i] == '*' && sql[i + 1] == '/'))
                    {
                        i++;
                    }
                    i++;
                    pendingSpace = sb.Length > 0;
                    continue;
                }

                if (char.IsWhiteSpace(c))
                {
                    pendingSpace = sb.Length > 0;
                    continue;
                }
            }

            if (pendingSpace)
            {
                sb.Append(' ');
                pendingSpace = false;
            }

            sb.Append(c);
            if (c == '\'' && !inDouble)
            {
                if (inSingle && next == '\'')
                {
                    sb.Append(next);
                    i++;
                }
                else
                {
                    inSingle = !inSingle;
                }
            }
            else if (c == '"' && !inSingle)
            {
                if (inDouble && next == '"')
                {
                    sb.Append(next);
                    i++;
                }
                else
                {
                    inDouble = !inDouble;
                }
            }
        }

        return sb.ToString().Trim().TrimEnd(';').Trim();
    }

    public static IReadOnlyList<string> ExtractParameterPlaceholders(string sql)
    {
        List<string> result = new();
        bool inSingle = false;
        bool inDouble = false;

        for (int i = 0; i < sql.Length; i++)
        {
            char c = sql[i];
            char next = i + 1 < sql.Length ? sql[i + 1] : '\0';

            if (!inSingle && !inDouble)
            {
                if (c == '-' && next == '-')
                {
                    while (i < sql.Length && sql[i] != '\n')
                    {
                        i++;
                    }
                    continue;
                }

                if (c == '/' && next == '*')
                {
                    i += 2;
                    while (i + 1 < sql.Length && !(sql[i] == '*' && sql[i + 1] == '/'))
                    {
                        i++;
                    }
                    i++;
                    continue;
                }

                if (c == '?')
                {
                    result.Add("?");
                    continue;
                }

                if ((c == '@' || c == ':') && (char.IsLetter(next) || next == '_'))
                {
                    int start = i;
                    i++;
                    while (i < sql.Length && (char.IsLetterOrDigit(sql[i]) || sql[i] == '_'))
                    {
                        i++;
                    }
                    result.Add(sql[start..i]);
                    i--;
                    continue;
                }

                if (c == '$' && char.IsDigit(next))
                {
                    int start = i;
                    i++;
                    while (i < sql.Length && char.IsDigit(sql[i]))
                    {
                        i++;
                    }
                    result.Add(sql[start..i]);
                    i--;
                    continue;
                }
            }

            if (c == '\'' && !inDouble)
            {
                if (inSingle && next == '\'')
                {
                    i++;
                }
                else
                {
                    inSingle = !inSingle;
                }
            }
            else if (c == '"' && !inSingle)
            {
                if (inDouble && next == '"')
                {
                    i++;
                }
                else
                {
                    inDouble = !inDouble;
                }
            }
        }

        return result;
    }

    private PreparedStatementEntry InsertInternal(
        string name,
        string sql,
        IReadOnlyList<string>? parameterNames,
        long schemaVersion)
    {
        if (_entries.Count >= _capacity && _lruOrder.Last is not null)
        {
            LinkedListNode<CacheEntry> victim = _lruOrder.Last;
            _lruOrder.RemoveLast();
            _entries.Remove(victim.Value.Statement.Name);
            _evictions++;
        }

        string normalized = NormalizeSql(sql);
        IReadOnlyList<string> detected = parameterNames is { Count: > 0 }
            ? parameterNames.ToArray()
            : ExtractParameterPlaceholders(normalized);

        DateTimeOffset now = DateTimeOffset.UtcNow;
        PreparedStatementEntry entry = new(
            name.Trim(),
            normalized,
            sql,
            detected,
            detected.Count,
            now,
            now,
            0,
            schemaVersion);

        LinkedListNode<CacheEntry> node = new(new CacheEntry { Statement = entry });
        _lruOrder.AddFirst(node);
        _entries[entry.Name] = node;
        return entry;
    }

    private static void ValidateNameAndSql(string name, string sql)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Prepared statement name cannot be null or empty.", nameof(name));
        }

        if (string.IsNullOrWhiteSpace(sql))
        {
            throw new ArgumentException("SQL text cannot be null or empty.", nameof(sql));
        }
    }
}
