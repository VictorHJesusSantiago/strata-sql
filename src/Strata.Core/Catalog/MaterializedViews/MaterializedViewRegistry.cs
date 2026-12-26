using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Text;
using System.Text.Json;
using Strata.Core.Catalog;
using Strata.Core.Storage;

namespace Strata.Core.Catalog.MaterializedViews;

public enum RefreshPolicy
{
    OnDemand = 1,
    OnCommit = 2,
    Scheduled = 3
}

public enum MaterializedViewState
{
    Unpopulated = 0,
    Fresh = 1,
    Stale = 2,
    Invalid = 3
}

public sealed record MaterializedViewColumn(
    string Name,
    ColumnType Type,
    bool IsNullable = true);

public sealed record MaterializedViewDefinition(
    string SchemaName,
    string ViewName,
    string QuerySql,
    IReadOnlyList<string> SourceRelations,
    IReadOnlyList<MaterializedViewColumn> Columns,
    RefreshPolicy Policy = RefreshPolicy.OnDemand,
    TimeSpan? RefreshInterval = null,
    bool WithData = true);

public sealed record MaterializedViewEntry(
    MaterializedViewDefinition Definition,
    MaterializedViewState State,
    long Version,
    long RowCount,
    long LastRefreshedEpochMs,
    long DefinitionChecksum,
    long DataChecksum,
    string? InvalidationReason = null);

/// <summary>
/// Registro de catálogo para views materializadas, mantendo definições, estado de frescor,
/// política de atualização, propagação de invalidação e serialização JSON.
/// </summary>
public sealed class MaterializedViewRegistry
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    private readonly Dictionary<string, MaterializedViewEntry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly DependencyGraphResolver _graphResolver;

    public MaterializedViewRegistry(DependencyGraphResolver? graphResolver = null)
    {
        _graphResolver = graphResolver ?? new DependencyGraphResolver();
    }

    public DependencyGraphResolver DependencyGraph => _graphResolver;
    public int Count => _entries.Count;
    public IReadOnlyCollection<MaterializedViewEntry> AllViews => _entries.Values;

    public MaterializedViewEntry Register(MaterializedViewDefinition definition, long nowEpochMs = 0)
    {
        MaterializedViewDefinition normalized = ValidateDefinition(definition);
        string key = DependencyGraphResolver.NormalizeKey(normalized.SchemaName, normalized.ViewName);
        if (_entries.ContainsKey(key))
        {
            throw new StrataStorageException("ST2201", $"View materializada '{key}' já existe no catálogo.");
        }

        List<(string Schema, string Name)> parsedSources = ParseAllSources(normalized.SourceRelations, normalized.SchemaName);
        SyncGraphForRegistration(normalized, parsedSources);

        MaterializedViewState initialState = normalized.WithData ? MaterializedViewState.Fresh : MaterializedViewState.Unpopulated;
        long refreshedAt = normalized.WithData ? nowEpochMs : 0L;
        MaterializedViewEntry entry = new(
            normalized,
            initialState,
            Version: 1L,
            RowCount: 0L,
            LastRefreshedEpochMs: refreshedAt,
            DefinitionChecksum: ComputeDefinitionChecksum(normalized),
            DataChecksum: 0L,
            InvalidationReason: null);
        _entries[key] = entry;
        return entry;
    }

    public bool TryGet(string schemaName, string viewName, [NotNullWhen(true)] out MaterializedViewEntry? entry)
    {
        string key = DependencyGraphResolver.NormalizeKey(schemaName, viewName);
        return _entries.TryGetValue(key, out entry);
    }

    public MaterializedViewEntry GetOrThrow(string schemaName, string viewName)
    {
        if (!TryGet(schemaName, viewName, out MaterializedViewEntry? entry))
        {
            string key = DependencyGraphResolver.NormalizeKey(schemaName, viewName);
            throw new StrataStorageException("ST2202", $"View materializada '{key}' não encontrada no catálogo.");
        }
        return entry;
    }

    public MaterializedViewEntry UpdateQueryDefinition(
        string schemaName,
        string viewName,
        string newQuerySql,
        IReadOnlyList<string> newSources,
        IReadOnlyList<MaterializedViewColumn> newColumns)
    {
        MaterializedViewEntry current = GetOrThrow(schemaName, viewName);
        MaterializedViewDefinition updatedDef = ValidateDefinition(current.Definition with
        {
            QuerySql = newQuerySql,
            SourceRelations = newSources,
            Columns = newColumns
        });

        List<(string Schema, string Name)> parsedSources = ParseAllSources(updatedDef.SourceRelations, updatedDef.SchemaName);
        foreach ((string Schema, string Name) src in parsedSources)
        {
            if (_graphResolver.WouldIntroduceCycle(updatedDef.SchemaName, updatedDef.ViewName, src.Schema, src.Name))
            {
                throw new StrataStorageException("ST2103", $"Nova definição de '{updatedDef.SchemaName}.{updatedDef.ViewName}' introduziria dependência circular com '{src.Schema}.{src.Name}'.");
            }
        }

        foreach (CatalogObjectId oldDep in _graphResolver.GetDirectDependencies(updatedDef.SchemaName, updatedDef.ViewName))
        {
            _graphResolver.RemoveDependency(updatedDef.SchemaName, updatedDef.ViewName, oldDep.SchemaName, oldDep.ObjectName);
        }
        EnsureSourcesRegisteredAndLinked(updatedDef.SchemaName, updatedDef.ViewName, parsedSources);

        string key = DependencyGraphResolver.NormalizeKey(updatedDef.SchemaName, updatedDef.ViewName);
        MaterializedViewEntry updated = current with
        {
            Definition = updatedDef,
            State = MaterializedViewState.Stale,
            Version = current.Version + 1,
            DefinitionChecksum = ComputeDefinitionChecksum(updatedDef),
            InvalidationReason = "Definição SQL alterada; atualização pendente."
        };
        _entries[key] = updated;
        PropagateStaleToDependents(updatedDef.SchemaName, updatedDef.ViewName, $"Dependência '{key}' teve definição alterada.");
        return updated;
    }

    public MaterializedViewEntry UpdateRefreshPolicy(string schemaName, string viewName, RefreshPolicy policy, TimeSpan? interval = null)
    {
        MaterializedViewEntry current = GetOrThrow(schemaName, viewName);
        MaterializedViewDefinition candidate = ValidateDefinition(current.Definition with
        {
            Policy = policy,
            RefreshInterval = interval
        });
        string key = DependencyGraphResolver.NormalizeKey(candidate.SchemaName, candidate.ViewName);
        MaterializedViewEntry updated = current with { Definition = candidate, Version = current.Version + 1 };
        _entries[key] = updated;
        return updated;
    }

    public void MarkPopulated(string schemaName, string viewName, long rowCount, long refreshedAtEpochMs, long dataChecksum)
    {
        if (rowCount < 0)
        {
            throw new StrataStorageException("ST2204", "Contagem de linhas materializadas não pode ser negativa.");
        }
        MaterializedViewEntry current = GetOrThrow(schemaName, viewName);
        if (current.State == MaterializedViewState.Invalid)
        {
            throw new StrataStorageException("ST2205", $"View materializada '{current.Definition.SchemaName}.{current.Definition.ViewName}' está inválida e não pode ser marcada como atualizada.");
        }
        string key = DependencyGraphResolver.NormalizeKey(schemaName, viewName);
        _entries[key] = current with
        {
            State = MaterializedViewState.Fresh,
            RowCount = rowCount,
            LastRefreshedEpochMs = refreshedAtEpochMs,
            DataChecksum = dataChecksum,
            InvalidationReason = null
        };
    }

    public IReadOnlyList<string> MarkStale(string schemaName, string viewName, string? reason = null)
    {
        MaterializedViewEntry current = GetOrThrow(schemaName, viewName);
        string key = DependencyGraphResolver.NormalizeKey(schemaName, viewName);
        List<string> affected = new();
        if (current.State != MaterializedViewState.Invalid)
        {
            _entries[key] = current with
            {
                State = MaterializedViewState.Stale,
                InvalidationReason = reason ?? "Marcada como desatualizada manualmente."
            };
            affected.Add(key);
        }
        affected.AddRange(PropagateStaleToDependents(schemaName, viewName, reason ?? $"Dependência '{key}' ficou desatualizada."));
        return affected;
    }

    public IReadOnlyList<string> NotifySourceChanged(string sourceSchema, string sourceName, bool structuralChange, string? reason = null)
    {
        string sourceKey = DependencyGraphResolver.NormalizeKey(sourceSchema, sourceName);
        if (!_graphResolver.ContainsObject(sourceSchema, sourceName))
        {
            return Array.Empty<string>();
        }

        IReadOnlyList<CatalogObjectId> dependents = _graphResolver.GetSubgraphRefreshOrder(sourceSchema, sourceName);
        List<string> affected = new();
        foreach (CatalogObjectId dep in dependents)
        {
            if (!_entries.TryGetValue(dep.QualifiedName, out MaterializedViewEntry? entry))
            {
                continue;
            }
            MaterializedViewState nextState = structuralChange
                ? MaterializedViewState.Invalid
                : (entry.State == MaterializedViewState.Invalid ? MaterializedViewState.Invalid : MaterializedViewState.Stale);
            string msg = reason ?? (structuralChange
                ? $"Alteração estrutural na origem '{sourceKey}'."
                : $"Dados modificados na origem '{sourceKey}'.");
            _entries[dep.QualifiedName] = entry with { State = nextState, InvalidationReason = msg };
            affected.Add(dep.QualifiedName);
        }
        return affected;
    }

    public void Unregister(string schemaName, string viewName, bool cascade = false)
    {
        MaterializedViewEntry current = GetOrThrow(schemaName, viewName);
        string key = DependencyGraphResolver.NormalizeKey(schemaName, viewName);
        IReadOnlyList<CatalogObjectId> downstream = _graphResolver.GetSubgraphRefreshOrder(current.Definition.SchemaName, current.Definition.ViewName);

        if (!cascade && downstream.Count > 0)
        {
            throw new StrataStorageException("ST2206", $"Não é possível remover '{key}': existem objetos dependentes no grafo.");
        }

        for (int i = downstream.Count - 1; i >= 0; i--)
        {
            CatalogObjectId dep = downstream[i];
            _entries.Remove(dep.QualifiedName);
            if (_graphResolver.ContainsObject(dep.SchemaName, dep.ObjectName))
            {
                _graphResolver.RemoveObject(dep.SchemaName, dep.ObjectName);
            }
        }
        _entries.Remove(key);
        if (_graphResolver.ContainsObject(current.Definition.SchemaName, current.Definition.ViewName))
        {
            _graphResolver.RemoveObject(current.Definition.SchemaName, current.Definition.ViewName);
        }
    }

    public IReadOnlyList<MaterializedViewEntry> ListBySchema(string schemaName)
    {
        string normalized = schemaName?.Trim() ?? throw new ArgumentNullException(nameof(schemaName));
        return _entries.Values
            .Where(e => string.Equals(e.Definition.SchemaName, normalized, StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => e.Definition.ViewName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public IReadOnlyList<MaterializedViewEntry> ListByState(MaterializedViewState state)
    {
        return _entries.Values
            .Where(e => e.State == state)
            .OrderBy(e => e.Definition.SchemaName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => e.Definition.ViewName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public IReadOnlyList<MaterializedViewEntry> FindDueScheduledViews(long nowEpochMs)
    {
        List<MaterializedViewEntry> due = new();
        foreach (MaterializedViewEntry entry in _entries.Values)
        {
            if (entry.Definition.Policy != RefreshPolicy.Scheduled || entry.State == MaterializedViewState.Invalid)
            {
                continue;
            }
            TimeSpan interval = entry.Definition.RefreshInterval ?? TimeSpan.Zero;
            long intervalMs = (long)interval.TotalMilliseconds;
            if (entry.State != MaterializedViewState.Fresh || nowEpochMs - entry.LastRefreshedEpochMs >= intervalMs)
            {
                due.Add(entry);
            }
        }
        return due.OrderBy(e => e.Definition.SchemaName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => e.Definition.ViewName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public string ExportJson()
    {
        MaterializedViewEntry[] snapshot = _entries.Values
            .OrderBy(e => e.Definition.SchemaName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => e.Definition.ViewName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return JsonSerializer.Serialize(snapshot, JsonOptions);
    }

    public static MaterializedViewRegistry ImportJson(string json, DependencyGraphResolver? graphResolver = null)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new StrataStorageException("ST2207", "Conteúdo JSON do registro de views materializadas não pode ser vazio.");
        }
        MaterializedViewEntry[]? loaded = JsonSerializer.Deserialize<MaterializedViewEntry[]>(json, JsonOptions);
        if (loaded is null)
        {
            throw new StrataStorageException("ST2207", "Dados JSON do registro de views materializadas corrompidos.");
        }

        MaterializedViewRegistry registry = new(graphResolver);
        foreach (MaterializedViewEntry entry in loaded)
        {
            MaterializedViewDefinition valid = ValidateDefinition(entry.Definition);
            if (!registry._graphResolver.ContainsObject(valid.SchemaName, valid.ViewName))
            {
                registry._graphResolver.RegisterObject(new CatalogObjectId(valid.SchemaName, valid.ViewName, CatalogObjectKind.MaterializedView));
            }
        }
        foreach (MaterializedViewEntry entry in loaded)
        {
            MaterializedViewEntry registered = registry.Register(entry.Definition, entry.LastRefreshedEpochMs);
            string key = DependencyGraphResolver.NormalizeKey(entry.Definition.SchemaName, entry.Definition.ViewName);
            registry._entries[key] = entry with { Definition = registered.Definition };
        }
        return registry;
    }

    private IReadOnlyList<string> PropagateStaleToDependents(string schemaName, string viewName, string reason)
    {
        List<string> propagated = new();
        IReadOnlyList<CatalogObjectId> downstream = _graphResolver.GetSubgraphRefreshOrder(schemaName, viewName);
        foreach (CatalogObjectId dep in downstream)
        {
            if (_entries.TryGetValue(dep.QualifiedName, out MaterializedViewEntry? existing) && existing.State != MaterializedViewState.Invalid)
            {
                _entries[dep.QualifiedName] = existing with
                {
                    State = MaterializedViewState.Stale,
                    InvalidationReason = reason
                };
                propagated.Add(dep.QualifiedName);
            }
        }
        return propagated;
    }

    private void SyncGraphForRegistration(MaterializedViewDefinition def, List<(string Schema, string Name)> sources)
    {
        bool createdNode = false;
        try
        {
            if (!_graphResolver.ContainsObject(def.SchemaName, def.ViewName))
            {
                _graphResolver.RegisterObject(new CatalogObjectId(def.SchemaName, def.ViewName, CatalogObjectKind.MaterializedView));
                createdNode = true;
            }
            EnsureSourcesRegisteredAndLinked(def.SchemaName, def.ViewName, sources);
        }
        catch
        {
            if (createdNode && _graphResolver.ContainsObject(def.SchemaName, def.ViewName))
            {
                _graphResolver.RemoveObject(def.SchemaName, def.ViewName);
            }
            throw;
        }
    }

    private void EnsureSourcesRegisteredAndLinked(string viewSchema, string viewName, List<(string Schema, string Name)> sources)
    {
        foreach ((string Schema, string Name) src in sources)
        {
            if (!_graphResolver.ContainsObject(src.Schema, src.Name))
            {
                _graphResolver.RegisterObject(new CatalogObjectId(src.Schema, src.Name, CatalogObjectKind.Table));
            }
            _graphResolver.AddDependency(viewSchema, viewName, src.Schema, src.Name);
        }
    }

    private static MaterializedViewDefinition ValidateDefinition(MaterializedViewDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(definition.SourceRelations);
        ArgumentNullException.ThrowIfNull(definition.Columns);

        string schema = ValidateToken(definition.SchemaName, "SchemaName");
        string name = ValidateToken(definition.ViewName, "ViewName");
        if (string.IsNullOrWhiteSpace(definition.QuerySql))
        {
            throw new StrataStorageException("ST2203", "Consulta SQL da view materializada não pode ser vazia.");
        }
        if (definition.Columns.Count == 0)
        {
            throw new StrataStorageException("ST2203", $"View materializada '{schema}.{name}' deve possuir ao menos uma coluna.");
        }

        HashSet<string> colNames = new(StringComparer.OrdinalIgnoreCase);
        List<MaterializedViewColumn> cleanColumns = new(definition.Columns.Count);
        foreach (MaterializedViewColumn col in definition.Columns)
        {
            string colName = ValidateToken(col.Name, "ColumnName");
            if (!colNames.Add(colName))
            {
                throw new StrataStorageException("ST2203", $"Coluna duplicada '{colName}' na view materializada '{schema}.{name}'.");
            }
            cleanColumns.Add(col with { Name = colName });
        }

        if (definition.Policy == RefreshPolicy.Scheduled && definition.RefreshInterval is not { Ticks: > 0 })
        {
            throw new StrataStorageException("ST2203", "Política Scheduled exige RefreshInterval positivo.");
        }

        return definition with
        {
            SchemaName = schema,
            ViewName = name,
            QuerySql = definition.QuerySql.Trim(),
            Columns = cleanColumns
        };
    }

    private static List<(string Schema, string Name)> ParseAllSources(IReadOnlyList<string> sources, string defaultSchema)
    {
        List<(string Schema, string Name)> parsed = new(sources.Count);
        foreach (string raw in sources)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                throw new StrataStorageException("ST2203", "Nome de relação de origem não pode ser vazio.");
            }
            string trimmed = raw.Trim();
            string[] parts = trimmed.Split('.', StringSplitOptions.None);
            if (parts.Length == 1)
            {
                parsed.Add((defaultSchema, ValidateToken(parts[0], "SourceRelation")));
            }
            else if (parts.Length == 2)
            {
                parsed.Add((ValidateToken(parts[0], "SourceSchema"), ValidateToken(parts[1], "SourceTable")));
            }
            else
            {
                throw new StrataStorageException("ST2203", $"Identificador de origem inválido: '{raw}'.");
            }
        }
        return parsed;
    }

    private static string ValidateToken(string value, string field)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new StrataStorageException("ST2203", $"Campo '{field}' não pode ser vazio.");
        }
        return value.Trim();
    }

    private static long ComputeDefinitionChecksum(MaterializedViewDefinition def)
    {
        StringBuilder sb = new();
        sb.Append(def.SchemaName.ToLowerInvariant()).Append('.').Append(def.ViewName.ToLowerInvariant()).Append('|');
        sb.Append(def.QuerySql).Append('|');
        foreach (MaterializedViewColumn col in def.Columns)
        {
            sb.Append(col.Name.ToLowerInvariant()).Append(':').Append((int)col.Type).Append(':').Append(col.IsNullable).Append(';');
        }
        byte[] bytes = Encoding.UTF8.GetBytes(sb.ToString());
        ulong hash = 14695981039346656037UL;
        foreach (byte b in bytes)
        {
            hash ^= b;
            hash *= 1099511628211UL;
        }
        return unchecked((long)hash);
    }
}
