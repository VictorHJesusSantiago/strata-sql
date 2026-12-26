using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;
using Strata.Core.Storage;

namespace Strata.Core.DataTypes.Jsonb;

public enum JsonMergeConflictStrategy
{
    Overwrite = 1,
    KeepExisting = 2,
    ThrowOnConflict = 3
}

public enum JsonArrayMergeMode
{
    Replace = 1,
    Concat = 2,
    UnionDistinct = 3
}

public sealed record JsonMergeOptions(
    JsonMergeConflictStrategy ConflictStrategy = JsonMergeConflictStrategy.Overwrite,
    JsonArrayMergeMode ArrayMode = JsonArrayMergeMode.Replace,
    bool NullRemovesKey = false,
    bool IgnoreNullPatchValues = false,
    int MaxDepth = 64);

/// <summary>
/// Motor de mesclagem, concatenação (||), RFC 7396 JSON Merge Patch,
/// cálculo de diff e remoção de chaves/nulos para colunas JSONB.
/// </summary>
public sealed class JsonObjectMerger
{
    public string ShallowConcatJson(string leftJson, string rightJson)
    {
        JsonNode? left = ParseOrThrow(leftJson, nameof(leftJson));
        JsonNode? right = ParseOrThrow(rightJson, nameof(rightJson));
        JsonNode? merged = ShallowConcat(left, right);
        return merged is null ? "null" : merged.ToJsonString();
    }

    public JsonNode? ShallowConcat(JsonNode? left, JsonNode? right)
    {
        if (left is JsonObject leftObj && right is JsonObject rightObj)
        {
            JsonObject result = new();
            foreach (KeyValuePair<string, JsonNode?> kvp in leftObj)
            {
                result[kvp.Key] = JsonBinaryEncoder.CloneNode(kvp.Value);
            }
            foreach (KeyValuePair<string, JsonNode?> kvp in rightObj)
            {
                result[kvp.Key] = JsonBinaryEncoder.CloneNode(kvp.Value);
            }
            return result;
        }

        if (left is JsonArray leftArr && right is JsonArray rightArr)
        {
            JsonArray result = new();
            foreach (JsonNode? item in leftArr)
            {
                result.Add(JsonBinaryEncoder.CloneNode(item));
            }
            foreach (JsonNode? item in rightArr)
            {
                result.Add(JsonBinaryEncoder.CloneNode(item));
            }
            return result;
        }

        if (left is JsonArray lArr)
        {
            JsonArray result = new();
            foreach (JsonNode? item in lArr)
            {
                result.Add(JsonBinaryEncoder.CloneNode(item));
            }
            result.Add(JsonBinaryEncoder.CloneNode(right));
            return result;
        }

        if (right is JsonArray rArr)
        {
            JsonArray result = new();
            result.Add(JsonBinaryEncoder.CloneNode(left));
            foreach (JsonNode? item in rArr)
            {
                result.Add(JsonBinaryEncoder.CloneNode(item));
            }
            return result;
        }

        return new JsonArray(JsonBinaryEncoder.CloneNode(left), JsonBinaryEncoder.CloneNode(right));
    }

    public string DeepMergeJson(string targetJson, string patchJson, JsonMergeOptions? options = null)
    {
        JsonNode? target = ParseOrThrow(targetJson, nameof(targetJson));
        JsonNode? patch = ParseOrThrow(patchJson, nameof(patchJson));
        JsonNode? merged = DeepMerge(target, patch, options);
        return merged is null ? "null" : merged.ToJsonString();
    }

    public JsonNode? DeepMerge(JsonNode? target, JsonNode? patch, JsonMergeOptions? options = null)
    {
        JsonMergeOptions opts = options ?? new JsonMergeOptions();
        if (opts.MaxDepth < 1 || opts.MaxDepth > 512)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxDepth deve estar entre 1 e 512.");
        }
        return DeepMergeInternal(target, patch, opts, "$", depth: 1);
    }

    public JsonNode? MergeMany(IEnumerable<JsonNode?> documents, JsonMergeOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(documents);
        JsonMergeOptions opts = options ?? new JsonMergeOptions();
        using IEnumerator<JsonNode?> enumerator = documents.GetEnumerator();
        if (!enumerator.MoveNext())
        {
            return new JsonObject();
        }
        JsonNode? acc = JsonBinaryEncoder.CloneNode(enumerator.Current);
        while (enumerator.MoveNext())
        {
            acc = DeepMerge(acc, enumerator.Current, opts);
        }
        return acc;
    }

    public string ApplyMergePatchJson(string targetJson, string rfc7396PatchJson)
    {
        JsonNode? target = ParseOrThrow(targetJson, nameof(targetJson));
        JsonNode? patch = ParseOrThrow(rfc7396PatchJson, nameof(rfc7396PatchJson));
        JsonNode? result = ApplyMergePatch(target, patch);
        return result is null ? "null" : result.ToJsonString();
    }

    public JsonNode? ApplyMergePatch(JsonNode? target, JsonNode? rfc7396Patch, int maxDepth = 64)
    {
        if (maxDepth < 1 || maxDepth > 512)
        {
            throw new ArgumentOutOfRangeException(nameof(maxDepth), "MaxDepth deve estar entre 1 e 512.");
        }
        return ApplyRfc7396Internal(target, rfc7396Patch, depth: 1, maxDepth);
    }

    public JsonNode? ComputeMergePatch(JsonNode? source, JsonNode? target, bool strictRfc7396 = false)
    {
        return ComputeRfc7396Internal(source, target, strictRfc7396, "$", depth: 1, maxDepth: 64);
    }

    public JsonNode? StripKeys(JsonNode? node, IEnumerable<string> keys, bool recursive = false)
    {
        ArgumentNullException.ThrowIfNull(keys);
        HashSet<string> keySet = new(keys, StringComparer.Ordinal);
        return StripKeysInternal(node, keySet, recursive, depth: 1, maxDepth: 64);
    }

    public JsonNode? StripNulls(JsonNode? node, bool recursive = true)
    {
        return StripNullsInternal(node, recursive, depth: 1, maxDepth: 64);
    }

    private JsonNode? DeepMergeInternal(
        JsonNode? target,
        JsonNode? patch,
        JsonMergeOptions opts,
        string path,
        int depth)
    {
        if (depth > opts.MaxDepth)
        {
            throw new StrataStorageException("ST4232", $"Profundidade máxima de mesclagem ({opts.MaxDepth}) excedida em '{path}'.");
        }

        if (patch is null || patch.GetValueKind() == JsonValueKind.Null)
        {
            if (opts.IgnoreNullPatchValues)
            {
                return JsonBinaryEncoder.CloneNode(target);
            }
            if (opts.ConflictStrategy == JsonMergeConflictStrategy.KeepExisting && target is not null)
            {
                return JsonBinaryEncoder.CloneNode(target);
            }
            if (opts.ConflictStrategy == JsonMergeConflictStrategy.ThrowOnConflict && target is not null)
            {
                throw new StrataStorageException("ST4230", $"Conflito de mesclagem em '{path}': patch nulo sobrescreveria valor existente.");
            }
            return null;
        }

        if (target is JsonObject targetObj && patch is JsonObject patchObj)
        {
            JsonObject result = new();
            foreach (KeyValuePair<string, JsonNode?> kvp in targetObj)
            {
                result[kvp.Key] = JsonBinaryEncoder.CloneNode(kvp.Value);
            }

            foreach (KeyValuePair<string, JsonNode?> kvp in patchObj)
            {
                string childPath = $"{path}.{kvp.Key}";
                bool isPatchNull = kvp.Value is null || kvp.Value.GetValueKind() == JsonValueKind.Null;

                if (isPatchNull)
                {
                    if (opts.IgnoreNullPatchValues)
                    {
                        continue;
                    }
                    if (opts.NullRemovesKey)
                    {
                        if (opts.ConflictStrategy == JsonMergeConflictStrategy.KeepExisting && result.ContainsKey(kvp.Key))
                        {
                            continue;
                        }
                        if (opts.ConflictStrategy == JsonMergeConflictStrategy.ThrowOnConflict && result.ContainsKey(kvp.Key))
                        {
                            throw new StrataStorageException("ST4230", $"Conflito em '{childPath}': remoção por nulo rejeitada.");
                        }
                        result.Remove(kvp.Key);
                        continue;
                    }
                }

                if (!result.TryGetPropertyValue(kvp.Key, out JsonNode? existing))
                {
                    result[kvp.Key] = kvp.Value is JsonObject && opts.NullRemovesKey
                        ? DeepMergeInternal(new JsonObject(), kvp.Value, opts, childPath, depth + 1)
                        : JsonBinaryEncoder.CloneNode(kvp.Value);
                }
                else
                {
                    result[kvp.Key] = DeepMergeInternal(existing, kvp.Value, opts, childPath, depth + 1);
                }
            }
            return result;
        }

        if (target is JsonArray targetArr && patch is JsonArray patchArr)
        {
            return MergeArrays(targetArr, patchArr, opts, path);
        }

        if (target is null || target.GetValueKind() == JsonValueKind.Null)
        {
            return JsonBinaryEncoder.CloneNode(patch);
        }

        if (JsonBinaryEncoder.DeepEquals(target, patch))
        {
            return JsonBinaryEncoder.CloneNode(target);
        }

        return opts.ConflictStrategy switch
        {
            JsonMergeConflictStrategy.Overwrite => JsonBinaryEncoder.CloneNode(patch),
            JsonMergeConflictStrategy.KeepExisting => JsonBinaryEncoder.CloneNode(target),
            JsonMergeConflictStrategy.ThrowOnConflict => throw new StrataStorageException("ST4230", $"Conflito de mesclagem em '{path}' entre valores incompatíveis."),
            _ => JsonBinaryEncoder.CloneNode(patch)
        };
    }

    private static JsonArray MergeArrays(JsonArray targetArr, JsonArray patchArr, JsonMergeOptions opts, string path)
    {
        switch (opts.ArrayMode)
        {
            case JsonArrayMergeMode.Replace:
                if (opts.ConflictStrategy == JsonMergeConflictStrategy.KeepExisting)
                {
                    return (JsonArray)targetArr.DeepClone();
                }
                if (opts.ConflictStrategy == JsonMergeConflictStrategy.ThrowOnConflict &&
                    !JsonBinaryEncoder.DeepEquals(targetArr, patchArr))
                {
                    throw new StrataStorageException("ST4230", $"Conflito de array em '{path}' com modo Replace.");
                }
                return (JsonArray)patchArr.DeepClone();

            case JsonArrayMergeMode.Concat:
                JsonArray concat = new();
                foreach (JsonNode? item in targetArr)
                {
                    concat.Add(JsonBinaryEncoder.CloneNode(item));
                }
                foreach (JsonNode? item in patchArr)
                {
                    concat.Add(JsonBinaryEncoder.CloneNode(item));
                }
                return concat;

            case JsonArrayMergeMode.UnionDistinct:
                JsonArray union = new();
                foreach (JsonNode? item in targetArr)
                {
                    if (!ContainsItem(union, item))
                    {
                        union.Add(JsonBinaryEncoder.CloneNode(item));
                    }
                }
                foreach (JsonNode? item in patchArr)
                {
                    if (!ContainsItem(union, item))
                    {
                        union.Add(JsonBinaryEncoder.CloneNode(item));
                    }
                }
                return union;

            default:
                return (JsonArray)patchArr.DeepClone();
        }
    }

    private static bool ContainsItem(JsonArray array, JsonNode? candidate)
    {
        foreach (JsonNode? existing in array)
        {
            if (JsonBinaryEncoder.DeepEquals(existing, candidate))
            {
                return true;
            }
        }
        return false;
    }

    private JsonNode? ApplyRfc7396Internal(JsonNode? target, JsonNode? patch, int depth, int maxDepth)
    {
        if (depth > maxDepth)
        {
            throw new StrataStorageException("ST4232", $"Profundidade máxima RFC 7396 ({maxDepth}) excedida.");
        }
        if (patch is not JsonObject patchObj)
        {
            return JsonBinaryEncoder.CloneNode(patch);
        }

        JsonObject result = new();
        if (target is JsonObject targetObj)
        {
            foreach (KeyValuePair<string, JsonNode?> kvp in targetObj)
            {
                result[kvp.Key] = JsonBinaryEncoder.CloneNode(kvp.Value);
            }
        }

        foreach (KeyValuePair<string, JsonNode?> kvp in patchObj)
        {
            if (kvp.Value is null || kvp.Value.GetValueKind() == JsonValueKind.Null)
            {
                result.Remove(kvp.Key);
            }
            else if (result.TryGetPropertyValue(kvp.Key, out JsonNode? existing))
            {
                result[kvp.Key] = ApplyRfc7396Internal(existing, kvp.Value, depth + 1, maxDepth);
            }
            else
            {
                result[kvp.Key] = ApplyRfc7396Internal(null, kvp.Value, depth + 1, maxDepth);
            }
        }
        return result;
    }

    private JsonNode? ComputeRfc7396Internal(
        JsonNode? source,
        JsonNode? target,
        bool strictRfc7396,
        string path,
        int depth,
        int maxDepth)
    {
        if (depth > maxDepth)
        {
            throw new StrataStorageException("ST4232", $"Profundidade máxima ao calcular diff RFC 7396 ({maxDepth}) excedida em '{path}'.");
        }
        if (target is not JsonObject targetObj)
        {
            return JsonBinaryEncoder.CloneNode(target);
        }

        JsonObject? sourceObj = source as JsonObject;
        JsonObject patch = new();

        if (sourceObj is not null)
        {
            foreach (KeyValuePair<string, JsonNode?> kvp in sourceObj)
            {
                if (!targetObj.ContainsKey(kvp.Key))
                {
                    patch[kvp.Key] = null;
                }
            }
        }

        foreach (KeyValuePair<string, JsonNode?> kvp in targetObj)
        {
            string childPath = $"{path}.{kvp.Key}";
            bool targetValIsNull = kvp.Value is null || kvp.Value.GetValueKind() == JsonValueKind.Null;
            if (targetValIsNull && strictRfc7396)
            {
                throw new StrataStorageException("ST4231", $"RFC 7396 não permite representar propriedade com valor null explícito sem removê-la em '{childPath}'.");
            }

            if (sourceObj is null || !sourceObj.TryGetPropertyValue(kvp.Key, out JsonNode? sourceVal))
            {
                if (!targetValIsNull)
                {
                    patch[kvp.Key] = ComputeRfc7396Internal(null, kvp.Value, strictRfc7396, childPath, depth + 1, maxDepth);
                }
            }
            else if (!JsonBinaryEncoder.DeepEquals(sourceVal, kvp.Value))
            {
                if (targetValIsNull)
                {
                    patch[kvp.Key] = null;
                }
                else
                {
                    patch[kvp.Key] = ComputeRfc7396Internal(sourceVal, kvp.Value, strictRfc7396, childPath, depth + 1, maxDepth);
                }
            }
        }
        return patch;
    }

    private JsonNode? StripKeysInternal(
        JsonNode? node,
        HashSet<string> keySet,
        bool recursive,
        int depth,
        int maxDepth)
    {
        if (depth > maxDepth)
        {
            throw new StrataStorageException("ST4232", $"Profundidade máxima ({maxDepth}) excedida em StripKeys.");
        }
        if (node is JsonObject obj)
        {
            JsonObject result = new();
            foreach (KeyValuePair<string, JsonNode?> kvp in obj)
            {
                if (keySet.Contains(kvp.Key))
                {
                    continue;
                }
                result[kvp.Key] = recursive
                    ? StripKeysInternal(kvp.Value, keySet, recursive: true, depth + 1, maxDepth)
                    : JsonBinaryEncoder.CloneNode(kvp.Value);
            }
            return result;
        }
        if (node is JsonArray arr)
        {
            JsonArray result = new();
            foreach (JsonNode? item in arr)
            {
                if (!recursive && item is not null && item.GetValueKind() == JsonValueKind.String &&
                    keySet.Contains(JsonBinaryEncoder.ExtractString(item)))
                {
                    continue;
                }
                result.Add(recursive
                    ? StripKeysInternal(item, keySet, recursive: true, depth + 1, maxDepth)
                    : JsonBinaryEncoder.CloneNode(item));
            }
            return result;
        }
        return JsonBinaryEncoder.CloneNode(node);
    }

    private JsonNode? StripNullsInternal(JsonNode? node, bool recursive, int depth, int maxDepth)
    {
        if (depth > maxDepth)
        {
            throw new StrataStorageException("ST4232", $"Profundidade máxima ({maxDepth}) excedida em StripNulls.");
        }
        if (node is JsonObject obj)
        {
            JsonObject result = new();
            foreach (KeyValuePair<string, JsonNode?> kvp in obj)
            {
                if (kvp.Value is null || kvp.Value.GetValueKind() == JsonValueKind.Null)
                {
                    continue;
                }
                result[kvp.Key] = recursive
                    ? StripNullsInternal(kvp.Value, recursive: true, depth + 1, maxDepth)
                    : JsonBinaryEncoder.CloneNode(kvp.Value);
            }
            return result;
        }
        if (node is JsonArray arr)
        {
            JsonArray result = new();
            foreach (JsonNode? item in arr)
            {
                result.Add(recursive
                    ? StripNullsInternal(item, recursive: true, depth + 1, maxDepth)
                    : JsonBinaryEncoder.CloneNode(item));
            }
            return result;
        }
        return JsonBinaryEncoder.CloneNode(node);
    }

    private static JsonNode? ParseOrThrow(string json, string paramName)
    {
        if (json is null)
        {
            throw new ArgumentNullException(paramName);
        }
        try
        {
            return JsonNode.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new StrataStorageException("ST4201", $"JSON inválido em '{paramName}': {ex.Message}");
        }
    }
}
