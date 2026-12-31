using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace Strata.Core.Programmability.Tvf;

public sealed record JsonEachRow(
    string Key,
    string? RawValue,
    object? TypedValue,
    string ValueKind,
    int? ArrayIndex,
    string Path,
    string ParentPath,
    int Depth);

public sealed record JsonPathOptions(
    int MaxDepth = 64,
    bool Recursive = false,
    bool IncludeContainers = true,
    string RootPath = "$");

public sealed class JsonEachTableFunction
{
    public IReadOnlyList<JsonEachRow> Expand(string json, JsonPathOptions? options = null)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new ArgumentException("JSON input cannot be null or whitespace.", nameof(json));
        }

        JsonPathOptions effective = options ?? new JsonPathOptions();
        if (effective.MaxDepth < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxDepth cannot be negative.");
        }

        using JsonDocument doc = JsonDocument.Parse(json);
        List<JsonEachRow> rows = new();
        ExpandElement(doc.RootElement, effective.RootPath, effective, 0, rows);
        return rows;
    }

    public IReadOnlyList<JsonEachRow> ExpandObject(
        string json,
        string? propertyPath = null,
        JsonPathOptions? options = null)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new ArgumentException("JSON input cannot be null or whitespace.", nameof(json));
        }

        JsonPathOptions effective = options ?? new JsonPathOptions();
        using JsonDocument doc = JsonDocument.Parse(json);
        string resolvedPath = string.IsNullOrWhiteSpace(propertyPath) ? "$" : propertyPath;
        JsonElement target = ResolvePath(doc.RootElement, resolvedPath);

        List<JsonEachRow> rows = new();
        JsonPathOptions adjusted = effective with { RootPath = resolvedPath };
        ExpandElement(target, resolvedPath, adjusted, 0, rows);
        return rows;
    }

    public IReadOnlyList<JsonEachRow> ExpandTree(string json, int maxDepth = 32)
    {
        return Expand(json, new JsonPathOptions(MaxDepth: maxDepth, Recursive: true, IncludeContainers: true));
    }

    public IReadOnlyDictionary<string, object?> FlattenScalarLeaves(string json, int maxDepth = 32)
    {
        IReadOnlyList<JsonEachRow> rows = Expand(
            json,
            new JsonPathOptions(MaxDepth: maxDepth, Recursive: true, IncludeContainers: false));

        Dictionary<string, object?> map = new(StringComparer.Ordinal);
        foreach (JsonEachRow row in rows)
        {
            map[row.Path] = row.TypedValue;
        }

        return map;
    }

    public int CountNodes(string json, string? valueKindFilter = null, bool recursive = true)
    {
        IReadOnlyList<JsonEachRow> rows = Expand(
            json,
            new JsonPathOptions(Recursive: recursive, IncludeContainers: true));

        if (string.IsNullOrWhiteSpace(valueKindFilter))
        {
            return rows.Count;
        }

        return rows.Count(r => string.Equals(r.ValueKind, valueKindFilter, StringComparison.OrdinalIgnoreCase));
    }

    public static JsonElement ResolvePath(JsonElement root, string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path == "$")
        {
            return root;
        }

        if (!path.StartsWith('$'))
        {
            throw new FormatException($"JSON path '{path}' must start with '$'.");
        }

        JsonElement current = root;
        int i = 1;
        while (i < path.Length)
        {
            if (path[i] == '.')
            {
                i++;
                int start = i;
                while (i < path.Length && path[i] != '.' && path[i] != '[')
                {
                    i++;
                }

                string segment = path[start..i];
                if (segment.Length == 0)
                {
                    throw new FormatException($"Empty property segment in JSON path '{path}'.");
                }

                if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(segment, out JsonElement next))
                {
                    throw new KeyNotFoundException($"Property '{segment}' not found while resolving '{path}'.");
                }

                current = next;
            }
            else if (path[i] == '[')
            {
                int close = path.IndexOf(']', i + 1);
                if (close < 0)
                {
                    throw new FormatException($"Unclosed '[' in JSON path '{path}'.");
                }

                string token = path[(i + 1)..close];
                if (!int.TryParse(token, out int index) || index < 0)
                {
                    throw new FormatException($"Invalid array index '{token}' in JSON path '{path}'.");
                }

                if (current.ValueKind != JsonValueKind.Array || index >= current.GetArrayLength())
                {
                    throw new IndexOutOfRangeException($"Array index {index} out of bounds while resolving '{path}'.");
                }

                current = current[index];
                i = close + 1;
            }
            else
            {
                throw new FormatException($"Unexpected character '{path[i]}' at index {i} in JSON path '{path}'.");
            }
        }

        return current;
    }

    private static void ExpandElement(
        JsonElement element,
        string currentPath,
        JsonPathOptions options,
        int depth,
        List<JsonEachRow> rows)
    {
        if (depth > options.MaxDepth)
        {
            throw new InvalidOperationException($"JSON nesting depth exceeded MaxDepth of {options.MaxDepth}.");
        }

        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty prop in element.EnumerateObject())
            {
                string childPath = FormatChildPath(currentPath, prop.Name, null);
                AddRowIfIncluded(prop.Name, prop.Value, null, childPath, currentPath, depth + 1, options, rows);
                if (options.Recursive && IsContainer(prop.Value.ValueKind))
                {
                    ExpandElement(prop.Value, childPath, options, depth + 1, rows);
                }
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            int index = 0;
            foreach (JsonElement item in element.EnumerateArray())
            {
                string childPath = FormatChildPath(currentPath, null, index);
                AddRowIfIncluded(index.ToString(), item, index, childPath, currentPath, depth + 1, options, rows);
                if (options.Recursive && IsContainer(item.ValueKind))
                {
                    ExpandElement(item, childPath, options, depth + 1, rows);
                }

                index++;
            }
        }
        else
        {
            AddRowIfIncluded("$", element, null, currentPath, currentPath, depth, options, rows);
        }
    }

    private static void AddRowIfIncluded(
        string key,
        JsonElement value,
        int? arrayIndex,
        string path,
        string parentPath,
        int depth,
        JsonPathOptions options,
        List<JsonEachRow> rows)
    {
        if (depth > options.MaxDepth)
        {
            throw new InvalidOperationException($"JSON nesting depth exceeded MaxDepth of {options.MaxDepth}.");
        }

        bool container = IsContainer(value.ValueKind);
        if (container && !options.IncludeContainers)
        {
            return;
        }

        string? raw = value.ValueKind == JsonValueKind.Null ? null : value.GetRawText();
        object? typed = ExtractTypedValue(value);
        rows.Add(new JsonEachRow(key, raw, typed, value.ValueKind.ToString().ToLowerInvariant(), arrayIndex, path, parentPath, depth));
    }

    private static bool IsContainer(JsonValueKind kind) =>
        kind == JsonValueKind.Object || kind == JsonValueKind.Array;

    private static string FormatChildPath(string parentPath, string? propertyName, int? arrayIndex)
    {
        if (arrayIndex.HasValue)
        {
            return $"{parentPath}[{arrayIndex.Value}]";
        }

        string name = propertyName ?? string.Empty;
        bool simple = name.Length > 0 && name.All(c => char.IsLetterOrDigit(c) || c == '_');
        if (simple)
        {
            return $"{parentPath}.{name}";
        }

        string escaped = name.Replace("'", "\\'");
        return $"{parentPath}['{escaped}']";
    }

    private static object? ExtractTypedValue(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.String => element.GetString(),
        JsonValueKind.Number when element.TryGetInt64(out long l) => l,
        JsonValueKind.Number => element.GetDouble(),
        _ => element.GetRawText(),
    };
}
