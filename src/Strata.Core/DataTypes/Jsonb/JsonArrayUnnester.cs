using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Strata.Core.Catalog;
using Strata.Core.Engine;
using Strata.Core.Storage;

namespace Strata.Core.DataTypes.Jsonb;

public enum JsonNodeKind
{
    Null = 0,
    Boolean = 1,
    Number = 2,
    String = 3,
    Array = 4,
    Object = 5
}

public sealed record UnnestedArrayElement(
    int Ordinal,
    int ZeroBasedIndex,
    JsonNode? Value,
    string? TextValue,
    JsonNodeKind Kind);

public sealed record UnnestedObjectEntry(
    int Ordinal,
    string Key,
    JsonNode? Value,
    string? TextValue,
    JsonNodeKind Kind);

public sealed record FlattenedJsonRow(
    string Path,
    int Depth,
    string? ParentKey,
    int? ArrayIndex,
    JsonNode? Value,
    string? TextValue,
    JsonNodeKind Kind);

public sealed record JsonColumnProjection(
    string OutputColumn,
    string JsonPath,
    ColumnType TargetType,
    bool IsRequired = false,
    DbValue? DefaultValue = null);

/// <summary>
/// Funções tabulares de expansão JSONB para SQL (jsonb_array_elements, jsonb_each,
/// achatamento recursivo FLATTEN, projeção jsonb_to_recordset e junção LATERAL).
/// </summary>
public sealed class JsonArrayUnnester
{
    private readonly JsonPathQueryEngine _pathEngine;

    public JsonArrayUnnester(JsonPathQueryEngine? pathEngine = null)
    {
        _pathEngine = pathEngine ?? new JsonPathQueryEngine();
    }

    public IReadOnlyList<UnnestedArrayElement> UnnestArrayJson(
        string json,
        string? arrayPath = null,
        bool errorOnNonArray = true,
        bool treatNullAsEmpty = true)
    {
        if (json is null)
        {
            throw new ArgumentNullException(nameof(json));
        }
        JsonNode? root = ParseJsonOrThrow(json);
        return UnnestArray(root, arrayPath, errorOnNonArray, treatNullAsEmpty);
    }

    public IReadOnlyList<UnnestedArrayElement> UnnestArray(
        JsonNode? root,
        string? arrayPath = null,
        bool errorOnNonArray = true,
        bool treatNullAsEmpty = true)
    {
        JsonNode? target = ResolveTargetNode(root, arrayPath, out bool found);
        if (!found || target is null || target.GetValueKind() == JsonValueKind.Null)
        {
            if (treatNullAsEmpty)
            {
                return Array.Empty<UnnestedArrayElement>();
            }
            throw new StrataStorageException("ST4240", "Não é possível expandir valor JSON nulo como array.");
        }

        if (target is not JsonArray arr)
        {
            if (!errorOnNonArray)
            {
                return Array.Empty<UnnestedArrayElement>();
            }
            throw new StrataStorageException("ST4240", $"Esperado array JSONB para unnest, encontrado {GetKind(target)}.");
        }

        List<UnnestedArrayElement> rows = new(arr.Count);
        for (int i = 0; i < arr.Count; i++)
        {
            JsonNode? item = JsonBinaryEncoder.CloneNode(arr[i]);
            rows.Add(new UnnestedArrayElement(
                Ordinal: i + 1,
                ZeroBasedIndex: i,
                Value: item,
                TextValue: ExtractTextRepresentation(item),
                Kind: GetKind(item)));
        }
        return rows;
    }

    public IReadOnlyList<UnnestedObjectEntry> UnnestObjectJson(
        string json,
        string? objectPath = null,
        bool sortKeys = false,
        bool errorOnNonObject = true,
        bool treatNullAsEmpty = true)
    {
        if (json is null)
        {
            throw new ArgumentNullException(nameof(json));
        }
        JsonNode? root = ParseJsonOrThrow(json);
        return UnnestObject(root, objectPath, sortKeys, errorOnNonObject, treatNullAsEmpty);
    }

    public IReadOnlyList<UnnestedObjectEntry> UnnestObject(
        JsonNode? root,
        string? objectPath = null,
        bool sortKeys = false,
        bool errorOnNonObject = true,
        bool treatNullAsEmpty = true)
    {
        JsonNode? target = ResolveTargetNode(root, objectPath, out bool found);
        if (!found || target is null || target.GetValueKind() == JsonValueKind.Null)
        {
            if (treatNullAsEmpty)
            {
                return Array.Empty<UnnestedObjectEntry>();
            }
            throw new StrataStorageException("ST4240", "Não é possível expandir valor JSON nulo como objeto.");
        }

        if (target is not JsonObject obj)
        {
            if (!errorOnNonObject)
            {
                return Array.Empty<UnnestedObjectEntry>();
            }
            throw new StrataStorageException("ST4240", $"Esperado objeto JSONB para jsonb_each, encontrado {GetKind(target)}.");
        }

        List<KeyValuePair<string, JsonNode?>> pairs = new(obj);
        if (sortKeys)
        {
            pairs.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
        }

        List<UnnestedObjectEntry> rows = new(pairs.Count);
        for (int i = 0; i < pairs.Count; i++)
        {
            JsonNode? val = JsonBinaryEncoder.CloneNode(pairs[i].Value);
            rows.Add(new UnnestedObjectEntry(
                Ordinal: i + 1,
                Key: pairs[i].Key,
                Value: val,
                TextValue: ExtractTextRepresentation(val),
                Kind: GetKind(val)));
        }
        return rows;
    }

    public IReadOnlyList<FlattenedJsonRow> Flatten(
        JsonNode? root,
        bool includeContainers = false,
        bool preserveEmptyContainers = true,
        int maxDepth = 64)
    {
        if (maxDepth < 1 || maxDepth > 512)
        {
            throw new ArgumentOutOfRangeException(nameof(maxDepth), "MaxDepth deve estar entre 1 e 512.");
        }
        List<FlattenedJsonRow> rows = new();
        FlattenRecursive(
            node: root,
            path: "$",
            depth: 0,
            parentKey: null,
            arrayIndex: null,
            includeContainers,
            preserveEmptyContainers,
            maxDepth,
            rows);
        return rows;
    }

    public IReadOnlyList<IReadOnlyDictionary<string, DbValue>> ProjectToRecordSet(
        JsonNode? rootArray,
        IReadOnlyList<JsonColumnProjection> projections,
        bool strictTypes = false)
    {
        ArgumentNullException.ThrowIfNull(projections);
        if (projections.Count == 0)
        {
            throw new StrataStorageException("ST4241", "Projeção jsonb_to_recordset requer ao menos uma coluna.");
        }

        HashSet<string> seenCols = new(StringComparer.OrdinalIgnoreCase);
        List<(JsonColumnProjection Spec, CompiledJsonPath Compiled)> compiled = new(projections.Count);
        foreach (JsonColumnProjection proj in projections)
        {
            if (string.IsNullOrWhiteSpace(proj.OutputColumn))
            {
                throw new StrataStorageException("ST4241", "Nome de coluna de saída não pode ser vazio.");
            }
            if (!seenCols.Add(proj.OutputColumn.Trim()))
            {
                throw new StrataStorageException("ST4241", $"Coluna duplicada na projeção: '{proj.OutputColumn}'.");
            }
            compiled.Add((proj, _pathEngine.Compile(proj.JsonPath)));
        }

        if (rootArray is null || rootArray.GetValueKind() == JsonValueKind.Null)
        {
            return Array.Empty<IReadOnlyDictionary<string, DbValue>>();
        }
        if (rootArray is not JsonArray arr)
        {
            throw new StrataStorageException("ST4240", $"jsonb_to_recordset esperava array raiz, encontrado {GetKind(rootArray)}.");
        }

        List<IReadOnlyDictionary<string, DbValue>> resultRows = new(arr.Count);
        for (int rowIdx = 0; rowIdx < arr.Count; rowIdx++)
        {
            JsonNode? element = arr[rowIdx];
            Dictionary<string, DbValue> row = new(compiled.Count, StringComparer.OrdinalIgnoreCase);
            foreach ((JsonColumnProjection spec, CompiledJsonPath path) in compiled)
            {
                IReadOnlyList<JsonNode?> matches = _pathEngine.Evaluate(element, path);
                if (matches.Count > 1)
                {
                    throw new StrataStorageException("ST4242", $"Caminho '{spec.JsonPath}' retornou múltiplos valores ({matches.Count}) na linha {rowIdx}.");
                }

                JsonNode? rawVal = matches.Count == 1 ? matches[0] : null;
                if (rawVal is null || rawVal.GetValueKind() == JsonValueKind.Null)
                {
                    if (spec.DefaultValue is not null)
                    {
                        row[spec.OutputColumn] = spec.DefaultValue;
                    }
                    else if (spec.IsRequired)
                    {
                        throw new StrataStorageException("ST4243", $"Coluna obrigatória '{spec.OutputColumn}' ausente ou nula na linha {rowIdx}.");
                    }
                    else
                    {
                        row[spec.OutputColumn] = DbValue.Null(spec.TargetType);
                    }
                    continue;
                }

                row[spec.OutputColumn] = ConvertToDbValue(rawVal, spec.TargetType, spec.OutputColumn, rowIdx, strictTypes);
            }
            resultRows.Add(row);
        }
        return resultRows;
    }

    public IReadOnlyList<(TRow Row, UnnestedArrayElement? Element)> LateralJoin<TRow>(
        IEnumerable<TRow> rows,
        Func<TRow, JsonNode?> arraySelector,
        bool leftJoinPreserveEmpty = false,
        bool errorOnNonArray = true)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(arraySelector);

        List<(TRow Row, UnnestedArrayElement? Element)> output = new();
        foreach (TRow row in rows)
        {
            JsonNode? arrayNode = arraySelector(row);
            IReadOnlyList<UnnestedArrayElement> unnested = UnnestArray(
                arrayNode,
                arrayPath: null,
                errorOnNonArray: errorOnNonArray,
                treatNullAsEmpty: true);

            if (unnested.Count == 0)
            {
                if (leftJoinPreserveEmpty)
                {
                    output.Add((row, null));
                }
            }
            else
            {
                foreach (UnnestedArrayElement elem in unnested)
                {
                    output.Add((row, elem));
                }
            }
        }
        return output;
    }

    public static JsonNodeKind GetKind(JsonNode? node)
    {
        if (node is null)
        {
            return JsonNodeKind.Null;
        }
        return node.GetValueKind() switch
        {
            JsonValueKind.Null or JsonValueKind.Undefined => JsonNodeKind.Null,
            JsonValueKind.True or JsonValueKind.False => JsonNodeKind.Boolean,
            JsonValueKind.Number => JsonNodeKind.Number,
            JsonValueKind.String => JsonNodeKind.String,
            JsonValueKind.Array => JsonNodeKind.Array,
            JsonValueKind.Object => JsonNodeKind.Object,
            _ => JsonNodeKind.Null
        };
    }

    public static string? ExtractTextRepresentation(JsonNode? node)
    {
        if (node is null || node.GetValueKind() == JsonValueKind.Null)
        {
            return null;
        }
        return node.GetValueKind() switch
        {
            JsonValueKind.String => JsonBinaryEncoder.ExtractString(node),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => node.ToJsonString()
        };
    }

    private JsonNode? ResolveTargetNode(JsonNode? root, string? path, out bool found)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Trim() == "$")
        {
            found = true;
            return root;
        }
        IReadOnlyList<JsonNode?> matches = _pathEngine.Evaluate(root, path);
        if (matches.Count == 0)
        {
            found = false;
            return null;
        }
        if (matches.Count > 1)
        {
            throw new StrataStorageException("ST4242", $"Caminho '{path}' retornou múltiplos nós ({matches.Count}) para unnest.");
        }
        found = true;
        return matches[0];
    }

    private void FlattenRecursive(
        JsonNode? node,
        string path,
        int depth,
        string? parentKey,
        int? arrayIndex,
        bool includeContainers,
        bool preserveEmptyContainers,
        int maxDepth,
        List<FlattenedJsonRow> rows)
    {
        if (depth > maxDepth)
        {
            throw new StrataStorageException("ST4245", $"Profundidade máxima de achatamento ({maxDepth}) excedida em '{path}'.");
        }

        if (node is JsonObject obj)
        {
            if (includeContainers || (preserveEmptyContainers && obj.Count == 0))
            {
                rows.Add(new FlattenedJsonRow(
                    path,
                    depth,
                    parentKey,
                    arrayIndex,
                    JsonBinaryEncoder.CloneNode(obj),
                    obj.ToJsonString(),
                    JsonNodeKind.Object));
            }
            foreach (KeyValuePair<string, JsonNode?> kvp in obj)
            {
                string childPath = FormatMemberPath(path, kvp.Key);
                FlattenRecursive(
                    kvp.Value,
                    childPath,
                    depth + 1,
                    kvp.Key,
                    arrayIndex: null,
                    includeContainers,
                    preserveEmptyContainers,
                    maxDepth,
                    rows);
            }
            return;
        }

        if (node is JsonArray arr)
        {
            if (includeContainers || (preserveEmptyContainers && arr.Count == 0))
            {
                rows.Add(new FlattenedJsonRow(
                    path,
                    depth,
                    parentKey,
                    arrayIndex,
                    JsonBinaryEncoder.CloneNode(arr),
                    arr.ToJsonString(),
                    JsonNodeKind.Array));
            }
            for (int i = 0; i < arr.Count; i++)
            {
                FlattenRecursive(
                    arr[i],
                    $"{path}[{i}]",
                    depth + 1,
                    parentKey,
                    i,
                    includeContainers,
                    preserveEmptyContainers,
                    maxDepth,
                    rows);
            }
            return;
        }

        JsonNode? cloned = JsonBinaryEncoder.CloneNode(node);
        rows.Add(new FlattenedJsonRow(
            path,
            depth,
            parentKey,
            arrayIndex,
            cloned,
            ExtractTextRepresentation(cloned),
            GetKind(cloned)));
    }

    private static DbValue ConvertToDbValue(
        JsonNode node,
        ColumnType targetType,
        string colName,
        int rowIndex,
        bool strictTypes)
    {
        JsonValueKind kind = node.GetValueKind();
        switch (targetType)
        {
            case ColumnType.Text:
                if (kind == JsonValueKind.String)
                {
                    return DbValue.FromText(JsonBinaryEncoder.ExtractString(node));
                }
                if (!strictTypes)
                {
                    return DbValue.FromText(ExtractTextRepresentation(node) ?? string.Empty);
                }
                break;

            case ColumnType.Int:
                if (kind == JsonValueKind.Number &&
                    JsonBinaryEncoder.TryExtractNumeric(node, out decimal decInt, out double dblInt, out bool isIntegral) &&
                    isIntegral)
                {
                    if (decInt != 0m || dblInt == 0.0)
                    {
                        if (decInt >= long.MinValue && decInt <= long.MaxValue)
                        {
                            return DbValue.FromInt((long)decInt);
                        }
                    }
                    else if (dblInt >= long.MinValue && dblInt < 9223372036854775808.0)
                    {
                        return DbValue.FromInt((long)dblInt);
                    }
                }
                if (!strictTypes && kind == JsonValueKind.String &&
                    long.TryParse(JsonBinaryEncoder.ExtractString(node), NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedInt))
                {
                    return DbValue.FromInt(parsedInt);
                }
                break;

            case ColumnType.Real:
                if (kind == JsonValueKind.Number &&
                    JsonBinaryEncoder.TryExtractNumeric(node, out _, out double dblVal, out _))
                {
                    return DbValue.FromReal(dblVal);
                }
                if (!strictTypes && kind == JsonValueKind.String &&
                    double.TryParse(JsonBinaryEncoder.ExtractString(node), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsedDbl) &&
                    double.IsFinite(parsedDbl))
                {
                    return DbValue.FromReal(parsedDbl);
                }
                break;

            case ColumnType.Bool:
                if (kind is JsonValueKind.True or JsonValueKind.False)
                {
                    return DbValue.FromBool(kind == JsonValueKind.True);
                }
                if (!strictTypes && kind == JsonValueKind.String)
                {
                    string s = JsonBinaryEncoder.ExtractString(node).Trim();
                    if (string.Equals(s, "true", StringComparison.OrdinalIgnoreCase) || s == "1")
                    {
                        return DbValue.FromBool(true);
                    }
                    if (string.Equals(s, "false", StringComparison.OrdinalIgnoreCase) || s == "0")
                    {
                        return DbValue.FromBool(false);
                    }
                }
                break;
        }

        throw new StrataStorageException("ST4244", $"Não foi possível converter '{colName}' (linha {rowIndex}, tipo JSON {GetKind(node)}) para {targetType}.");
    }

    private static string FormatMemberPath(string parentPath, string key)
    {
        if (key.Length > 0 && IsSimpleIdentifier(key))
        {
            return $"{parentPath}.{key}";
        }
        return $"{parentPath}[\"{key.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal)}\"]";
    }

    private static bool IsSimpleIdentifier(string key)
    {
        if (key.Length == 0 || (!char.IsLetter(key[0]) && key[0] != '_'))
        {
            return false;
        }
        for (int i = 1; i < key.Length; i++)
        {
            if (!char.IsLetterOrDigit(key[i]) && key[i] != '_')
            {
                return false;
            }
        }
        return true;
    }

    private static JsonNode? ParseJsonOrThrow(string json)
    {
        try
        {
            return JsonNode.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new StrataStorageException("ST4201", $"JSON inválido para unnest: {ex.Message}");
        }
    }
}
