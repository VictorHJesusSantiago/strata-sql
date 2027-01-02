using System;
using System.Collections.Generic;
using Strata.Cli.Formatting;
using Xunit;

namespace Strata.Core.Tests.Cli.Formatting;

public sealed class CliFormattingTests
{
    [Fact]
    public void BoxDrawingUnicodeTable_RendersSingleWithTitleAndFooter()
    {
        BoxDrawingUnicodeTable table = new(TableBorderStyle.Single, showRowSeparators: true, padding: 1);
        string output = table.Render(
            headers: ["ID", "Name", "Score"],
            rows:
            [
                ["1", "Alice", "95"],
                ["2", null, "88"]
            ],
            alignments: [ColumnAlignment.Right, ColumnAlignment.Left, ColumnAlignment.Right],
            title: "Results",
            footer: ["Total", "2 rows", "183"]);

        Assert.Contains("┌", output);
        Assert.Contains("Results", output);
        Assert.Contains("NULL", output);
        Assert.Contains("Total", output);
        Assert.Contains("┘", output);
        Assert.Contains("├", output);
    }

    [Fact]
    public void BoxDrawingUnicodeTable_HandlesAnsiMultiLineAndTruncation()
    {
        ColorAnsiPaletteHelper palette = new(AnsiColorMode.TrueColor);
        string colored = palette.Foreground("Administrator", new RgbColor(255, 0, 0));
        BoxDrawingUnicodeTable table = new(TableBorderStyle.Ascii, truncateWithEllipsis: true);

        string output = table.Render(
            headers: ["User", "Note"],
            rows: [[colored, "Line1\nLine2"]],
            columnWidths: [8, 6]);

        string plain = ColorAnsiPaletteHelper.StripAnsi(output);
        Assert.Contains("Admin...", plain);
        Assert.Contains("Line1", plain);
        Assert.Contains("Line2", plain);
        Assert.Contains("\x1b[0m", output);
    }

    [Fact]
    public void BoxDrawingUnicodeTable_ValidatesInvalidArguments()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new BoxDrawingUnicodeTable(padding: -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new BoxDrawingUnicodeTable((TableBorderStyle)99));

        BoxDrawingUnicodeTable table = new();
        Assert.Throws<ArgumentException>(() => table.Render([], []));
        Assert.Throws<ArgumentException>(() => table.Render(["A", "B"], [["1", "2", "3"]]));
        Assert.Throws<ArgumentException>(() => table.Render(["A", "B"], [], columnWidths: [5]));
        Assert.Throws<ArgumentException>(() => table.Render(["A", "B"], [], alignments: [ColumnAlignment.Left]));
        Assert.Throws<ArgumentException>(() => table.Render(["A", "B"], [], footer: ["OnlyOne"]));
        Assert.Throws<ArgumentOutOfRangeException>(() => table.Render(["A"], [], columnWidths: [0]));
    }

    [Fact]
    public void ColorAnsiPaletteHelper_DetectsModesAndDowngradesColors()
    {
        Assert.Equal(AnsiColorMode.None, ColorAnsiPaletteHelper.DetectColorMode(true, null, "xterm-256color", "truecolor"));
        Assert.Equal(AnsiColorMode.None, ColorAnsiPaletteHelper.DetectColorMode(false, "1", "xterm-256color", "truecolor"));
        Assert.Equal(AnsiColorMode.None, ColorAnsiPaletteHelper.DetectColorMode(false, null, "dumb", null));
        Assert.Equal(AnsiColorMode.TrueColor, ColorAnsiPaletteHelper.DetectColorMode(false, null, "xterm-256color", "truecolor"));
        Assert.Equal(AnsiColorMode.Extended256, ColorAnsiPaletteHelper.DetectColorMode(false, null, "xterm-256color", null));
        Assert.Equal(AnsiColorMode.Standard16, ColorAnsiPaletteHelper.DetectColorMode(false, null, "xterm", null));

        RgbColor parsedShort = RgbColor.FromHex("#f0a");
        Assert.Equal(new RgbColor(255, 0, 170), parsedShort);
        Assert.Throws<FormatException>(() => RgbColor.FromHex("not-a-color"));

        Assert.Equal(16, ColorAnsiPaletteHelper.RgbToAnsi256(new RgbColor(0, 0, 0)));
        Assert.Equal(231, ColorAnsiPaletteHelper.RgbToAnsi256(new RgbColor(255, 255, 255)));
        Assert.Equal(91, ColorAnsiPaletteHelper.RgbToAnsi16(new RgbColor(250, 10, 10)));
    }

    [Fact]
    public void ColorAnsiPaletteHelper_StylesStripsAndTruncatesSafely()
    {
        ColorAnsiPaletteHelper trueColor = new(AnsiColorMode.TrueColor);
        ColorAnsiPaletteHelper plainMode = new(AnsiColorMode.None);

        string kw = trueColor.Style("SELECT", SemanticTokenStyle.Keyword);
        Assert.Equal(6, ColorAnsiPaletteHelper.VisibleLength(kw));
        Assert.Equal("SELECT", ColorAnsiPaletteHelper.StripAnsi(kw));
        Assert.Equal("SELECT", plainMode.Style("SELECT", SemanticTokenStyle.Keyword));
        Assert.Equal("abc", plainMode.Bold("abc"));

        string truncated = ColorAnsiPaletteHelper.TruncateVisible(kw, 4, "…");
        Assert.Equal("SEL…", ColorAnsiPaletteHelper.StripAnsi(truncated));
        Assert.EndsWith("\x1b[0m", truncated);
        Assert.Equal(string.Empty, ColorAnsiPaletteHelper.TruncateVisible(kw, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => ColorAnsiPaletteHelper.TruncateVisible("abc", -1));
    }

    [Fact]
    public void ColumnWidthAutoFitter_FitsAllStrategiesAndDetectsWideChars()
    {
        string[] headers = ["ID", "Description", "Notes"];
        IReadOnlyList<string?>[] rows =
        [
            ["1", "Very long description value here", "Another fairly long note"],
            ["2", "Short", "漢字"]
        ];

        ColumnWidthAutoFitter fitter = new();
        ColumnFitResult widest = fitter.Fit(headers, rows, new ColumnFitOptions(40, MinColumnWidth: 3, Strategy: WidthShrinkStrategy.WidestFirst));
        ColumnFitResult proportional = fitter.Fit(headers, rows, new ColumnFitOptions(40, MinColumnWidth: 3, Strategy: WidthShrinkStrategy.Proportional));
        ColumnFitResult keepFirst = fitter.Fit(headers, rows, new ColumnFitOptions(40, MinColumnWidth: 3, Strategy: WidthShrinkStrategy.KeepFirstAndShrinkRest));

        Assert.True(widest.WasTruncated);
        Assert.True(widest.TotalWidth <= 40);
        Assert.True(proportional.TotalWidth <= 40);
        Assert.True(keepFirst.TotalWidth <= 40);
        Assert.Equal(Math.Max(3, widest.NaturalWidths[0]), keepFirst.Widths[0]);
        Assert.Equal(4, ColumnWidthAutoFitter.MeasureDisplayWidth("漢字"));
    }

    [Fact]
    public void ColumnWidthAutoFitter_SuggestsNumericAlignmentsAndValidates()
    {
        ColumnWidthAutoFitter fitter = new();
        IReadOnlyList<ColumnAlignment> alignments = fitter.SuggestAlignments(
            [
                ["Alice", "$1,200.50", "10%"],
                ["Bob", null, "NULL"]
            ],
            3);

        Assert.Equal(new[] { ColumnAlignment.Left, ColumnAlignment.Right, ColumnAlignment.Right }, alignments);
        Assert.Throws<ArgumentException>(() => fitter.Fit([], [], new ColumnFitOptions(80)));
        Assert.Throws<ArgumentOutOfRangeException>(() => fitter.Fit(["A"], [], new ColumnFitOptions(80, MinColumnWidth: 0)));
        Assert.Throws<ArgumentOutOfRangeException>(() => fitter.Fit(["A"], [], new ColumnFitOptions(80, MinColumnWidth: 5, MaxColumnWidth: 3)));
        Assert.Throws<ArgumentOutOfRangeException>(() => fitter.SuggestAlignments([], 0));
    }

    [Fact]
    public void PagerViewportSlicer_PagesScrollsSearchesAndSlicesAnsi()
    {
        ColorAnsiPaletteHelper palette = new(AnsiColorMode.TrueColor);
        string content = string.Join('\n',
            "HEADER LINE 1",
            palette.Foreground("alpha beta gamma delta", new RgbColor(0, 255, 0)),
            "row two target",
            "row three",
            "row four TARGET",
            "row five");

        PagerViewportSlicer slicer = new(content, pinnedHeaderLineCount: 1);
        Assert.Equal(1, slicer.PinnedHeaderLineCount);
        Assert.Equal(5, slicer.TotalBodyRows);

        ViewportSlice slice = slicer.Slice(startRow: 0, viewportHeight: 3, viewportWidth: 10, horizontalOffset: 6);
        Assert.Single(slice.HeaderLines);
        Assert.Equal(2, slice.BodyLines.Count);
        Assert.True(slice.HasMoreBelow);
        Assert.True(slice.HasMoreRight);
        Assert.StartsWith("beta gamma", ColorAnsiPaletteHelper.StripAnsi(slice.BodyLines[0]));

        Assert.Equal(2, slicer.PageDown(0, 3));
        Assert.Equal(0, slicer.PageUp(2, 3));
        Assert.Equal(3, slicer.ScrollToBottom(3));

        Assert.Equal(1, slicer.FindNext("target", -1));
        Assert.Equal(3, slicer.FindNext("target", 1));
        Assert.Equal(1, slicer.FindNext("target", 3, wrapAround: true));
        Assert.Equal(-1, slicer.FindNext("target", 3, wrapAround: false));
        Assert.Equal(3, slicer.FindPrevious("target", 0, wrapAround: true));
        Assert.Equal(new[] { 1, 3 }, slicer.FindAllMatches("target"));
        Assert.Equal(2, slicer.GoToLine(3, 3, 20).StartRow);
    }

    [Fact]
    public void PagerViewportSlicer_ValidatesInvalidArguments()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new PagerViewportSlicer("a\nb", pinnedHeaderLineCount: -1));
        PagerViewportSlicer slicer = new("a\nb\nc");
        Assert.Throws<ArgumentOutOfRangeException>(() => slicer.Slice(0, 0, 10));
        Assert.Throws<ArgumentOutOfRangeException>(() => slicer.Slice(0, 2, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => slicer.Slice(0, 2, 10, -1));
        Assert.Throws<ArgumentException>(() => slicer.FindNext(string.Empty, 0));
        Assert.Throws<ArgumentException>(() => slicer.FindPrevious(string.Empty, 0));
        Assert.Throws<ArgumentException>(() => slicer.FindAllMatches(string.Empty));
        Assert.Throws<ArgumentOutOfRangeException>(() => slicer.GoToLine(0, 2, 10));
    }

    [Fact]
    public void MarkdownReportBuilder_BuildsCompleteReportWithTocAndEscaping()
    {
        MarkdownReportBuilder builder = new();
        string markdown = builder
            .WithTableOfContents(maxLevel: 3)
            .Heading(1, "Query Report")
            .Heading(2, "Summary")
            .Paragraph("Execution overview.")
            .Alert("note", "All checks passed.")
            .CodeBlock("```sql\nSELECT 1;\n```", "markdown")
            .Table(
                ["Col|A", "Val"],
                [["a|b\nc", null]],
                [MarkdownAlignment.Left, MarkdownAlignment.Right])
            .KeyValueSummary([new KeyValuePair<string, string?>("Rows", "42")])
            .BulletList(["Fast", "Safe"])
            .NumberedList(["First", "Second"], start: 3)
            .TaskList([("Compile", true), ("Deploy", false)])
            .Blockquote("Line 1\nLine 2")
            .Details("Raw Plan", "Seq Scan")
            .HorizontalRule()
            .Heading(2, "Summary")
            .Build();

        Assert.Contains("## Table of Contents", markdown);
        Assert.Contains("(#summary)", markdown);
        Assert.Contains("(#summary-1)", markdown);
        Assert.Contains("> [!NOTE]", markdown);
        Assert.Contains("````markdown", markdown);
        Assert.Contains("a\\|b<br/>c", markdown);
        Assert.Contains("| --- | ---: |", markdown);
        Assert.Contains("3. First", markdown);
        Assert.Contains("- [x] Compile", markdown);
        Assert.Contains("- [ ] Deploy", markdown);
        Assert.Contains("<details>", markdown);
    }

    [Fact]
    public void MarkdownReportBuilder_ValidatesAndClears()
    {
        MarkdownReportBuilder builder = new();
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.Heading(0, "Bad"));
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.Heading(7, "Bad"));
        Assert.Throws<ArgumentException>(() => builder.Alert("   ", "msg"));
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.NumberedList(["x"], -1));
        Assert.Throws<ArgumentException>(() => builder.Table([], []));
        Assert.Throws<ArgumentException>(() => builder.Table(["A"], [["1", "2"]]));
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.WithTableOfContents(0));

        builder.Heading(1, "Keep").Clear();
        Assert.Equal(string.Empty, builder.Build());
    }
}
