using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace Strata.Core.Connectors.Cdc;

public sealed record DebeziumSourceMetadata(
    string Connector,
    string Name,
    long TsMs,
    string Database,
    string Schema,
    string Table,
    long TxId,
    long Lsn,
    string Snapshot);

public sealed record DebeziumEnvelope(
    string Op,
    IReadOnlyDictionary<string, object?>? Before,
    IReadOnlyDictionary<string, object?>? After,
    DebeziumSourceMetadata Source,
    long TsMs,
    IReadOnlyDictionary<string, object?>? Transaction);

public sealed class DebeziumStyleEnvelopeFormatter
{
    private const string RedactedMarker = "***REDACTED***";
    private readonly string _connectorName;
    private readonly string _logicalName;
    private readonly string _database;
    private readonly string _snapshotMode;
    private readonly HashSet<string> _redactedColumns = new(StringComparer.OrdinalIgnoreCase);

    public DebeziumStyleEnvelopeFormatter(
        string connectorName = "strata-sql",
        string logicalName = "strata-cdc",
        string database = "strata",
        string snapshotMode = "false")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectorName);
        ArgumentException.ThrowIfNullOrWhiteSpace(logicalName);
        ArgumentException.ThrowIfNullOrWhiteSpace(database);
        ArgumentException.ThrowIfNullOrWhiteSpace(snapshotMode);

        _connectorName = connectorName;
        _logicalName = logicalName;
        _database = database;
        _snapshotMode = snapshotMode;
    }

    public void AddRedactedColumn(string columnName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(columnName);
        _redactedColumns.Add(columnName);
    }

    public bool RemoveRedactedColumn(string columnName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(columnName);
        return _redactedColumns.Remove(columnName);
    }

    public DebeziumEnvelope Format(LogicalDecodingRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        string op = MapOperationCode(record.Operation);
        long tsMs = record.TimestampUtc.ToUnixTimeMilliseconds();

        var source = new DebeziumSourceMetadata(
            _connectorName,
            _logicalName,
            tsMs,
            _database,
            record.Schema,
            record.Table,
            record.TransactionId,
            record.Lsn,
            _snapshotMode);

        IReadOnlyDictionary<string, object?>? before = NormalizeRow(record.Before);
        IReadOnlyDictionary<string, object?>? after = NormalizeRow(record.After);
        var transaction = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = record.TransactionId.ToString(),
            ["total_order"] = record.Lsn
        };

        return new DebeziumEnvelope(op, before, after, source, tsMs, transaction);
    }

    public string FormatToJson(LogicalDecodingRecord record, bool indented = false)
    {
        DebeziumEnvelope envelope = Format(record);
        using var stream = new MemoryStream();
        using var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = indented });
        WriteEnvelopePayload(writer, envelope);
        writer.Flush();
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    public string FormatWithSchemaJson(
        LogicalDecodingRecord record,
        IReadOnlyDictionary<string, string>? columnTypes = null,
        bool indented = false)
    {
        DebeziumEnvelope envelope = Format(record);
        using var stream = new MemoryStream();
        using var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = indented });
        writer.WriteStartObject();
        writer.WritePropertyName("schema");
        WriteSchemaDescriptor(writer, record.Schema, record.Table, columnTypes);
        writer.WritePropertyName("payload");
        WriteEnvelopePayload(writer, envelope);
        writer.WriteEndObject();
        writer.Flush();
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    public string BuildRecordKeyJson(LogicalDecodingRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        IReadOnlyDictionary<string, object?>? sourceRow = record.After ?? record.Before;
        if (sourceRow is null || record.KeyColumns.Count == 0)
        {
            return "{}";
        }

        using var stream = new MemoryStream();
        using var writer = new Utf8JsonWriter(stream);
        writer.WriteStartObject();
        foreach (string keyColumn in record.KeyColumns.OrderBy(k => k, StringComparer.Ordinal))
        {
            if (sourceRow.TryGetValue(keyColumn, out object? value))
            {
                writer.WritePropertyName(keyColumn);
                WriteValue(writer, NormalizeValue(keyColumn, value));
            }
        }

        writer.WriteEndObject();
        writer.Flush();
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    public static DebeziumEnvelope ParseEnvelopeJson(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("payload", out JsonElement payloadElement))
        {
            root = payloadElement;
        }

        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new FormatException("Debezium envelope must be a JSON object.");
        }

        if (!root.TryGetProperty("op", out JsonElement opEl) || opEl.ValueKind != JsonValueKind.String)
        {
            throw new FormatException("Debezium envelope missing string 'op' property.");
        }

        if (!root.TryGetProperty("ts_ms", out JsonElement tsEl) || tsEl.ValueKind != JsonValueKind.Number)
        {
            throw new FormatException("Debezium envelope missing numeric 'ts_ms' property.");
        }

        if (!root.TryGetProperty("source", out JsonElement sourceEl) || sourceEl.ValueKind != JsonValueKind.Object)
        {
            throw new FormatException("Debezium envelope missing object 'source' property.");
        }

        var source = new DebeziumSourceMetadata(
            ReadRequiredString(sourceEl, "connector"),
            ReadRequiredString(sourceEl, "name"),
            sourceEl.TryGetProperty("ts_ms", out JsonElement stsEl) ? stsEl.GetInt64() : tsEl.GetInt64(),
            ReadRequiredString(sourceEl, "db"),
            ReadRequiredString(sourceEl, "schema"),
            ReadRequiredString(sourceEl, "table"),
            sourceEl.TryGetProperty("txId", out JsonElement txEl) ? txEl.GetInt64() : 0,
            sourceEl.TryGetProperty("lsn", out JsonElement lsnEl) ? lsnEl.GetInt64() : 0,
            sourceEl.TryGetProperty("snapshot", out JsonElement snapEl) ? snapEl.GetString() ?? "false" : "false");

        return new DebeziumEnvelope(
            opEl.GetString() ?? throw new FormatException("Envelope 'op' cannot be null."),
            ReadNullableObject(root, "before"),
            ReadNullableObject(root, "after"),
            source,
            tsEl.GetInt64(),
            ReadNullableObject(root, "transaction"));
    }

    private static string MapOperationCode(LogicalChangeOperation operation) => operation switch
    {
        LogicalChangeOperation.Insert => "c",
        LogicalChangeOperation.Update => "u",
        LogicalChangeOperation.Delete => "d",
        LogicalChangeOperation.Truncate => "t",
        _ => throw new NotSupportedException($"Operation '{operation}' cannot be formatted as a Debezium row envelope.")
    };

    private Dictionary<string, object?>? NormalizeRow(IReadOnlyDictionary<string, object?>? row)
    {
        if (row is null)
        {
            return null;
        }

        var result = new Dictionary<string, object?>(row.Count, StringComparer.Ordinal);
        foreach (KeyValuePair<string, object?> pair in row.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            result[pair.Key] = NormalizeValue(pair.Key, pair.Value);
        }

        return result;
    }

    private object? NormalizeValue(string columnName, object? value)
    {
        if (value is null)
        {
            return null;
        }

        if (_redactedColumns.Contains(columnName))
        {
            return RedactedMarker;
        }

        return value switch
        {
            DateTimeOffset dto => dto.ToUnixTimeMilliseconds(),
            DateTime dt => new DateTimeOffset(dt.ToUniversalTime(), TimeSpan.Zero).ToUnixTimeMilliseconds(),
            Guid guid => guid.ToString("D"),
            byte[] bytes => Convert.ToBase64String(bytes),
            _ => value
        };
    }

    private static void WriteSchemaDescriptor(
        Utf8JsonWriter writer,
        string schema,
        string table,
        IReadOnlyDictionary<string, string>? columnTypes)
    {
        writer.WriteStartObject();
        writer.WriteString("type", "struct");
        writer.WriteString("name", $"{schema}.{table}.Envelope");
        writer.WriteBoolean("optional", false);
        writer.WritePropertyName("fields");
        writer.WriteStartArray();
        if (columnTypes is not null)
        {
            foreach (KeyValuePair<string, string> pair in columnTypes.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                writer.WriteStartObject();
                writer.WriteString("field", pair.Key);
                writer.WriteString("type", pair.Value);
                writer.WriteBoolean("optional", true);
                writer.WriteEndObject();
            }
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static void WriteEnvelopePayload(Utf8JsonWriter writer, DebeziumEnvelope envelope)
    {
        writer.WriteStartObject();
        writer.WriteString("op", envelope.Op);
        writer.WriteNumber("ts_ms", envelope.TsMs);
        writer.WritePropertyName("before");
        WriteDictionaryOrNull(writer, envelope.Before);
        writer.WritePropertyName("after");
        WriteDictionaryOrNull(writer, envelope.After);
        writer.WritePropertyName("source");
        writer.WriteStartObject();
        writer.WriteString("connector", envelope.Source.Connector);
        writer.WriteString("name", envelope.Source.Name);
        writer.WriteNumber("ts_ms", envelope.Source.TsMs);
        writer.WriteString("db", envelope.Source.Database);
        writer.WriteString("schema", envelope.Source.Schema);
        writer.WriteString("table", envelope.Source.Table);
        writer.WriteNumber("txId", envelope.Source.TxId);
        writer.WriteNumber("lsn", envelope.Source.Lsn);
        writer.WriteString("snapshot", envelope.Source.Snapshot);
        writer.WriteEndObject();
        writer.WritePropertyName("transaction");
        WriteDictionaryOrNull(writer, envelope.Transaction);
        writer.WriteEndObject();
    }

    private static void WriteDictionaryOrNull(Utf8JsonWriter writer, IReadOnlyDictionary<string, object?>? dict)
    {
        if (dict is null)
        {
            writer.WriteNullValue();
            return;
        }

        writer.WriteStartObject();
        foreach (KeyValuePair<string, object?> pair in dict)
        {
            writer.WritePropertyName(pair.Key);
            WriteValue(writer, pair.Value);
        }

        writer.WriteEndObject();
    }

    private static void WriteValue(Utf8JsonWriter writer, object? value)
    {
        switch (value)
        {
            case null:
                writer.WriteNullValue();
                break;
            case string s:
                writer.WriteStringValue(s);
                break;
            case bool b:
                writer.WriteBooleanValue(b);
                break;
            case int i:
                writer.WriteNumberValue(i);
                break;
            case long l:
                writer.WriteNumberValue(l);
                break;
            case double d:
                writer.WriteNumberValue(d);
                break;
            case decimal m:
                writer.WriteNumberValue(m);
                break;
            default:
                writer.WriteStringValue(value.ToString());
                break;
        }
    }

    private static string ReadRequiredString(JsonElement obj, string propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out JsonElement el) || el.ValueKind != JsonValueKind.String)
        {
            throw new FormatException($"Source metadata missing string '{propertyName}' property.");
        }

        return el.GetString() ?? throw new FormatException($"Source metadata '{propertyName}' cannot be null.");
    }

    private static Dictionary<string, object?>? ReadNullableObject(JsonElement obj, string propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out JsonElement el) || el.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (el.ValueKind != JsonValueKind.Object)
        {
            throw new FormatException($"Envelope property '{propertyName}' must be an object or null.");
        }

        var map = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (JsonProperty prop in el.EnumerateObject())
        {
            map[prop.Name] = prop.Value.ValueKind switch
            {
                JsonValueKind.Null => null,
                JsonValueKind.String => prop.Value.GetString(),
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.Number when prop.Value.TryGetInt64(out long l) => l,
                JsonValueKind.Number => prop.Value.GetDouble(),
                _ => prop.Value.GetRawText()
            };
        }

        return map;
    }
}
