using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Strata.Cli.Formatting;

public enum MarkdownAlignment
{
    Left,
    Center,
    Right
}

public sealed class MarkdownReportBuilder
{
    private readonly List<string> _blocks = [];
    private readonly List<(int Level, string Text, string Slug)> _headings = [];
    private readonly Dictionary<string, int> _slugCounts = new(StringComparer.Ordinal);
    private bool _includeToc;
    private int _tocMaxLevel = 3;

    public MarkdownReportBuilder Heading(int level, string text)
    {
        if (level is < 1 or > 6)
        {
            throw new ArgumentOutOfRangeException(nameof(level), level, "Markdown heading level must be between 1 and 6.");
        }

        ArgumentNullException.ThrowIfNull(text);
        string cleaned = text.Replace("\r\n", " ", StringComparison.Ordinal)
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Trim();

        string slug = CreateUniqueSlug(cleaned);
        _headings.Add((level, cleaned, slug));
        _blocks.Add($"{new string('#', level)} {cleaned}");
        return this;
    }

    public MarkdownReportBuilder Paragraph(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        _blocks.Add(text.TrimEnd());
        return this;
    }

    public MarkdownReportBuilder HorizontalRule()
    {
        _blocks.Add("---");
        return this;
    }

    public MarkdownReportBuilder Blockquote(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        string[] lines = SplitLines(text);
        StringBuilder sb = new();
        for (int i = 0; i < lines.Length; i++)
        {
            if (i > 0)
            {
                sb.AppendLine();
            }

            sb.Append("> ");
            sb.Append(lines[i]);
        }

        _blocks.Add(sb.ToString());
        return this;
    }

    public MarkdownReportBuilder Alert(string kind, string message)
    {
        if (string.IsNullOrWhiteSpace(kind))
        {
            throw new ArgumentException("Alert kind cannot be null or whitespace.", nameof(kind));
        }

        ArgumentNullException.ThrowIfNull(message);
        string normalizedKind = kind.Trim().ToUpperInvariant();
        StringBuilder sb = new();
        sb.AppendLine($"> [!{normalizedKind}]");

        string[] lines = SplitLines(message);
        for (int i = 0; i < lines.Length; i++)
        {
            if (i > 0)
            {
                sb.AppendLine();
            }

            sb.Append("> ");
            sb.Append(lines[i]);
        }

        _blocks.Add(sb.ToString());
        return this;
    }

    public MarkdownReportBuilder CodeBlock(string code, string language = "")
    {
        ArgumentNullException.ThrowIfNull(code);
        ArgumentNullException.ThrowIfNull(language);

        int fenceLen = Math.Max(3, LongestBacktickRun(code) + 1);
        string fence = new('`', fenceLen);
        string normalizedCode = code.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

        StringBuilder sb = new();
        sb.Append(fence);
        sb.AppendLine(language.Trim());
        sb.Append(normalizedCode);
        if (!normalizedCode.EndsWith('\n') && normalizedCode.Length > 0)
        {
            sb.AppendLine();
        }

        sb.Append(fence);
        _blocks.Add(sb.ToString());
        return this;
    }

    public MarkdownReportBuilder BulletList(IEnumerable<string> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        List<string> lines = [];
        foreach (string item in items)
        {
            ArgumentNullException.ThrowIfNull(item);
            lines.Add($"- {item}");
        }

        if (lines.Count > 0)
        {
            _blocks.Add(string.Join(Environment.NewLine, lines));
        }

        return this;
    }

    public MarkdownReportBuilder NumberedList(IEnumerable<string> items, int start = 1)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (start < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(start), start, "List start index cannot be negative.");
        }

        List<string> lines = [];
        int index = start;
        foreach (string item in items)
        {
            ArgumentNullException.ThrowIfNull(item);
            lines.Add($"{index}. {item}");
            index++;
        }

        if (lines.Count > 0)
        {
            _blocks.Add(string.Join(Environment.NewLine, lines));
        }

        return this;
    }

    public MarkdownReportBuilder TaskList(IEnumerable<(string Text, bool Done)> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        List<string> lines = [];
        foreach ((string text, bool done) in items)
        {
            ArgumentNullException.ThrowIfNull(text);
            lines.Add($"- [{(done ? "x" : " ")}] {text}");
        }

        if (lines.Count > 0)
        {
            _blocks.Add(string.Join(Environment.NewLine, lines));
        }

        return this;
    }

    public MarkdownReportBuilder Table(
        IReadOnlyList<string> headers,
        IReadOnlyList<IReadOnlyList<string?>> rows,
        IReadOnlyList<MarkdownAlignment>? alignments = null,
        string nullPlaceholder = "NULL")
    {
        ArgumentNullException.ThrowIfNull(headers);
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(nullPlaceholder);

        if (headers.Count == 0)
        {
            throw new ArgumentException("At least one table header is required.", nameof(headers));
        }

        if (alignments is not null && alignments.Count != headers.Count)
        {
            throw new ArgumentException("Alignments count must match header count.", nameof(alignments));
        }

        StringBuilder sb = new();
        sb.Append("| ");
        sb.Append(string.Join(" | ", headers.Select(h => EscapeTableCell(h, string.Empty))));
        sb.AppendLine(" |");

        sb.Append("| ");
        IEnumerable<string> separators = Enumerable.Range(0, headers.Count).Select(i =>
        {
            MarkdownAlignment align = alignments is not null ? alignments[i] : MarkdownAlignment.Left;
            return align switch
            {
                MarkdownAlignment.Left => "---",
                MarkdownAlignment.Center => ":---:",
                MarkdownAlignment.Right => "---:",
                _ => throw new ArgumentOutOfRangeException(nameof(alignments), align, "Unsupported markdown alignment.")
            };
        });
        sb.Append(string.Join(" | ", separators));
        sb.Append(" |");

        for (int r = 0; r < rows.Count; r++)
        {
            IReadOnlyList<string?> row = rows[r] ?? throw new ArgumentException($"Row at index {r} is null.", nameof(rows));
            if (row.Count > headers.Count)
            {
                throw new ArgumentException($"Row {r} has {row.Count} cells, exceeding header count {headers.Count}.", nameof(rows));
            }

            sb.AppendLine();
            sb.Append("| ");
            IEnumerable<string> cells = Enumerable.Range(0, headers.Count).Select(c =>
            {
                string? raw = c < row.Count ? row[c] : null;
                return EscapeTableCell(raw, nullPlaceholder);
            });
            sb.Append(string.Join(" | ", cells));
            sb.Append(" |");
        }

        _blocks.Add(sb.ToString());
        return this;
    }

    public MarkdownReportBuilder KeyValueSummary(
        IEnumerable<KeyValuePair<string, string?>> entries,
        string keyHeader = "Metric",
        string valueHeader = "Value")
    {
        ArgumentNullException.ThrowIfNull(entries);
        List<IReadOnlyList<string?>> rows = [];
        foreach (KeyValuePair<string, string?> pair in entries)
        {
            rows.Add([pair.Key, pair.Value]);
        }

        return Table([keyHeader, valueHeader], rows);
    }

    public MarkdownReportBuilder Details(string summary, string body)
    {
        ArgumentNullException.ThrowIfNull(summary);
        ArgumentNullException.ThrowIfNull(body);
        StringBuilder sb = new();
        sb.AppendLine("<details>");
        sb.AppendLine($"<summary>{summary.Trim()}</summary>");
        sb.AppendLine();
        sb.AppendLine(body.TrimEnd());
        sb.AppendLine();
        sb.Append("</details>");
        _blocks.Add(sb.ToString());
        return this;
    }

    public MarkdownReportBuilder WithTableOfContents(int maxLevel = 3)
    {
        if (maxLevel is < 1 or > 6)
        {
            throw new ArgumentOutOfRangeException(nameof(maxLevel), maxLevel, "TOC max level must be between 1 and 6.");
        }

        _includeToc = true;
        _tocMaxLevel = maxLevel;
        return this;
    }

    public MarkdownReportBuilder Clear()
    {
        _blocks.Clear();
        _headings.Clear();
        _slugCounts.Clear();
        _includeToc = false;
        _tocMaxLevel = 3;
        return this;
    }

    public string Build()
    {
        List<string> sections = [];
        if (_includeToc)
        {
            string? toc = BuildTableOfContents();
            if (!string.IsNullOrEmpty(toc))
            {
                sections.Add(toc);
            }
        }

        sections.AddRange(_blocks);
        return string.Join(Environment.NewLine + Environment.NewLine, sections);
    }

    public static string EscapeTableCell(string? value, string nullPlaceholder = "NULL")
    {
        if (value is null)
        {
            return nullPlaceholder;
        }

        return ColorAnsiPaletteHelper.StripAnsi(value)
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("|", "\\|", StringComparison.Ordinal)
            .Replace("\r\n", "<br/>", StringComparison.Ordinal)
            .Replace("\r", "<br/>", StringComparison.Ordinal)
            .Replace("\n", "<br/>", StringComparison.Ordinal);
    }

    private string? BuildTableOfContents()
    {
        List<(int Level, string Text, string Slug)> eligible = _headings
            .Where(h => h.Level <= _tocMaxLevel)
            .ToList();

        if (eligible.Count == 0)
        {
            return null;
        }

        int minLevel = eligible.Min(h => h.Level);
        StringBuilder sb = new();
        sb.Append("## Table of Contents");
        foreach ((int level, string text, string slug) in eligible)
        {
            sb.AppendLine();
            sb.Append(' ', (level - minLevel) * 2);
            sb.Append($"- [{text}](#{slug})");
        }

        return sb.ToString();
    }

    private string CreateUniqueSlug(string text)
    {
        StringBuilder sb = new(text.Length);
        bool lastWasDash = false;
        foreach (char c in text.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(c))
            {
                sb.Append(c);
                lastWasDash = false;
            }
            else if (char.IsWhiteSpace(c) || c == '-' || c == '_')
            {
                if (!lastWasDash && sb.Length > 0)
                {
                    sb.Append('-');
                    lastWasDash = true;
                }
            }
        }

        string baseSlug = sb.ToString().TrimEnd('-');
        if (baseSlug.Length == 0)
        {
            baseSlug = "section";
        }

        if (_slugCounts.TryGetValue(baseSlug, out int count))
        {
            _slugCounts[baseSlug] = count + 1;
            return $"{baseSlug}-{count}";
        }

        _slugCounts[baseSlug] = 1;
        return baseSlug;
    }

    private static int LongestBacktickRun(string text)
    {
        int longest = 0;
        int current = 0;
        foreach (char c in text)
        {
            if (c == '`')
            {
                current++;
                if (current > longest)
                {
                    longest = current;
                }
            }
            else
            {
                current = 0;
            }
        }

        return longest;
    }

    private static string[] SplitLines(string text)
    {
        return text.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n');
    }
}
