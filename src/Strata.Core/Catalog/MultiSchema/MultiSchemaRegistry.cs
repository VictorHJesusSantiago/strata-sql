using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using Strata.Core.Storage;

namespace Strata.Core.Catalog.MultiSchema;

public enum SchemaObjectKind
{
    Table = 1,
    View = 2,
    Sequence = 3,
    Synonym = 4,
    MaterializedView = 5,
    Function = 6
}

public sealed record QualifiedObjectName(string SchemaName, string ObjectName)
{
    public string FullName => $"{SchemaName}.{ObjectName}";
}

public sealed record SchemaMetadata(
    string Name,
    string Owner,
    DateTimeOffset CreatedAtUtc,
    bool IsSystem = false);

public sealed record CatalogObjectEntry(
    QualifiedObjectName QualifiedName,
    SchemaObjectKind Kind,
    DateTimeOffset RegisteredAtUtc);

/// <summary>
/// Registro multi-esquema do catálogo relacional com isolamento de namespaces,
/// resolução via search_path e remoção segura com semântica RESTRICT/CASCADE.
/// </summary>
public sealed class MultiSchemaRegistry
{
    private readonly Dictionary<string, SchemaMetadata> _schemas = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Dictionary<string, CatalogObjectEntry>> _objects = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _searchPath = new();

    public MultiSchemaRegistry()
    {
        CreateSchemaInternal("sys", "system", isSystem: true);
        CreateSchemaInternal("public", "dbo", isSystem: false);
        _searchPath.Add("public");
    }

    public IReadOnlyList<string> SearchPath => _searchPath;
    public int SchemaCount => _schemas.Count;
    public int TotalObjectCount => _objects.Values.Sum(dict => dict.Count);

    public SchemaMetadata CreateSchema(string schemaName, string owner = "dbo", bool ifNotExists = false)
    {
        string normalized = ValidateIdentifier(schemaName, "esquema");
        string normalizedOwner = string.IsNullOrWhiteSpace(owner) ? "dbo" : owner.Trim();
        if (_schemas.TryGetValue(normalized, out SchemaMetadata? existing))
        {
            if (ifNotExists)
            {
                return existing;
            }
            throw new StrataStorageException("ST2001", $"Esquema '{normalized}' já existe no catálogo.");
        }
        return CreateSchemaInternal(normalized, normalizedOwner, isSystem: false);
    }

    public int DropSchema(string schemaName, bool cascade = false, bool ifExists = false)
    {
        string normalized = ValidateIdentifier(schemaName, "esquema");
        if (!_schemas.TryGetValue(normalized, out SchemaMetadata? meta))
        {
            if (ifExists)
            {
                return 0;
            }
            throw new StrataStorageException("ST2003", $"Esquema '{normalized}' não encontrado.");
        }
        if (meta.IsSystem)
        {
            throw new StrataStorageException("ST2002", $"Esquema de sistema '{normalized}' não pode ser removido.");
        }

        Dictionary<string, CatalogObjectEntry> bucket = _objects[normalized];
        if (bucket.Count > 0 && !cascade)
        {
            throw new StrataStorageException("ST2004", $"Esquema '{normalized}' possui {bucket.Count} objeto(s); utilize CASCADE.");
        }

        int removedCount = bucket.Count;
        _objects.Remove(normalized);
        _schemas.Remove(normalized);
        _searchPath.RemoveAll(s => string.Equals(s, normalized, StringComparison.OrdinalIgnoreCase));
        if (_searchPath.Count == 0 && _schemas.ContainsKey("public"))
        {
            _searchPath.Add("public");
        }
        return removedCount;
    }

    public void SetSearchPath(IEnumerable<string> schemas)
    {
        ArgumentNullException.ThrowIfNull(schemas);
        List<string> validated = new();
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        foreach (string raw in schemas)
        {
            string normalized = ValidateIdentifier(raw, "esquema");
            if (!_schemas.TryGetValue(normalized, out SchemaMetadata? meta))
            {
                throw new StrataStorageException("ST2003", $"Esquema '{normalized}' informado no search_path não existe.");
            }
            if (seen.Add(meta.Name))
            {
                validated.Add(meta.Name);
            }
        }
        if (validated.Count == 0)
        {
            throw new StrataStorageException("ST2009", "search_path deve conter ao menos um esquema válido.");
        }
        _searchPath.Clear();
        _searchPath.AddRange(validated);
    }

    public bool SchemaExists(string schemaName)
    {
        return !string.IsNullOrWhiteSpace(schemaName) && _schemas.ContainsKey(schemaName.Trim());
    }

    public CatalogObjectEntry RegisterObject(string schemaName, string objectName, SchemaObjectKind kind)
    {
        (SchemaMetadata meta, Dictionary<string, CatalogObjectEntry> bucket) = GetBucketOrThrow(schemaName);
        string obj = ValidateIdentifier(objectName, "objeto");
        if (bucket.ContainsKey(obj))
        {
            throw new StrataStorageException("ST2006", $"Objeto '{meta.Name}.{obj}' já está registrado.");
        }
        CatalogObjectEntry entry = new(new QualifiedObjectName(meta.Name, obj), kind, DateTimeOffset.UtcNow);
        bucket[obj] = entry;
        return entry;
    }

    public bool UnregisterObject(string schemaName, string objectName)
    {
        string schema = ValidateIdentifier(schemaName, "esquema");
        string obj = ValidateIdentifier(objectName, "objeto");
        return _objects.TryGetValue(schema, out Dictionary<string, CatalogObjectEntry>? bucket) && bucket.Remove(obj);
    }

    public CatalogObjectEntry MoveObject(string sourceSchema, string objectName, string targetSchema)
    {
        (SchemaMetadata srcMeta, Dictionary<string, CatalogObjectEntry> srcBucket) = GetBucketOrThrow(sourceSchema);
        (SchemaMetadata dstMeta, Dictionary<string, CatalogObjectEntry> dstBucket) = GetBucketOrThrow(targetSchema);
        string obj = ValidateIdentifier(objectName, "objeto");
        if (!srcBucket.TryGetValue(obj, out CatalogObjectEntry? entry))
        {
            throw new StrataStorageException("ST2008", $"Objeto '{srcMeta.Name}.{obj}' não encontrado.");
        }
        if (string.Equals(srcMeta.Name, dstMeta.Name, StringComparison.OrdinalIgnoreCase))
        {
            return entry;
        }
        if (dstBucket.ContainsKey(obj))
        {
            throw new StrataStorageException("ST2006", $"Destino '{dstMeta.Name}.{obj}' já existe.");
        }
        srcBucket.Remove(obj);
        CatalogObjectEntry moved = entry with { QualifiedName = new QualifiedObjectName(dstMeta.Name, obj) };
        dstBucket[obj] = moved;
        return moved;
    }

    public QualifiedObjectName ParseIdentifier(string identifier, string? defaultSchema = null)
    {
        if (string.IsNullOrWhiteSpace(identifier))
        {
            throw new StrataStorageException("ST2005", "Identificador de objeto não pode ser vazio.");
        }
        string[] parts = identifier.Trim().Split('.');
        if (parts.Length == 1)
        {
            string fallback = !string.IsNullOrWhiteSpace(defaultSchema)
                ? ValidateIdentifier(defaultSchema, "esquema")
                : (_searchPath.Count > 0 ? _searchPath[0] : "public");
            return new QualifiedObjectName(fallback, ValidateIdentifier(parts[0], "objeto"));
        }
        if (parts.Length == 2)
        {
            return new QualifiedObjectName(ValidateIdentifier(parts[0], "esquema"), ValidateIdentifier(parts[1], "objeto"));
        }
        throw new StrataStorageException("ST2005", $"Identificador '{identifier}' possui qualificação inválida.");
    }

    public bool TryResolveObject(string identifier, [NotNullWhen(true)] out CatalogObjectEntry? entry, SchemaObjectKind? expectedKind = null)
    {
        entry = null;
        if (string.IsNullOrWhiteSpace(identifier))
        {
            return false;
        }
        string trimmed = identifier.Trim();
        if (trimmed.Contains('.', StringComparison.Ordinal))
        {
            QualifiedObjectName q = ParseIdentifier(trimmed);
            if (_objects.TryGetValue(q.SchemaName, out Dictionary<string, CatalogObjectEntry>? bucket) &&
                bucket.TryGetValue(q.ObjectName, out CatalogObjectEntry? found))
            {
                EnsureExpectedKind(found, expectedKind);
                entry = found;
                return true;
            }
            return false;
        }

        string objName = ValidateIdentifier(trimmed, "objeto");
        foreach (string schema in _searchPath)
        {
            if (_objects.TryGetValue(schema, out Dictionary<string, CatalogObjectEntry>? bucket) &&
                bucket.TryGetValue(objName, out CatalogObjectEntry? found))
            {
                EnsureExpectedKind(found, expectedKind);
                entry = found;
                return true;
            }
        }
        return false;
    }

    public CatalogObjectEntry ResolveOrThrow(string identifier, SchemaObjectKind? expectedKind = null)
    {
        if (!TryResolveObject(identifier, out CatalogObjectEntry? entry, expectedKind))
        {
            throw new StrataStorageException("ST2008", $"Objeto '{identifier}' não encontrado nos esquemas ativos.");
        }
        return entry;
    }

    public IReadOnlyList<CatalogObjectEntry> ListObjects(string? schemaName = null, SchemaObjectKind? kind = null)
    {
        IEnumerable<CatalogObjectEntry> query = string.IsNullOrWhiteSpace(schemaName)
            ? _objects.Values.SelectMany(b => b.Values)
            : GetBucketOrThrow(schemaName).Bucket.Values;

        if (kind.HasValue)
        {
            query = query.Where(e => e.Kind == kind.Value);
        }
        return query.OrderBy(e => e.QualifiedName.FullName, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public IReadOnlyList<SchemaMetadata> ListSchemas()
    {
        return _schemas.Values.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private SchemaMetadata CreateSchemaInternal(string name, string owner, bool isSystem)
    {
        SchemaMetadata meta = new(name, owner, DateTimeOffset.UtcNow, isSystem);
        _schemas[name] = meta;
        _objects[name] = new Dictionary<string, CatalogObjectEntry>(StringComparer.OrdinalIgnoreCase);
        return meta;
    }

    private (SchemaMetadata Meta, Dictionary<string, CatalogObjectEntry> Bucket) GetBucketOrThrow(string schemaName)
    {
        string normalized = ValidateIdentifier(schemaName, "esquema");
        if (!_schemas.TryGetValue(normalized, out SchemaMetadata? meta) ||
            !_objects.TryGetValue(normalized, out Dictionary<string, CatalogObjectEntry>? bucket))
        {
            throw new StrataStorageException("ST2003", $"Esquema '{normalized}' não encontrado.");
        }
        return (meta, bucket);
    }

    private static void EnsureExpectedKind(CatalogObjectEntry entry, SchemaObjectKind? expectedKind)
    {
        if (expectedKind.HasValue && entry.Kind != expectedKind.Value)
        {
            throw new StrataStorageException(
                "ST2007",
                $"Objeto '{entry.QualifiedName.FullName}' é do tipo {entry.Kind}, esperado {expectedKind.Value}.");
        }
    }

    private static string ValidateIdentifier(string identifier, string role)
    {
        if (string.IsNullOrWhiteSpace(identifier))
        {
            throw new StrataStorageException("ST2005", $"Nome de {role} não pode ser vazio.");
        }
        string trimmed = identifier.Trim();
        if (trimmed.Length > 128 || (!char.IsLetter(trimmed[0]) && trimmed[0] != '_'))
        {
            throw new StrataStorageException("ST2005", $"Identificador '{trimmed}' inválido para {role}.");
        }
        for (int i = 1; i < trimmed.Length; i++)
        {
            char c = trimmed[i];
            if (!char.IsLetterOrDigit(c) && c != '_')
            {
                throw new StrataStorageException("ST2005", $"Caractere inválido '{c}' no identificador '{trimmed}'.");
            }
        }
        return trimmed;
    }
}
