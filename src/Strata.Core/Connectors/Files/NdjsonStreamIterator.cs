using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace Strata.Core.Connectors.Files;

public sealed class NdjsonOptions
{
    public bool SkipEmptyLines { get; init; } = true;
    public int MaxDepth { get; init; } = 64;
    public bool AllowTrailingCommas { get; init; }
    public JsonCommentHandling CommentHandling { get; init; } = JsonCommentHandling.Disallow;
    public int MaxLineLength { get; init; } = 10 * 1024 * 1024;
    public bool FlattenNestedObjects { get; init; }
    public string NestedSeparator { get; init; } = ".";
    public bool RequireObjectRoot { get; init; }

    public void Validate()
    {
        if (MaxDepth <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxDepth), "MaxDepth must be positive.");
        }

        if (MaxLineLength <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxLineLength), "MaxLineLength must be positive.");
        }

        if (string.IsNullOrEmpty(NestedSeparator))
        {
            throw new ArgumentException("NestedSeparator cannot be null or empty.", nameof(NestedSeparator));
        }
    }
}

public sealed record NdjsonRecord(
    long LineNumber,
    long RecordIndex,
    string RawJson,
    JsonValueKind RootKind,
    IReadOnlyDictionary<string, object?> Fields);

public sealed class NdjsonStreamIterator : IDisposable
{
    private readonly TextReader _reader;
    private readonly NdjsonOptions _options;
    private readonly JsonDocumentOptions _jsonOptions;
    private readonly bool _leaveOpen;
    private bool _disposed;
    private bool _bomChecked;
    private long _linesRead;
    private long _recordsYielded;

    public NdjsonStreamIterator(TextReader reader, NdjsonOptions? options = null, bool leaveOpen = false)
    {
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));
        _options = options ?? new NdjsonOptions();
        _options.Validate();
        _leaveOpen = leaveOpen;
        _jsonOptions = new JsonDocumentOptions
        {
            MaxDepth = _options.MaxDepth,
            AllowTrailingCommas = _options.AllowTrailingCommas,
            CommentHandling = _options.CommentHandling
        };
    }

    public long LinesRead => _linesRead;
    public long RecordsYielded => _recordsYielded;

    public bool ReadNext(out NdjsonRecord? record)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!TryReadNext(out record, out string? error))
        {
            if (error is not null)
            {
                throw new FormatException(error);
            }

            return false;
        }

        return true;
    }

    public bool TryReadNext(out NdjsonRecord? record, out string? error)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        record = null;
        error = null;

        while (true)
        {
            string? line = _reader.ReadLine();
            if (line is null)
            {
                return false;
            }

            _linesRead++;
            if (!_bomChecked)
            {
                _bomChecked = true;
                if (line.Length > 0 && line[0] == '\uFEFF')
                {
                    line = line[1..];
                }
            }

            if (line.Length > _options.MaxLineLength)
            {
                error = $"Line {_linesRead} exceeds maximum allowed length of {_options.MaxLineLength} characters.";
                return false;
            }

            if (_options.SkipEmptyLines && string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            return TryParseLine(line, _linesRead, out record, out error);
        }
    }

    public IReadOnlyList<NdjsonRecord> ReadAll()
    {
        var results = new List<NdjsonRecord>();
        while (ReadNext(out NdjsonRecord? record) && record is not null)
        {
            results.Add(record);
        }

        return results;
    }

    public IEnumerable<NdjsonRecord> ReadRecords()
    {
        while (ReadNext(out NdjsonRecord? record) && record is not null)
        {
            yield return record;
        }
    }

    private bool TryParseLine(string line, long lineNumber, out NdjsonRecord? record, out string? error)
    {
        record = null;
        error = null;

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(line, _jsonOptions);
        }
        catch (JsonException ex)
        {
            error = $"Invalid JSON on line {lineNumber}: {ex.Message}";
            return false;
        }

        using (document)
        {
            JsonElement root = document.RootElement;
            if (_options.RequireObjectRoot && root.ValueKind != JsonValueKind.Object)
            {
                error = $"Expected JSON object at line {lineNumber}, found {root.ValueKind}.";
                return false;
            }

            var fields = new Dictionary<string, object?>(StringComparer.Ordinal);
            if (root.ValueKind == JsonValueKind.Object)
            {
                PopulateObjectFields(root, string.Empty, fields);
            }
            else
            {
                fields["$value"] = ConvertElement(root);
            }

            record = new NdjsonRecord(lineNumber, _recordsYielded++, line, root.ValueKind, fields);
            return true;
        }
    }

    private void PopulateObjectFields(JsonElement obj, string prefix, Dictionary<string, object?> target)
    {
        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            string key = prefix.Length == 0 ? prop.Name : $"{prefix}{_options.NestedSeparator}{prop.Name}";
            if (_options.FlattenNestedObjects && prop.Value.ValueKind == JsonValueKind.Object)
            {
                if (!prop.Value.EnumerateObject().MoveNext())
                {
                    target[key] = new Dictionary<string, object?>(StringComparer.Ordinal);
                }
                else
                {
                    PopulateObjectFields(prop.Value, key, target);
                }
            }
            else
            {
                target[key] = ConvertElement(prop.Value);
            }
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
            JsonValueKind.Number => element.TryGetInt64(out long longVal) ? (object)longVal : element.GetDouble(),
            JsonValueKind.Array => ConvertArray(element),
            JsonValueKind.Object => ConvertObject(element),
            _ => element.GetRawText()
        };
    }

    private static List<object?> ConvertArray(JsonElement array)
    {
        var list = new List<object?>(array.GetArrayLength());
        foreach (JsonElement item in array.EnumerateArray())
        {
            list.Add(ConvertElement(item));
        }

        return list;
    }

    private static Dictionary<string, object?> ConvertObject(JsonElement obj)
    {
        var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            dict[prop.Name] = ConvertElement(prop.Value);
        }

        return dict;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (!_leaveOpen)
        {
            _reader.Dispose();
        }
    }
}
