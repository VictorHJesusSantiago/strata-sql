using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Strata.Cli.Formatting;

public enum TableBorderStyle
{
    Single,
    Double,
    Rounded,
    Heavy,
    Ascii
}

public enum ColumnAlignment
{
    Left,
    Center,
    Right
}

public sealed record BoxGlyphSet(
    char TopLeft,
    char TopTee,
    char TopRight,
    char Horizontal,
    char Vertical,
    char LeftTee,
    char Cross,
    char RightTee,
    char BottomLeft,
    char BottomTee,
    char BottomRight)
{
    public static BoxGlyphSet ForStyle(TableBorderStyle style) => style switch
    {
        TableBorderStyle.Single => new('┌', '┬', '┐', '─', '│', '├', '┼', '┤', '└', '┴', '┘'),
        TableBorderStyle.Double => new('╔', '╦', '╗', '═', '║', '╠', '╬', '╣', '╚', '╩', '╝'),
        TableBorderStyle.Rounded => new('╭', '┬', '╮', '─', '│', '├', '┼', '┤', '╰', '┴', '╯'),
        TableBorderStyle.Heavy => new('┏', '┳', '┓', '━', '┃', '┣', '╋', '┫', '┗', '┻', '┛'),
        TableBorderStyle.Ascii => new('+', '+', '+', '-', '|', '+', '+', '+', '+', '+', '+'),
        _ => throw new ArgumentOutOfRangeException(nameof(style), style, "Unsupported table border style.")
    };
}

public sealed class BoxDrawingUnicodeTable
{
    public TableBorderStyle Style { get; }
    public bool ShowRowSeparators { get; }
    public int Padding { get; }
    public string NullPlaceholder { get; }
    public bool TruncateWithEllipsis { get; }

    public BoxDrawingUnicodeTable(
        TableBorderStyle style = TableBorderStyle.Single,
        bool showRowSeparators = false,
        int padding = 1,
        string nullPlaceholder = "NULL",
        bool truncateWithEllipsis = true)
    {
        if (padding < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(padding), padding, "Cell padding cannot be negative.");
        }

        ArgumentNullException.ThrowIfNull(nullPlaceholder);
        _ = BoxGlyphSet.ForStyle(style);

        Style = style;
        ShowRowSeparators = showRowSeparators;
        Padding = padding;
        NullPlaceholder = nullPlaceholder;
        TruncateWithEllipsis = truncateWithEllipsis;
    }

    public string Render(
        IReadOnlyList<string> headers,
        IReadOnlyList<IReadOnlyList<string?>> rows,
        IReadOnlyList<int>? columnWidths = null,
        IReadOnlyList<ColumnAlignment>? alignments = null,
        string? title = null,
        IReadOnlyList<string?>? footer = null)
    {
        ArgumentNullException.ThrowIfNull(headers);
        ArgumentNullException.ThrowIfNull(rows);

        if (headers.Count == 0)
        {
            throw new ArgumentException("At least one header column is required.", nameof(headers));
        }

        int columnCount = headers.Count;
        if (columnWidths is not null && columnWidths.Count != columnCount)
        {
            throw new ArgumentException("Column widths count must match headers count.", nameof(columnWidths));
        }

        if (alignments is not null && alignments.Count != columnCount)
        {
            throw new ArgumentException("Alignments count must match headers count.", nameof(alignments));
        }

        if (footer is not null && footer.Count != columnCount)
        {
            throw new ArgumentException("Footer count must match headers count.", nameof(footer));
        }

        int[] widths = ResolveWidths(headers, rows, columnWidths, footer);
        ColumnAlignment[] resolvedAlignments = alignments?.ToArray() ?? Enumerable.Repeat(ColumnAlignment.Left, columnCount).ToArray();
        BoxGlyphSet glyphs = BoxGlyphSet.ForStyle(Style);
        string ellipsis = Style == TableBorderStyle.Ascii ? "..." : "…";
        StringBuilder sb = new();

        int innerTotalWidth = widths.Sum(w => w + (Padding * 2)) + (columnCount - 1);
        if (!string.IsNullOrEmpty(title))
        {
            AppendSpanningTitle(sb, title, innerTotalWidth, glyphs, ellipsis);
            AppendRule(sb, widths, glyphs.LeftTee, glyphs.TopTee, glyphs.RightTee, glyphs.Horizontal);
        }
        else
        {
            AppendRule(sb, widths, glyphs.TopLeft, glyphs.TopTee, glyphs.TopRight, glyphs.Horizontal);
        }

        AppendRowLines(sb, headers.Select(h => (string?)h).ToArray(), widths, resolvedAlignments, glyphs, ellipsis);
        AppendRule(sb, widths, glyphs.LeftTee, glyphs.Cross, glyphs.RightTee, glyphs.Horizontal);

        for (int r = 0; r < rows.Count; r++)
        {
            IReadOnlyList<string?> row = rows[r] ?? throw new ArgumentException($"Row at index {r} is null.", nameof(rows));
            if (row.Count > columnCount)
            {
                throw new ArgumentException($"Row {r} has {row.Count} cells, exceeding header count {columnCount}.", nameof(rows));
            }

            AppendRowLines(sb, row, widths, resolvedAlignments, glyphs, ellipsis);
            if (ShowRowSeparators && r < rows.Count - 1)
            {
                AppendRule(sb, widths, glyphs.LeftTee, glyphs.Cross, glyphs.RightTee, glyphs.Horizontal);
            }
        }

        if (footer is not null)
        {
            AppendRule(sb, widths, glyphs.LeftTee, glyphs.Cross, glyphs.RightTee, glyphs.Horizontal);
            AppendRowLines(sb, footer, widths, resolvedAlignments, glyphs, ellipsis);
        }

        AppendRule(sb, widths, glyphs.BottomLeft, glyphs.BottomTee, glyphs.BottomRight, glyphs.Horizontal);
        return sb.ToString();
    }

    private int[] ResolveWidths(
        IReadOnlyList<string> headers,
        IReadOnlyList<IReadOnlyList<string?>> rows,
        IReadOnlyList<int>? explicitWidths,
        IReadOnlyList<string?>? footer)
    {
        int[] widths = new int[headers.Count];
        if (explicitWidths is not null)
        {
            for (int i = 0; i < headers.Count; i++)
            {
                if (explicitWidths[i] < 1)
                {
                    throw new ArgumentOutOfRangeException(nameof(explicitWidths), explicitWidths[i], "Column widths must be at least 1.");
                }

                widths[i] = explicitWidths[i];
            }

            return widths;
        }

        for (int c = 0; c < headers.Count; c++)
        {
            widths[c] = Math.Max(1, MaxLineVisibleLength(headers[c]));
        }

        for (int r = 0; r < rows.Count; r++)
        {
            IReadOnlyList<string?>? row = rows[r];
            if (row is null)
            {
                continue;
            }

            int limit = Math.Min(row.Count, headers.Count);
            for (int c = 0; c < limit; c++)
            {
                string value = row[c] ?? NullPlaceholder;
                widths[c] = Math.Max(widths[c], MaxLineVisibleLength(value));
            }
        }

        if (footer is not null)
        {
            for (int c = 0; c < headers.Count; c++)
            {
                string value = footer[c] ?? string.Empty;
                widths[c] = Math.Max(widths[c], MaxLineVisibleLength(value));
            }
        }

        return widths;
    }

    private void AppendSpanningTitle(StringBuilder sb, string title, int innerTotalWidth, BoxGlyphSet glyphs, string ellipsis)
    {
        sb.Append(glyphs.TopLeft);
        sb.Append(glyphs.Horizontal, innerTotalWidth);
        sb.Append(glyphs.TopRight);
        sb.AppendLine();

        int textBudget = Math.Max(1, innerTotalWidth - (Padding * 2));
        string normalized = NormalizeLine(title);
        string fitted = FitCellText(normalized, textBudget, ellipsis);
        string aligned = AlignCell(fitted, textBudget, ColumnAlignment.Center);

        sb.Append(glyphs.Vertical);
        sb.Append(' ', Padding);
        sb.Append(aligned);
        sb.Append(' ', Padding);
        sb.Append(glyphs.Vertical);
        sb.AppendLine();
    }

    private void AppendRule(StringBuilder sb, int[] widths, char left, char mid, char right, char horizontal)
    {
        sb.Append(left);
        for (int i = 0; i < widths.Length; i++)
        {
            if (i > 0)
            {
                sb.Append(mid);
            }

            sb.Append(horizontal, widths[i] + (Padding * 2));
        }

        sb.Append(right);
        sb.AppendLine();
    }

    private void AppendRowLines(
        StringBuilder sb,
        IReadOnlyList<string?> row,
        int[] widths,
        ColumnAlignment[] alignments,
        BoxGlyphSet glyphs,
        string ellipsis)
    {
        string[][] splitCells = new string[widths.Length][];
        int maxLines = 1;

        for (int c = 0; c < widths.Length; c++)
        {
            string raw = c < row.Count ? (row[c] ?? NullPlaceholder) : NullPlaceholder;
            string[] lines = SplitLines(raw);
            splitCells[c] = lines;
            if (lines.Length > maxLines)
            {
                maxLines = lines.Length;
            }
        }

        for (int lineIdx = 0; lineIdx < maxLines; lineIdx++)
        {
            sb.Append(glyphs.Vertical);
            for (int c = 0; c < widths.Length; c++)
            {
                string segment = lineIdx < splitCells[c].Length ? splitCells[c][lineIdx] : string.Empty;
                string fitted = FitCellText(segment, widths[c], ellipsis);
                string aligned = AlignCell(fitted, widths[c], alignments[c]);

                sb.Append(' ', Padding);
                sb.Append(aligned);
                sb.Append(' ', Padding);
                sb.Append(glyphs.Vertical);
            }

            sb.AppendLine();
        }
    }

    private string FitCellText(string text, int width, string ellipsis)
    {
        int visibleLen = ColorAnsiPaletteHelper.VisibleLength(text);
        if (visibleLen <= width)
        {
            return text;
        }

        return TruncateWithEllipsis
            ? ColorAnsiPaletteHelper.TruncateVisible(text, width, ellipsis)
            : ColorAnsiPaletteHelper.TruncateVisible(text, width, string.Empty);
    }

    private static string AlignCell(string text, int width, ColumnAlignment alignment)
    {
        int visibleLen = ColorAnsiPaletteHelper.VisibleLength(text);
        int padTotal = Math.Max(0, width - visibleLen);
        return alignment switch
        {
            ColumnAlignment.Left => text + new string(' ', padTotal),
            ColumnAlignment.Right => new string(' ', padTotal) + text,
            ColumnAlignment.Center => new string(' ', padTotal / 2) + text + new string(' ', padTotal - (padTotal / 2)),
            _ => throw new ArgumentOutOfRangeException(nameof(alignment), alignment, "Unsupported column alignment.")
        };
    }

    private static int MaxLineVisibleLength(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        int max = 0;
        foreach (string line in SplitLines(text))
        {
            int len = ColorAnsiPaletteHelper.VisibleLength(line);
            if (len > max)
            {
                max = len;
            }
        }

        return max;
    }

    private static string[] SplitLines(string text)
    {
        return text.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n');
    }

    private static string NormalizeLine(string text)
    {
        return text.Replace("\r\n", " ", StringComparison.Ordinal)
            .Replace('\r', ' ')
            .Replace('\n', ' ');
    }
}
