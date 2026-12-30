using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Strata.Core.Connectors.Files;

public sealed class DelimitedOptions
{
    public char Delimiter { get; init; } = ',';
    public char Quote { get; init; } = '"';
    public char Escape { get; init; } = '"';
    public bool HasHeader { get; init; } = true;
    public bool TrimFields { get; init; }
    public bool SkipEmptyLines { get; init; } = true;
    public char? CommentPrefix { get; init; }
    public IReadOnlySet<string>? NullTokens { get; init; }

    public void Validate()
    {
        if (Delimiter is '\r' or '\n' or '\0')
        {
            throw new ArgumentException("Delimiter cannot be CR, LF, or null character.", nameof(Delimiter));
        }

        if (Quote is '\r' or '\n' or '\0')
        {
            throw new ArgumentException("Quote character cannot be CR, LF, or null character.", nameof(Quote));
        }

        if (Escape is '\r' or '\n' or '\0')
        {
            throw new ArgumentException("Escape character cannot be CR, LF, or null character.", nameof(Escape));
        }

        if (Delimiter == Quote)
        {
            throw new ArgumentException("Delimiter and Quote characters must be distinct.");
        }

        if (CommentPrefix is '\r' or '\n' or '\0')
        {
            throw new ArgumentException("CommentPrefix cannot be CR, LF, or null character.");
        }

        if (CommentPrefix.HasValue && (CommentPrefix.Value == Delimiter || CommentPrefix.Value == Quote))
        {
            throw new ArgumentException("CommentPrefix cannot match Delimiter or Quote character.");
        }
    }
}

public sealed record DelimitedRecord(
    long LineNumber,
    long RecordIndex,
    string RawLine,
    IReadOnlyList<string?> Fields);

public sealed class DelimitedStreamReader : IDisposable
{
    private readonly TextReader _reader;
    private readonly DelimitedOptions _options;
    private readonly bool _leaveOpen;
    private bool _disposed;
    private bool _headerConsumed;
    private long _currentLine = 1;
    private long _recordIndex;
    private int _peekedChar = -2;
    private IReadOnlyList<string>? _headers;

    public DelimitedStreamReader(TextReader reader, DelimitedOptions? options = null, bool leaveOpen = false)
    {
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));
        _options = options ?? new DelimitedOptions();
        _options.Validate();
        _leaveOpen = leaveOpen;
    }

    public IReadOnlyList<string>? Headers => _headers;
    public long CurrentLineNumber => _currentLine;
    public long RecordsRead => _recordIndex;

    public IReadOnlyList<string>? ReadHeader()
    {
        ThrowIfDisposed();
        if (_headerConsumed)
        {
            return _headers;
        }

        _headerConsumed = true;
        if (!_options.HasHeader)
        {
            return null;
        }

        if (!TryReadRecordInternal(isHeader: true, out DelimitedRecord? record) || record is null)
        {
            return null;
        }

        var names = new List<string>(record.Fields.Count);
        for (int i = 0; i < record.Fields.Count; i++)
        {
            string? value = record.Fields[i];
            names.Add(string.IsNullOrWhiteSpace(value) ? $"col_{i}" : value.Trim());
        }

        _headers = names;
        return _headers;
    }

    public bool ReadNext(out DelimitedRecord? record)
    {
        ThrowIfDisposed();
        if (_options.HasHeader && !_headerConsumed)
        {
            ReadHeader();
        }

        return TryReadRecordInternal(isHeader: false, out record);
    }

    public IReadOnlyList<DelimitedRecord> ReadAll()
    {
        var results = new List<DelimitedRecord>();
        while (ReadNext(out DelimitedRecord? record) && record is not null)
        {
            results.Add(record);
        }

        return results;
    }

    public IEnumerable<DelimitedRecord> ReadRecords()
    {
        while (ReadNext(out DelimitedRecord? record) && record is not null)
        {
            yield return record;
        }
    }

    private bool TryReadRecordInternal(bool isHeader, out DelimitedRecord? record)
    {
        record = null;
        while (true)
        {
            int first = PeekChar();
            if (first == -1)
            {
                return false;
            }

            long recordStartLine = _currentLine;
            if (first is '\r' or '\n')
            {
                ConsumeNewLine();
                if (_options.SkipEmptyLines)
                {
                    continue;
                }

                string?[] emptyFields = [NormalizeField(string.Empty, wasQuoted: false)];
                record = new DelimitedRecord(recordStartLine, isHeader ? -1 : _recordIndex++, string.Empty, emptyFields);
                return true;
            }

            if (_options.CommentPrefix.HasValue && (char)first == _options.CommentPrefix.Value)
            {
                SkipRestOfPhysicalLine();
                continue;
            }

            var fields = new List<string?>();
            var raw = new StringBuilder();
            ParseRecordFields(fields, raw, recordStartLine);

            long index = isHeader ? -1 : _recordIndex++;
            record = new DelimitedRecord(recordStartLine, index, raw.ToString(), fields);
            return true;
        }
    }

    private void ParseRecordFields(List<string?> fields, StringBuilder raw, long recordStartLine)
    {
        var field = new StringBuilder();
        bool inQuotes = false;
        bool fieldStarted = false;
        bool wasQuoted = false;
        bool closedQuote = false;

        while (true)
        {
            int ch = ReadChar();
            if (ch == -1)
            {
                if (inQuotes)
                {
                    throw new FormatException($"Unterminated quoted field starting at line {recordStartLine}.");
                }

                fields.Add(NormalizeField(field.ToString(), wasQuoted));
                return;
            }

            char c = (char)ch;
            if (inQuotes)
            {
                raw.Append(c);
                if (c == _options.Escape && _options.Escape != _options.Quote)
                {
                    int next = ReadChar();
                    if (next == -1)
                    {
                        throw new FormatException($"Dangling escape character at line {_currentLine}.");
                    }

                    char nc = (char)next;
                    raw.Append(nc);
                    field.Append(nc);
                    continue;
                }

                if (c == _options.Quote)
                {
                    if (_options.Escape == _options.Quote && PeekChar() == _options.Quote)
                    {
                        char escaped = (char)ReadChar();
                        raw.Append(escaped);
                        field.Append(escaped);
                        continue;
                    }

                    inQuotes = false;
                    closedQuote = true;
                    continue;
                }

                if (c == '\r')
                {
                    if (PeekChar() == '\n')
                    {
                        raw.Append((char)ReadChar());
                        field.Append("\r\n");
                    }
                    else
                    {
                        field.Append('\r');
                    }

                    _currentLine++;
                    continue;
                }

                if (c == '\n')
                {
                    _currentLine++;
                }

                field.Append(c);
                continue;
            }

            if (c is '\r' or '\n')
            {
                if (c == '\r' && PeekChar() == '\n')
                {
                    ReadChar();
                }

                _currentLine++;
                fields.Add(NormalizeField(field.ToString(), wasQuoted));
                return;
            }

            if (c == _options.Delimiter)
            {
                raw.Append(c);
                fields.Add(NormalizeField(field.ToString(), wasQuoted));
                field.Clear();
                fieldStarted = false;
                wasQuoted = false;
                closedQuote = false;
                continue;
            }

            if (closedQuote)
            {
                if (_options.TrimFields && char.IsWhiteSpace(c))
                {
                    raw.Append(c);
                    continue;
                }

                throw new FormatException($"Unexpected character '{c}' after closing quote on line {_currentLine}.");
            }

            if (!fieldStarted && c == _options.Quote)
            {
                raw.Append(c);
                inQuotes = true;
                fieldStarted = true;
                wasQuoted = true;
                continue;
            }

            raw.Append(c);
            field.Append(c);
            fieldStarted = true;
        }
    }

    private string? NormalizeField(string value, bool wasQuoted)
    {
        string result = _options.TrimFields && !wasQuoted ? value.Trim() : value;
        if (_options.NullTokens is not null && _options.NullTokens.Contains(result))
        {
            return null;
        }

        return result;
    }

    private void SkipRestOfPhysicalLine()
    {
        while (true)
        {
            int ch = ReadChar();
            if (ch == -1)
            {
                return;
            }

            if (ch == '\r')
            {
                if (PeekChar() == '\n')
                {
                    ReadChar();
                }

                _currentLine++;
                return;
            }

            if (ch == '\n')
            {
                _currentLine++;
                return;
            }
        }
    }

    private void ConsumeNewLine()
    {
        int ch = ReadChar();
        if (ch == '\r' && PeekChar() == '\n')
        {
            ReadChar();
        }

        _currentLine++;
    }

    private int PeekChar()
    {
        if (_peekedChar == -2)
        {
            _peekedChar = _reader.Read();
        }

        return _peekedChar;
    }

    private int ReadChar()
    {
        if (_peekedChar != -2)
        {
            int value = _peekedChar;
            _peekedChar = -2;
            return value;
        }

        return _reader.Read();
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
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
