using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Text.Json.Serialization;
using Strata.Core.Storage;

namespace Strata.Core.Catalog.MaterializedViews;

public enum CatalogObjectKind
{
    Table = 1,
    View = 2,
    MaterializedView = 3,
    Index = 4,
    Sequence = 5,
    Partition = 6
}

public sealed record CatalogObjectId(
    string SchemaName,
    string ObjectName,
    CatalogObjectKind Kind)
{
    [JsonIgnore]
    public string QualifiedName => $"{SchemaName}.{ObjectName}";
}

public sealed record DependencyEdge(
    CatalogObjectId Dependent,
    CatalogObjectId Referenced,
    bool IsHardDependency = true);

/// <summary>
/// Resolve dependências direcionadas entre objetos do catálogo (tabelas, views e views materializadas),
/// garantindo detecção de ciclos, ordenação topológica e fechamentos transitivos.
/// </summary>
public sealed class DependencyGraphResolver
{
    private readonly Dictionary<string, CatalogObjectId> _objects = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Dictionary<string, bool>> _dependencies = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<string>> _dependents = new(StringComparer.OrdinalIgnoreCase);

    public int ObjectCount => _objects.Count;
    public int EdgeCount => _dependencies.Values.Sum(map => map.Count);

    public static string NormalizeKey(string schemaName, string objectName)
    {
        string schema = ValidatePart(schemaName, nameof(schemaName));
        string name = ValidatePart(objectName, nameof(objectName));
        return $"{schema}.{name}";
    }

    public void RegisterObject(CatalogObjectId id)
    {
        ArgumentNullException.ThrowIfNull(id);
        string key = NormalizeKey(id.SchemaName, id.ObjectName);
        if (_objects.TryGetValue(key, out CatalogObjectId? existing))
        {
            if (existing.Kind != id.Kind)
            {
                throw new StrataStorageException("ST2101", $"Objeto '{key}' já registrado como {existing.Kind}, incompatível com {id.Kind}.");
            }
            return;
        }

        _objects[key] = new CatalogObjectId(id.SchemaName.Trim(), id.ObjectName.Trim(), id.Kind);
        _dependencies[key] = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        _dependents[key] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    public bool ContainsObject(string schemaName, string objectName)
    {
        string key = NormalizeKey(schemaName, objectName);
        return _objects.ContainsKey(key);
    }

    public bool TryGetObject(string schemaName, string objectName, [NotNullWhen(true)] out CatalogObjectId? id)
    {
        string key = NormalizeKey(schemaName, objectName);
        return _objects.TryGetValue(key, out id);
    }

    public void RemoveObject(string schemaName, string objectName)
    {
        string key = NormalizeKey(schemaName, objectName);
        if (!_objects.ContainsKey(key))
        {
            throw new StrataStorageException("ST2102", $"Objeto '{key}' não encontrado no grafo de dependências.");
        }

        foreach (string upstream in _dependencies[key].Keys.ToList())
        {
            if (_dependents.TryGetValue(upstream, out HashSet<string>? set))
            {
                set.Remove(key);
            }
        }
        foreach (string downstream in _dependents[key].ToList())
        {
            if (_dependencies.TryGetValue(downstream, out Dictionary<string, bool>? map))
            {
                map.Remove(key);
            }
        }
        _dependencies.Remove(key);
        _dependents.Remove(key);
        _objects.Remove(key);
    }

    public void AddDependency(
        string dependentSchema,
        string dependentName,
        string referencedSchema,
        string referencedName,
        bool isHardDependency = true)
    {
        string depKey = NormalizeKey(dependentSchema, dependentName);
        string refKey = NormalizeKey(referencedSchema, referencedName);
        EnsureRegistered(depKey);
        EnsureRegistered(refKey);

        if (string.Equals(depKey, refKey, StringComparison.OrdinalIgnoreCase))
        {
            throw new StrataStorageException("ST2103", $"Dependência circular detectada: '{depKey}' não pode depender de si mesmo.");
        }
        if (IsReachableUpstream(refKey, depKey))
        {
            throw new StrataStorageException("ST2103", $"Dependência '{depKey}' -> '{refKey}' introduziria ciclo no grafo.");
        }

        _dependencies[depKey][refKey] = isHardDependency;
        _dependents[refKey].Add(depKey);
    }

    public bool RemoveDependency(string dependentSchema, string dependentName, string referencedSchema, string referencedName)
    {
        string depKey = NormalizeKey(dependentSchema, dependentName);
        string refKey = NormalizeKey(referencedSchema, referencedName);
        if (!_dependencies.TryGetValue(depKey, out Dictionary<string, bool>? map) || !map.Remove(refKey))
        {
            return false;
        }
        if (_dependents.TryGetValue(refKey, out HashSet<string>? set))
        {
            set.Remove(depKey);
        }
        return true;
    }

    public bool WouldIntroduceCycle(string dependentSchema, string dependentName, string referencedSchema, string referencedName)
    {
        string depKey = NormalizeKey(dependentSchema, dependentName);
        string refKey = NormalizeKey(referencedSchema, referencedName);
        if (string.Equals(depKey, refKey, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return _objects.ContainsKey(depKey) && _objects.ContainsKey(refKey) && IsReachableUpstream(refKey, depKey);
    }

    public IReadOnlyList<CatalogObjectId> GetDirectDependencies(string schemaName, string objectName)
    {
        string key = NormalizeKey(schemaName, objectName);
        EnsureRegistered(key);
        return _dependencies[key].Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).Select(k => _objects[k]).ToList();
    }

    public IReadOnlyList<CatalogObjectId> GetDirectDependents(string schemaName, string objectName)
    {
        string key = NormalizeKey(schemaName, objectName);
        EnsureRegistered(key);
        return _dependents[key].OrderBy(k => k, StringComparer.OrdinalIgnoreCase).Select(k => _objects[k]).ToList();
    }

    public IReadOnlyList<CatalogObjectId> GetTransitiveDependencies(string schemaName, string objectName)
    {
        return TraverseClosure(NormalizeKey(schemaName, objectName), downstream: false);
    }

    public IReadOnlyList<CatalogObjectId> GetTransitiveDependents(string schemaName, string objectName)
    {
        return TraverseClosure(NormalizeKey(schemaName, objectName), downstream: true);
    }

    public IReadOnlyList<DependencyEdge> GetEdges()
    {
        List<DependencyEdge> edges = new();
        foreach (string depKey in _dependencies.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
        {
            foreach (KeyValuePair<string, bool> pair in _dependencies[depKey].OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
            {
                edges.Add(new DependencyEdge(_objects[depKey], _objects[pair.Key], pair.Value));
            }
        }
        return edges;
    }

    public IReadOnlyList<CatalogObjectId> GetTopologicalOrder()
    {
        return ComputeSubgraphTopologicalOrder(_objects.Keys);
    }

    public IReadOnlyList<CatalogObjectId> GetSubgraphRefreshOrder(string rootSchema, string rootName)
    {
        IReadOnlyList<CatalogObjectId> closure = GetTransitiveDependents(rootSchema, rootName);
        return ComputeSubgraphTopologicalOrder(closure.Select(id => id.QualifiedName));
    }

    private IReadOnlyList<CatalogObjectId> ComputeSubgraphTopologicalOrder(IEnumerable<string> nodeKeys)
    {
        HashSet<string> subset = new(nodeKeys, StringComparer.OrdinalIgnoreCase);
        if (subset.Count == 0)
        {
            return Array.Empty<CatalogObjectId>();
        }

        Dictionary<string, int> inDegree = new(StringComparer.OrdinalIgnoreCase);
        SortedSet<string> ready = new(StringComparer.OrdinalIgnoreCase);
        foreach (string key in subset)
        {
            EnsureRegistered(key);
            int deg = _dependencies[key].Keys.Count(subset.Contains);
            inDegree[key] = deg;
            if (deg == 0)
            {
                ready.Add(key);
            }
        }

        List<CatalogObjectId> ordered = new(subset.Count);
        while (ready.Count > 0)
        {
            string current = ready.Min!;
            ready.Remove(current);
            ordered.Add(_objects[current]);

            foreach (string next in _dependents[current])
            {
                if (!subset.Contains(next))
                {
                    continue;
                }
                int updated = inDegree[next] - 1;
                inDegree[next] = updated;
                if (updated == 0)
                {
                    ready.Add(next);
                }
            }
        }

        if (ordered.Count != subset.Count)
        {
            throw new StrataStorageException("ST2104", "Não foi possível resolver ordem topológica devido a ciclo no grafo.");
        }
        return ordered;
    }

    private IReadOnlyList<CatalogObjectId> TraverseClosure(string startKey, bool downstream)
    {
        EnsureRegistered(startKey);
        HashSet<string> visited = new(StringComparer.OrdinalIgnoreCase);
        Queue<string> queue = new();
        queue.Enqueue(startKey);

        while (queue.Count > 0)
        {
            string current = queue.Dequeue();
            IEnumerable<string> neighbors = downstream ? _dependents[current] : _dependencies[current].Keys;
            foreach (string next in neighbors)
            {
                if (visited.Add(next))
                {
                    queue.Enqueue(next);
                }
            }
        }
        return visited.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).Select(k => _objects[k]).ToList();
    }

    private bool IsReachableUpstream(string startKey, string targetKey)
    {
        HashSet<string> visited = new(StringComparer.OrdinalIgnoreCase);
        Stack<string> stack = new();
        stack.Push(startKey);

        while (stack.Count > 0)
        {
            string current = stack.Pop();
            if (!visited.Add(current))
            {
                continue;
            }
            if (string.Equals(current, targetKey, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (_dependencies.TryGetValue(current, out Dictionary<string, bool>? ups))
            {
                foreach (string next in ups.Keys)
                {
                    stack.Push(next);
                }
            }
        }
        return false;
    }

    private void EnsureRegistered(string key)
    {
        if (!_objects.ContainsKey(key))
        {
            throw new StrataStorageException("ST2102", $"Objeto '{key}' não está registrado no grafo de dependências.");
        }
    }

    private static string ValidatePart(string value, string paramName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new StrataStorageException("ST2105", $"Identificador '{paramName}' não pode ser vazio.");
        }
        return value.Trim();
    }
}
