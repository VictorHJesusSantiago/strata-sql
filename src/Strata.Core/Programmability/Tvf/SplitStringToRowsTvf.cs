using System;
using System.Collections.Generic;
using System.Text;

namespace Strata.Core.Programmability.Tvf;

public sealed record SplitRow(
    int Ordinal,
    string Value,
    int StartOffset,
    int Length,
    bool IsEmpty);

public sealed record SplitOptions(
    bool TrimEntries = false,
    bool RemoveEmptyEntries = false,
    bool IgnoreCase = false,
    char? EscapeChar = null,
    char? QuoteChar = null,
    int? MaxSplits = null);

public sealed class SplitStringToRowsTvf
{
    public IReadOnlyList<SplitRow> Split(string? input, string delimiter, SplitOptions? options = null)
    {
        if (string.IsNullOrEmpty(delimiter))
        {
            throw new ArgumentException("Delimiter cannot be null or empty.", nameof(delimiter));
        }

        if (input is null)
        {
            return Array.Empty<SplitRow>();
        }

        SplitOptions effective = options ?? new SplitOptions();
        if (effective.MaxSplits.HasValue && effective.MaxSplits.Value < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxSplits cannot be negative.");
        }

        StringComparison comparison = effective.IgnoreCase
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        List<SplitRow> rows = new();
        int searchStart = 0;
        int splitsPerformed = 0;

        while (true)
        {
            bool allowMoreSplits = !effective.MaxSplits.HasValue || splitsPerformed < effective.MaxSplits.Value;
            int delimiterIndex = allowMoreSplits
                ? input.IndexOf(delimiter, searchStart, comparison)
                : -1;

            int segmentEnd = delimiterIndex >= 0 ? delimiterIndex : input.Length;
            string rawSegment = input[searchStart..segmentEnd];
            AppendRow(rows, rawSegment, searchStart, effective);

            if (delimiterIndex < 0)
            {
                break;
            }

            searchStart = delimiterIndex + delimiter.Length;
            splitsPerformed++;
        }

        return rows;
    }

    public IReadOnlyList<SplitRow> SplitByChar(string? input, char delimiter, SplitOptions? options = null)
    {
        if (input is null)
        {
            return Array.Empty<SplitRow>();
        }

        SplitOptions effective = options ?? new SplitOptions();
        if (effective.MaxSplits.HasValue && effective.MaxSplits.Value < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxSplits cannot be negative.");
        }

        if (!effective.EscapeChar.HasValue && !effective.QuoteChar.HasValue)
        {
            return Split(input, delimiter.ToString(), effective);
        }

        List<SplitRow> rows = new();
        StringBuilder buffer = new();
        bool inQuotes = false;
        int segmentStart = 0;
        int splitsPerformed = 0;
        char? esc = effective.EscapeChar;
        char? quote = effective.QuoteChar;

        for (int i = 0; i < input.Length; i++)
        {
            char c = input[i];
            if (esc.HasValue && c == esc.Value && i + 1 < input.Length)
            {
                buffer.Append(input[++i]);
                continue;
            }

            if (quote.HasValue && c == quote.Value)
            {
                if (inQuotes && i + 1 < input.Length && input[i + 1] == quote.Value)
                {
                    buffer.Append(quote.Value);
                    i++;
                }
                else
                {
                    inQuotes = !inQuotes;
                }

                continue;
            }

            bool isMatch = effective.IgnoreCase
                ? char.ToUpperInvariant(c) == char.ToUpperInvariant(delimiter)
                : c == delimiter;
            bool allowSplit = !inQuotes && isMatch && (!effective.MaxSplits.HasValue || splitsPerformed < effective.MaxSplits.Value);

            if (allowSplit)
            {
                AppendRow(rows, buffer.ToString(), segmentStart, effective);
                buffer.Clear();
                segmentStart = i + 1;
                splitsPerformed++;
            }
            else
            {
                buffer.Append(c);
            }
        }

        if (inQuotes)
        {
            throw new FormatException("Unterminated quoted token in input string.");
        }

        AppendRow(rows, buffer.ToString(), segmentStart, effective);
        return rows;
    }

    public IReadOnlyList<SplitRow> SplitLines(string? input, bool removeEmptyLines = false, bool trimLines = false)
    {
        if (input is null)
        {
            return Array.Empty<SplitRow>();
        }

        SplitOptions options = new(TrimEntries: trimLines, RemoveEmptyEntries: removeEmptyLines);
        List<SplitRow> rows = new();
        int lineStart = 0;

        for (int i = 0; i < input.Length; i++)
        {
            char c = input[i];
            if (c == '\r' || c == '\n')
            {
                AppendRow(rows, input[lineStart..i], lineStart, options);
                if (c == '\r' && i + 1 < input.Length && input[i + 1] == '\n')
                {
                    i++;
                }

                lineStart = i + 1;
            }
        }

        AppendRow(rows, input[lineStart..], lineStart, options);
        return rows;
    }

    public IReadOnlyList<SplitRow> SplitFixedWidth(string? input, int width, bool trimEntries = false)
    {
        if (width <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "Chunk width must be positive.");
        }

        if (string.IsNullOrEmpty(input))
        {
            return Array.Empty<SplitRow>();
        }

        SplitOptions options = new(TrimEntries: trimEntries);
        List<SplitRow> rows = new();
        for (int offset = 0; offset < input.Length; offset += width)
        {
            int length = Math.Min(width, input.Length - offset);
            AppendRow(rows, input.Substring(offset, length), offset, options);
        }

        return rows;
    }

    public int CountTokens(string? input, string delimiter, SplitOptions? options = null)
    {
        return Split(input, delimiter, options).Count;
    }

    private static void AppendRow(List<SplitRow> rows, string raw, int startOffset, SplitOptions options)
    {
        string value = options.TrimEntries ? raw.Trim() : raw;
        if (options.RemoveEmptyEntries && value.Length == 0)
        {
            return;
        }

        rows.Add(new SplitRow(rows.Count + 1, value, startOffset, value.Length, value.Length == 0));
    }
}
