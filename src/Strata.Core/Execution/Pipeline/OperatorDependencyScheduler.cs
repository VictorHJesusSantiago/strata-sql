using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Strata.Core.Execution.Pipeline;

public enum SchedulerPriorityPolicy
{
    CriticalPathFirst = 0,
    LowestCostFirst = 1,
    Fifo = 2
}

public sealed record ScheduledTaskSnapshot(
    string TaskId,
    string OperatorName,
    PipelineTaskState State,
    int EstimatedCost,
    int DownstreamWeight,
    long ElapsedTicks,
    string? FailureReason);

public sealed record SchedulerSummary(
    int TotalTasks,
    int PendingCount,
    int ReadyCount,
    int RunningCount,
    int CompletedCount,
    int FailedCount,
    int BlockedCount,
    int CancelledCount,
    long TotalElapsedTicks);

public sealed class OperatorDependencyScheduler
{
    private readonly PipelineTaskGraph _graph;
    private readonly int _maxConcurrentTasks;
    private readonly SchedulerPriorityPolicy _policy;
    private readonly bool _allowStreamingOverlap;
    private readonly Lock _gate = new();

    private readonly Dictionary<string, PipelineTaskState> _states = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _downstreamWeights = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _elapsedTicks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> _failureReasons = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _readyOrder = new(StringComparer.Ordinal);

    private int _runningCount;
    private long _nextReadySequence = 1;

    public OperatorDependencyScheduler(
        PipelineTaskGraph graph,
        int maxConcurrentTasks,
        SchedulerPriorityPolicy policy = SchedulerPriorityPolicy.CriticalPathFirst,
        bool allowStreamingOverlap = false)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxConcurrentTasks, 1);

        _graph = graph;
        _maxConcurrentTasks = maxConcurrentTasks;
        _policy = policy;
        _allowStreamingOverlap = allowStreamingOverlap;

        IReadOnlyList<PipelineTaskNode> topo = _graph.GetTopologicalOrder();
        ComputeDownstreamWeights(topo);

        for (int i = 0; i < topo.Count; i++)
        {
            string taskId = topo[i].TaskId;
            _states[taskId] = PipelineTaskState.Pending;
            _elapsedTicks[taskId] = 0;
            _failureReasons[taskId] = null;
        }

        RefreshReadiness();
    }

    public int MaxConcurrentTasks => _maxConcurrentTasks;

    public SchedulerPriorityPolicy Policy => _policy;

    public bool IsFinished
    {
        get
        {
            lock (_gate)
            {
                foreach (PipelineTaskState state in _states.Values)
                {
                    if (state is PipelineTaskState.Pending or PipelineTaskState.Ready or PipelineTaskState.Running)
                    {
                        return false;
                    }
                }

                return true;
            }
        }
    }

    public bool TryDequeueNext(out PipelineTaskNode? task)
    {
        lock (_gate)
        {
            task = null;
            if (_runningCount >= _maxConcurrentTasks)
            {
                return false;
            }

            List<PipelineTaskNode> candidates = CollectReadyNodesLocked();
            if (candidates.Count == 0)
            {
                return false;
            }

            candidates.Sort(CompareCandidatesLocked);
            PipelineTaskNode chosen = candidates[0];
            _states[chosen.TaskId] = PipelineTaskState.Running;
            _runningCount++;

            if (_allowStreamingOverlap)
            {
                RefreshReadiness();
            }

            task = chosen;
            return true;
        }
    }

    public void MarkCompleted(string taskId, long elapsedTicks = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        ArgumentOutOfRangeException.ThrowIfNegative(elapsedTicks);

        lock (_gate)
        {
            PipelineTaskState current = GetStateOrThrowLocked(taskId);
            if (current != PipelineTaskState.Running)
            {
                throw new InvalidOperationException(
                    $"Task '{taskId}' cannot be completed from state '{current}'.");
            }

            _states[taskId] = PipelineTaskState.Completed;
            _elapsedTicks[taskId] = elapsedTicks;
            _runningCount--;
            RefreshReadiness();
        }
    }

    public void MarkFailed(string taskId, string reason, long elapsedTicks = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        ArgumentOutOfRangeException.ThrowIfNegative(elapsedTicks);

        lock (_gate)
        {
            PipelineTaskState current = GetStateOrThrowLocked(taskId);
            if (current is not (PipelineTaskState.Running or PipelineTaskState.Ready or PipelineTaskState.Pending))
            {
                throw new InvalidOperationException(
                    $"Task '{taskId}' cannot be marked failed from state '{current}'.");
            }

            if (current == PipelineTaskState.Running)
            {
                _runningCount--;
            }

            _states[taskId] = PipelineTaskState.Failed;
            _failureReasons[taskId] = reason;
            _elapsedTicks[taskId] = elapsedTicks;
            BlockDownstreamLocked(taskId, $"Blocked by failed upstream task '{taskId}': {reason}");
            RefreshReadiness();
        }
    }

    public bool MarkCancelled(string taskId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);

        lock (_gate)
        {
            PipelineTaskState current = GetStateOrThrowLocked(taskId);
            if (current is not (PipelineTaskState.Pending or PipelineTaskState.Ready))
            {
                return false;
            }

            _states[taskId] = PipelineTaskState.Cancelled;
            _failureReasons[taskId] = "Cancelled by scheduler.";
            BlockDownstreamLocked(taskId, $"Blocked by cancelled upstream task '{taskId}'.");
            return true;
        }
    }

    public PipelineTaskState GetState(string taskId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        lock (_gate)
        {
            return GetStateOrThrowLocked(taskId);
        }
    }

    public IReadOnlyList<PipelineTaskNode> GetReadyTasks()
    {
        lock (_gate)
        {
            List<PipelineTaskNode> ready = CollectReadyNodesLocked();
            ready.Sort(CompareCandidatesLocked);
            return ready;
        }
    }

    public IReadOnlyList<ScheduledTaskSnapshot> GetSnapshots()
    {
        lock (_gate)
        {
            var snapshots = new List<ScheduledTaskSnapshot>(_states.Count);
            foreach (PipelineTaskNode node in _graph.Tasks.OrderBy(t => t.TaskId, StringComparer.Ordinal))
            {
                snapshots.Add(new ScheduledTaskSnapshot(
                    node.TaskId,
                    node.OperatorName,
                    _states[node.TaskId],
                    node.EstimatedCost,
                    _downstreamWeights[node.TaskId],
                    _elapsedTicks[node.TaskId],
                    _failureReasons[node.TaskId]));
            }

            return snapshots;
        }
    }

    public SchedulerSummary GetSummary()
    {
        lock (_gate)
        {
            int pending = 0;
            int ready = 0;
            int running = 0;
            int completed = 0;
            int failed = 0;
            int blocked = 0;
            int cancelled = 0;
            long totalTicks = 0;

            foreach (KeyValuePair<string, PipelineTaskState> kvp in _states)
            {
                switch (kvp.Value)
                {
                    case PipelineTaskState.Pending: pending++; break;
                    case PipelineTaskState.Ready: ready++; break;
                    case PipelineTaskState.Running: running++; break;
                    case PipelineTaskState.Completed: completed++; break;
                    case PipelineTaskState.Failed: failed++; break;
                    case PipelineTaskState.Blocked: blocked++; break;
                    case PipelineTaskState.Cancelled: cancelled++; break;
                }

                totalTicks += _elapsedTicks[kvp.Key];
            }

            return new SchedulerSummary(
                _states.Count,
                pending,
                ready,
                running,
                completed,
                failed,
                blocked,
                cancelled,
                totalTicks);
        }
    }

    private void ComputeDownstreamWeights(IReadOnlyList<PipelineTaskNode> topo)
    {
        for (int i = topo.Count - 1; i >= 0; i--)
        {
            PipelineTaskNode node = topo[i];
            int maxDownstream = 0;
            foreach (PipelineDependencyEdge edge in _graph.GetDownstreamDependents(node.TaskId))
            {
                int weight = _downstreamWeights[edge.DownstreamTaskId];
                if (weight > maxDownstream)
                {
                    maxDownstream = weight;
                }
            }

            _downstreamWeights[node.TaskId] = node.EstimatedCost + maxDownstream;
        }
    }

    private void RefreshReadiness()
    {
        foreach (PipelineTaskNode node in _graph.Tasks)
        {
            if (_states[node.TaskId] != PipelineTaskState.Pending)
            {
                continue;
            }

            if (AreDependenciesSatisfiedLocked(node.TaskId))
            {
                _states[node.TaskId] = PipelineTaskState.Ready;
                _readyOrder[node.TaskId] = _nextReadySequence++;
            }
        }
    }

    private bool AreDependenciesSatisfiedLocked(string taskId)
    {
        foreach (PipelineDependencyEdge edge in _graph.GetUpstreamDependencies(taskId))
        {
            PipelineTaskState upstreamState = _states[edge.UpstreamTaskId];
            bool canStream = _allowStreamingOverlap && edge.Kind == PipelineEdgeKind.DataStream;
            if (canStream)
            {
                if (upstreamState is not (PipelineTaskState.Running or PipelineTaskState.Completed))
                {
                    return false;
                }
            }
            else if (upstreamState != PipelineTaskState.Completed)
            {
                return false;
            }
        }

        return true;
    }

    private void BlockDownstreamLocked(string rootTaskId, string reason)
    {
        var stack = new Stack<string>();
        stack.Push(rootTaskId);

        while (stack.Count > 0)
        {
            string current = stack.Pop();
            foreach (PipelineDependencyEdge edge in _graph.GetDownstreamDependents(current))
            {
                PipelineTaskState depState = _states[edge.DownstreamTaskId];
                if (depState is PipelineTaskState.Pending or PipelineTaskState.Ready)
                {
                    _states[edge.DownstreamTaskId] = PipelineTaskState.Blocked;
                    _failureReasons[edge.DownstreamTaskId] = reason;
                    stack.Push(edge.DownstreamTaskId);
                }
            }
        }
    }

    private List<PipelineTaskNode> CollectReadyNodesLocked()
    {
        var ready = new List<PipelineTaskNode>();
        foreach (PipelineTaskNode node in _graph.Tasks)
        {
            if (_states[node.TaskId] == PipelineTaskState.Ready)
            {
                ready.Add(node);
            }
        }

        return ready;
    }

    private int CompareCandidatesLocked(PipelineTaskNode left, PipelineTaskNode right)
    {
        int cmp = _policy switch
        {
            SchedulerPriorityPolicy.CriticalPathFirst =>
                _downstreamWeights[right.TaskId].CompareTo(_downstreamWeights[left.TaskId]),
            SchedulerPriorityPolicy.LowestCostFirst =>
                left.EstimatedCost.CompareTo(right.EstimatedCost),
            SchedulerPriorityPolicy.Fifo =>
                _readyOrder.GetValueOrDefault(left.TaskId).CompareTo(_readyOrder.GetValueOrDefault(right.TaskId)),
            _ => 0
        };

        return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(left.TaskId, right.TaskId);
    }

    private PipelineTaskState GetStateOrThrowLocked(string taskId)
    {
        if (!_states.TryGetValue(taskId, out PipelineTaskState state))
        {
            throw new KeyNotFoundException($"Task '{taskId}' was not found in scheduler.");
        }

        return state;
    }
}
