using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Strata.Cli.Exporters
{
    public enum HeatmapMetric
    {
        UsedBytes,
        FillRatio,
        Fragmentation,
        WastedBytes
    }

    public sealed record StorageCell(
        string Name,
        string Group,
        long UsedBytes,
        long AllocatedBytes,
        long PageCount = 0,
        double FragmentationRatio = 0.0);

    public sealed record HeatmapRenderOptions(
        int Width = 60,
        HeatmapMetric Metric = HeatmapMetric.UsedBytes,
        bool UseUnicodeBlocks = true,
        bool IncludeLegend = true,
        bool SortDescending = true);

    public sealed class StorageHeatmapRenderer
    {
        private static readonly char[] AsciiRamp = ['.', ':', '-', '=', '+', '*', '#', '%', '@'];
        private static readonly char[] UnicodeRamp = ['░', '▒', '▓', '█'];

        public string RenderAscii(IReadOnlyList<StorageCell> cells, HeatmapRenderOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(cells);
            var opts = options ?? new HeatmapRenderOptions();
            ValidateCellsAndOptions(cells, opts);

            var scored = cells
                .Select(c => (Cell: c, Value: ComputeMetricValue(c, opts.Metric)))
                .ToList();

            var maxVal = scored.Max(s => s.Value);
            var barWidth = Math.Max(10, opts.Width - 32);
            var sb = new StringBuilder();
            sb.Append("Storage Heatmap (Metric: ").Append(opts.Metric).AppendLine(")");
            sb.AppendLine(new string('-', Math.Max(40, opts.Width)));

            var groups = scored
                .GroupBy(s => string.IsNullOrWhiteSpace(s.Cell.Group) ? "default" : s.Cell.Group.Trim(), StringComparer.OrdinalIgnoreCase)
                .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase);

            foreach (var group in groups)
            {
                sb.Append('[').Append(group.Key).AppendLine("]");
                var ordered = opts.SortDescending
                    ? group.OrderByDescending(s => s.Value).ThenBy(s => s.Cell.Name, StringComparer.OrdinalIgnoreCase)
                    : group.OrderBy(s => s.Cell.Name, StringComparer.OrdinalIgnoreCase);

                foreach (var item in ordered)
                {
                    var normalized = NormalizeValue(item.Value, maxVal, opts.Metric);
                    var filled = (int)Math.Round(normalized * barWidth);
                    var fillChar = GetIntensityChar(normalized, opts.UseUnicodeBlocks);
                    var bar = new string(fillChar, filled) + new string(' ', barWidth - filled);
                    var label = TruncateOrPad(item.Cell.Name, 18);
                    var formatted = FormatMetric(item.Value, opts.Metric);

                    sb.Append("  ").Append(label).Append(" |").Append(bar).Append("| ").AppendLine(formatted);
                }
            }

            if (opts.IncludeLegend)
            {
                var ramp = opts.UseUnicodeBlocks ? new string(UnicodeRamp) : new string(AsciiRamp);
                sb.AppendLine(new string('-', Math.Max(40, opts.Width)));
                sb.Append("Legend: low [").Append(ramp).AppendLine("] high");
            }

            return sb.ToString().TrimEnd();
        }

        public string RenderSvg(
            IReadOnlyList<StorageCell> cells,
            int columns = 4,
            HeatmapMetric metric = HeatmapMetric.UsedBytes)
        {
            ArgumentNullException.ThrowIfNull(cells);
            if (columns < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(columns), columns, "columns must be at least 1.");
            }

            ValidateCells(cells);

            var scored = cells
                .Select(c => (Cell: c, Value: ComputeMetricValue(c, metric)))
                .OrderByDescending(s => s.Value)
                .ThenBy(s => s.Cell.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var maxVal = scored.Max(s => s.Value);
            var rows = (int)Math.Ceiling(scored.Count / (double)columns);
            const int cellWidth = 180;
            const int cellHeight = 76;
            const int pad = 10;
            var width = (columns * (cellWidth + pad)) + pad;
            var height = (rows * (cellHeight + pad)) + pad + 32;

            var sb = new StringBuilder();
            sb.Append("<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"").Append(width)
              .Append("\" height=\"").Append(height).AppendLine("\" font-family=\"Helvetica, Arial, sans-serif\">");
            sb.Append("  <rect width=\"100%\" height=\"100%\" fill=\"#fafafa\" />");
            sb.AppendLine();
            sb.Append("  <text x=\"").Append(pad).Append("\" y=\"22\" font-size=\"14\" font-weight=\"bold\" fill=\"#263238\">")
              .Append("Storage Heatmap - ").Append(metric).AppendLine("</text>");

            for (var i = 0; i < scored.Count; i++)
            {
                var item = scored[i];
                var col = i % columns;
                var row = i / columns;
                var x = pad + (col * (cellWidth + pad));
                var y = 32 + pad + (row * (cellHeight + pad));
                var normalized = NormalizeValue(item.Value, maxVal, metric);
                var fill = InterpolateColorHex(normalized);
                var textColor = normalized > 0.6 ? "#ffffff" : "#263238";
                var formatted = FormatMetric(item.Value, metric);

                sb.Append("  <g><title>")
                  .Append(EscapeXml(item.Cell.Name)).Append(" (").Append(EscapeXml(item.Cell.Group))
                  .Append("): ").Append(EscapeXml(formatted)).Append("</title>");
                sb.Append("<rect x=\"").Append(x).Append("\" y=\"").Append(y)
                  .Append("\" width=\"").Append(cellWidth).Append("\" height=\"").Append(cellHeight)
                  .Append("\" rx=\"6\" fill=\"").Append(fill).Append("\" stroke=\"#cfd8dc\" />");
                sb.Append("<text x=\"").Append(x + 10).Append("\" y=\"").Append(y + 28)
                  .Append("\" font-size=\"12\" font-weight=\"bold\" fill=\"").Append(textColor).Append("\">")
                  .Append(EscapeXml(Truncate(item.Cell.Name, 20))).Append("</text>");
                sb.Append("<text x=\"").Append(x + 10).Append("\" y=\"").Append(y + 52)
                  .Append("\" font-size=\"11\" fill=\"").Append(textColor).Append("\">")
                  .Append(EscapeXml(formatted)).AppendLine("</text></g>");
            }

            sb.Append("</svg>");
            return sb.ToString();
        }

        public static char GetIntensityChar(double normalized, bool useUnicode)
        {
            var clamped = Math.Clamp(normalized, 0.0, 1.0);
            var ramp = useUnicode ? UnicodeRamp : AsciiRamp;
            var index = (int)Math.Round(clamped * (ramp.Length - 1));
            return ramp[index];
        }

        public static string InterpolateColorHex(double normalized)
        {
            var t = Math.Clamp(normalized, 0.0, 1.0);
            int r;
            int g;
            int b;

            if (t < 0.5)
            {
                var local = t * 2.0;
                r = (int)Math.Round(224 + ((255 - 224) * local));
                g = (int)Math.Round(242 + ((193 - 242) * local));
                b = (int)Math.Round(241 + ((7 - 241) * local));
            }
            else
            {
                var local = (t - 0.5) * 2.0;
                r = (int)Math.Round(255 + ((198 - 255) * local));
                g = (int)Math.Round(193 + ((40 - 193) * local));
                b = (int)Math.Round(7 + ((40 - 7) * local));
            }

            return $"#{r:x2}{g:x2}{b:x2}";
        }

        public static double ComputeMetricValue(StorageCell cell, HeatmapMetric metric)
        {
            ArgumentNullException.ThrowIfNull(cell);
            return metric switch
            {
                HeatmapMetric.UsedBytes => cell.UsedBytes,
                HeatmapMetric.FillRatio => cell.AllocatedBytes > 0 ? Math.Clamp((double)cell.UsedBytes / cell.AllocatedBytes, 0.0, 1.0) : 0.0,
                HeatmapMetric.Fragmentation => Math.Clamp(cell.FragmentationRatio, 0.0, 1.0),
                HeatmapMetric.WastedBytes => Math.Max(0L, cell.AllocatedBytes - cell.UsedBytes),
                _ => throw new ArgumentOutOfRangeException(nameof(metric), metric, "Unsupported heatmap metric.")
            };
        }

        private static void ValidateCellsAndOptions(IReadOnlyList<StorageCell> cells, HeatmapRenderOptions opts)
        {
            if (opts.Width < 10)
            {
                throw new ArgumentOutOfRangeException(nameof(opts), opts.Width, "Width must be at least 10.");
            }

            ValidateCells(cells);
        }

        private static void ValidateCells(IReadOnlyList<StorageCell> cells)
        {
            if (cells.Count == 0)
            {
                throw new ArgumentException("At least one storage cell is required.", nameof(cells));
            }

            foreach (var cell in cells)
            {
                ArgumentNullException.ThrowIfNull(cell);
                if (string.IsNullOrWhiteSpace(cell.Name))
                {
                    throw new ArgumentException("Storage cell name cannot be empty.");
                }

                if (cell.UsedBytes < 0 || cell.AllocatedBytes < 0 || cell.PageCount < 0)
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(cells),
                        $"Storage cell '{cell.Name}' cannot have negative byte or page counts.");
                }

                if (double.IsNaN(cell.FragmentationRatio)
                    || cell.FragmentationRatio < 0.0
                    || cell.FragmentationRatio > 1.0)
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(cells),
                        cell.FragmentationRatio,
                        $"FragmentationRatio for '{cell.Name}' must be between 0 and 1.");
                }
            }
        }

        private static double NormalizeValue(double value, double maxVal, HeatmapMetric metric)
        {
            if (metric is HeatmapMetric.FillRatio or HeatmapMetric.Fragmentation)
            {
                return Math.Clamp(value, 0.0, 1.0);
            }

            return maxVal > 0.0 ? Math.Clamp(value / maxVal, 0.0, 1.0) : 0.0;
        }

        private static string FormatMetric(double value, HeatmapMetric metric)
        {
            return metric switch
            {
                HeatmapMetric.FillRatio or HeatmapMetric.Fragmentation =>
                    $"{(value * 100.0).ToString("F1", CultureInfo.InvariantCulture)}%",
                _ => TableProfileMarkdownReport.FormatBytes((long)Math.Round(value))
            };
        }

        private static string TruncateOrPad(string value, int width)
        {
            return value.Length > width ? Truncate(value, width) : value.PadRight(width);
        }

        private static string Truncate(string value, int maxLen)
        {
            return value.Length <= maxLen ? value : $"{value[..(maxLen - 1)]}~";
        }

        private static string EscapeXml(string value)
        {
            return value
                .Replace("&", "&amp;", StringComparison.Ordinal)
                .Replace("<", "&lt;", StringComparison.Ordinal)
                .Replace(">", "&gt;", StringComparison.Ordinal)
                .Replace("\"", "&quot;", StringComparison.Ordinal);
        }
    }
}
