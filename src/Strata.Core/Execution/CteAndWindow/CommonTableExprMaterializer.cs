using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Execution.CteAndWindow;

public sealed record CteDefinition(
    string Name,
    IReadOnlyList<string> Columns,
    IReadOnlyList<string> Dependencies,
    Func<CommonTableExprMaterializer, IReadOnlyList<object?[]>> Materialize,
    bool ForceMaterialize = true,
    bool IsRecursive = false);

public sealed class MaterializedCte
{
    public MaterializedCte(
        string name,
        IReadOnlyList<string> columns,
        IReadOnlyList<object?[]> rows,
        long estimatedBytes,
        bool spilledToDisk)
    {
        Name = name;
        Columns = columns.ToArray();
        Rows = rows.Select(static r => (object?[])r.Clone()).ToArray();
        EstimatedBytes = estimatedBytes;
        SpilledToDisk = spilledToDisk;
        MaterializedAtUtc = DateTimeOffset.UtcNow;
    }

    public string Name { get; }
    public IReadOnlyList<string> Columns { get; }
    public IReadOnlyList<object?[]> Rows { get; }
    public long EstimatedBytes { get; }
    public bool SpilledToDisk { get; }
    public DateTimeOffset MaterializedAtUtc { get; }
    public int ReadCount { get; internal set; }
}

public sealed class CommonTableExprMaterializer
{
    private readonly Dictionary<string, CteDefinition> _definitions =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, MaterializedCte> _materialized =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly long _memoryBudgetBytes;
    private long _totalEstimatedBytes;

    public CommonTableExprMaterializer(long memoryBudgetBytes = 64L * 1024L * 1024L)
    {
        if (memoryBudgetBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(memoryBudgetBytes),
                "Memory budget must be positive.");
        }

        _memoryBudgetBytes = memoryBudgetBytes;
    }

    public long MemoryBudgetBytes => _memoryBudgetBytes;
    public long TotalEstimatedBytes => _totalEstimatedBytes;
    public int RegisteredCount => _definitions.Count;
    public int MaterializedCount => _materialized.Count;

    public void RegisterCte(CteDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (string.IsNullOrWhiteSpace(definition.Name))
        {
            throw new ArgumentException("CTE name must not be empty.", nameof(definition));
        }

        if (definition.Columns.Count == 0)
        {
            throw new ArgumentException(
                $"CTE '{definition.Name}' must declare at least one column.",
                nameof(definition));
        }

        if (_definitions.ContainsKey(definition.Name))
        {
            throw new InvalidOperationException($"CTE '{definition.Name}' is already registered.");
        }

        _definitions[definition.Name] = definition;
    }

    public IReadOnlyList<string> GetExecutionOrder()
    {
        var inDegree = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var dependents = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var def in _definitions.Values)
        {
            inDegree[def.Name] = 0;
            dependents[def.Name] = new List<string>();
        }

        foreach (var def in _definitions.Values)
        {
            var uniqueDeps = new HashSet<string>(def.Dependencies, StringComparer.OrdinalIgnoreCase);
            foreach (var dep in uniqueDeps)
            {
                if (def.IsRecursive && string.Equals(dep, def.Name, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!_definitions.ContainsKey(dep))
                {
                    throw new InvalidOperationException(
                        $"CTE '{def.Name}' depends on unknown CTE '{dep}'.");
                }

                dependents[dep].Add(def.Name);
                inDegree[def.Name] = inDegree[def.Name] + 1;
            }
        }

        var queue = new Queue<string>(
            inDegree.Where(static kv => kv.Value == 0)
                    .OrderBy(static kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                    .Select(static kv => kv.Key));

        var order = new List<string>(_definitions.Count);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            order.Add(current);
            foreach (var next in dependents[current])
            {
                inDegree[next] = inDegree[next] - 1;
                if (inDegree[next] == 0)
                {
                    queue.Enqueue(next);
                }
            }
        }

        if (order.Count != _definitions.Count)
        {
            var remaining = inDegree.Where(static kv => kv.Value > 0).Select(static kv => kv.Key);
            throw new InvalidOperationException(
                $"Circular CTE dependency detected involving: {string.Join(", ", remaining)}.");
        }

        return order;
    }

    public void MaterializeAll()
    {
        var order = GetExecutionOrder();
        foreach (var name in order)
        {
            Materialize(name);
        }
    }

    public MaterializedCte Materialize(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("CTE name must not be empty.", nameof(name));
        }

        if (_materialized.TryGetValue(name, out var cached))
        {
            return cached;
        }

        if (!_definitions.TryGetValue(name, out var def))
        {
            throw new KeyNotFoundException($"CTE '{name}' is not registered.");
        }

        foreach (var dep in def.Dependencies)
        {
            if (def.IsRecursive && string.Equals(dep, def.Name, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!_materialized.ContainsKey(dep))
            {
                Materialize(dep);
            }
        }

        var rows = def.Materialize(this) ?? Array.Empty<object?[]>();
        ValidateColumns(def, rows);

        long estimatedBytes = 0;
        for (var i = 0; i < rows.Count; i++)
        {
            estimatedBytes += EstimateRowBytes(rows[i]);
        }

        bool spilled = (_totalEstimatedBytes + estimatedBytes) > _memoryBudgetBytes;
        var entry = new MaterializedCte(def.Name, def.Columns, rows, estimatedBytes, spilled);
        _materialized[def.Name] = entry;
        _totalEstimatedBytes += estimatedBytes;
        return entry;
    }

    public bool TryGetCte(string name, out MaterializedCte? cte)
    {
        return _materialized.TryGetValue(name, out cte);
    }

    public IReadOnlyList<object?[]> ReadRows(string name)
    {
        var entry = Materialize(name);
        entry.ReadCount += 1;
        return entry.Rows.Select(static r => (object?[])r.Clone()).ToArray();
    }

    public bool Evict(string name)
    {
        if (!_materialized.TryGetValue(name, out var existing))
        {
            return false;
        }

        _totalEstimatedBytes = Math.Max(0, _totalEstimatedBytes - existing.EstimatedBytes);
        return _materialized.Remove(name);
    }

    public void Reset()
    {
        _materialized.Clear();
        _totalEstimatedBytes = 0;
    }

    public static void ValidateColumns(CteDefinition definition, IReadOnlyList<object?[]> rows)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(rows);
        var expected = definition.Columns.Count;
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i] ?? throw new InvalidOperationException(
                $"CTE '{definition.Name}' returned a null row at index {i}.");
            if (row.Length != expected)
            {
                throw new InvalidOperationException(
                    $"CTE '{definition.Name}' expects {expected} column(s), but row {i} has {row.Length}.");
            }
        }
    }

    public static long EstimateRowBytes(object?[] row)
    {
        ArgumentNullException.ThrowIfNull(row);
        long bytes = 24 + (row.Length * 8L);
        for (var i = 0; i < row.Length; i++)
        {
            bytes += row[i] switch
            {
                null => 0,
                string s => 24 + (s.Length * 2L),
                byte[] b => 24 + b.LongLength,
                decimal => 16,
                double or long or DateTime or DateTimeOffset => 8,
                int or float => 4,
                bool => 1,
                _ => 32
            };
        }

        return bytes;
    }
}
