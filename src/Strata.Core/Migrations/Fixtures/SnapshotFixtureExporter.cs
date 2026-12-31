using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Strata.Core.Migrations.Fixtures;

public sealed class SnapshotFixtureExporter
{
    private const string FormatVersion = "1";

    public string ExportToJson(FixtureDataset dataset, bool indented = false)
    {
        ArgumentNullException.ThrowIfNull(dataset);
        using MemoryStream stream = new();
        JsonWriterOptions options = new() { Indented = indented };
        using (Utf8JsonWriter writer = new(stream, options))
        {
            writer.WriteStartObject();
            writer.WriteString("formatVersion", FormatVersion);
            writer.WriteString("datasetVersion", dataset.Version);
            writer.WriteNumber("seed", dataset.Seed);
            writer.WriteString("digest", ComputeCanonicalDigest(dataset));

            writer.WriteStartArray("foreignKeys");
            foreach (FixtureForeignKeySpec fk in dataset.ForeignKeys)
            {
                writer.WriteStartObject();
                writer.WriteString("childTable", fk.ChildTable);
                writer.WriteString("childColumn", fk.ChildColumn);
                writer.WriteString("parentTable", fk.ParentTable);
                writer.WriteString("parentColumn", fk.ParentColumn);
                writer.WriteNumber("zipfExponent", fk.ZipfExponent);
                writer.WriteNumber("nullProbability", fk.NullProbability);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteStartArray("tables");
            foreach (FixtureTableData table in dataset.Tables)
            {
                WriteTableJson(writer, table);
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    public FixtureDataset ImportFromJson(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;

        string datasetVersion = root.GetProperty("datasetVersion").GetString()
            ?? throw new InvalidDataException("Missing datasetVersion in fixture JSON.");
        ulong seed = root.GetProperty("seed").GetUInt64();

        List<FixtureForeignKeySpec> foreignKeys = [];
        foreach (JsonElement fkElement in root.GetProperty("foreignKeys").EnumerateArray())
        {
            foreignKeys.Add(new FixtureForeignKeySpec(
                fkElement.GetProperty("childTable").GetString() ?? throw new InvalidDataException("Missing childTable."),
                fkElement.GetProperty("childColumn").GetString() ?? throw new InvalidDataException("Missing childColumn."),
                fkElement.GetProperty("parentTable").GetString() ?? throw new InvalidDataException("Missing parentTable."),
                fkElement.GetProperty("parentColumn").GetString() ?? throw new InvalidDataException("Missing parentColumn."),
                fkElement.GetProperty("zipfExponent").GetDouble(),
                fkElement.GetProperty("nullProbability").GetDouble()));
        }

        List<FixtureTableData> tables = [];
        foreach (JsonElement tableElement in root.GetProperty("tables").EnumerateArray())
        {
            tables.Add(ReadTableJson(tableElement));
        }

        return new FixtureDataset(seed, datasetVersion, tables, foreignKeys);
    }

    public string ExportTableToCsv(FixtureTableData table)
    {
        ArgumentNullException.ThrowIfNull(table);
        StringBuilder sb = new();
        for (int i = 0; i < table.Columns.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(',');
            }

            sb.Append(EscapeCsvField(table.Columns[i].Name));
        }

        sb.Append('\n');
        foreach (object?[] row in table.Rows)
        {
            for (int i = 0; i < row.Length; i++)
            {
                if (i > 0)
                {
                    sb.Append(',');
                }

                string formatted = FormatValueCanonical(row[i]);
                sb.Append(EscapeCsvField(formatted));
            }

            sb.Append('\n');
        }

        return sb.ToString();
    }

    public string ComputeCanonicalDigest(FixtureDataset dataset)
    {
        ArgumentNullException.ThrowIfNull(dataset);
        StringBuilder sb = new();
        sb.Append("v=").Append(dataset.Version).Append(";seed=").Append(dataset.Seed.ToString(CultureInfo.InvariantCulture)).Append('\n');
        foreach (FixtureTableData table in dataset.Tables)
        {
            sb.Append("T:").Append(table.TableName).Append(':').Append(table.Rows.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
            foreach (FixtureColumnSpec col in table.Columns)
            {
                sb.Append("C:").Append(col.Name).Append(':').Append(col.Kind).Append(':').Append(col.IsPrimaryKey ? '1' : '0').Append('\n');
            }

            foreach (object?[] row in table.Rows)
            {
                sb.Append("R:");
                for (int i = 0; i < row.Length; i++)
                {
                    if (i > 0)
                    {
                        sb.Append('|');
                    }

                    sb.Append(row[i] is null ? "\\N" : FormatValueCanonical(row[i]));
                }

                sb.Append('\n');
            }
        }

        byte[] bytes = Encoding.UTF8.GetBytes(sb.ToString());
        byte[] hash = SHA256.HashData(bytes);
        return Convert.ToHexStringLower(hash);
    }

    public static string EscapeCsvField(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        bool mustQuote = value.Contains(',') || value.Contains('"') || value.Contains('\n') || value.Contains('\r');
        if (!mustQuote)
        {
            return value;
        }

        return $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
    }

    private static void WriteTableJson(Utf8JsonWriter writer, FixtureTableData table)
    {
        writer.WriteStartObject();
        writer.WriteString("name", table.TableName);

        writer.WriteStartArray("columns");
        foreach (FixtureColumnSpec col in table.Columns)
        {
            writer.WriteStartObject();
            writer.WriteString("name", col.Name);
            writer.WriteString("kind", col.Kind.ToString());
            writer.WriteBoolean("isPrimaryKey", col.IsPrimaryKey);
            writer.WriteBoolean("isNullable", col.IsNullable);
            writer.WriteNumber("nullProbability", col.NullProbability);
            writer.WriteNumber("minLength", col.MinLength);
            writer.WriteNumber("maxLength", col.MaxLength);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteStartArray("rows");
        foreach (object?[] row in table.Rows)
        {
            writer.WriteStartArray();
            foreach (object? value in row)
            {
                WriteTypedValue(writer, value);
            }

            writer.WriteEndArray();
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static FixtureTableData ReadTableJson(JsonElement tableElement)
    {
        string name = tableElement.GetProperty("name").GetString() ?? throw new InvalidDataException("Missing table name.");
        List<FixtureColumnSpec> columns = [];
        foreach (JsonElement colEl in tableElement.GetProperty("columns").EnumerateArray())
        {
            string colName = colEl.GetProperty("name").GetString() ?? throw new InvalidDataException("Missing column name.");
            FixtureColumnKind kind = Enum.Parse<FixtureColumnKind>(colEl.GetProperty("kind").GetString() ?? string.Empty);
            columns.Add(new FixtureColumnSpec(
                colName,
                kind,
                colEl.GetProperty("isPrimaryKey").GetBoolean(),
                colEl.GetProperty("isNullable").GetBoolean(),
                colEl.GetProperty("nullProbability").GetDouble(),
                colEl.GetProperty("minLength").GetInt32(),
                colEl.GetProperty("maxLength").GetInt32()));
        }

        List<object?[]> rows = [];
        foreach (JsonElement rowEl in tableElement.GetProperty("rows").EnumerateArray())
        {
            object?[] values = new object?[columns.Count];
            int idx = 0;
            foreach (JsonElement cellEl in rowEl.EnumerateArray())
            {
                values[idx++] = ReadTypedValue(cellEl);
            }

            rows.Add(values);
        }

        return new FixtureTableData(name, columns, rows);
    }

    private static void WriteTypedValue(Utf8JsonWriter writer, object? value)
    {
        if (value is null)
        {
            writer.WriteNullValue();
            return;
        }

        writer.WriteStartObject();
        switch (value)
        {
            case long l:
                writer.WriteString("t", "i64");
                writer.WriteNumber("v", l);
                break;
            case int i:
                writer.WriteString("t", "i64");
                writer.WriteNumber("v", i);
                break;
            case bool b:
                writer.WriteString("t", "bool");
                writer.WriteBoolean("v", b);
                break;
            case decimal d:
                writer.WriteString("t", "dec");
                writer.WriteString("v", d.ToString(CultureInfo.InvariantCulture));
                break;
            case double dbl:
                writer.WriteString("t", "f64");
                writer.WriteNumber("v", dbl);
                break;
            case DateTimeOffset dto:
                writer.WriteString("t", "dto");
                writer.WriteString("v", dto.ToString("O", CultureInfo.InvariantCulture));
                break;
            case byte[] bytes:
                writer.WriteString("t", "bin");
                writer.WriteString("v", Convert.ToBase64String(bytes));
                break;
            default:
                writer.WriteString("t", "str");
                writer.WriteString("v", value.ToString());
                break;
        }

        writer.WriteEndObject();
    }

    private static object? ReadTypedValue(JsonElement cellEl)
    {
        if (cellEl.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        string tag = cellEl.GetProperty("t").GetString() ?? throw new InvalidDataException("Missing value type tag.");
        JsonElement v = cellEl.GetProperty("v");
        return tag switch
        {
            "i64" => v.GetInt64(),
            "bool" => v.GetBoolean(),
            "dec" => decimal.Parse(v.GetString() ?? "0", CultureInfo.InvariantCulture),
            "f64" => v.GetDouble(),
            "dto" => DateTimeOffset.Parse(v.GetString() ?? string.Empty, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
            "bin" => Convert.FromBase64String(v.GetString() ?? string.Empty),
            "str" => v.GetString(),
            _ => throw new InvalidDataException($"Unknown fixture value type tag '{tag}'.")
        };
    }

    private static string FormatValueCanonical(object? value)
    {
        return value switch
        {
            null => string.Empty,
            long l => l.ToString(CultureInfo.InvariantCulture),
            int i => i.ToString(CultureInfo.InvariantCulture),
            bool b => b ? "true" : "false",
            decimal d => d.ToString(CultureInfo.InvariantCulture),
            double dbl => dbl.ToString("R", CultureInfo.InvariantCulture),
            DateTimeOffset dto => dto.ToString("O", CultureInfo.InvariantCulture),
            byte[] bytes => Convert.ToBase64String(bytes),
            _ => value.ToString() ?? string.Empty
        };
    }
}
