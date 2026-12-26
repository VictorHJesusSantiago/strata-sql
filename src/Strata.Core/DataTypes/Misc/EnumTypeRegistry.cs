using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Strata.Core.Storage;

namespace Strata.Core.DataTypes.Misc;

public sealed record SqlEnumLabel(int LabelId, string Label, double SortOrder);

public sealed record SqlEnumTypeDefinition(
    string SchemaName,
    string TypeName,
    IReadOnlyList<SqlEnumLabel> Labels,
    int NextLabelId,
    long Version)
{
    [JsonIgnore]
    public string QualifiedName => $"{SchemaName}.{TypeName}";
}

/// <summary>
/// Registro de catálogo para tipos SQL ENUM definidos pelo usuário (CREATE TYPE AS ENUM),
/// mantendo IDs estáveis de armazenamento, ordem de declaração, ALTER TYPE ADD/RENAME VALUE e JSON.
/// </summary>
public sealed class EnumTypeRegistry
{
    public const string DefaultSchema = "public";
    private const double MinSortOrderGap = 1e-9;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    private readonly Dictionary<string, SqlEnumTypeDefinition> _types = new(StringComparer.OrdinalIgnoreCase);

    public int Count => _types.Count;

    public IReadOnlyList<SqlEnumTypeDefinition> ListAll()
    {
        return _types.Values.OrderBy(t => t.QualifiedName, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public SqlEnumTypeDefinition CreateEnum(string typeName, IReadOnlyList<string> labels, bool ifNotExists = false)
    {
        return CreateEnum(DefaultSchema, typeName, labels, ifNotExists);
    }

    public SqlEnumTypeDefinition CreateEnum(
        string schemaName,
        string typeName,
        IReadOnlyList<string> labels,
        bool ifNotExists = false)
    {
        ArgumentNullException.ThrowIfNull(labels);
        (string schema, string type, string key) = NormalizeTypeKey(schemaName, typeName);
        if (_types.TryGetValue(key, out SqlEnumTypeDefinition? existing))
        {
            if (ifNotExists)
            {
                return existing;
            }
            throw new StrataStorageException("ST3701", $"Tipo ENUM '{key}' já existe no catálogo.");
        }

        if (labels.Count == 0)
        {
            throw new StrataStorageException("ST3702", $"Tipo ENUM '{key}' deve declarar ao menos um rótulo.");
        }

        HashSet<string> seen = new(StringComparer.Ordinal);
        List<SqlEnumLabel> entries = new(labels.Count);
        for (int i = 0; i < labels.Count; i++)
        {
            string label = ValidateLabel(labels[i]);
            if (!seen.Add(label))
            {
                throw new StrataStorageException("ST3703", $"Rótulo duplicado '{label}' na definição de ENUM '{key}'.");
            }
            entries.Add(new SqlEnumLabel(i + 1, label, (i + 1) * 1.0));
        }

        SqlEnumTypeDefinition definition = new(schema, type, entries.ToArray(), entries.Count + 1, Version: 1L);
        _types[key] = definition;
        return definition;
    }

    public bool DropEnum(string schemaName, string typeName, bool ifExists = false)
    {
        (_, _, string key) = NormalizeTypeKey(schemaName, typeName);
        if (!_types.Remove(key))
        {
            if (ifExists)
            {
                return false;
            }
            throw new StrataStorageException("ST3704", $"Tipo ENUM '{key}' não encontrado para remoção.");
        }
        return true;
    }

    public bool TryGetEnum(string schemaName, string typeName, [NotNullWhen(true)] out SqlEnumTypeDefinition? definition)
    {
        if (string.IsNullOrWhiteSpace(schemaName) || string.IsNullOrWhiteSpace(typeName))
        {
            definition = null;
            return false;
        }

        string key = BuildKey(schemaName.Trim(), typeName.Trim());
        return _types.TryGetValue(key, out definition);
    }

    public SqlEnumTypeDefinition GetRequired(string schemaName, string typeName)
    {
        (_, _, string key) = NormalizeTypeKey(schemaName, typeName);
        if (!_types.TryGetValue(key, out SqlEnumTypeDefinition? def) || def is null)
        {
            throw new StrataStorageException("ST3704", $"Tipo ENUM '{key}' não encontrado no registro.");
        }
        return def;
    }

    public SqlEnumTypeDefinition AddValue(
        string schemaName,
        string typeName,
        string newLabel,
        string? beforeLabel = null,
        string? afterLabel = null,
        bool ifNotExists = false)
    {
        if (beforeLabel is not null && afterLabel is not null)
        {
            throw new StrataStorageException("ST3705", "Não é permitido informar BEFORE e AFTER simultaneamente em ADD VALUE.");
        }

        SqlEnumTypeDefinition current = GetRequired(schemaName, typeName);
        string cleanNew = ValidateLabel(newLabel);
        int existingIndex = FindLabelIndex(current.Labels, cleanNew);
        if (existingIndex >= 0)
        {
            if (ifNotExists)
            {
                return current;
            }
            throw new StrataStorageException("ST3706", $"Rótulo '{cleanNew}' já existe no ENUM '{current.QualifiedName}'.");
        }

        List<SqlEnumLabel> mutable = new(current.Labels);
        int insertIndex;
        if (beforeLabel is not null)
        {
            string anchor = ValidateLabel(beforeLabel);
            insertIndex = FindLabelIndex(mutable, anchor);
            if (insertIndex < 0)
            {
                throw new StrataStorageException("ST3707", $"Rótulo âncora BEFORE '{anchor}' não existe em '{current.QualifiedName}'.");
            }
        }
        else if (afterLabel is not null)
        {
            string anchor = ValidateLabel(afterLabel);
            int anchorIndex = FindLabelIndex(mutable, anchor);
            if (anchorIndex < 0)
            {
                throw new StrataStorageException("ST3707", $"Rótulo âncora AFTER '{anchor}' não existe em '{current.QualifiedName}'.");
            }
            insertIndex = anchorIndex + 1;
        }
        else
        {
            insertIndex = mutable.Count;
        }

        bool needsRebalance = false;
        double sortOrder;
        if (mutable.Count == 0)
        {
            sortOrder = 1.0;
        }
        else if (insertIndex == 0)
        {
            sortOrder = mutable[0].SortOrder - 1.0;
        }
        else if (insertIndex == mutable.Count)
        {
            sortOrder = mutable[^1].SortOrder + 1.0;
        }
        else
        {
            double prev = mutable[insertIndex - 1].SortOrder;
            double next = mutable[insertIndex].SortOrder;
            double gap = next - prev;
            sortOrder = prev + (gap * 0.5);
            if (gap < MinSortOrderGap || sortOrder <= prev || sortOrder >= next)
            {
                needsRebalance = true;
            }
        }

        mutable.Insert(insertIndex, new SqlEnumLabel(current.NextLabelId, cleanNew, sortOrder));
        if (needsRebalance)
        {
            for (int i = 0; i < mutable.Count; i++)
            {
                mutable[i] = mutable[i] with { SortOrder = (i + 1) * 1.0 };
            }
        }

        SqlEnumTypeDefinition updated = current with
        {
            Labels = mutable.ToArray(),
            NextLabelId = current.NextLabelId + 1,
            Version = current.Version + 1
        };
        _types[BuildKey(current.SchemaName, current.TypeName)] = updated;
        return updated;
    }

    public SqlEnumTypeDefinition RenameValue(
        string schemaName,
        string typeName,
        string existingLabel,
        string newLabel)
    {
        SqlEnumTypeDefinition current = GetRequired(schemaName, typeName);
        string oldClean = ValidateLabel(existingLabel);
        string newClean = ValidateLabel(newLabel);

        int idx = FindLabelIndex(current.Labels, oldClean);
        if (idx < 0)
        {
            throw new StrataStorageException("ST3707", $"Rótulo '{oldClean}' não encontrado em '{current.QualifiedName}'.");
        }
        if (string.Equals(oldClean, newClean, StringComparison.Ordinal))
        {
            return current;
        }
        if (FindLabelIndex(current.Labels, newClean) >= 0)
        {
            throw new StrataStorageException("ST3706", $"Novo rótulo '{newClean}' já existe em '{current.QualifiedName}'.");
        }

        List<SqlEnumLabel> mutable = new(current.Labels);
        mutable[idx] = mutable[idx] with { Label = newClean };
        SqlEnumTypeDefinition updated = current with
        {
            Labels = mutable.ToArray(),
            Version = current.Version + 1
        };
        _types[BuildKey(current.SchemaName, current.TypeName)] = updated;
        return updated;
    }

    public bool IsValidLabel(string schemaName, string typeName, string label)
    {
        if (string.IsNullOrEmpty(label) || !TryGetEnum(schemaName, typeName, out SqlEnumTypeDefinition? def))
        {
            return false;
        }
        return FindLabelIndex(def.Labels, label) >= 0;
    }

    public int EncodeLabelToId(string schemaName, string typeName, string label)
    {
        SqlEnumTypeDefinition def = GetRequired(schemaName, typeName);
        int idx = FindLabelIndex(def.Labels, ValidateLabel(label));
        if (idx < 0)
        {
            throw new StrataStorageException("ST3708", $"Valor '{label}' não pertence ao tipo ENUM '{def.QualifiedName}'.");
        }
        return def.Labels[idx].LabelId;
    }

    public string DecodeIdToLabel(string schemaName, string typeName, int labelId)
    {
        SqlEnumTypeDefinition def = GetRequired(schemaName, typeName);
        foreach (SqlEnumLabel entry in def.Labels)
        {
            if (entry.LabelId == labelId)
            {
                return entry.Label;
            }
        }
        throw new StrataStorageException("ST3708", $"Identificador interno {labelId} inválido para ENUM '{def.QualifiedName}'.");
    }

    public int CompareLabels(string schemaName, string typeName, string leftLabel, string rightLabel)
    {
        SqlEnumTypeDefinition def = GetRequired(schemaName, typeName);
        int leftIdx = FindRequiredIndex(def, leftLabel);
        int rightIdx = FindRequiredIndex(def, rightLabel);
        return def.Labels[leftIdx].SortOrder.CompareTo(def.Labels[rightIdx].SortOrder);
    }

    public IReadOnlyList<string> GetRange(
        string schemaName,
        string typeName,
        string? minInclusive = null,
        string? maxInclusive = null)
    {
        SqlEnumTypeDefinition def = GetRequired(schemaName, typeName);
        int startIdx = minInclusive is null ? 0 : FindRequiredIndex(def, minInclusive);
        int endIdx = maxInclusive is null ? def.Labels.Count - 1 : FindRequiredIndex(def, maxInclusive);
        if (startIdx > endIdx)
        {
            return Array.Empty<string>();
        }

        List<string> slice = new(endIdx - startIdx + 1);
        for (int i = startIdx; i <= endIdx; i++)
        {
            slice.Add(def.Labels[i].Label);
        }
        return slice;
    }

    public string GetFirstLabel(string schemaName, string typeName)
    {
        SqlEnumTypeDefinition def = GetRequired(schemaName, typeName);
        return def.Labels[0].Label;
    }

    public string GetLastLabel(string schemaName, string typeName)
    {
        SqlEnumTypeDefinition def = GetRequired(schemaName, typeName);
        return def.Labels[^1].Label;
    }

    public string ExportJson()
    {
        return JsonSerializer.Serialize(ListAll(), JsonOptions);
    }

    public static EnumTypeRegistry ImportJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new StrataStorageException("ST3709", "JSON de catálogo ENUM não pode ser vazio.");
        }

        SqlEnumTypeDefinition?[]? definitions;
        try
        {
            definitions = JsonSerializer.Deserialize<SqlEnumTypeDefinition?[]>(json, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new StrataStorageException("ST3709", $"Falha ao desserializar catálogo ENUM: {ex.Message}");
        }

        if (definitions is null)
        {
            throw new StrataStorageException("ST3709", "Catálogo ENUM JSON nulo ou corrompido.");
        }

        EnumTypeRegistry registry = new();
        foreach (SqlEnumTypeDefinition? raw in definitions)
        {
            SqlEnumTypeDefinition valid = ValidateLoadedDefinition(raw);
            string key = BuildKey(valid.SchemaName.Trim(), valid.TypeName.Trim());
            if (registry._types.ContainsKey(key))
            {
                throw new StrataStorageException("ST3709", $"Tipo ENUM duplicado '{key}' no snapshot JSON.");
            }
            registry._types[key] = valid with { SchemaName = valid.SchemaName.Trim(), TypeName = valid.TypeName.Trim() };
        }
        return registry;
    }

    private static SqlEnumTypeDefinition ValidateLoadedDefinition(SqlEnumTypeDefinition? raw)
    {
        if (raw is null || string.IsNullOrWhiteSpace(raw.SchemaName) || string.IsNullOrWhiteSpace(raw.TypeName))
        {
            throw new StrataStorageException("ST3709", "Definição de ENUM inválida no snapshot JSON.");
        }
        if (raw.Labels is null || raw.Labels.Count == 0)
        {
            throw new StrataStorageException("ST3709", $"Tipo ENUM '{raw.SchemaName}.{raw.TypeName}' sem rótulos no JSON.");
        }

        HashSet<int> ids = new();
        HashSet<string> names = new(StringComparer.Ordinal);
        double prevSort = double.NegativeInfinity;
        int maxId = 0;
        foreach (SqlEnumLabel entry in raw.Labels)
        {
            if (entry is null || entry.LabelId <= 0 || !ids.Add(entry.LabelId))
            {
                throw new StrataStorageException("ST3709", $"LabelId inválido ou duplicado em '{raw.SchemaName}.{raw.TypeName}'.");
            }
            string clean = ValidateLabel(entry.Label);
            if (!names.Add(clean))
            {
                throw new StrataStorageException("ST3709", $"Rótulo duplicado '{clean}' em '{raw.SchemaName}.{raw.TypeName}'.");
            }
            if (double.IsNaN(entry.SortOrder) || entry.SortOrder <= prevSort)
            {
                throw new StrataStorageException("ST3709", $"SortOrder não estritamente crescente em '{raw.SchemaName}.{raw.TypeName}'.");
            }
            prevSort = entry.SortOrder;
            if (entry.LabelId > maxId)
            {
                maxId = entry.LabelId;
            }
        }

        if (raw.NextLabelId <= maxId)
        {
            throw new StrataStorageException("ST3709", $"NextLabelId inconsistente em '{raw.SchemaName}.{raw.TypeName}'.");
        }
        return raw;
    }

    private static int FindRequiredIndex(SqlEnumTypeDefinition def, string label)
    {
        int idx = FindLabelIndex(def.Labels, ValidateLabel(label));
        if (idx < 0)
        {
            throw new StrataStorageException("ST3708", $"Rótulo '{label}' não pertence ao tipo ENUM '{def.QualifiedName}'.");
        }
        return idx;
    }

    private static int FindLabelIndex(IReadOnlyList<SqlEnumLabel> labels, string target)
    {
        for (int i = 0; i < labels.Count; i++)
        {
            if (string.Equals(labels[i].Label, target, StringComparison.Ordinal))
            {
                return i;
            }
        }
        return -1;
    }

    private static (string Schema, string Type, string Key) NormalizeTypeKey(string schemaName, string typeName)
    {
        if (string.IsNullOrWhiteSpace(schemaName))
        {
            throw new StrataStorageException("ST3702", "Nome do schema do tipo ENUM não pode ser vazio.");
        }
        if (string.IsNullOrWhiteSpace(typeName))
        {
            throw new StrataStorageException("ST3702", "Nome do tipo ENUM não pode ser vazio.");
        }

        string schema = schemaName.Trim();
        string type = typeName.Trim();
        return (schema, type, BuildKey(schema, type));
    }

    private static string BuildKey(string schema, string type)
    {
        return $"{schema}.{type}";
    }

    private static string ValidateLabel(string? label)
    {
        if (string.IsNullOrWhiteSpace(label))
        {
            throw new StrataStorageException("ST3702", "Rótulo de ENUM não pode ser nulo ou vazio.");
        }
        return label;
    }
}
