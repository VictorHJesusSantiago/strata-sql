using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Sql.ForeignKeys;

public enum ReferentialAction
{
    NoAction,
    Restrict,
    Cascade,
    SetNull,
    SetDefault
}

public sealed record ForeignKeyEdge(
    string ConstraintName,
    string ChildTable,
    IReadOnlyList<string> ChildColumns,
    string ParentTable,
    IReadOnlyList<string> ParentColumns,
    ReferentialAction OnDelete,
    ReferentialAction OnUpdate);

public sealed record CascadeStep(
    int Depth,
    string ConstraintName,
    string SourceTable,
    string TargetTable,
    ReferentialAction Action,
    IReadOnlyList<string> Path);

public sealed class ForeignKeyCascadeGraph
{
    private readonly Dictionary<string, ForeignKeyEdge> _byName = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<ForeignKeyEdge>> _byParent = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<ForeignKeyEdge>> _byChild = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _tables = new(StringComparer.OrdinalIgnoreCase);

    public int EdgeCount => _byName.Count;

    public void AddForeignKey(ForeignKeyEdge edge)
    {
        ArgumentNullException.ThrowIfNull(edge);

        if (string.IsNullOrWhiteSpace(edge.ConstraintName))
        {
            throw new ArgumentException("Constraint name cannot be null or whitespace.", nameof(edge));
        }

        if (string.IsNullOrWhiteSpace(edge.ChildTable) || string.IsNullOrWhiteSpace(edge.ParentTable))
        {
            throw new ArgumentException("Child and parent table names cannot be null or whitespace.", nameof(edge));
        }

        if (edge.ChildColumns.Count == 0 || edge.ChildColumns.Count != edge.ParentColumns.Count)
        {
            throw new ArgumentException("Foreign key must specify non-empty matching child and parent column lists.", nameof(edge));
        }

        if (_byName.ContainsKey(edge.ConstraintName))
        {
            throw new InvalidOperationException($"Foreign key constraint '{edge.ConstraintName}' already exists.");
        }

        _byName[edge.ConstraintName] = edge;
        _tables.Add(edge.ParentTable);
        _tables.Add(edge.ChildTable);

        GetOrCreateList(_byParent, edge.ParentTable).Add(edge);
        GetOrCreateList(_byChild, edge.ChildTable).Add(edge);
    }

    public bool RemoveForeignKey(string constraintName)
    {
        if (!_byName.Remove(constraintName, out ForeignKeyEdge? edge))
        {
            return false;
        }

        if (_byParent.TryGetValue(edge.ParentTable, out List<ForeignKeyEdge>? parentEdges))
        {
            parentEdges.Remove(edge);
        }

        if (_byChild.TryGetValue(edge.ChildTable, out List<ForeignKeyEdge>? childEdges))
        {
            childEdges.Remove(edge);
        }

        RebuildTableSet();
        return true;
    }

    public IReadOnlyList<ForeignKeyEdge> GetOutgoingFromParent(string parentTable)
    {
        return _byParent.TryGetValue(parentTable, out List<ForeignKeyEdge>? edges)
            ? edges.ToList()
            : Array.Empty<ForeignKeyEdge>();
    }

    public IReadOnlyList<ForeignKeyEdge> GetIncomingToChild(string childTable)
    {
        return _byChild.TryGetValue(childTable, out List<ForeignKeyEdge>? edges)
            ? edges.ToList()
            : Array.Empty<ForeignKeyEdge>();
    }

    public IReadOnlyList<string> GetAllTables()
    {
        return _tables.OrderBy(static t => t, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public bool HasCycle()
    {
        return FindCyclePath().Count > 0;
    }

    public IReadOnlyList<string> FindCyclePath()
    {
        Dictionary<string, int> state = new(StringComparer.OrdinalIgnoreCase);
        List<string> stack = new();

        foreach (string table in GetAllTables())
        {
            if (state.GetValueOrDefault(table) != 0)
            {
                continue;
            }

            List<string>? cycle = DfsCycle(table, state, stack);
            if (cycle is not null)
            {
                return cycle;
            }
        }

        return Array.Empty<string>();
    }

    public IReadOnlyList<string> GetTopologicalInsertOrder()
    {
        Dictionary<string, int> inDegree = new(StringComparer.OrdinalIgnoreCase);
        foreach (string table in _tables)
        {
            inDegree[table] = 0;
        }

        foreach (ForeignKeyEdge edge in _byName.Values)
        {
            inDegree[edge.ChildTable] = inDegree.GetValueOrDefault(edge.ChildTable) + 1;
        }

        Queue<string> queue = new(
            inDegree.Where(static kvp => kvp.Value == 0)
                .Select(static kvp => kvp.Key)
                .OrderBy(static t => t, StringComparer.OrdinalIgnoreCase));

        List<string> result = new(_tables.Count);
        while (queue.Count > 0)
        {
            string current = queue.Dequeue();
            result.Add(current);

            if (!_byParent.TryGetValue(current, out List<ForeignKeyEdge>? outgoing))
            {
                continue;
            }

            foreach (ForeignKeyEdge edge in outgoing)
            {
                int remaining = inDegree[edge.ChildTable] - 1;
                inDegree[edge.ChildTable] = remaining;
                if (remaining == 0)
                {
                    queue.Enqueue(edge.ChildTable);
                }
            }
        }

        if (result.Count != _tables.Count)
        {
            throw new InvalidOperationException("Cannot compute topological order: foreign key graph contains a cycle.");
        }

        return result;
    }

    public IReadOnlyList<string> GetTopologicalDeleteOrder()
    {
        List<string> insertOrder = GetTopologicalInsertOrder().ToList();
        insertOrder.Reverse();
        return insertOrder;
    }

    public IReadOnlyList<CascadeStep> PlanDeleteCascade(string rootTable)
    {
        if (string.IsNullOrWhiteSpace(rootTable))
        {
            throw new ArgumentException("Root table name cannot be null or whitespace.", nameof(rootTable));
        }

        List<CascadeStep> steps = new();
        Queue<(string Table, int Depth, List<string> Path)> queue = new();
        queue.Enqueue((rootTable, 0, new List<string> { rootTable }));

        while (queue.Count > 0)
        {
            (string current, int depth, List<string> path) = queue.Dequeue();
            if (!_byParent.TryGetValue(current, out List<ForeignKeyEdge>? outgoing))
            {
                continue;
            }

            foreach (ForeignKeyEdge edge in outgoing.OrderBy(static e => e.ConstraintName, StringComparer.OrdinalIgnoreCase))
            {
                List<string> nextPath = new(path) { edge.ChildTable };
                steps.Add(new CascadeStep(depth + 1, edge.ConstraintName, current, edge.ChildTable, edge.OnDelete, nextPath));

                if (edge.OnDelete != ReferentialAction.Cascade)
                {
                    continue;
                }

                if (path.Contains(edge.ChildTable, StringComparer.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        $"Cyclic ON DELETE CASCADE detected involving table '{edge.ChildTable}'.");
                }

                queue.Enqueue((edge.ChildTable, depth + 1, nextPath));
            }
        }

        return steps;
    }

    public IReadOnlyList<string> DetectCascadeConflicts(string rootTable)
    {
        IReadOnlyList<CascadeStep> steps = PlanDeleteCascade(rootTable);
        Dictionary<string, HashSet<ReferentialAction>> actionsByTable = new(StringComparer.OrdinalIgnoreCase);

        foreach (CascadeStep step in steps)
        {
            if (!actionsByTable.TryGetValue(step.TargetTable, out HashSet<ReferentialAction>? actions))
            {
                actions = new HashSet<ReferentialAction>();
                actionsByTable[step.TargetTable] = actions;
            }

            actions.Add(step.Action);
        }

        return actionsByTable
            .Where(static kvp => kvp.Value.Count > 1)
            .Select(static kvp =>
            {
                string list = string.Join("/", kvp.Value.OrderBy(static a => a.ToString(), StringComparer.Ordinal));
                return $"Table '{kvp.Key}' has conflicting delete actions from '{list}'.";
            })
            .OrderBy(static msg => msg, StringComparer.Ordinal)
            .ToList();
    }

    private List<string>? DfsCycle(string node, Dictionary<string, int> state, List<string> stack)
    {
        state[node] = 1;
        stack.Add(node);

        if (_byParent.TryGetValue(node, out List<ForeignKeyEdge>? outgoing))
        {
            foreach (ForeignKeyEdge edge in outgoing)
            {
                string next = edge.ChildTable;
                int nextState = state.GetValueOrDefault(next);
                if (nextState == 1)
                {
                    int startIdx = stack.FindIndex(t => string.Equals(t, next, StringComparison.OrdinalIgnoreCase));
                    List<string> cycle = stack.GetRange(startIdx, stack.Count - startIdx);
                    cycle.Add(next);
                    return cycle;
                }

                if (nextState == 0)
                {
                    List<string>? found = DfsCycle(next, state, stack);
                    if (found is not null)
                    {
                        return found;
                    }
                }
            }
        }

        stack.RemoveAt(stack.Count - 1);
        state[node] = 2;
        return null;
    }

    private void RebuildTableSet()
    {
        _tables.Clear();
        foreach (ForeignKeyEdge edge in _byName.Values)
        {
            _tables.Add(edge.ParentTable);
            _tables.Add(edge.ChildTable);
        }
    }

    private static List<ForeignKeyEdge> GetOrCreateList(Dictionary<string, List<ForeignKeyEdge>> map, string key)
    {
        if (!map.TryGetValue(key, out List<ForeignKeyEdge>? list))
        {
            list = new List<ForeignKeyEdge>();
            map[key] = list;
        }

        return list;
    }
}
