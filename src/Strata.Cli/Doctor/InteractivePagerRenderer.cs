using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Strata.Cli.Doctor;

public sealed record PagerOptions(
    int ViewportWidth,
    int ViewportHeight,
    int MaxColumnWidth = 40,
    bool ShowRowNumbers = false,
    bool FreezeHeader = true,
    string NullDisplay = "NULL",
    string TruncationSuffix = "...");

public sealed record PagerPage(
    int PageIndex,
    int TotalPages,
    int StartRow,
    int EndRow,
    int HorizontalOffset,
    IReadOnlyList<string> Lines,
    string StatusBar);

public sealed class InteractivePagerRenderer
{
    public IReadOnlyList<PagerPage> RenderPages(
        IReadOnlyList<string> headers,
        IReadOnlyList<IReadOnlyList<string?>> rows,
        PagerOptions options)
    {
        ArgumentNullException.ThrowIfNull(headers);
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(options);
        ValidateOptions(options);

        if (headers.Count == 0)
        {
            throw new ArgumentException("At least one column header is required.", nameof(headers));
        }

        int[] widths = ComputeColumnWidths(headers, rows, options);
        int rowNumberWidth = options.ShowRowNumbers
            ? Math.Max(1, rows.Count.ToString().Length)
            : 0;

        string headerLine = BuildRowLine(headers, widths, rowNumberWidth, "#", options);
        string separatorLine = BuildSeparatorLine(widths, rowNumberWidth);
        int overhead = options.FreezeHeader ? 3 : 1;
        int dataRowsPerPage = Math.Max(1, options.ViewportHeight - overhead);

        if (rows.Count == 0)
        {
            List<string> emptyLines = options.FreezeHeader
                ? new List<string> { headerLine, separatorLine, "(0 rows)" }
                : new List<string> { "(0 rows)" };
            string status = BuildStatusBar(1, 1, 0, 0, 0, 0);
            return new List<PagerPage> { new(0, 1, 0, 0, 0, emptyLines, status) };
        }

        int totalPages = (rows.Count + dataRowsPerPage - 1) / dataRowsPerPage;
        List<PagerPage> pages = new(totalPages);

        for (int pageIndex = 0; pageIndex < totalPages; pageIndex++)
        {
            int startRow = pageIndex * dataRowsPerPage;
            int endRow = Math.Min(rows.Count, startRow + dataRowsPerPage);
            List<string> lines = new(dataRowsPerPage + 2);

            if (options.FreezeHeader || pageIndex == 0)
            {
                lines.Add(headerLine);
                lines.Add(separatorLine);
            }

            for (int r = startRow; r < endRow; r++)
            {
                string marker = (r + 1).ToString();
                lines.Add(BuildRowLine(rows[r], widths, rowNumberWidth, marker, options));
            }

            string status = BuildStatusBar(pageIndex + 1, totalPages, startRow + 1, endRow, rows.Count, 0);
            pages.Add(new PagerPage(pageIndex, totalPages, startRow, endRow, 0, lines, status));
        }

        return pages;
    }

    public int[] ComputeColumnWidths(
        IReadOnlyList<string> headers,
        IReadOnlyList<IReadOnlyList<string?>> rows,
        PagerOptions options)
    {
        ArgumentNullException.ThrowIfNull(headers);
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(options);
        ValidateOptions(options);

        int[] widths = new int[headers.Count];
        for (int c = 0; c < headers.Count; c++)
        {
            string formattedHeader = FormatCell(headers[c], options.MaxColumnWidth, options.NullDisplay, options.TruncationSuffix);
            widths[c] = formattedHeader.Length;
        }

        for (int r = 0; r < rows.Count; r++)
        {
            IReadOnlyList<string?> row = rows[r];
            if (row.Count != headers.Count)
            {
                throw new ArgumentException(
                    $"Row {r} has {row.Count} columns, expected {headers.Count}.",
                    nameof(rows));
            }

            for (int c = 0; c < headers.Count; c++)
            {
                string formatted = FormatCell(row[c], options.MaxColumnWidth, options.NullDisplay, options.TruncationSuffix);
                if (formatted.Length > widths[c])
                {
                    widths[c] = formatted.Length;
                }
            }
        }

        return widths;
    }

    public PagerPage SliceHorizontally(PagerPage page, int horizontalOffset, int viewportWidth)
    {
        ArgumentNullException.ThrowIfNull(page);
        if (horizontalOffset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(horizontalOffset), "Horizontal offset cannot be negative.");
        }

        if (viewportWidth < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(viewportWidth), "Viewport width must be at least 1.");
        }

        List<string> sliced = new(page.Lines.Count);
        foreach (string line in page.Lines)
        {
            if (horizontalOffset >= line.Length)
            {
                sliced.Add(string.Empty);
                continue;
            }

            int take = Math.Min(viewportWidth, line.Length - horizontalOffset);
            sliced.Add(line.Substring(horizontalOffset, take));
        }

        string status = $"{page.StatusBar} | col {horizontalOffset + 1}..{horizontalOffset + viewportWidth}";
        return page with { HorizontalOffset = horizontalOffset, Lines = sliced, StatusBar = status };
    }

    public string FormatCell(string? value, int maxWidth, string nullDisplay, string truncationSuffix)
    {
        if (maxWidth < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxWidth), "Maximum width must be at least 1.");
        }

        string raw = value ?? nullDisplay;
        StringBuilder sanitized = new(raw.Length);
        foreach (char ch in raw)
        {
            sanitized.Append(ch switch
            {
                '\r' => ' ',
                '\n' => ' ',
                '\t' => ' ',
                _ when char.IsControl(ch) => '?',
                _ => ch
            });
        }

        string text = sanitized.ToString();
        if (text.Length <= maxWidth)
        {
            return text;
        }

        if (maxWidth <= truncationSuffix.Length)
        {
            return truncationSuffix.Substring(0, maxWidth);
        }

        return string.Concat(text.AsSpan(0, maxWidth - truncationSuffix.Length), truncationSuffix);
    }

    public int Navigate(IReadOnlyList<PagerPage> pages, int currentPage, string command)
    {
        ArgumentNullException.ThrowIfNull(pages);
        if (pages.Count == 0)
        {
            throw new ArgumentException("Page collection cannot be empty.", nameof(pages));
        }

        if (string.IsNullOrWhiteSpace(command))
        {
            throw new ArgumentException("Navigation command cannot be empty.", nameof(command));
        }

        int clamped = Math.Clamp(currentPage, 0, pages.Count - 1);
        string trimmed = command.Trim();

        if (int.TryParse(trimmed, out int oneBasedPage))
        {
            return Math.Clamp(oneBasedPage - 1, 0, pages.Count - 1);
        }

        return trimmed switch
        {
            "n" or "next" or "j" => Math.Min(pages.Count - 1, clamped + 1),
            "p" or "prev" or "k" => Math.Max(0, clamped - 1),
            "g" or "home" => 0,
            "G" or "end" => pages.Count - 1,
            _ => throw new ArgumentException($"Unsupported pager navigation command: '{trimmed}'.", nameof(command))
        };
    }

    private string BuildRowLine(
        IReadOnlyList<string?> cells,
        int[] widths,
        int rowNumberWidth,
        string rowMarker,
        PagerOptions options)
    {
        StringBuilder sb = new();
        sb.Append("| ");
        if (rowNumberWidth > 0)
        {
            sb.Append(rowMarker.PadLeft(rowNumberWidth));
            sb.Append(" | ");
        }

        for (int c = 0; c < widths.Length; c++)
        {
            string formatted = FormatCell(cells[c], options.MaxColumnWidth, options.NullDisplay, options.TruncationSuffix);
            sb.Append(formatted.PadRight(widths[c]));
            sb.Append(" | ");
        }

        return sb.ToString().TrimEnd();
    }

    private static string BuildSeparatorLine(int[] widths, int rowNumberWidth)
    {
        StringBuilder sb = new();
        sb.Append("+-");
        if (rowNumberWidth > 0)
        {
            sb.Append(new string('-', rowNumberWidth));
            sb.Append("-+-");
        }

        for (int c = 0; c < widths.Length; c++)
        {
            sb.Append(new string('-', widths[c]));
            sb.Append(c == widths.Length - 1 ? "-+" : "-+-");
        }

        return sb.ToString();
    }

    private static string BuildStatusBar(int page, int totalPages, int startRow, int endRow, int totalRows, int colOffset)
    {
        string rowSummary = totalRows == 0 ? "0 rows" : $"rows {startRow}-{endRow}/{totalRows}";
        return colOffset > 0
            ? $"Page {page}/{totalPages} | {rowSummary} | offset {colOffset}"
            : $"Page {page}/{totalPages} | {rowSummary}";
    }

    private static void ValidateOptions(PagerOptions options)
    {
        if (options.ViewportWidth < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "ViewportWidth must be at least 1.");
        }

        if (options.ViewportHeight < 2)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "ViewportHeight must be at least 2.");
        }

        if (options.MaxColumnWidth < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxColumnWidth must be at least 1.");
        }
    }
}
