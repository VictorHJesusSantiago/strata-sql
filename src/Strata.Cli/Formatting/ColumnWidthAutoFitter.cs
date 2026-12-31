using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Strata.Cli.Formatting;

public enum WidthShrinkStrategy
{
    Proportional,
    WidestFirst,
    KeepFirstAndShrinkRest
}

public sealed record ColumnFitOptions(
    int MaxTableWidth,
    int MinColumnWidth = 3,
    int MaxColumnWidth = 64,
    int CellPadding = 1,
    bool IncludeBorders = true,
    WidthShrinkStrategy Strategy = WidthShrinkStrategy.WidestFirst);

public sealed record ColumnFitResult(
    IReadOnlyList<int> Widths,
    int TotalWidth,
    bool WasTruncated,
    IReadOnlyList<int> NaturalWidths);

public sealed class ColumnWidthAutoFitter
{
    private readonly string _nullPlaceholder;

    public ColumnWidthAutoFitter(string nullPlaceholder = "NULL")
    {
        ArgumentNullException.ThrowIfNull(nullPlaceholder);
        _nullPlaceholder = nullPlaceholder;
    }

    public ColumnFitResult Fit(
        IReadOnlyList<string> headers,
        IReadOnlyList<IReadOnlyList<string?>> rows,
        ColumnFitOptions options)
    {
        ArgumentNullException.ThrowIfNull(headers);
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(options);

        if (headers.Count == 0)
        {
            throw new ArgumentException("At least one header column is required.", nameof(headers));
        }

        if (options.MinColumnWidth < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.MinColumnWidth, "Minimum column width must be at least 1.");
        }

        if (options.MaxColumnWidth < options.MinColumnWidth)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.MaxColumnWidth, "Maximum column width cannot be smaller than minimum column width.");
        }

        if (options.CellPadding < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.CellPadding, "Cell padding cannot be negative.");
        }

        int columnCount = headers.Count;
        int overhead = ComputeOverhead(columnCount, options.CellPadding, options.IncludeBorders);
        int[] natural = MeasureNaturalWidths(headers, rows);
        int[] widths = natural
            .Select(w => Math.Clamp(w, options.MinColumnWidth, options.MaxColumnWidth))
            .ToArray();

        bool wasTruncated = false;
        for (int i = 0; i < columnCount; i++)
        {
            if (natural[i] > widths[i])
            {
                wasTruncated = true;
            }
        }

        int contentBudget = Math.Max(columnCount * options.MinColumnWidth, options.MaxTableWidth - overhead);
        int currentSum = widths.Sum();
        if (currentSum > contentBudget)
        {
            wasTruncated = true;
            int deficit = currentSum - contentBudget;
            ApplyShrinkStrategy(widths, deficit, options.MinColumnWidth, options.Strategy);
        }

        int totalWidth = widths.Sum() + overhead;
        return new ColumnFitResult(widths, totalWidth, wasTruncated, natural);
    }

    public IReadOnlyList<ColumnAlignment> SuggestAlignments(
        IReadOnlyList<IReadOnlyList<string?>> rows,
        int columnCount)
    {
        ArgumentNullException.ThrowIfNull(rows);
        if (columnCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(columnCount), columnCount, "Column count must be positive.");
        }

        ColumnAlignment[] alignments = new ColumnAlignment[columnCount];
        for (int c = 0; c < columnCount; c++)
        {
            int nonNullCount = 0;
            int numericCount = 0;

            for (int r = 0; r < rows.Count; r++)
            {
                IReadOnlyList<string?>? row = rows[r];
                if (row is null || c >= row.Count || string.IsNullOrWhiteSpace(row[c]))
                {
                    continue;
                }

                string plain = ColorAnsiPaletteHelper.StripAnsi(row[c]!).Trim();
                if (string.Equals(plain, _nullPlaceholder, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                nonNullCount++;
                if (LooksNumeric(plain))
                {
                    numericCount++;
                }
            }

            alignments[c] = nonNullCount > 0 && numericCount == nonNullCount
                ? ColumnAlignment.Right
                : ColumnAlignment.Left;
        }

        return alignments;
    }

    public static int MeasureDisplayWidth(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        string plain = ColorAnsiPaletteHelper.StripAnsi(text);
        int maxLine = 0;
        int current = 0;

        foreach (Rune rune in plain.EnumerateRunes())
        {
            if (rune.Value is '\n' or '\r')
            {
                if (current > maxLine)
                {
                    maxLine = current;
                }

                current = 0;
                continue;
            }

            current += GetRuneDisplayWidth(rune);
        }

        return Math.Max(maxLine, current);
    }

    private int[] MeasureNaturalWidths(IReadOnlyList<string> headers, IReadOnlyList<IReadOnlyList<string?>> rows)
    {
        int[] widths = new int[headers.Count];
        for (int c = 0; c < headers.Count; c++)
        {
            widths[c] = Math.Max(1, MeasureDisplayWidth(headers[c]));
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
                string value = row[c] ?? _nullPlaceholder;
                int measured = MeasureDisplayWidth(value);
                if (measured > widths[c])
                {
                    widths[c] = measured;
                }
            }
        }

        return widths;
    }

    private static int ComputeOverhead(int columnCount, int cellPadding, bool includeBorders)
    {
        int borderChars = includeBorders ? columnCount + 1 : Math.Max(0, columnCount - 1);
        return borderChars + (columnCount * cellPadding * 2);
    }

    private static void ApplyShrinkStrategy(int[] widths, int deficit, int minWidth, WidthShrinkStrategy strategy)
    {
        switch (strategy)
        {
            case WidthShrinkStrategy.WidestFirst:
                ShrinkWidestFirst(widths, deficit, minWidth);
                break;
            case WidthShrinkStrategy.Proportional:
                ShrinkProportional(widths, deficit, minWidth);
                break;
            case WidthShrinkStrategy.KeepFirstAndShrinkRest:
                ShrinkKeepFirst(widths, deficit, minWidth);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(strategy), strategy, "Unsupported width shrink strategy.");
        }
    }

    private static void ShrinkWidestFirst(int[] widths, int deficit, int minWidth)
    {
        while (deficit > 0)
        {
            int widestIdx = -1;
            int widestVal = minWidth;
            for (int i = 0; i < widths.Length; i++)
            {
                if (widths[i] > widestVal)
                {
                    widestVal = widths[i];
                    widestIdx = i;
                }
            }

            if (widestIdx < 0)
            {
                break;
            }

            widths[widestIdx]--;
            deficit--;
        }
    }

    private static void ShrinkProportional(int[] widths, int deficit, int minWidth)
    {
        int[] reducible = widths.Select(w => Math.Max(0, w - minWidth)).ToArray();
        int totalReducible = reducible.Sum();
        if (totalReducible <= 0)
        {
            return;
        }

        if (deficit >= totalReducible)
        {
            Array.Fill(widths, minWidth);
            return;
        }

        double[] rawShares = new double[widths.Length];
        int[] taken = new int[widths.Length];
        int allocated = 0;

        for (int i = 0; i < widths.Length; i++)
        {
            rawShares[i] = (double)deficit * reducible[i] / totalReducible;
            taken[i] = Math.Min(reducible[i], (int)Math.Floor(rawShares[i]));
            allocated += taken[i];
        }

        int remainder = deficit - allocated;
        int[] order = Enumerable.Range(0, widths.Length)
            .OrderByDescending(i => rawShares[i] - Math.Floor(rawShares[i]))
            .ThenByDescending(i => reducible[i] - taken[i])
            .ToArray();

        foreach (int idx in order)
        {
            if (remainder <= 0)
            {
                break;
            }

            if (taken[idx] < reducible[idx])
            {
                taken[idx]++;
                remainder--;
            }
        }

        for (int i = 0; i < widths.Length; i++)
        {
            widths[i] -= taken[i];
        }
    }

    private static void ShrinkKeepFirst(int[] widths, int deficit, int minWidth)
    {
        for (int pass = widths.Length - 1; pass >= 1 && deficit > 0; pass--)
        {
            int reducible = widths[pass] - minWidth;
            if (reducible <= 0)
            {
                continue;
            }

            int cut = Math.Min(reducible, deficit);
            widths[pass] -= cut;
            deficit -= cut;
        }

        if (deficit > 0 && widths[0] > minWidth)
        {
            int cut = Math.Min(widths[0] - minWidth, deficit);
            widths[0] -= cut;
        }
    }

    private static bool LooksNumeric(string text)
    {
        string normalized = text.Trim().TrimEnd('%');
        if (normalized.StartsWith('$') || normalized.StartsWith('€') || normalized.StartsWith('£'))
        {
            normalized = normalized[1..];
        }

        return double.TryParse(
            normalized,
            NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowThousands | NumberStyles.AllowExponent,
            CultureInfo.InvariantCulture,
            out _);
    }

    private static int GetRuneDisplayWidth(Rune rune)
    {
        UnicodeCategory category = Rune.GetUnicodeCategory(rune);
        if (category is UnicodeCategory.Control or UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark or UnicodeCategory.Format)
        {
            return 0;
        }

        int value = rune.Value;
        bool isWide =
            (value >= 0x1100 && value <= 0x115F) ||
            (value >= 0x2E80 && value <= 0xA4CF) ||
            (value >= 0xAC00 && value <= 0xD7A3) ||
            (value >= 0xF900 && value <= 0xFAFF) ||
            (value >= 0xFE10 && value <= 0xFE6F) ||
            (value >= 0xFF00 && value <= 0xFF60) ||
            (value >= 0xFFE0 && value <= 0xFFE6) ||
            (value >= 0x20000 && value <= 0x2FFFD);

        return isWide ? 2 : 1;
    }
}
