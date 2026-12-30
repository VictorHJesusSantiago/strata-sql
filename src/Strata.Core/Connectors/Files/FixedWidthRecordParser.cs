using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Strata.Core.Connectors.Files;

public enum FieldAlignment
{
    Left,
    Right
}

public sealed record FixedWidthColumn(
    string Name,
    int Start,
    int Length,
    FieldAlignment Alignment = FieldAlignment.Left,
    char PadChar = ' ',
    bool Trim = true,
    bool TreatEmptyAsNull = true)
{
    public int End => Start + Length;
}

public sealed class FixedWidthRecord
{
    private readonly IReadOnlyDictionary<string, int> _columnIndex;

    public FixedWidthRecord(
        long lineNumber,
        string rawLine,
        IReadOnlyList<string?> values,
        IReadOnlyDictionary<string, int> columnIndex)
    {
        LineNumber = lineNumber;
        RawLine = rawLine;
        Values = values;
        _columnIndex = columnIndex;
    }

    public long LineNumber { get; }
    public string RawLine { get; }
    public IReadOnlyList<string?> Values { get; }

    public string? GetValue(string columnName)
    {
        if (TryGetValue(columnName, out string? value))
        {
            return value;
        }

        throw new KeyNotFoundException($"Column '{columnName}' was not defined in the fixed-width layout.");
    }

    public bool TryGetValue(string columnName, out string? value)
    {
        if (_columnIndex.TryGetValue(columnName, out int index))
        {
            value = Values[index];
            return true;
        }

        value = null;
        return false;
    }
}

public sealed class FixedWidthRecordParser
{
    private readonly FixedWidthColumn[] _columns;
    private readonly Dictionary<string, int> _columnIndex;
    private readonly bool _allowShortLines;
    private readonly bool _allowLongLines;
    private readonly int _expectedLength;

    public FixedWidthRecordParser(
        IEnumerable<FixedWidthColumn> columns,
        bool allowShortLines = false,
        bool allowLongLines = false,
        bool rejectOverlapping = true)
    {
        ArgumentNullException.ThrowIfNull(columns);

        _columns = columns.ToArray();
        if (_columns.Length == 0)
        {
            throw new ArgumentException("At least one fixed-width column definition is required.", nameof(columns));
        }

        _allowShortLines = allowShortLines;
        _allowLongLines = allowLongLines;
        _columnIndex = new Dictionary<string, int>(_columns.Length, StringComparer.OrdinalIgnoreCase);

        int maxEnd = 0;
        for (int i = 0; i < _columns.Length; i++)
        {
            FixedWidthColumn col = _columns[i];
            if (string.IsNullOrWhiteSpace(col.Name))
            {
                throw new ArgumentException($"Column at index {i} has an empty name.", nameof(columns));
            }

            if (col.Start < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(columns), $"Column '{col.Name}' has negative Start ({col.Start}).");
            }

            if (col.Length <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(columns), $"Column '{col.Name}' must have positive Length ({col.Length}).");
            }

            if (!_columnIndex.TryAdd(col.Name, i))
            {
                throw new ArgumentException($"Duplicate column name '{col.Name}'.", nameof(columns));
            }

            if (col.End > maxEnd)
            {
                maxEnd = col.End;
            }
        }

        if (rejectOverlapping)
        {
            ValidateNoOverlap(_columns);
        }

        _expectedLength = maxEnd;
    }

    public IReadOnlyList<FixedWidthColumn> Columns => _columns;
    public int ExpectedLineLength => _expectedLength;

    public FixedWidthRecord ParseLine(string line, long lineNumber = 1)
    {
        if (!TryParseLine(line, lineNumber, out FixedWidthRecord? record, out string? error) || record is null)
        {
            throw new FormatException(error ?? $"Failed to parse fixed-width line {lineNumber}.");
        }

        return record;
    }

    public bool TryParseLine(string line, long lineNumber, out FixedWidthRecord? record, out string? error)
    {
        record = null;
        error = null;

        if (line is null)
        {
            error = $"Line {lineNumber} is null.";
            return false;
        }

        if (line.Length < _expectedLength && !_allowShortLines)
        {
            error = $"Line {lineNumber} is too short: expected at least {_expectedLength} characters, got {line.Length}.";
            return false;
        }

        if (line.Length > _expectedLength && !_allowLongLines)
        {
            error = $"Line {lineNumber} is too long: expected at most {_expectedLength} characters, got {line.Length}.";
            return false;
        }

        var values = new string?[_columns.Length];
        for (int i = 0; i < _columns.Length; i++)
        {
            FixedWidthColumn col = _columns[i];
            if (col.Start >= line.Length)
            {
                values[i] = col.TreatEmptyAsNull ? null : string.Empty;
                continue;
            }

            int available = Math.Min(col.Length, line.Length - col.Start);
            string slice = line.Substring(col.Start, available);
            if (col.Trim)
            {
                slice = col.Alignment == FieldAlignment.Right
                    ? slice.TrimStart(col.PadChar)
                    : slice.TrimEnd(col.PadChar);
            }

            values[i] = col.TreatEmptyAsNull && slice.Length == 0 ? null : slice;
        }

        record = new FixedWidthRecord(lineNumber, line, values, _columnIndex);
        return true;
    }

    public IReadOnlyList<FixedWidthRecord> ParseStream(TextReader reader, bool skipEmptyLines = true)
    {
        ArgumentNullException.ThrowIfNull(reader);

        var results = new List<FixedWidthRecord>();
        long lineNumber = 0;
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            lineNumber++;
            if (skipEmptyLines && line.Length == 0)
            {
                continue;
            }

            results.Add(ParseLine(line, lineNumber));
        }

        return results;
    }

    public string FormatRecord(IReadOnlyDictionary<string, string?> values, bool truncateOverflow = false)
    {
        ArgumentNullException.ThrowIfNull(values);

        char[] buffer = new char[_expectedLength];
        Array.Fill(buffer, ' ');

        for (int i = 0; i < _columns.Length; i++)
        {
            FixedWidthColumn col = _columns[i];
            string raw = values.TryGetValue(col.Name, out string? v) && v is not null ? v : string.Empty;

            if (raw.Length > col.Length)
            {
                if (!truncateOverflow)
                {
                    throw new FormatException(
                        $"Value for column '{col.Name}' exceeds fixed width {col.Length} (actual {raw.Length}).");
                }

                raw = raw.Substring(0, col.Length);
            }

            string padded = col.Alignment == FieldAlignment.Right
                ? raw.PadLeft(col.Length, col.PadChar)
                : raw.PadRight(col.Length, col.PadChar);

            padded.CopyTo(0, buffer, col.Start, col.Length);
        }

        return new string(buffer);
    }

    private static void ValidateNoOverlap(FixedWidthColumn[] columns)
    {
        FixedWidthColumn[] sorted = columns.OrderBy(c => c.Start).ThenBy(c => c.End).ToArray();
        for (int i = 1; i < sorted.Length; i++)
        {
            FixedWidthColumn prev = sorted[i - 1];
            FixedWidthColumn curr = sorted[i];
            if (prev.End > curr.Start)
            {
                throw new ArgumentException(
                    $"Fixed-width columns '{prev.Name}' [{prev.Start}..{prev.End}) and '{curr.Name}' [{curr.Start}..{curr.End}) overlap.");
            }
        }
    }
}
