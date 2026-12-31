using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace Strata.Core.Observability.Tracing
{
    public sealed record OperatorTimingSample(
        string Path,
        string OperatorName,
        TimeSpan InclusiveDuration,
        TimeSpan ExclusiveDuration,
        long RowCount);

    public sealed record FlameFrame(
        string Name,
        string FullPath,
        int Depth,
        TimeSpan InclusiveDuration,
        TimeSpan ExclusiveDuration,
        int CallCount,
        long TotalRows,
        IReadOnlyList<FlameFrame> Children);

    public sealed class OperatorTimingFlameCollector
    {
        private readonly Func<long> _clock;
        private readonly double _ticksToSeconds;
        private readonly Stack<ActiveFrame> _stack = new();
        private readonly List<OperatorTimingSample> _samples = new();
        private readonly Dictionary<string, AggregateNode> _roots = new(StringComparer.Ordinal);
        private long _totalRootTicks;

        public OperatorTimingFlameCollector(Func<long>? clock = null, long? clockFrequency = null)
        {
            var freq = clockFrequency ?? Stopwatch.Frequency;
            if (freq <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(clockFrequency), "Clock frequency must be positive.");
            }

            _clock = clock ?? Stopwatch.GetTimestamp;
            _ticksToSeconds = 1.0 / freq;
        }

        public int ActiveDepth => _stack.Count;

        public int SampleCount => _samples.Count;

        public OperatorScope BeginOperator(string operatorName, long initialRows = 0)
        {
            if (string.IsNullOrWhiteSpace(operatorName))
            {
                throw new ArgumentException("Operator name cannot be null or whitespace.", nameof(operatorName));
            }

            if (initialRows < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(initialRows), "Initial rows cannot be negative.");
            }

            var name = operatorName.Trim();
            var path = _stack.Count == 0 ? name : $"{_stack.Peek().Path};{name}";
            var frame = new ActiveFrame(name, path, _stack.Count, _clock(), initialRows);
            _stack.Push(frame);
            return new OperatorScope(this, frame);
        }

        public OperatorTimingSample EndOperator(string? expectedOperatorName = null, long additionalRows = 0)
        {
            if (_stack.Count == 0)
            {
                throw new InvalidOperationException("No active operator frame to end.");
            }

            if (additionalRows < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(additionalRows), "Additional rows cannot be negative.");
            }

            var top = _stack.Peek();
            if (expectedOperatorName is not null &&
                !string.Equals(top.Name, expectedOperatorName.Trim(), StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Expected operator '{expectedOperatorName}' to end, but top frame is '{top.Name}'.");
            }

            return CloseFrame(top, additionalRows);
        }

        public void IngestSpanTree(IReadOnlyList<SpanNode> roots)
        {
            ArgumentNullException.ThrowIfNull(roots);
            foreach (var root in roots)
            {
                IngestNode(root, null, 0, isRoot: true);
            }
        }

        public IReadOnlyList<OperatorTimingSample> GetSamples()
        {
            return _samples.ToList();
        }

        public IReadOnlyList<FlameFrame> BuildFlameTree()
        {
            return _roots.Values
                .OrderByDescending(n => n.InclusiveTicks)
                .ThenBy(n => n.Name, StringComparer.Ordinal)
                .Select(ToFlameFrame)
                .ToList();
        }

        public IReadOnlyList<FlameFrame> GetHotspots(int topN)
        {
            if (topN <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(topN), "Top N must be positive.");
            }

            var all = new List<FlameFrame>();
            foreach (var root in BuildFlameTree())
            {
                Flatten(root, all);
            }

            return all
                .OrderByDescending(f => f.ExclusiveDuration)
                .ThenByDescending(f => f.InclusiveDuration)
                .Take(topN)
                .ToList();
        }

        public TimeSpan GetTotalElapsed()
        {
            return TicksToTimeSpan(_totalRootTicks);
        }

        public void Reset()
        {
            _stack.Clear();
            _samples.Clear();
            _roots.Clear();
            _totalRootTicks = 0;
        }

        private OperatorTimingSample CloseFrame(ActiveFrame frame, long additionalRows)
        {
            if (_stack.Count == 0 || !ReferenceEquals(_stack.Peek(), frame))
            {
                throw new InvalidOperationException(
                    $"Operator frame '{frame.Name}' cannot be closed out of LIFO order.");
            }

            _stack.Pop();
            frame.IsClosed = true;
            frame.RowCount += additionalRows;

            var endTicks = _clock();
            var inclusiveTicks = Math.Max(0, endTicks - frame.StartTicks);
            var exclusiveTicks = Math.Max(0, inclusiveTicks - frame.ChildElapsedTicks);

            if (_stack.Count > 0)
            {
                _stack.Peek().ChildElapsedTicks += inclusiveTicks;
            }
            else
            {
                _totalRootTicks += inclusiveTicks;
            }

            var sample = new OperatorTimingSample(
                frame.Path,
                frame.Name,
                TicksToTimeSpan(inclusiveTicks),
                TicksToTimeSpan(exclusiveTicks),
                frame.RowCount);

            _samples.Add(sample);
            RecordAggregatePath(frame.Path, inclusiveTicks, exclusiveTicks, frame.RowCount);
            return sample;
        }

        private void IngestNode(SpanNode node, string? parentPath, int depth, bool isRoot)
        {
            var name = node.Span.OperationName;
            var path = parentPath is null ? name : $"{parentPath};{name}";
            var inclusiveTicks = DurationToTicks(node.Span.Duration);
            long childSumTicks = 0;

            foreach (var child in node.Children)
            {
                childSumTicks += DurationToTicks(child.Span.Duration);
                IngestNode(child, path, depth + 1, isRoot: false);
            }

            var exclusiveTicks = Math.Max(0, inclusiveTicks - childSumTicks);
            long rowCount = 0;
            if (node.Span.Tags.TryGetValue("rows", out var rowsText) && long.TryParse(rowsText, out var parsed) && parsed >= 0)
            {
                rowCount = parsed;
            }

            if (isRoot)
            {
                _totalRootTicks += inclusiveTicks;
            }

            _samples.Add(new OperatorTimingSample(
                path,
                name,
                TicksToTimeSpan(inclusiveTicks),
                TicksToTimeSpan(exclusiveTicks),
                rowCount));

            RecordAggregatePath(path, inclusiveTicks, exclusiveTicks, rowCount);
        }

        private void RecordAggregatePath(string fullPath, long inclusiveTicks, long exclusiveTicks, long rows)
        {
            var segments = fullPath.Split(';');
            Dictionary<string, AggregateNode> currentMap = _roots;
            var builtPath = string.Empty;

            for (var i = 0; i < segments.Length; i++)
            {
                var segment = segments[i];
                builtPath = i == 0 ? segment : $"{builtPath};{segment}";

                if (!currentMap.TryGetValue(segment, out var node))
                {
                    node = new AggregateNode(segment, builtPath, i);
                    currentMap[segment] = node;
                }

                if (i == segments.Length - 1)
                {
                    node.InclusiveTicks += inclusiveTicks;
                    node.ExclusiveTicks += exclusiveTicks;
                    node.CallCount++;
                    node.TotalRows += rows;
                }

                currentMap = node.Children;
            }
        }

        private FlameFrame ToFlameFrame(AggregateNode node)
        {
            var children = node.Children.Values
                .OrderByDescending(c => c.InclusiveTicks)
                .ThenBy(c => c.Name, StringComparer.Ordinal)
                .Select(ToFlameFrame)
                .ToList();

            return new FlameFrame(
                node.Name,
                node.FullPath,
                node.Depth,
                TicksToTimeSpan(node.InclusiveTicks),
                TicksToTimeSpan(node.ExclusiveTicks),
                node.CallCount,
                node.TotalRows,
                children);
        }

        private static void Flatten(FlameFrame frame, List<FlameFrame> target)
        {
            target.Add(frame);
            foreach (var child in frame.Children)
            {
                Flatten(child, target);
            }
        }

        private TimeSpan TicksToTimeSpan(long ticks)
        {
            return TimeSpan.FromSeconds(ticks * _ticksToSeconds);
        }

        private long DurationToTicks(TimeSpan duration)
        {
            if (duration <= TimeSpan.Zero)
            {
                return 0;
            }

            return (long)Math.Round(duration.TotalSeconds / _ticksToSeconds);
        }

        internal sealed class ActiveFrame
        {
            public ActiveFrame(string name, string path, int depth, long startTicks, long initialRows)
            {
                Name = name;
                Path = path;
                Depth = depth;
                StartTicks = startTicks;
                RowCount = initialRows;
            }

            public string Name { get; }
            public string Path { get; }
            public int Depth { get; }
            public long StartTicks { get; }
            public long RowCount { get; set; }
            public long ChildElapsedTicks { get; set; }
            public bool IsClosed { get; set; }
        }

        private sealed class AggregateNode
        {
            public AggregateNode(string name, string fullPath, int depth)
            {
                Name = name;
                FullPath = fullPath;
                Depth = depth;
            }

            public string Name { get; }
            public string FullPath { get; }
            public int Depth { get; }
            public long InclusiveTicks { get; set; }
            public long ExclusiveTicks { get; set; }
            public int CallCount { get; set; }
            public long TotalRows { get; set; }
            public Dictionary<string, AggregateNode> Children { get; } = new(StringComparer.Ordinal);
        }

        public sealed class OperatorScope : IDisposable
        {
            private readonly OperatorTimingFlameCollector _collector;
            private readonly ActiveFrame _frame;

            internal OperatorScope(OperatorTimingFlameCollector collector, ActiveFrame frame)
            {
                _collector = collector;
                _frame = frame;
            }

            public string Path => _frame.Path;

            public void AddRows(long rows)
            {
                if (rows < 0)
                {
                    throw new ArgumentOutOfRangeException(nameof(rows), "Rows cannot be negative.");
                }

                if (!_frame.IsClosed)
                {
                    _frame.RowCount += rows;
                }
            }

            public void Dispose()
            {
                if (!_frame.IsClosed)
                {
                    _collector.CloseFrame(_frame, 0);
                }
            }
        }
    }
}
