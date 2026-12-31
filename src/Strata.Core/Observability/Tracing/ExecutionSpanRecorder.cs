using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace Strata.Core.Observability.Tracing
{
    public enum SpanStatus
    {
        Unset = 0,
        Ok = 1,
        Error = 2
    }

    public enum SpanKind
    {
        Internal = 0,
        Server = 1,
        Client = 2,
        Query = 3,
        Operator = 4
    }

    public sealed record SpanEvent(
        string Name,
        long TimestampTicks,
        IReadOnlyDictionary<string, string> Attributes);

    public sealed record RecordedSpan(
        string TraceId,
        string SpanId,
        string? ParentSpanId,
        string OperationName,
        SpanKind Kind,
        long StartTimestampTicks,
        long EndTimestampTicks,
        TimeSpan Duration,
        SpanStatus Status,
        string? StatusDescription,
        IReadOnlyDictionary<string, string> Tags,
        IReadOnlyList<SpanEvent> Events);

    public sealed record SpanNode(
        RecordedSpan Span,
        IReadOnlyList<SpanNode> Children);

    public sealed class ExecutionSpanRecorder
    {
        private readonly object _sync = new();
        private readonly TraceContextPropagator _propagator;
        private readonly Func<long> _clock;
        private readonly double _ticksToSeconds;
        private readonly int _maxCompletedSpans;
        private readonly Dictionary<string, MutableSpan> _activeSpans = new(StringComparer.Ordinal);
        private readonly Queue<RecordedSpan> _completedSpans = new();
        private long _droppedSpanCount;

        public ExecutionSpanRecorder(
            int maxCompletedSpans = 4096,
            TraceContextPropagator? propagator = null,
            Func<long>? clock = null,
            long? clockFrequency = null)
        {
            if (maxCompletedSpans <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxCompletedSpans), "Max completed spans must be positive.");
            }

            var freq = clockFrequency ?? Stopwatch.Frequency;
            if (freq <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(clockFrequency), "Clock frequency must be positive.");
            }

            _maxCompletedSpans = maxCompletedSpans;
            _propagator = propagator ?? new TraceContextPropagator();
            _clock = clock ?? Stopwatch.GetTimestamp;
            _ticksToSeconds = 1.0 / freq;
        }

        public int ActiveSpanCount
        {
            get
            {
                lock (_sync)
                {
                    return _activeSpans.Count;
                }
            }
        }

        public int CompletedSpanCount
        {
            get
            {
                lock (_sync)
                {
                    return _completedSpans.Count;
                }
            }
        }

        public long DroppedSpanCount
        {
            get
            {
                lock (_sync)
                {
                    return _droppedSpanCount;
                }
            }
        }

        public SpanScope StartSpan(
            string operationName,
            TraceContext? parentContext = null,
            SpanKind kind = SpanKind.Internal)
        {
            if (string.IsNullOrWhiteSpace(operationName))
            {
                throw new ArgumentException("Operation name cannot be null or whitespace.", nameof(operationName));
            }

            var context = parentContext is null
                ? _propagator.CreateRoot()
                : _propagator.CreateChild(parentContext);

            var span = new MutableSpan(
                context,
                parentContext?.SpanId,
                operationName.Trim(),
                kind,
                _clock());

            lock (_sync)
            {
                _activeSpans[context.SpanId] = span;
            }

            return new SpanScope(this, span);
        }

        public IReadOnlyList<RecordedSpan> GetCompletedSpans()
        {
            lock (_sync)
            {
                return _completedSpans.ToList();
            }
        }

        public IReadOnlyList<string> GetActiveSpanIds()
        {
            lock (_sync)
            {
                return _activeSpans.Keys.ToList();
            }
        }

        public IReadOnlyList<RecordedSpan> GetSpansByTrace(string traceId)
        {
            if (string.IsNullOrWhiteSpace(traceId))
            {
                throw new ArgumentException("Trace ID cannot be null or whitespace.", nameof(traceId));
            }

            lock (_sync)
            {
                return _completedSpans
                    .Where(s => string.Equals(s.TraceId, traceId, StringComparison.Ordinal))
                    .OrderBy(s => s.StartTimestampTicks)
                    .ToList();
            }
        }

        public IReadOnlyList<SpanNode> BuildSpanTree(string traceId)
        {
            var spans = GetSpansByTrace(traceId);
            if (spans.Count == 0)
            {
                return Array.Empty<SpanNode>();
            }

            var spanIds = new HashSet<string>(spans.Select(s => s.SpanId), StringComparer.Ordinal);
            var childrenByParent = new Dictionary<string, List<RecordedSpan>>(StringComparer.Ordinal);
            var roots = new List<RecordedSpan>();

            foreach (var span in spans)
            {
                if (span.ParentSpanId is not null && spanIds.Contains(span.ParentSpanId))
                {
                    if (!childrenByParent.TryGetValue(span.ParentSpanId, out var list))
                    {
                        list = new List<RecordedSpan>();
                        childrenByParent[span.ParentSpanId] = list;
                    }

                    list.Add(span);
                }
                else
                {
                    roots.Add(span);
                }
            }

            SpanNode BuildNode(RecordedSpan current)
            {
                if (!childrenByParent.TryGetValue(current.SpanId, out var children))
                {
                    return new SpanNode(current, Array.Empty<SpanNode>());
                }

                var ordered = children
                    .OrderBy(c => c.StartTimestampTicks)
                    .Select(BuildNode)
                    .ToList();
                return new SpanNode(current, ordered);
            }

            return roots.OrderBy(r => r.StartTimestampTicks).Select(BuildNode).ToList();
        }

        public IReadOnlyList<RecordedSpan> FindSlowestSpans(int count)
        {
            if (count <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(count), "Count must be positive.");
            }

            lock (_sync)
            {
                return _completedSpans
                    .OrderByDescending(s => s.Duration)
                    .Take(count)
                    .ToList();
            }
        }

        public TimeSpan GetTotalTraceDuration(string traceId)
        {
            var spans = GetSpansByTrace(traceId);
            if (spans.Count == 0)
            {
                return TimeSpan.Zero;
            }

            var minStart = spans.Min(s => s.StartTimestampTicks);
            var maxEnd = spans.Max(s => s.EndTimestampTicks);
            return TicksToTimeSpan(Math.Max(0, maxEnd - minStart));
        }

        public void Clear()
        {
            lock (_sync)
            {
                _activeSpans.Clear();
                _completedSpans.Clear();
                _droppedSpanCount = 0;
            }
        }

        private void CompleteSpan(MutableSpan mutable)
        {
            RecordedSpan recorded;
            lock (_sync)
            {
                if (mutable.IsCompleted)
                {
                    return;
                }

                mutable.IsCompleted = true;
                var endTicks = _clock();
                var elapsedTicks = Math.Max(0, endTicks - mutable.StartTimestampTicks);
                recorded = new RecordedSpan(
                    mutable.Context.TraceId,
                    mutable.Context.SpanId,
                    mutable.ParentSpanId,
                    mutable.OperationName,
                    mutable.Kind,
                    mutable.StartTimestampTicks,
                    endTicks,
                    TicksToTimeSpan(elapsedTicks),
                    mutable.Status,
                    mutable.StatusDescription,
                    new Dictionary<string, string>(mutable.Tags, StringComparer.Ordinal),
                    mutable.Events.ToList());

                _activeSpans.Remove(mutable.Context.SpanId);
                if (_completedSpans.Count >= _maxCompletedSpans)
                {
                    _completedSpans.Dequeue();
                    _droppedSpanCount++;
                }

                _completedSpans.Enqueue(recorded);
            }
        }

        private TimeSpan TicksToTimeSpan(long ticks)
        {
            return TimeSpan.FromSeconds(ticks * _ticksToSeconds);
        }

        internal sealed class MutableSpan
        {
            public MutableSpan(
                TraceContext context,
                string? parentSpanId,
                string operationName,
                SpanKind kind,
                long startTimestampTicks)
            {
                Context = context;
                ParentSpanId = parentSpanId;
                OperationName = operationName;
                Kind = kind;
                StartTimestampTicks = startTimestampTicks;
            }

            public TraceContext Context { get; }
            public string? ParentSpanId { get; }
            public string OperationName { get; }
            public SpanKind Kind { get; }
            public long StartTimestampTicks { get; }
            public SpanStatus Status { get; set; } = SpanStatus.Unset;
            public string? StatusDescription { get; set; }
            public bool IsCompleted { get; set; }
            public Dictionary<string, string> Tags { get; } = new(StringComparer.Ordinal);
            public List<SpanEvent> Events { get; } = new();
        }

        public sealed class SpanScope : IDisposable
        {
            private readonly ExecutionSpanRecorder _recorder;
            private readonly MutableSpan _span;

            internal SpanScope(ExecutionSpanRecorder recorder, MutableSpan span)
            {
                _recorder = recorder;
                _span = span;
            }

            public TraceContext Context => _span.Context;

            public SpanScope SetTag(string key, string value)
            {
                if (string.IsNullOrWhiteSpace(key))
                {
                    throw new ArgumentException("Tag key cannot be null or whitespace.", nameof(key));
                }

                ArgumentNullException.ThrowIfNull(value);
                lock (_recorder._sync)
                {
                    if (!_span.IsCompleted)
                    {
                        _span.Tags[key.Trim()] = value;
                    }
                }

                return this;
            }

            public SpanScope AddEvent(string name, IReadOnlyDictionary<string, string>? attributes = null)
            {
                if (string.IsNullOrWhiteSpace(name))
                {
                    throw new ArgumentException("Event name cannot be null or whitespace.", nameof(name));
                }

                var copy = attributes is null
                    ? new Dictionary<string, string>(StringComparer.Ordinal)
                    : new Dictionary<string, string>(attributes, StringComparer.Ordinal);

                lock (_recorder._sync)
                {
                    if (!_span.IsCompleted)
                    {
                        _span.Events.Add(new SpanEvent(name.Trim(), _recorder._clock(), copy));
                    }
                }

                return this;
            }

            public SpanScope SetStatus(SpanStatus status, string? description = null)
            {
                lock (_recorder._sync)
                {
                    if (!_span.IsCompleted)
                    {
                        _span.Status = status;
                        _span.StatusDescription = description;
                    }
                }

                return this;
            }

            public SpanScope RecordException(Exception exception)
            {
                ArgumentNullException.ThrowIfNull(exception);
                var attrs = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["exception.type"] = exception.GetType().FullName ?? exception.GetType().Name,
                    ["exception.message"] = exception.Message
                };

                AddEvent("exception", attrs);
                SetStatus(SpanStatus.Error, exception.Message);
                return this;
            }

            public void Dispose()
            {
                _recorder.CompleteSpan(_span);
            }
        }
    }
}
