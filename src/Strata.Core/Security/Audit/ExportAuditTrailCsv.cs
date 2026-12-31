using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Strata.Core.Security.Audit;

public sealed class CsvExportOptions
{
    public char Delimiter { get; init; } = ',';
    public bool IncludeHeader { get; init; } = true;
    public bool IncludeBom { get; init; } = false;
    public bool NeutralizeFormulas { get; init; } = true;
    public string LineEnding { get; init; } = "\r\n";
    public string TimestampFormat { get; init; } = "O";
    public IReadOnlyList<string>? Columns { get; init; }
}

public sealed class ExportAuditTrailCsv
{
    public static readonly IReadOnlyList<string> DefaultChainColumns = new[]
    {
        "Sequence",
        "TimestampUtc",
        "Actor",
        "Action",
        "Resource",
        "Payload",
        "PreviousHash",
        "EntryHash"
    };

    public static readonly IReadOnlyList<string> DefaultDdlColumns = new[]
    {
        "EventId",
        "TimestampUtc",
        "Actor",
        "DatabaseName",
        "SchemaName",
        "ObjectType",
        "ObjectName",
        "Operation",
        "Severity",
        "Statement",
        "CorrelationId"
    };

    public string ExportChain(
        IEnumerable<AuditChainEntry> entries,
        CsvExportOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(entries);
        using var writer = new StringWriter(new StringBuilder());
        ExportChainToWriter(entries, writer, options);
        return writer.ToString();
    }

    public void ExportChainToWriter(
        IEnumerable<AuditChainEntry> entries,
        TextWriter writer,
        CsvExportOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(writer);

        CsvExportOptions effective = options ?? new CsvExportOptions();
        ValidateOptions(effective);

        IReadOnlyList<string> columns = ResolveColumns(effective.Columns, DefaultChainColumns);
        if (effective.IncludeBom)
        {
            writer.Write('\uFEFF');
        }

        if (effective.IncludeHeader)
        {
            WriteRow(writer, columns, effective);
        }

        foreach (AuditChainEntry entry in entries)
        {
            if (entry is null)
            {
                throw new ArgumentException("Audit chain entries cannot contain null elements.", nameof(entries));
            }

            var values = new string?[columns.Count];
            for (int i = 0; i < columns.Count; i++)
            {
                values[i] = ResolveChainField(entry, columns[i], effective.TimestampFormat);
            }

            WriteRow(writer, values, effective);
        }
    }

    public string ExportDdlEvents(
        IEnumerable<DdlChangeEvent> events,
        CsvExportOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(events);
        using var writer = new StringWriter(new StringBuilder());
        ExportDdlEventsToWriter(events, writer, options);
        return writer.ToString();
    }

    public void ExportDdlEventsToWriter(
        IEnumerable<DdlChangeEvent> events,
        TextWriter writer,
        CsvExportOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(writer);

        CsvExportOptions effective = options ?? new CsvExportOptions();
        ValidateOptions(effective);

        IReadOnlyList<string> columns = ResolveColumns(effective.Columns, DefaultDdlColumns);
        if (effective.IncludeBom)
        {
            writer.Write('\uFEFF');
        }

        if (effective.IncludeHeader)
        {
            WriteRow(writer, columns, effective);
        }

        foreach (DdlChangeEvent ev in events)
        {
            if (ev is null)
            {
                throw new ArgumentException("DDL events cannot contain null elements.", nameof(events));
            }

            var values = new string?[columns.Count];
            for (int i = 0; i < columns.Count; i++)
            {
                values[i] = ResolveDdlField(ev, columns[i], effective.TimestampFormat);
            }

            WriteRow(writer, values, effective);
        }
    }

    public static string EscapeField(
        string? value,
        char delimiter = ',',
        bool neutralizeFormulas = true)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        string processed = value;
        if (neutralizeFormulas && IsFormulaPrefix(processed[0]))
        {
            processed = "'" + processed;
        }

        bool needsQuoting = processed.Contains(delimiter)
            || processed.Contains('"')
            || processed.Contains('\r')
            || processed.Contains('\n');

        if (!needsQuoting)
        {
            return processed;
        }

        return "\"" + processed.Replace("\"", "\"\"") + "\"";
    }

    private static bool IsFormulaPrefix(char firstChar)
    {
        return firstChar is '=' or '+' or '-' or '@' or '\t' or '\r';
    }

    private static void WriteRow(
        TextWriter writer,
        IReadOnlyList<string?> values,
        CsvExportOptions options)
    {
        for (int i = 0; i < values.Count; i++)
        {
            if (i > 0)
            {
                writer.Write(options.Delimiter);
            }

            writer.Write(EscapeField(values[i], options.Delimiter, options.NeutralizeFormulas));
        }

        writer.Write(options.LineEnding);
    }

    private static string? ResolveChainField(AuditChainEntry entry, string column, string timestampFormat)
    {
        return column.ToUpperInvariant() switch
        {
            "SEQUENCE" => entry.Sequence.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "TIMESTAMPUTC" => entry.TimestampUtc.ToUniversalTime().ToString(timestampFormat, System.Globalization.CultureInfo.InvariantCulture),
            "ACTOR" => entry.Actor,
            "ACTION" => entry.Action,
            "RESOURCE" => entry.Resource,
            "PAYLOAD" => entry.Payload,
            "PREVIOUSHASH" => entry.PreviousHash,
            "ENTRYHASH" => entry.EntryHash,
            _ => throw new ArgumentException($"Unknown audit chain column: '{column}'.", nameof(column))
        };
    }

    private static string? ResolveDdlField(DdlChangeEvent ev, string column, string timestampFormat)
    {
        return column.ToUpperInvariant() switch
        {
            "EVENTID" => ev.EventId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "TIMESTAMPUTC" => ev.TimestampUtc.ToUniversalTime().ToString(timestampFormat, System.Globalization.CultureInfo.InvariantCulture),
            "ACTOR" => ev.Actor,
            "DATABASENAME" => ev.DatabaseName,
            "SCHEMANAME" => ev.SchemaName,
            "OBJECTTYPE" => ev.ObjectType,
            "OBJECTNAME" => ev.ObjectName,
            "OPERATION" => ev.Operation.ToString(),
            "SEVERITY" => ev.Severity.ToString(),
            "STATEMENT" => ev.Statement,
            "PREVIOUSDEFINITION" => ev.PreviousDefinition,
            "NEWDEFINITION" => ev.NewDefinition,
            "CORRELATIONID" => ev.CorrelationId,
            _ => throw new ArgumentException($"Unknown DDL event column: '{column}'.", nameof(column))
        };
    }

    private static IReadOnlyList<string> ResolveColumns(
        IReadOnlyList<string>? requested,
        IReadOnlyList<string> allowed)
    {
        if (requested is null || requested.Count == 0)
        {
            return allowed;
        }

        var allowedSet = new HashSet<string>(allowed, StringComparer.OrdinalIgnoreCase);
        foreach (string column in requested)
        {
            if (string.IsNullOrWhiteSpace(column) || !allowedSet.Contains(column))
            {
                throw new ArgumentException($"Invalid CSV column name: '{column}'.", nameof(requested));
            }
        }

        return requested;
    }

    private static void ValidateOptions(CsvExportOptions options)
    {
        if (options.Delimiter is '\r' or '\n' or '"')
        {
            throw new ArgumentException(
                "CSV delimiter cannot be a quote or newline character.",
                nameof(options));
        }

        if (string.IsNullOrEmpty(options.LineEnding))
        {
            throw new ArgumentException("CSV line ending cannot be empty.", nameof(options));
        }
    }
}
