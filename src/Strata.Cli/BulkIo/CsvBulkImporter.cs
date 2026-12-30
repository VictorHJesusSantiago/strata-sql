using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace Strata.Cli.BulkIo;

public sealed record CsvImportOptions
{
    public char Delimiter { get; init; } = ',';
    public char QuoteChar { get; init; } = '"';
    public bool HasHeader { get; init; } = true;
    public string? NullToken { get; init; } = @"\N";
    public int MaxRowLength { get; init; } = 1_048_576;
    public bool TrimUnquotedFields { get; init; }
    public bool AllowRaggedRows { get; init; }
    public bool SkipEmptyLines { get; init; } = true;
}

public sealed record CsvRowError(int LineNumber, string Message);

public sealed record CsvImportResult(
    IReadOnlyList<string> Headers,
    IReadOnlyList<string?[]> Rows,
    int TotalLinesRead,
    int EmptyLinesSkipped,
    IReadOnlyList<CsvRowError> Errors)
{
    public bool HasErrors => Errors.Count > 0;
}

public sealed class CsvBulkImporter
{
    public CsvImportResult Import(string csvContent, CsvImportOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(csvContent);
        using var reader = new StringReader(csvContent);
        return Import(reader, options);
    }

    public CsvImportResult Import(TextReader reader, CsvImportOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(reader);
        CsvImportOptions cfg = options ?? new CsvImportOptions();
        ValidateOptions(cfg);

        var headers = new List<string>();
        var rows = new List<string?[]>();
        var errors = new List<CsvRowError>();
        int lineNumber = 0;
        int emptySkipped = 0;
        bool headerConsumed = !cfg.HasHeader;
        int expectedColumnCount = -1;

        while (true)
        {
            int startLine = lineNumber + 1;
            List<string?>? fields = ReadRecord(reader, cfg, ref lineNumber, out bool isEmpty, out string? parseError);
            if (fields is null && parseError is null)
            {
                break;
            }

            if (parseError is not null)
            {
                errors.Add(new CsvRowError(startLine, parseError));
                continue;
            }

            if (isEmpty)
            {
                if (cfg.SkipEmptyLines)
                {
                    emptySkipped++;
                    continue;
                }
            }

            if (!headerConsumed)
            {
                headers.AddRange(BuildHeaders(fields!, errors, startLine));
                expectedColumnCount = headers.Count;
                headerConsumed = true;
                continue;
            }

            if (expectedColumnCount < 0)
            {
                expectedColumnCount = fields!.Count;
                for (int i = 0; i < expectedColumnCount; i++)
                {
                    headers.Add($"column_{i + 1}");
                }
            }

            if (fields!.Count != expectedColumnCount)
            {
                if (!cfg.AllowRaggedRows)
                {
                    errors.Add(new CsvRowError(
                        startLine,
                        $"Expected {expectedColumnCount} columns but found {fields.Count}."));
                    continue;
                }

                if (fields.Count < expectedColumnCount)
                {
                    while (fields.Count < expectedColumnCount)
                    {
                        fields.Add(null);
                    }
                }
                else
                {
                    fields.RemoveRange(expectedColumnCount, fields.Count - expectedColumnCount);
                }
            }

            rows.Add(fields.ToArray());
        }

        return new CsvImportResult(headers, rows, lineNumber, emptySkipped, errors);
    }

    public IReadOnlyDictionary<string, string> InferColumnTypes(CsvImportResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var types = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int col = 0; col < result.Headers.Count; col++)
        {
            string current = "NULL";
            foreach (string?[] row in result.Rows)
            {
                if (col >= row.Length || row[col] is null)
                {
                    continue;
                }

                string detected = ClassifyValue(row[col]!);
                current = WidenType(current, detected);
                if (string.Equals(current, "TEXT", StringComparison.Ordinal))
                {
                    break;
                }
            }

            types[result.Headers[col]] = current;
        }

        return types;
    }

    private static void ValidateOptions(CsvImportOptions cfg)
    {
        if (cfg.Delimiter == cfg.QuoteChar)
        {
            throw new ArgumentException("Delimiter and QuoteChar must be different characters.", nameof(cfg));
        }

        if (cfg.Delimiter is '\r' or '\n')
        {
            throw new ArgumentException("Delimiter cannot be a newline character.", nameof(cfg));
        }

        if (cfg.QuoteChar is '\r' or '\n')
        {
            throw new ArgumentException("QuoteChar cannot be a newline character.", nameof(cfg));
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(cfg.MaxRowLength, 1);
    }

    private static List<string?>? ReadRecord(
        TextReader reader,
        CsvImportOptions cfg,
        ref int lineNumber,
        out bool isEmpty,
        out string? error)
    {
        isEmpty = false;
        error = null;

        int firstChar = reader.Peek();
        if (firstChar == -1)
        {
            return null;
        }

        var fields = new List<string?>();
        var fieldBuilder = new StringBuilder();
        bool inQuotes = false;
        bool fieldWasQuoted = false;
        int totalChars = 0;
        bool seenAnyChar = false;

        while (true)
        {
            int next = reader.Read();
            if (next == -1)
            {
                if (inQuotes)
                {
                    error = "Unclosed quoted field encountered at end of input.";
                    return null;
                }

                if (seenAnyChar)
                {
                    lineNumber++;
                    fields.Add(FinalizeField(fieldBuilder.ToString(), fieldWasQuoted, cfg));
                    isEmpty = fields.Count == 1 && !fieldWasQuoted && string.IsNullOrEmpty(fields[0]);
                    return fields;
                }

                return null;
            }

            char ch = (char)next;
            seenAnyChar = true;
            totalChars++;
            if (totalChars > cfg.MaxRowLength)
            {
                ConsumeRestOfLine(reader, ref lineNumber);
                error = $"Row exceeded maximum allowed length of {cfg.MaxRowLength} characters.";
                return null;
            }

            if (inQuotes)
            {
                if (ch == cfg.QuoteChar)
                {
                    if (reader.Peek() == cfg.QuoteChar)
                    {
                        reader.Read();
                        fieldBuilder.Append(cfg.QuoteChar);
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    if (ch == '\r')
                    {
                        if (reader.Peek() == '\n')
                        {
                            reader.Read();
                        }

                        lineNumber++;
                        fieldBuilder.Append('\n');
                    }
                    else if (ch == '\n')
                    {
                        lineNumber++;
                        fieldBuilder.Append('\n');
                    }
                    else
                    {
                        fieldBuilder.Append(ch);
                    }
                }

                continue;
            }

            if (ch == cfg.QuoteChar && fieldBuilder.Length == 0 && !fieldWasQuoted)
            {
                inQuotes = true;
                fieldWasQuoted = true;
                continue;
            }

            if (ch == cfg.Delimiter)
            {
                fields.Add(FinalizeField(fieldBuilder.ToString(), fieldWasQuoted, cfg));
                fieldBuilder.Clear();
                fieldWasQuoted = false;
                continue;
            }

            if (ch is '\r' or '\n')
            {
                if (ch == '\r' && reader.Peek() == '\n')
                {
                    reader.Read();
                }

                lineNumber++;
                fields.Add(FinalizeField(fieldBuilder.ToString(), fieldWasQuoted, cfg));
                isEmpty = fields.Count == 1 && !fieldWasQuoted && fields[0] is null or "";
                return fields;
            }

            fieldBuilder.Append(ch);
        }
    }

    private static void ConsumeRestOfLine(TextReader reader, ref int lineNumber)
    {
        while (true)
        {
            int next = reader.Read();
            if (next == -1)
            {
                lineNumber++;
                return;
            }

            if (next == '\r')
            {
                if (reader.Peek() == '\n')
                {
                    reader.Read();
                }

                lineNumber++;
                return;
            }

            if (next == '\n')
            {
                lineNumber++;
                return;
            }
        }
    }

    private static string? FinalizeField(string raw, bool wasQuoted, CsvImportOptions cfg)
    {
        string value = !wasQuoted && cfg.TrimUnquotedFields ? raw.Trim() : raw;
        if (!wasQuoted && cfg.NullToken is not null && string.Equals(value, cfg.NullToken, StringComparison.Ordinal))
        {
            return null;
        }

        return value;
    }

    private static List<string> BuildHeaders(List<string?> rawHeaders, List<CsvRowError> errors, int lineNumber)
    {
        var result = new List<string>(rawHeaders.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < rawHeaders.Count; i++)
        {
            string name = string.IsNullOrWhiteSpace(rawHeaders[i])
                ? $"column_{i + 1}"
                : rawHeaders[i]!.Trim();
            if (!seen.Add(name))
            {
                errors.Add(new CsvRowError(lineNumber, $"Duplicate header name '{name}' renamed."));
                int suffix = 2;
                while (!seen.Add($"{name}_{suffix}"))
                {
                    suffix++;
                }

                name = $"{name}_{suffix}";
            }

            result.Add(name);
        }

        return result;
    }

    private static string ClassifyValue(string value)
    {
        if (bool.TryParse(value, out _))
        {
            return "BOOLEAN";
        }

        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
        {
            return "INT";
        }

        if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
        {
            return "BIGINT";
        }

        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
        {
            return "DOUBLE";
        }

        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out _))
        {
            return "TIMESTAMP";
        }

        return "TEXT";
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
