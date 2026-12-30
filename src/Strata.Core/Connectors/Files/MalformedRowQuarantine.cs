using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace Strata.Core.Connectors.Files;

public enum QuarantineReason
{
    ParseError,
    SchemaMismatch,
    TypeConversionError,
    ConstraintViolation,
    LineTooLong,
    UnexpectedFieldCount,
    Custom
}

public sealed record QuarantinedRow(
    long LineNumber,
    string SourceName,
    QuarantineReason Reason,
    string ErrorMessage,
    string RawContent,
    DateTimeOffset CapturedAtUtc,
    IReadOnlyDictionary<string, string>? Metadata);

public sealed record QuarantineSummary(
    long TotalCaptured,
    long TotalDropped,
    bool LimitExceeded,
    IReadOnlyDictionary<QuarantineReason, long> CountsByReason);

public sealed class MalformedRowQuarantine
{
    private readonly object _sync = new();
    private readonly List<QuarantinedRow> _rows = [];
    private readonly Dictionary<QuarantineReason, long> _reasonCounts = [];
    private readonly int _maxRetainedRows;
    private readonly bool _throwOnLimitExceeded;
    private readonly Func<DateTimeOffset> _clock;
    private long _totalCaptured;
    private long _totalDropped;

    public MalformedRowQuarantine(
        int maxRetainedRows = 1000,
        bool throwOnLimitExceeded = false,
        Func<DateTimeOffset>? clock = null)
    {
        if (maxRetainedRows <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxRetainedRows), "maxRetainedRows must be positive.");
        }

        _maxRetainedRows = maxRetainedRows;
        _throwOnLimitExceeded = throwOnLimitExceeded;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public int MaxRetainedRows => _maxRetainedRows;

    public long TotalCaptured
    {
        get
        {
            lock (_sync)
            {
                return _totalCaptured;
            }
        }
    }

    public long TotalDropped
    {
        get
        {
            lock (_sync)
            {
                return _totalDropped;
            }
        }
    }

    public int RetainedCount
    {
        get
        {
            lock (_sync)
            {
                return _rows.Count;
            }
        }
    }

    public bool Record(
        long lineNumber,
        string sourceName,
        QuarantineReason reason,
        string errorMessage,
        string rawContent,
        IReadOnlyDictionary<string, string>? metadata = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceName);
        ArgumentNullException.ThrowIfNull(errorMessage);
        ArgumentNullException.ThrowIfNull(rawContent);

        IReadOnlyDictionary<string, string>? metadataCopy = metadata is null
            ? null
            : new Dictionary<string, string>(metadata, StringComparer.Ordinal);

        lock (_sync)
        {
            _totalCaptured++;
            _reasonCounts[reason] = _reasonCounts.TryGetValue(reason, out long count) ? count + 1 : 1;

            if (_rows.Count >= _maxRetainedRows)
            {
                _totalDropped++;
                if (_throwOnLimitExceeded)
                {
                    throw new InvalidOperationException(
                        $"Quarantine limit of {_maxRetainedRows} retained rows exceeded for source '{sourceName}'.");
                }

                return false;
            }

            _rows.Add(new QuarantinedRow(
                lineNumber,
                sourceName,
                reason,
                errorMessage,
                rawContent,
                _clock(),
                metadataCopy));
            return true;
        }
    }

    public bool RecordException(
        long lineNumber,
        string sourceName,
        Exception exception,
        string rawContent,
        QuarantineReason reason = QuarantineReason.ParseError)
    {
        ArgumentNullException.ThrowIfNull(exception);

        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["exceptionType"] = exception.GetType().Name
        };

        return Record(lineNumber, sourceName, reason, exception.Message, rawContent, metadata);
    }

    public IReadOnlyList<QuarantinedRow> GetRows()
    {
        lock (_sync)
        {
            return _rows.ToList();
        }
    }

    public IReadOnlyList<QuarantinedRow> GetByReason(QuarantineReason reason)
    {
        lock (_sync)
        {
            return _rows.Where(r => r.Reason == reason).ToList();
        }
    }

    public IReadOnlyList<QuarantinedRow> GetBySource(string sourceName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceName);
        lock (_sync)
        {
            return _rows.Where(r => r.SourceName.Equals(sourceName, StringComparison.OrdinalIgnoreCase)).ToList();
        }
    }

    public QuarantineSummary GetSummary()
    {
        lock (_sync)
        {
            return new QuarantineSummary(
                _totalCaptured,
                _totalDropped,
                _totalDropped > 0,
                new Dictionary<QuarantineReason, long>(_reasonCounts));
        }
    }

    public void Clear()
    {
        lock (_sync)
        {
            _rows.Clear();
            _reasonCounts.Clear();
            _totalCaptured = 0;
            _totalDropped = 0;
        }
    }

    public void ExportAsNdjson(TextWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);

        IReadOnlyList<QuarantinedRow> snapshot = GetRows();
        foreach (QuarantinedRow row in snapshot)
        {
            using var stream = new MemoryStream();
            using (var json = new Utf8JsonWriter(stream))
            {
                json.WriteStartObject();
                json.WriteNumber("lineNumber", row.LineNumber);
                json.WriteString("sourceName", row.SourceName);
                json.WriteString("reason", row.Reason.ToString());
                json.WriteString("errorMessage", row.ErrorMessage);
                json.WriteString("rawContent", row.RawContent);
                json.WriteString("capturedAtUtc", row.CapturedAtUtc.ToString("O"));
                if (row.Metadata is not null)
                {
                    json.WriteStartObject("metadata");
                    foreach ((string k, string v) in row.Metadata)
                    {
                        json.WriteString(k, v);
                    }

                    json.WriteEndObject();
                }

                json.WriteEndObject();
            }

            writer.WriteLine(Encoding.UTF8.GetString(stream.ToArray()));
        }
    }

    public void ExportAsCsv(TextWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);

        writer.WriteLine("line_number,source_name,reason,error_message,raw_content,captured_at_utc");
        IReadOnlyList<QuarantinedRow> snapshot = GetRows();
        foreach (QuarantinedRow row in snapshot)
        {
            writer.Write(row.LineNumber);
            writer.Write(',');
            writer.Write(EscapeCsv(row.SourceName));
            writer.Write(',');
            writer.Write(EscapeCsv(row.Reason.ToString()));
            writer.Write(',');
            writer.Write(EscapeCsv(row.ErrorMessage));
            writer.Write(',');
            writer.Write(EscapeCsv(row.RawContent));
            writer.Write(',');
            writer.WriteLine(EscapeCsv(row.CapturedAtUtc.ToString("O")));
        }
    }

    private static string EscapeCsv(string value)
    {
        if (value.IndexOfAny([',', '"', '\r', '\n']) < 0)
        {
            return value;
        }

        return $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
    }
}
