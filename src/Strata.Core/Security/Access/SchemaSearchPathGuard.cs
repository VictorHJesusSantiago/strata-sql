using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Strata.Core.Security.Access;

public sealed record SchemaMetadata(
    string SchemaName,
    bool IsTrusted,
    bool IsPublicWritable,
    string Owner);

public sealed record SearchPathValidationResult(
    bool IsSafe,
    IReadOnlyList<string> NormalizedPath,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<string> Violations,
    bool ContainsTempSchema,
    bool TempPlacedExplicitlyLast);

public sealed record ResolvedObjectResult(
    bool Found,
    string? ResolvedSchema,
    string ObjectName,
    bool IsShadowingDetected,
    IReadOnlyList<string> CandidateSchemas);

public sealed class SchemaSearchPathGuard
{
    private const string SystemCatalog = "pg_catalog";
    private const string TempSchema = "pg_temp";
    private const string UserPlaceholder = "$user";
    private static readonly Regex ValidSchemaRegex = new(@"^[a-zA-Z_][a-zA-Z0-9_]*$", RegexOptions.Compiled);

    private readonly Dictionary<string, SchemaMetadata> _schemas = new(StringComparer.OrdinalIgnoreCase);
    private readonly int _maxPathLength;

    public SchemaSearchPathGuard(int maxPathLength = 8)
    {
        if (maxPathLength < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxPathLength), "Maximum search path length must be at least 1.");
        }

        _maxPathLength = maxPathLength;
        _schemas[SystemCatalog] = new SchemaMetadata(SystemCatalog, true, false, "system");
        _schemas["information_schema"] = new SchemaMetadata("information_schema", true, false, "system");
    }

    public void RegisterSchema(string schemaName, bool isTrusted, bool isPublicWritable, string owner)
    {
        string normalized = NormalizeName(schemaName, nameof(schemaName));
        string normalizedOwner = NormalizeName(owner, nameof(owner));
        _schemas[normalized] = new SchemaMetadata(normalized, isTrusted, isPublicWritable, normalizedOwner);
    }

    public SearchPathValidationResult ValidateSearchPath(
        IEnumerable<string> rawPath,
        string currentPrincipal,
        bool requireTrustedFirst = true)
    {
        ArgumentNullException.ThrowIfNull(rawPath);
        string principal = NormalizeName(currentPrincipal, nameof(currentPrincipal));

        List<string> normalized = new();
        List<string> warnings = new();
        List<string> violations = new();
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        bool seenUntrusted = false;
        bool containsTemp = false;
        int tempIndex = -1;

        foreach (string rawEntry in rawPath)
        {
            string entry = rawEntry?.Trim().ToLowerInvariant() ?? string.Empty;
            if (string.IsNullOrEmpty(entry))
            {
                violations.Add("Search path contains an empty schema entry.");
                continue;
            }

            if (string.Equals(entry, UserPlaceholder, StringComparison.OrdinalIgnoreCase))
            {
                entry = principal;
            }
            else if (!ValidSchemaRegex.IsMatch(entry))
            {
                violations.Add($"Invalid schema identifier '{entry}' in search path.");
                continue;
            }

            if (!seen.Add(entry))
            {
                warnings.Add($"Duplicate schema '{entry}' removed from validation sequence.");
                continue;
            }

            if (string.Equals(entry, TempSchema, StringComparison.OrdinalIgnoreCase))
            {
                containsTemp = true;
                tempIndex = normalized.Count;
            }

            normalized.Add(entry);
            EvaluateSchemaTrust(entry, principal, seenUntrusted, normalized.Count == 1, requireTrustedFirst, warnings, violations, out bool isUntrusted);
            if (isUntrusted)
            {
                seenUntrusted = true;
            }
        }

        if (normalized.Count == 0)
        {
            violations.Add("Search path cannot be empty after normalization.");
        }

        if (normalized.Count > _maxPathLength)
        {
            violations.Add($"Search path length {normalized.Count} exceeds maximum allowed {_maxPathLength}.");
        }

        bool tempLast = !containsTemp || tempIndex == normalized.Count - 1;
        if (containsTemp && !tempLast)
        {
            violations.Add("Temporary schema 'pg_temp' must be placed last in search_path to prevent shadowing.");
        }

        return new SearchPathValidationResult(
            violations.Count == 0,
            normalized,
            warnings,
            violations,
            containsTemp,
            tempLast);
    }

    public IReadOnlyList<string> SanitizeSearchPath(IEnumerable<string> rawPath, string currentPrincipal)
    {
        ArgumentNullException.ThrowIfNull(rawPath);
        string principal = NormalizeName(currentPrincipal, nameof(currentPrincipal));

        List<string> sanitized = new() { SystemCatalog };
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase) { SystemCatalog };

        foreach (string rawEntry in rawPath)
        {
            string entry = rawEntry?.Trim().ToLowerInvariant() ?? string.Empty;
            if (string.Equals(entry, UserPlaceholder, StringComparison.OrdinalIgnoreCase))
            {
                entry = principal;
            }

            if (!ValidSchemaRegex.IsMatch(entry) || string.Equals(entry, TempSchema, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (_schemas.TryGetValue(entry, out SchemaMetadata? meta) && meta.IsTrusted && !meta.IsPublicWritable)
            {
                if (sanitized.Count < _maxPathLength && seen.Add(entry))
                {
                    sanitized.Add(entry);
                }
            }
        }

        return sanitized;
    }

    public ResolvedObjectResult ResolveUnqualifiedObject(
        string objectName,
        IEnumerable<string> searchPath,
        Func<string, string, bool> objectExists)
    {
        string normalizedObj = NormalizeName(objectName, nameof(objectName));
        ArgumentNullException.ThrowIfNull(searchPath);
        ArgumentNullException.ThrowIfNull(objectExists);

        List<string> candidates = new();
        foreach (string rawSchema in searchPath)
        {
            string schema = NormalizeName(rawSchema, nameof(searchPath));
            if (objectExists(schema, normalizedObj))
            {
                candidates.Add(schema);
            }
        }

        if (candidates.Count == 0)
        {
            return new ResolvedObjectResult(false, null, normalizedObj, false, candidates);
        }

        string winner = candidates[0];
        bool winnerUntrusted = !IsSchemaTrusted(winner);
        bool hasLaterTrusted = candidates.Skip(1).Any(IsSchemaTrusted);
        bool shadowing = winnerUntrusted && hasLaterTrusted;

        return new ResolvedObjectResult(true, winner, normalizedObj, shadowing, candidates);
    }

    private void EvaluateSchemaTrust(
        string schema,
        string principal,
        bool seenUntrustedBefore,
        bool isFirst,
        bool requireTrustedFirst,
        List<string> warnings,
        List<string> violations,
        out bool isUntrusted)
    {
        isUntrusted = false;
        if (string.Equals(schema, TempSchema, StringComparison.OrdinalIgnoreCase))
        {
            isUntrusted = true;
            return;
        }

        if (!_schemas.TryGetValue(schema, out SchemaMetadata? meta))
        {
            isUntrusted = true;
            warnings.Add($"Unregistered schema '{schema}' is treated as untrusted.");
            if (isFirst && requireTrustedFirst)
            {
                violations.Add($"First schema '{schema}' is unregistered and untrusted.");
            }
            return;
        }

        if (meta.IsPublicWritable)
        {
            isUntrusted = true;
            violations.Add($"Schema '{schema}' is writable by PUBLIC and cannot safely appear in search_path.");
        }
        else if (!meta.IsTrusted && !string.Equals(meta.Owner, principal, StringComparison.OrdinalIgnoreCase))
        {
            isUntrusted = true;
            if (isFirst && requireTrustedFirst)
            {
                violations.Add($"Untrusted schema '{schema}' cannot appear first in search_path.");
            }
            else
            {
                warnings.Add($"Untrusted schema '{schema}' appears in search_path.");
            }
        }
        else if (meta.IsTrusted && seenUntrustedBefore)
        {
            violations.Add($"Trusted schema '{schema}' appears after an untrusted schema, enabling object shadowing.");
        }
    }

    private bool IsSchemaTrusted(string schema)
    {
        return _schemas.TryGetValue(schema, out SchemaMetadata? meta) && meta.IsTrusted && !meta.IsPublicWritable;
    }

    private static string NormalizeName(string value, string paramName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("Name cannot be null or whitespace.", paramName);
        }

        return value.Trim().ToLowerInvariant();
    }
}
