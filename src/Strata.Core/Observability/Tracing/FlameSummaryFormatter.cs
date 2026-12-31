using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Strata.Core.Observability.Tracing
{
    public enum DurationUnit
    {
        Microseconds = 0,
        Milliseconds = 1,
        Seconds = 2
    }

    public sealed record FlameFormatOptions(
        int MaxDepth = 16,
        double MinSharePercent = 0.0,
        bool ShowRowCounts = true,
        bool ShowPercentages = true,
        bool IncludeHeader = true,
        DurationUnit Unit = DurationUnit.Milliseconds);

    public sealed class FlameSummaryFormatter
    {
        public string FormatTree(IReadOnlyList<FlameFrame> roots, FlameFormatOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(roots);
            var opts = ValidateOptions(options ?? new FlameFormatOptions());

            if (roots.Count == 0)
            {
                return "(no operator timing frames)";
            }

            var totalDuration = TimeSpan.FromTicks(roots.Sum(r => r.InclusiveDuration.Ticks));
            var sb = new StringBuilder();

            if (opts.IncludeHeader)
            {
                sb.Append("Flame Summary (total: ")
                  .Append(FormatDuration(totalDuration, opts.Unit))
                  .AppendLine(")");
            }

            for (var i = 0; i < roots.Count; i++)
            {
                var isLast = i == roots.Count - 1;
                FormatNode(sb, roots[i], string.Empty, isLast, isRoot: true, totalDuration, opts);
            }

            return sb.ToString().TrimEnd();
        }

        public string FormatFoldedStacks(IReadOnlyList<OperatorTimingSample> samples)
        {
            ArgumentNullException.ThrowIfNull(samples);
            if (samples.Count == 0)
            {
                return string.Empty;
            }

            var grouped = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (var sample in samples)
            {
                var micros = Math.Max(0.0, sample.ExclusiveDuration.TotalMicroseconds);
                if (grouped.TryGetValue(sample.Path, out var existing))
                {
                    grouped[sample.Path] = existing + micros;
                }
                else
                {
                    grouped[sample.Path] = micros;
                }
            }

            var lines = grouped
                .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair =>
                {
                    var rounded = (long)Math.Round(pair.Value);
                    return $"{pair.Key} {rounded}";
                });

            return string.Join(Environment.NewLine, lines);
        }

        public string FormatHotspotTable(IReadOnlyList<FlameFrame> hotspots, TimeSpan totalDuration, DurationUnit unit = DurationUnit.Milliseconds)
        {
            ArgumentNullException.ThrowIfNull(hotspots);
            if (hotspots.Count == 0)
            {
                return "(no hotspots)";
            }

            var nameWidth = Math.Max("Operator".Length, hotspots.Max(h => h.Name.Length));
            var sb = new StringBuilder();
            sb.Append("Operator".PadRight(nameWidth))
              .Append(" | Self".PadRight(14))
              .Append(" | Total".PadRight(14))
              .Append(" | Share".PadRight(9))
              .AppendLine(" | Calls");
            sb.AppendLine(new string('-', nameWidth + 46));

            foreach (var frame in hotspots)
            {
                var share = ComputeSharePercent(frame.ExclusiveDuration, totalDuration);
                sb.Append(frame.Name.PadRight(nameWidth))
                  .Append(" | ")
                  .Append(FormatDuration(frame.ExclusiveDuration, unit).PadLeft(11))
                  .Append(" | ")
                  .Append(FormatDuration(frame.InclusiveDuration, unit).PadLeft(11))
                  .Append(" | ")
                  .Append(share.ToString("F1", CultureInfo.InvariantCulture).PadLeft(5))
                  .Append("% | ")
                  .AppendLine(frame.CallCount.ToString(CultureInfo.InvariantCulture));
            }

            return sb.ToString().TrimEnd();
        }

        public string FormatSpanTimeline(IReadOnlyList<RecordedSpan> spans, int barWidth = 40, DurationUnit unit = DurationUnit.Milliseconds)
        {
            ArgumentNullException.ThrowIfNull(spans);
            if (barWidth < 10)
            {
                throw new ArgumentOutOfRangeException(nameof(barWidth), "Bar width must be at least 10.");
            }

            if (spans.Count == 0)
            {
                return "(no spans)";
            }

            var ordered = spans.OrderBy(s => s.StartTimestampTicks).ToList();
            var minStart = ordered.Min(s => s.StartTimestampTicks);
            var maxEnd = ordered.Max(s => s.EndTimestampTicks);
            var totalTicks = Math.Max(0, maxEnd - minStart);
            var labelWidth = Math.Max(8, ordered.Max(s => s.OperationName.Length));

            var sb = new StringBuilder();
            foreach (var span in ordered)
            {
                var startOffset = 0;
                var spanLength = 1;
                if (totalTicks > 0)
                {
                    var relStart = (double)(span.StartTimestampTicks - minStart) / totalTicks;
                    var relEnd = (double)(span.EndTimestampTicks - minStart) / totalTicks;
                    startOffset = Math.Clamp((int)Math.Floor(relStart * barWidth), 0, barWidth - 1);
                    var endPos = Math.Clamp((int)Math.Ceiling(relEnd * barWidth), startOffset + 1, barWidth);
                    spanLength = Math.Max(1, endPos - startOffset);
                }

                var bar = new StringBuilder(barWidth);
                bar.Append('.', startOffset);
                bar.Append(span.Status == SpanStatus.Error ? '!' : '#', spanLength);
                bar.Append('.', Math.Max(0, barWidth - startOffset - spanLength));

                sb.Append(span.OperationName.PadRight(labelWidth))
                  .Append(" [")
                  .Append(bar)
                  .Append("] ")
                  .AppendLine(FormatDuration(span.Duration, unit));
            }

            return sb.ToString().TrimEnd();
        }

        private void FormatNode(
            StringBuilder sb,
            FlameFrame frame,
            string prefix,
            bool isLast,
            bool isRoot,
            TimeSpan totalDuration,
            FlameFormatOptions options)
        {
            if (frame.Depth > options.MaxDepth)
            {
                return;
            }

            var share = ComputeSharePercent(frame.InclusiveDuration, totalDuration);
            if (!isRoot && share < options.MinSharePercent)
            {
                return;
            }

            sb.Append(prefix);
            if (!isRoot)
            {
                sb.Append(isLast ? "\\-- " : "|-- ");
            }

            sb.Append(frame.Name)
              .Append(" [incl: ")
              .Append(FormatDuration(frame.InclusiveDuration, options.Unit))
              .Append(", self: ")
              .Append(FormatDuration(frame.ExclusiveDuration, options.Unit));

            if (options.ShowPercentages)
            {
                sb.Append(", ")
                  .Append(share.ToString("F1", CultureInfo.InvariantCulture))
                  .Append('%');
            }

            sb.Append(", calls: ")
              .Append(frame.CallCount.ToString(CultureInfo.InvariantCulture));

            if (options.ShowRowCounts && frame.TotalRows > 0)
            {
                sb.Append(", rows: ")
                  .Append(frame.TotalRows.ToString(CultureInfo.InvariantCulture));
            }

            sb.AppendLine("]");

            var childPrefix = isRoot ? string.Empty : prefix + (isLast ? "    " : "|   ");
            for (var i = 0; i < frame.Children.Count; i++)
            {
                FormatNode(sb, frame.Children[i], childPrefix, i == frame.Children.Count - 1, isRoot: false, totalDuration, options);
            }
        }

        private static FlameFormatOptions ValidateOptions(FlameFormatOptions options)
        {
            if (options.MaxDepth < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(options), "MaxDepth cannot be negative.");
            }

            if (options.MinSharePercent < 0.0 || options.MinSharePercent > 100.0 || double.IsNaN(options.MinSharePercent))
            {
                throw new ArgumentOutOfRangeException(nameof(options), "MinSharePercent must be between 0 and 100.");
            }

            return options;
        }

        private static double ComputeSharePercent(TimeSpan part, TimeSpan total)
        {
            if (total <= TimeSpan.Zero || part <= TimeSpan.Zero)
            {
                return 0.0;
            }

            return (part.TotalSeconds / total.TotalSeconds) * 100.0;
        }

        private static string FormatDuration(TimeSpan duration, DurationUnit unit)
        {
            return unit switch
            {
                DurationUnit.Microseconds => $"{duration.TotalMicroseconds.ToString("F1", CultureInfo.InvariantCulture)}us",
                DurationUnit.Milliseconds => $"{duration.TotalMilliseconds.ToString("F2", CultureInfo.InvariantCulture)}ms",
                DurationUnit.Seconds => $"{duration.TotalSeconds.ToString("F3", CultureInfo.InvariantCulture)}s",
                _ => throw new ArgumentOutOfRangeException(nameof(unit), $"Unsupported duration unit: {unit}.")
            };
        }
    }
}
