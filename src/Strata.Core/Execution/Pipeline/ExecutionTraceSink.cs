using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;

namespace Strata.Core.Execution.Pipeline;

public enum TraceEventKind
{
    TaskScheduled = 0,
    TaskStarted = 1,
    TaskCompleted = 2,
    TaskFailed = 3,
    ChunkProduced = 4,
    ChunkConsumed = 5,
    BackpressureEntered = 6,
    BackpressureExited = 7,
    SpillStarted = 8,
    SpillCompleted = 9
}

public sealed record ExecutionTraceEvent(
    long Sequence,
    TraceEventKind Kind,
    string TaskId,
    string OperatorName,
    long TimestampTicks,
    long RowCount,
    long Bytes,
    string? Detail);

public sealed record TraceOperatorSummary(
    string OperatorName,
    int EventCount,
    long TotalRows,
    long TotalBytes,
    int BackpressureEvents,
    int SpillEvents,
    long FirstTimestampTicks,
    long LastTimestampTicks);

public sealed class ExecutionTraceSink
{
    private readonly ExecutionTraceEvent?[] _ring;
    private readonly Lock _gate = new();

    private int _writeIndex;
    private int _count;
    private long _droppedCount;
    private long _lastSequence;

    public ExecutionTraceSink(int maxCapacity = 4096)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCapacity, 1);
        _ring = new ExecutionTraceEvent?[maxCapacity];
    }

    public int MaxCapacity => _ring.Length;

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _count;
            }
        }
    }

    public long DroppedCount
    {
        get
        {
            lock (_gate)
            {
                return _droppedCount;
            }
        }
    }

    public long LastSequence
    {
        get
        {
            lock (_gate)
            {
                return _lastSequence;
            }
        }
    }

    public ExecutionTraceEvent Record(
        TraceEventKind kind,
        string taskId,
        string operatorName,
        long timestampTicks,
        long rowCount = 0,
        long bytes = 0,
        string? detail = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        ArgumentException.ThrowIfNullOrWhiteSpace(operatorName);
        ArgumentOutOfRangeException.ThrowIfNegative(timestampTicks);
        ArgumentOutOfRangeException.ThrowIfNegative(rowCount);
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);

        lock (_gate)
        {
            long sequence = ++_lastSequence;
            var traceEvent = new ExecutionTraceEvent(
                sequence,
                kind,
                taskId,
                operatorName,
                timestampTicks,
                rowCount,
                bytes,
                detail);

            if (_count == _ring.Length)
            {
                _droppedCount++;
            }
            else
            {
                _count++;
            }

            _ring[_writeIndex] = traceEvent;
            _writeIndex = (_writeIndex + 1) % _ring.Length;
            return traceEvent;
        }
    }

    public IReadOnlyList<ExecutionTraceEvent> GetEvents(
        TraceEventKind? kind = null,
        string? taskId = null,
        long sinceSequence = 0)
    {
        lock (_gate)
        {
            var result = new List<ExecutionTraceEvent>(_count);
            foreach (ExecutionTraceEvent evt in EnumerateOrderedLocked())
            {
                if (evt.Sequence <= sinceSequence)
                {
                    continue;
                }

                if (kind.HasValue && evt.Kind != kind.Value)
                {
                    continue;
                }

                if (taskId is not null && !string.Equals(evt.TaskId, taskId, StringComparison.Ordinal))
                {
                    continue;
                }

                result.Add(evt);
            }

            return result;
        }
    }

    public IReadOnlyList<TraceOperatorSummary> SummarizeByOperator()
    {
        lock (_gate)
        {
            var groups = new Dictionary<string, List<ExecutionTraceEvent>>(StringComparer.Ordinal);
            foreach (ExecutionTraceEvent evt in EnumerateOrderedLocked())
            {
                if (!groups.TryGetValue(evt.OperatorName, out List<ExecutionTraceEvent>? bucket))
                {
                    bucket = [];
                    groups[evt.OperatorName] = bucket;
                }

                bucket.Add(evt);
            }

            var summaries = new List<TraceOperatorSummary>(groups.Count);
            foreach (KeyValuePair<string, List<ExecutionTraceEvent>> kvp in groups.OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                List<ExecutionTraceEvent> events = kvp.Value;
                long totalRows = 0;
                long totalBytes = 0;
                int backpressure = 0;
                int spills = 0;
                long minTs = long.MaxValue;
                long maxTs = long.MinValue;

                for (int i = 0; i < events.Count; i++)
                {
                    ExecutionTraceEvent evt = events[i];
                    totalRows += evt.RowCount;
                    totalBytes += evt.Bytes;
                    if (evt.Kind is TraceEventKind.BackpressureEntered or TraceEventKind.BackpressureExited)
                    {
                        backpressure++;
                    }

                    if (evt.Kind is TraceEventKind.SpillStarted or TraceEventKind.SpillCompleted)
                    {
                        spills++;
                    }

                    if (evt.TimestampTicks < minTs)
                    {
                        minTs = evt.TimestampTicks;
                    }

                    if (evt.TimestampTicks > maxTs)
                    {
                        maxTs = evt.TimestampTicks;
                    }
                }

                summaries.Add(new TraceOperatorSummary(
                    kvp.Key,
                    events.Count,
                    totalRows,
                    totalBytes,
                    backpressure,
                    spills,
                    minTs,
                    maxTs));
            }

            return summaries;
        }
    }

    public long? GetDurationTicks(string taskId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);

        lock (_gate)
        {
            long? startTicks = null;
            long? endTicks = null;

            foreach (ExecutionTraceEvent evt in EnumerateOrderedLocked())
            {
                if (!string.Equals(evt.TaskId, taskId, StringComparison.Ordinal))
                {
                    continue;
                }

                if (evt.Kind == TraceEventKind.TaskStarted && !startTicks.HasValue)
                {
                    startTicks = evt.TimestampTicks;
                }
                else if (evt.Kind is TraceEventKind.TaskCompleted or TraceEventKind.TaskFailed)
                {
                    endTicks = evt.TimestampTicks;
                }
            }

            if (!startTicks.HasValue || !endTicks.HasValue || endTicks.Value < startTicks.Value)
            {
                return null;
            }

            return endTicks.Value - startTicks.Value;
        }
    }

    public string FormatTimeline(int maxEntries = 50)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxEntries, 1);

        lock (_gate)
        {
            List<ExecutionTraceEvent> ordered = EnumerateOrderedLocked().ToList();
            if (ordered.Count == 0)
            {
                return string.Empty;
            }

            int start = Math.Max(0, ordered.Count - maxEntries);
            var sb = new StringBuilder();
            for (int i = start; i < ordered.Count; i++)
            {
                ExecutionTraceEvent evt = ordered[i];
                sb.Append('#').Append(evt.Sequence)
                    .Append(" [t=").Append(evt.TimestampTicks).Append("] ")
                    .Append(evt.Kind)
                    .Append(" task=").Append(evt.TaskId)
                    .Append(" op=").Append(evt.OperatorName)
                    .Append(" rows=").Append(evt.RowCount)
                    .Append(" bytes=").Append(evt.Bytes);

                if (!string.IsNullOrEmpty(evt.Detail))
                {
                    sb.Append(" detail=").Append(evt.Detail);
                }

                if (i + 1 < ordered.Count)
                {
                    sb.AppendLine();
                }
            }

            return sb.ToString();
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            Array.Clear(_ring);
            _writeIndex = 0;
            _count = 0;
            _droppedCount = 0;
            _lastSequence = 0;
        }
    }

    private IEnumerable<ExecutionTraceEvent> EnumerateOrderedLocked()
    {
        if (_count == 0)
        {
            yield break;
        }

        int start = (_writeIndex - _count + _ring.Length) % _ring.Length;
        for (int i = 0; i < _count; i++)
        {
            ExecutionTraceEvent? evt = _ring[(start + i) % _ring.Length];
            if (evt is not null)
            {
                yield return evt;
            }
        }
    }
}
