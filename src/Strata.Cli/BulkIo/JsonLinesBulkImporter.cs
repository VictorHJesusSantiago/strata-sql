using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;

namespace Strata.Cli.BulkIo;

public sealed record JsonLinesImportOptions
{
    public int MaxDepth { get; init; } = 32;
    public bool SkipBlankLines { get; init; } = true;
    public bool StrictUniformSchema { get; init; }
    public bool FlattenNestedObjects { get; init; } = true;
    public int MaxLineBytes { get; init; } = 2_097_152;
    public bool StopOnFirstError { get; init; }
}

public sealed record JsonLinesImportError(int LineNumber, string Message);

public sealed record JsonLinesImportResult(
    IReadOnlyList<string> Columns,
    IReadOnlyList<object?[]> Rows,
    int RecordsProcessed,
    int BlankLinesSkipped,
    IReadOnlyList<JsonLinesImportError> Errors)
{
    public bool HasErrors => Errors.Count > 0;
}

public sealed class JsonLinesBulkImporter
{
    public JsonLinesImportResult Import(string jsonLinesContent, JsonLinesImportOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(jsonLinesContent);
        using var reader = new StringReader(jsonLinesContent);
        return Import(reader, options);
    }

    public JsonLinesImportResult Import(TextReader reader, JsonLinesImportOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(reader);
        JsonLinesImportOptions cfg = options ?? new JsonLinesImportOptions();
        ValidateOptions(cfg);

        var columns = new List<string>();
        var columnIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        var rawRecords = new List<Dictionary<string, object?>>();
        var errors = new List<JsonLinesImportError>();
        int lineNumber = 0;
        int blankSkipped = 0;
        bool schemaLocked = false;

        var docOptions = new JsonDocumentOptions
        {
            AllowTrailingCommas = false,
            CommentHandling = JsonCommentHandling.Disallow,
            MaxDepth = cfg.MaxDepth
        };

        while (true)
        {
            string? line = reader.ReadLine();
            if (line is null)
            {
                break;
            }

            lineNumber++;
            if (string.IsNullOrWhiteSpace(line))
            {
                if (cfg.SkipBlankLines)
                {
                    blankSkipped++;
                    continue;
                }

                errors.Add(new JsonLinesImportError(lineNumber, "Empty line encountered."));
                if (cfg.StopOnFirstError)
                {
                    break;
                }

                continue;
            }

            int byteCount = Encoding.UTF8.GetByteCount(line);
            if (byteCount > cfg.MaxLineBytes)
            {
                errors.Add(new JsonLinesImportError(
                    lineNumber,
                    $"Line size ({byteCount} bytes) exceeds maximum allowed ({cfg.MaxLineBytes} bytes)."));
                if (cfg.StopOnFirstError)
                {
                    break;
                }

                continue;
            }

            Dictionary<string, object?>? record = ParseRecord(line, lineNumber, docOptions, cfg, errors);
            if (record is null)
            {
                if (cfg.StopOnFirstError)
                {
                    break;
                }

                continue;
            }

            if (cfg.StrictUniformSchema && schemaLocked)
            {
                string? schemaMismatch = CheckSchemaMismatch(columnIndex, record);
                if (schemaMismatch is not null)
                {
                    errors.Add(new JsonLinesImportError(lineNumber, schemaMismatch));
                    if (cfg.StopOnFirstError)
                    {
                        break;
                    }

                    continue;
                }
            }

            foreach (string key in record.Keys)
            {
                if (!columnIndex.ContainsKey(key))
                {
                    columnIndex[key] = columns.Count;
                    columns.Add(key);
                }
            }

            if (!schemaLocked && cfg.StrictUniformSchema)
            {
                schemaLocked = true;
            }

            rawRecords.Add(record);
        }

        var rows = new List<object?[]>(rawRecords.Count);
        foreach (Dictionary<string, object?> rec in rawRecords)
        {
            var row = new object?[columns.Count];
            foreach (KeyValuePair<string, object?> kvp in rec)
            {
                row[columnIndex[kvp.Key]] = kvp.Value;
            }

            rows.Add(row);
        }

        return new JsonLinesImportResult(columns, rows, rawRecords.Count, blankSkipped, errors);
    }

    public IReadOnlyDictionary<string, string> InferColumnTypes(JsonLinesImportResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var types = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int col = 0; col < result.Columns.Count; col++)
        {
            string current = "NULL";
            foreach (object?[] row in result.Rows)
            {
                if (col >= row.Length || row[col] is null)
                {
                    continue;
                }

                string incoming = row[col] switch
                {
                    bool => "BOOLEAN",
                    long => "BIGINT",
                    int => "INT",
                    double => "DOUBLE",
                    _ => "TEXT"
                };

                current = WidenType(current, incoming);
                if (string.Equals(current, "TEXT", StringComparison.Ordinal))
                {
                    break;
                }
            }

            types[result.Columns[col]] = current;
        }

        return types;
    }

    private static void ValidateOptions(JsonLinesImportOptions cfg)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(cfg.MaxDepth, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(cfg.MaxLineBytes, 1);
    }

    private static Dictionary<string, object?>? ParseRecord(
        string line,
        int lineNumber,
        JsonDocumentOptions docOptions,
        JsonLinesImportOptions cfg,
        List<JsonLinesImportError> errors)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(line, docOptions);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                errors.Add(new JsonLinesImportError(
                    lineNumber,
                    $"Expected JSON object per line, found {doc.RootElement.ValueKind}."));
                return null;
            }

            var target = new Dictionary<string, object?>(StringComparer.Ordinal);
            ExtractObject(doc.RootElement, string.Empty, cfg.FlattenNestedObjects, target);
            return target;
        }
        catch (JsonException ex)
        {
            errors.Add(new JsonLinesImportError(lineNumber, $"Invalid JSON: {ex.Message}"));
            return null;
        }
    }

    private static void ExtractObject(
        JsonElement obj,
        string prefix,
        bool flatten,
        Dictionary<string, object?> target)
    {
        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            string key = string.IsNullOrEmpty(prefix) ? prop.Name : $"{prefix}.{prop.Name}";
            JsonElement val = prop.Value;

            if (val.ValueKind == JsonValueKind.Object && flatten)
            {
                ExtractObject(val, key, true, target);
                continue;
            }

            target[key] = ConvertElement(val);
        }
    }

    private static object? ConvertElement(JsonElement element)
    {
        return element.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String => element.GetString(),
            JsonValueKind.Number => element.TryGetInt64(out long l) ? (object)l : element.GetDouble(),
            JsonValueKind.Array or JsonValueKind.Object => element.GetRawText(),
            _ => element.GetRawText()
        };
    }

    private static string? CheckSchemaMismatch(
        Dictionary<string, int> expectedColumns,
        Dictionary<string, object?> record)
    {
        foreach (string key in record.Keys)
        {
            if (!expectedColumns.ContainsKey(key))
            {
                return $"Unexpected field '{key}' violates strict uniform schema.";
            }
        }

        if (record.Count != expectedColumns.Count)
        {
            foreach (string col in expectedColumns.Keys)
            {
                if (!record.ContainsKey(col))
                {
                    return $"Missing required field '{col}' violates strict uniform schema.";
                }
            }
        }

        return null;
    }

    private static string WidenType(string current, string incoming)
    {
        if (string.Equals(current, "NULL", StringComparison.Ordinal))
        {
            return incoming;
        }

        if (string.Equals(current, incoming, StringComparison.Ordinal))
        {
            return current;
        }

        return (current, incoming) switch
        {
            ("INT", "BIGINT") or ("BIGINT", "INT") => "BIGINT",
            ("INT", "DOUBLE") or ("DOUBLE", "INT") => "DOUBLE",
            ("BIGINT", "DOUBLE") or ("DOUBLE", "BIGINT") => "DOUBLE",
            _ => "TEXT"
        };
    }
}
