using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using Strata.Core.Storage;

namespace Strata.Core.Catalog.MultiSchema;

public sealed record SynonymDefinition(
    string Name,
    string SchemaName,
    string TargetName,
    bool IsPublic,
    DateTimeOffset CreatedAtUtc);

public sealed record SynonymResolutionResult(
    string OriginalIdentifier,
    string ResolvedTarget,
    IReadOnlyList<string> ResolutionChain,
    bool MatchedPublicSynonym,
    int HopCount);

public sealed record DanglingSynonymReport(
    string SynonymKey,
    string TargetName,
    string Reason);

/// <summary>
/// Resolvedor de sinônimos SQL públicos e privados com encadeamento multi-salto,
/// detecção de ciclos, proteção contra profundidade excessiva e auditoria de alvos órfãos.
/// </summary>
public sealed class SynonymResolver
{
    private readonly Dictionary<string, Dictionary<string, SynonymDefinition>> _privateSynonyms = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SynonymDefinition> _publicSynonyms = new(StringComparer.OrdinalIgnoreCase);

    public int PrivateSynonymCount => _privateSynonyms.Values.Sum(b => b.Count);
    public int PublicSynonymCount => _publicSynonyms.Count;

    public SynonymDefinition CreateSynonym(
        string name,
        string targetName,
        string schemaName = "public",
        bool isPublic = false,
        bool replace = false)
    {
        string synName = ValidateUnqualifiedName(name);
        string target = ValidateTargetName(targetName);
        string effectiveSchema = isPublic ? "PUBLIC" : ValidateUnqualifiedName(schemaName);
        string selfQualified = isPublic ? synName : $"{effectiveSchema}.{synName}";

        if (string.Equals(target, selfQualified, StringComparison.OrdinalIgnoreCase) ||
            (isPublic && string.Equals(target, $"PUBLIC.{synName}", StringComparison.OrdinalIgnoreCase)))
        {
            throw new StrataStorageException("ST2032", $"Sinônimo '{selfQualified}' não pode apontar para si mesmo.");
        }

        SynonymDefinition def = new(synName, effectiveSchema, target, isPublic, DateTimeOffset.UtcNow);
        if (isPublic)
        {
            if (_publicSynonyms.ContainsKey(synName) && !replace)
            {
                throw new StrataStorageException("ST2031", $"Sinônimo público '{synName}' já existe.");
            }
            _publicSynonyms[synName] = def;
            return def;
        }

        if (!_privateSynonyms.TryGetValue(effectiveSchema, out Dictionary<string, SynonymDefinition>? bucket))
        {
            bucket = new Dictionary<string, SynonymDefinition>(StringComparer.OrdinalIgnoreCase);
            _privateSynonyms[effectiveSchema] = bucket;
        }
        if (bucket.ContainsKey(synName) && !replace)
        {
            throw new StrataStorageException("ST2031", $"Sinônimo '{effectiveSchema}.{synName}' já existe.");
        }
        bucket[synName] = def;
        return def;
    }

    public bool DropSynonym(string name, string schemaName = "public", bool isPublic = false, bool ifExists = false)
    {
        string synName = ValidateUnqualifiedName(name);
        if (isPublic)
        {
            if (_publicSynonyms.Remove(synName))
            {
                return true;
            }
            if (ifExists)
            {
                return false;
            }
            throw new StrataStorageException("ST2034", $"Sinônimo público '{synName}' não encontrado.");
        }

        string schema = ValidateUnqualifiedName(schemaName);
        if (_privateSynonyms.TryGetValue(schema, out Dictionary<string, SynonymDefinition>? bucket) && bucket.Remove(synName))
        {
            if (bucket.Count == 0)
            {
                _privateSynonyms.Remove(schema);
            }
            return true;
        }
        if (ifExists)
        {
            return false;
        }
        throw new StrataStorageException("ST2034", $"Sinônimo '{schema}.{synName}' não encontrado.");
    }

    public bool TryGetSynonym(
        string identifier,
        string defaultSchema,
        [NotNullWhen(true)] out SynonymDefinition? synonym)
    {
        synonym = null;
        if (string.IsNullOrWhiteSpace(identifier))
        {
            return false;
        }
        string trimmed = identifier.Trim();
        if (trimmed.Contains('.', StringComparison.Ordinal))
        {
            string[] parts = trimmed.Split('.');
            if (parts.Length != 2 || string.IsNullOrWhiteSpace(parts[0]) || string.IsNullOrWhiteSpace(parts[1]))
            {
                return false;
            }
            string schema = parts[0].Trim();
            string name = parts[1].Trim();
            if (string.Equals(schema, "PUBLIC", StringComparison.OrdinalIgnoreCase) &&
                _publicSynonyms.TryGetValue(name, out SynonymDefinition? pubExplicit))
            {
                synonym = pubExplicit;
                return true;
            }
            return _privateSynonyms.TryGetValue(schema, out Dictionary<string, SynonymDefinition>? bucket) &&
                   bucket.TryGetValue(name, out synonym);
        }

        if (!string.IsNullOrWhiteSpace(defaultSchema) &&
            _privateSynonyms.TryGetValue(defaultSchema.Trim(), out Dictionary<string, SynonymDefinition>? privBucket) &&
            privBucket.TryGetValue(trimmed, out SynonymDefinition? priv))
        {
            synonym = priv;
            return true;
        }
        return _publicSynonyms.TryGetValue(trimmed, out synonym);
    }

    public SynonymResolutionResult Resolve(
        string identifier,
        IReadOnlyList<string>? searchPath = null,
        int maxHops = 16)
    {
        if (string.IsNullOrWhiteSpace(identifier))
        {
            throw new StrataStorageException("ST2030", "Identificador para resolução de sinônimo não pode ser vazio.");
        }
        if (maxHops < 1)
        {
            throw new StrataStorageException("ST2033", "Limite máximo de saltos deve ser positivo.");
        }

        IReadOnlyList<string> effectivePath = searchPath is { Count: > 0 } ? searchPath : new[] { "public" };
        string current = identifier.Trim();
        List<string> chain = new() { current };
        HashSet<string> visitedSynonyms = new(StringComparer.OrdinalIgnoreCase);
        bool matchedPublic = false;
        int hops = 0;

        while (TryLookupNextStep(current, effectivePath, out SynonymDefinition? step))
        {
            hops++;
            if (hops > maxHops)
            {
                throw new StrataStorageException(
                    "ST2033",
                    $"Profundidade máxima ({maxHops}) excedida ao resolver sinônimo '{identifier}': {string.Join(" -> ", chain)}.");
            }
            string canonicalKey = step.IsPublic ? $"PUBLIC.{step.Name}" : $"{step.SchemaName}.{step.Name}";
            if (!visitedSynonyms.Add(canonicalKey))
            {
                chain.Add(step.TargetName);
                throw new StrataStorageException(
                    "ST2032",
                    $"Ciclo detectado na cadeia de sinônimos: {string.Join(" -> ", chain)}.");
            }
            if (step.IsPublic)
            {
                matchedPublic = true;
            }
            chain.Add(step.TargetName);
            current = step.TargetName;
        }

        return new SynonymResolutionResult(identifier.Trim(), current, chain, matchedPublic, hops);
    }

    public IReadOnlyList<DanglingSynonymReport> FindDanglingSynonyms(
        Func<string, bool> targetExists,
        IReadOnlyList<string>? searchPath = null)
    {
        ArgumentNullException.ThrowIfNull(targetExists);
        List<DanglingSynonymReport> reports = new();
        foreach (SynonymDefinition syn in ListSynonyms())
        {
            string lookupKey = syn.IsPublic ? $"PUBLIC.{syn.Name}" : $"{syn.SchemaName}.{syn.Name}";
            try
            {
                SynonymResolutionResult res = Resolve(lookupKey, searchPath);
                if (!targetExists(res.ResolvedTarget))
                {
                    reports.Add(new DanglingSynonymReport(lookupKey, res.ResolvedTarget, $"Alvo final '{res.ResolvedTarget}' não existe."));
                }
            }
            catch (StrataStorageException ex)
            {
                reports.Add(new DanglingSynonymReport(lookupKey, syn.TargetName, ex.Message));
            }
        }
        return reports;
    }

    public IReadOnlyList<SynonymDefinition> FindSynonymsPointingTo(
        string targetIdentifier,
        bool transitive = true,
        IReadOnlyList<string>? searchPath = null)
    {
        string target = ValidateTargetName(targetIdentifier);
        List<SynonymDefinition> matches = new();
        foreach (SynonymDefinition syn in ListSynonyms())
        {
            if (!transitive)
            {
                if (string.Equals(syn.TargetName, target, StringComparison.OrdinalIgnoreCase))
                {
                    matches.Add(syn);
                }
                continue;
            }
            string lookupKey = syn.IsPublic ? $"PUBLIC.{syn.Name}" : $"{syn.SchemaName}.{syn.Name}";
            try
            {
                SynonymResolutionResult res = Resolve(lookupKey, searchPath);
                if (res.ResolutionChain.Skip(1).Any(hop => string.Equals(hop, target, StringComparison.OrdinalIgnoreCase)))
                {
                    matches.Add(syn);
                }
            }
            catch (StrataStorageException)
            {
            }
        }
        return matches;
    }

    public IReadOnlyList<SynonymDefinition> ListSynonyms(bool includePrivate = true, bool includePublic = true, string? schemaFilter = null)
    {
        List<SynonymDefinition> list = new();
        if (includePrivate)
        {
            IEnumerable<SynonymDefinition> priv = string.IsNullOrWhiteSpace(schemaFilter)
                ? _privateSynonyms.Values.SelectMany(b => b.Values)
                : (_privateSynonyms.TryGetValue(schemaFilter.Trim(), out Dictionary<string, SynonymDefinition>? bucket)
                    ? bucket.Values
                    : Array.Empty<SynonymDefinition>());
            list.AddRange(priv);
        }
        if (includePublic && string.IsNullOrWhiteSpace(schemaFilter))
        {
            list.AddRange(_publicSynonyms.Values);
        }
        return list.OrderBy(s => s.IsPublic ? 1 : 0)
            .ThenBy(s => s.SchemaName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private bool TryLookupNextStep(string identifier, IReadOnlyList<string> searchPath, [NotNullWhen(true)] out SynonymDefinition? step)
    {
        if (identifier.Contains('.', StringComparison.Ordinal))
        {
            return TryGetSynonym(identifier, string.Empty, out step);
        }
        foreach (string schema in searchPath)
        {
            if (_privateSynonyms.TryGetValue(schema, out Dictionary<string, SynonymDefinition>? bucket) &&
                bucket.TryGetValue(identifier, out SynonymDefinition? priv))
            {
                step = priv;
                return true;
            }
        }
        return _publicSynonyms.TryGetValue(identifier, out step);
    }

    private static string ValidateUnqualifiedName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Contains('.', StringComparison.Ordinal))
        {
            throw new StrataStorageException("ST2030", $"Nome de sinônimo ou esquema inválido: '{name}'.");
        }
        return name.Trim();
    }

    private static string ValidateTargetName(string targetName)
    {
        if (string.IsNullOrWhiteSpace(targetName))
        {
            throw new StrataStorageException("ST2030", "Alvo do sinônimo não pode ser vazio.");
        }
        string trimmed = targetName.Trim();
        string[] parts = trimmed.Split('.');
        if (parts.Length > 2 || parts.Any(string.IsNullOrWhiteSpace))
        {
            throw new StrataStorageException("ST2030", $"Identificador alvo '{trimmed}' inválido.");
        }
        return trimmed;
    }
}
