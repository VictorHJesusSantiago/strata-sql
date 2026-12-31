using System;
using System.Collections.Generic;
using System.Text;

namespace Strata.Cli.Formatting;

public sealed record ViewportSlice(
    IReadOnlyList<string> HeaderLines,
    IReadOnlyList<string> BodyLines,
    int StartRow,
    int EndRowExclusive,
    int TotalBodyRows,
    int HorizontalOffset,
    int ViewportWidth,
    bool HasMoreAbove,
    bool HasMoreBelow,
    bool HasMoreRight,
    string StatusLine);

public sealed class PagerViewportSlicer
{
    private const string ResetCode = "\x1b[0m";
    private readonly string[] _headerLines;
    private readonly string[] _bodyLines;

    public int PinnedHeaderLineCount => _headerLines.Length;
    public int TotalBodyRows => _bodyLines.Length;
    public int TotalLines => _headerLines.Length + _bodyLines.Length;

    public PagerViewportSlicer(string content, int pinnedHeaderLineCount = 0)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (pinnedHeaderLineCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(pinnedHeaderLineCount), pinnedHeaderLineCount, "Pinned header line count cannot be negative.");
        }

        string[] allLines = content.Length == 0
            ? []
            : content.Replace("\r\n", "\n", StringComparison.Ordinal)
                .Replace('\r', '\n')
                .Split('\n');

        int actualHeaderCount = Math.Min(pinnedHeaderLineCount, allLines.Length);
        _headerLines = new string[actualHeaderCount];
        _bodyLines = new string[allLines.Length - actualHeaderCount];

        Array.Copy(allLines, 0, _headerLines, 0, actualHeaderCount);
        Array.Copy(allLines, actualHeaderCount, _bodyLines, 0, _bodyLines.Length);
    }

    public ViewportSlice Slice(int startRow, int viewportHeight, int viewportWidth, int horizontalOffset = 0)
    {
        if (viewportHeight <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(viewportHeight), viewportHeight, "Viewport height must be positive.");
        }

        if (viewportWidth <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(viewportWidth), viewportWidth, "Viewport width must be positive.");
        }

        if (horizontalOffset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(horizontalOffset), horizontalOffset, "Horizontal offset cannot be negative.");
        }

        int bodyCapacity = Math.Max(0, viewportHeight - _headerLines.Length);
        int clampedStart = ClampStartRow(startRow, bodyCapacity);
        int endExclusive = Math.Min(_bodyLines.Length, clampedStart + bodyCapacity);
        bool hasMoreRight = false;

        string[] slicedHeaders = new string[_headerLines.Length];
        for (int i = 0; i < _headerLines.Length; i++)
        {
            slicedHeaders[i] = SliceHorizontalAnsiSafe(_headerLines[i], horizontalOffset, viewportWidth, out bool overflow);
            hasMoreRight |= overflow;
        }

        int bodyCount = Math.Max(0, endExclusive - clampedStart);
        string[] slicedBody = new string[bodyCount];
        for (int i = 0; i < bodyCount; i++)
        {
            slicedBody[i] = SliceHorizontalAnsiSafe(_bodyLines[clampedStart + i], horizontalOffset, viewportWidth, out bool overflow);
            hasMoreRight |= overflow;
        }

        bool hasMoreAbove = clampedStart > 0;
        bool hasMoreBelow = endExclusive < _bodyLines.Length;
        string status = BuildStatusLine(clampedStart, endExclusive, horizontalOffset, hasMoreRight);

        return new ViewportSlice(
            slicedHeaders,
            slicedBody,
            clampedStart,
            endExclusive,
            _bodyLines.Length,
            horizontalOffset,
            viewportWidth,
            hasMoreAbove,
            hasMoreBelow,
            hasMoreRight,
            status);
    }

    public int ScrollDown(int currentRow, int viewportHeight, int step = 1)
    {
        if (step < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(step), step, "Scroll step cannot be negative.");
        }

        int bodyCapacity = Math.Max(0, viewportHeight - _headerLines.Length);
        return ClampStartRow(currentRow + step, bodyCapacity);
    }

    public int ScrollUp(int currentRow, int step = 1)
    {
        if (step < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(step), step, "Scroll step cannot be negative.");
        }

        return Math.Max(0, currentRow - step);
    }

    public int PageDown(int currentRow, int viewportHeight)
    {
        int bodyCapacity = Math.Max(1, viewportHeight - _headerLines.Length);
        return ScrollDown(currentRow, viewportHeight, bodyCapacity);
    }

    public int PageUp(int currentRow, int viewportHeight)
    {
        int bodyCapacity = Math.Max(1, viewportHeight - _headerLines.Length);
        return ScrollUp(currentRow, bodyCapacity);
    }

    public int ScrollToBottom(int viewportHeight)
    {
        int bodyCapacity = Math.Max(0, viewportHeight - _headerLines.Length);
        return Math.Max(0, _bodyLines.Length - bodyCapacity);
    }

    public ViewportSlice GoToLine(int oneBasedLineNumber, int viewportHeight, int viewportWidth, int horizontalOffset = 0)
    {
        if (oneBasedLineNumber <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(oneBasedLineNumber), oneBasedLineNumber, "Line number must be at least 1.");
        }

        return Slice(oneBasedLineNumber - 1, viewportHeight, viewportWidth, horizontalOffset);
    }

    public int FindNext(string searchTerm, int startAfterRow, bool ignoreCase = true, bool wrapAround = true)
    {
        if (string.IsNullOrEmpty(searchTerm))
        {
            throw new ArgumentException("Search term cannot be null or empty.", nameof(searchTerm));
        }

        if (_bodyLines.Length == 0)
        {
            return -1;
        }

        StringComparison comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        int start = Math.Clamp(startAfterRow + 1, 0, _bodyLines.Length);

        for (int i = start; i < _bodyLines.Length; i++)
        {
            if (ColorAnsiPaletteHelper.StripAnsi(_bodyLines[i]).Contains(searchTerm, comparison))
            {
                return i;
            }
        }

        if (wrapAround)
        {
            int limit = Math.Min(start, _bodyLines.Length);
            for (int i = 0; i < limit; i++)
            {
                if (ColorAnsiPaletteHelper.StripAnsi(_bodyLines[i]).Contains(searchTerm, comparison))
                {
                    return i;
                }
            }
        }

        return -1;
    }

    public int FindPrevious(string searchTerm, int startBeforeRow, bool ignoreCase = true, bool wrapAround = true)
    {
        if (string.IsNullOrEmpty(searchTerm))
        {
            throw new ArgumentException("Search term cannot be null or empty.", nameof(searchTerm));
        }

        if (_bodyLines.Length == 0)
        {
            return -1;
        }

        StringComparison comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        int start = Math.Clamp(startBeforeRow - 1, -1, _bodyLines.Length - 1);

        for (int i = start; i >= 0; i--)
        {
            if (ColorAnsiPaletteHelper.StripAnsi(_bodyLines[i]).Contains(searchTerm, comparison))
            {
                return i;
            }
        }

        if (wrapAround)
        {
            for (int i = _bodyLines.Length - 1; i > start; i--)
            {
                if (ColorAnsiPaletteHelper.StripAnsi(_bodyLines[i]).Contains(searchTerm, comparison))
                {
                    return i;
                }
            }
        }

        return -1;
    }

    public IReadOnlyList<int> FindAllMatches(string searchTerm, bool ignoreCase = true)
    {
        if (string.IsNullOrEmpty(searchTerm))
        {
            throw new ArgumentException("Search term cannot be null or empty.", nameof(searchTerm));
        }

        StringComparison comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        List<int> matches = [];

        for (int i = 0; i < _bodyLines.Length; i++)
        {
            if (ColorAnsiPaletteHelper.StripAnsi(_bodyLines[i]).Contains(searchTerm, comparison))
            {
                matches.Add(i);
            }
        }

        return matches;
    }

    private int ClampStartRow(int startRow, int bodyCapacity)
    {
        if (_bodyLines.Length == 0 || bodyCapacity <= 0)
        {
            return 0;
        }

        int maxStart = Math.Max(0, _bodyLines.Length - bodyCapacity);
        return Math.Clamp(startRow, 0, maxStart);
    }

    private string BuildStatusLine(int startRow, int endExclusive, int horizontalOffset, bool hasMoreRight)
    {
        if (_bodyLines.Length == 0)
        {
            return "Rows 0-0 of 0 (100%)";
        }

        int percent = (int)Math.Round(((double)endExclusive / _bodyLines.Length) * 100.0);
        string horizontalNote = horizontalOffset > 0 || hasMoreRight
            ? $" | Col {horizontalOffset + 1}{(hasMoreRight ? "+" : string.Empty)}"
            : string.Empty;

        return $"Rows {startRow + 1}-{endExclusive} of {_bodyLines.Length} ({percent}%){horizontalNote}";
    }

    private static string SliceHorizontalAnsiSafe(string line, int offset, int width, out bool hasOverflow)
    {
        StringBuilder activeStyle = new();
        StringBuilder result = new(Math.Min(line.Length, width + 16));
        int visibleIndex = 0;
        int taken = 0;
        bool wroteEscape = false;
        hasOverflow = false;

        int i = 0;
        while (i < line.Length)
        {
            int escapeLen = ColorAnsiPaletteHelper.MatchAnsiEscapeLength(line, i);
            if (escapeLen > 0)
            {
                string seq = line.Substring(i, escapeLen);
                if (visibleIndex < offset)
                {
                    if (seq == ResetCode)
                    {
                        activeStyle.Clear();
                    }
                    else
                    {
                        activeStyle.Append(seq);
                    }
                }
                else if (taken < width)
                {
                    result.Append(seq);
                    wroteEscape = true;
                }

                i += escapeLen;
                continue;
            }

            if (visibleIndex < offset)
            {
                visibleIndex++;
                i++;
                continue;
            }

            if (taken >= width)
            {
                hasOverflow = true;
                break;
            }

            if (taken == 0 && activeStyle.Length > 0)
            {
                result.Append(activeStyle);
                wroteEscape = true;
            }

            result.Append(line[i]);
            taken++;
            visibleIndex++;
            i++;
        }

        if (wroteEscape)
        {
            result.Append(ResetCode);
        }

        return result.ToString();
    }
}
