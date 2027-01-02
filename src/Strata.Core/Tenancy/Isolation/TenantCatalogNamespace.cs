using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Strata.Core.Tenancy.Isolation;

public enum CatalogObjectKind
{
    Table,
    View,
    Index,
    Sequence,
    Function
}

public sealed record CatalogObjectEntry(
    string TenantId,
    string Schema,
    string Name,
    CatalogObjectKind Kind,
    DateTimeOffset CreatedAtUtc,
    string QualifiedName);

public sealed class TenantCatalogNamespace
{
    private const string TenantPrefix = "t_";
    private const string Separator = ".";
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Dictionary<string, CatalogObjectEntry>> _catalog =
        new(StringComparer.OrdinalIgnoreCase);

    public bool RegisterTenant(string tenantId)
    {
        var normalized = NormalizeIdentifier(tenantId, nameof(tenantId));
        lock (_gate)
        {
            if (_catalog.ContainsKey(normalized))
            {
                return false;
            }

            _catalog[normalized] = new Dictionary<string, CatalogObjectEntry>(StringComparer.OrdinalIgnoreCase);
            return true;
        }
    }

    public bool UnregisterTenant(string tenantId, bool force = false)
    {
        var normalized = NormalizeIdentifier(tenantId, nameof(tenantId));
        lock (_gate)
        {
            if (!_catalog.TryGetValue(normalized, out var objects))
            {
                return false;
            }

            if (objects.Count > 0 && !force)
            {
                throw new InvalidOperationException(
                    $"Tenant '{normalized}' still owns {objects.Count} catalog object(s).");
            }

            return _catalog.Remove(normalized);
        }
    }

    public bool IsTenantRegistered(string tenantId)
    {
        var normalized = NormalizeIdentifier(tenantId, nameof(tenantId));
        lock (_gate)
        {
            return _catalog.ContainsKey(normalized);
        }
    }

    public string QualifyName(string tenantId, string schema, string objectName)
    {
        var t = NormalizeIdentifier(tenantId, nameof(tenantId));
        var s = NormalizeIdentifier(schema, nameof(schema));
        var o = NormalizeIdentifier(objectName, nameof(objectName));
        return $"{TenantPrefix}{t}{Separator}{s}{Separator}{o}";
    }

    public bool TryParseQualifiedName(
        string? qualifiedName,
        out string tenantId,
        out string schema,
        out string objectName)
    {
        tenantId = string.Empty;
        schema = string.Empty;
        objectName = string.Empty;

        if (string.IsNullOrWhiteSpace(qualifiedName))
        {
            return false;
        }

        var parts = qualifiedName.Split(Separator);
        if (parts.Length != 3 || !parts[0].StartsWith(TenantPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var candidateTenant = parts[0][TenantPrefix.Length..];
        if (!IsValidIdentifier(candidateTenant) || !IsValidIdentifier(parts[1]) || !IsValidIdentifier(parts[2]))
        {
            return false;
        }

        tenantId = candidateTenant.ToLowerInvariant();
        schema = parts[1].ToLowerInvariant();
        objectName = parts[2].ToLowerInvariant();
        return true;
    }

    public CatalogObjectEntry RegisterObject(
        string tenantId,
        string schema,
        string objectName,
        CatalogObjectKind kind,
        DateTimeOffset? createdAtUtc = null)
    {
        var t = NormalizeIdentifier(tenantId, nameof(tenantId));
        var s = NormalizeIdentifier(schema, nameof(schema));
        var o = NormalizeIdentifier(objectName, nameof(objectName));
        var key = BuildObjectKey(s, o);
        var qualified = QualifyName(t, s, o);

        lock (_gate)
        {
            if (!_catalog.TryGetValue(t, out var objects))
            {
                throw new KeyNotFoundException($"Tenant '{t}' is not registered in the catalog.");
            }

            if (objects.ContainsKey(key))
            {
                throw new InvalidOperationException($"Object '{qualified}' already exists.");
            }

            var entry = new CatalogObjectEntry(t, s, o, kind, createdAtUtc ?? DateTimeOffset.UtcNow, qualified);
            objects[key] = entry;
            return entry;
        }
    }

    public bool DropObject(string tenantId, string schema, string objectName)
    {
        var t = NormalizeIdentifier(tenantId, nameof(tenantId));
        var s = NormalizeIdentifier(schema, nameof(schema));
        var o = NormalizeIdentifier(objectName, nameof(objectName));
        var key = BuildObjectKey(s, o);

        lock (_gate)
        {
            return _catalog.TryGetValue(t, out var objects) && objects.Remove(key);
        }
    }

    public CatalogObjectEntry RenameObject(string tenantId, string schema, string oldName, string newName)
    {
        var t = NormalizeIdentifier(tenantId, nameof(tenantId));
        var s = NormalizeIdentifier(schema, nameof(schema));
        var oldObj = NormalizeIdentifier(oldName, nameof(oldName));
        var newObj = NormalizeIdentifier(newName, nameof(newName));
        var oldKey = BuildObjectKey(s, oldObj);
        var newKey = BuildObjectKey(s, newObj);

        lock (_gate)
        {
            if (!_catalog.TryGetValue(t, out var objects))
            {
                throw new KeyNotFoundException($"Tenant '{t}' is not registered in the catalog.");
            }

            if (!objects.TryGetValue(oldKey, out var existing))
            {
                throw new KeyNotFoundException($"Object '{QualifyName(t, s, oldObj)}' was not found.");
            }

            if (objects.ContainsKey(newKey))
            {
                throw new InvalidOperationException($"Target object '{QualifyName(t, s, newObj)}' already exists.");
            }

            var renamed = existing with { Name = newObj, QualifiedName = QualifyName(t, s, newObj) };
            objects.Remove(oldKey);
            objects[newKey] = renamed;
            return renamed;
        }
    }

    public bool TryGetObject(string tenantId, string schema, string objectName, out CatalogObjectEntry? entry)
    {
        var t = NormalizeIdentifier(tenantId, nameof(tenantId));
        var s = NormalizeIdentifier(schema, nameof(schema));
        var o = NormalizeIdentifier(objectName, nameof(objectName));
        var key = BuildObjectKey(s, o);

        lock (_gate)
        {
            if (_catalog.TryGetValue(t, out var objects) && objects.TryGetValue(key, out var found))
            {
                entry = found;
                return true;
            }

            entry = null;
            return false;
        }
    }

    public bool ObjectExistsInTenant(string tenantId, string schema, string objectName)
    {
        return TryGetObject(tenantId, schema, objectName, out _);
    }

    public IReadOnlyList<CatalogObjectEntry> ListObjects(
        string tenantId,
        string? schema = null,
        CatalogObjectKind? kind = null)
    {
        var t = NormalizeIdentifier(tenantId, nameof(tenantId));
        var schemaFilter = schema is null ? null : NormalizeIdentifier(schema, nameof(schema));

        lock (_gate)
        {
            if (!_catalog.TryGetValue(t, out var objects))
            {
                return Array.Empty<CatalogObjectEntry>();
            }

            return objects.Values
                .Where(e => schemaFilter is null || string.Equals(e.Schema, schemaFilter, StringComparison.OrdinalIgnoreCase))
                .Where(e => kind is null || e.Kind == kind.Value)
                .OrderBy(e => e.QualifiedName, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    private static string BuildObjectKey(string schema, string objectName) => $"{schema}{Separator}{objectName}";

    private static string NormalizeIdentifier(string identifier, string paramName)
    {
        if (string.IsNullOrWhiteSpace(identifier))
        {
            throw new ArgumentException("Identifier cannot be null or whitespace.", paramName);
        }

        var trimmed = identifier.Trim();
        if (!IsValidIdentifier(trimmed))
        {
            throw new ArgumentException(
                $"Identifier '{identifier}' contains invalid characters or exceeds 64 characters.",
                paramName);
        }

        return trimmed.ToLowerInvariant();
    }

    private static bool IsValidIdentifier(string value)
    {
        if (value.Length == 0 || value.Length > 64)
        {
            return false;
        }

        if (!(char.IsAsciiLetter(value[0]) || value[0] == '_'))
        {
            return false;
        }

        for (var i = 1; i < value.Length; i++)
        {
            var ch = value[i];
            if (!(char.IsAsciiLetterOrDigit(ch) || ch == '_' || ch == '-'))
            {
                return false;
            }
        }

        return true;
    }
}
