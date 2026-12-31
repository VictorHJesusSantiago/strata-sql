using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Execution.Pipeline;

public enum PipelineEdgeKind
{
    DataStream = 0,
    BuildBarrier = 1,
    ExchangeReady = 2,
    ControlSignal = 3
}

public enum PipelineTaskState
{
    Pending = 0,
    Ready = 1,
    Running = 2,
    Completed = 3,
    Failed = 4,
    Blocked = 5,
    Cancelled = 6
}

public sealed record PipelineTaskNode(
    string TaskId,
    string OperatorName,
    int EstimatedCost,
    int DegreeOfParallelism = 1);

public sealed record PipelineDependencyEdge(
    string UpstreamTaskId,
    string DownstreamTaskId,
    PipelineEdgeKind Kind);

public sealed record CriticalPathResult(
    IReadOnlyList<string> TaskIds,
    int TotalCost);

public sealed record GraphValidationResult(
    bool IsValid,
    IReadOnlyList<string> Errors,
    int ConnectedComponentCount);

public sealed class PipelineTaskGraph
{
    private readonly Dictionary<string, PipelineTaskNode> _nodes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<PipelineDependencyEdge>> _outgoing = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<PipelineDependencyEdge>> _incoming = new(StringComparer.Ordinal);

    public int TaskCount => _nodes.Count;

    public int EdgeCount => _outgoing.Values.Sum(list => list.Count);

    public IReadOnlyCollection<PipelineTaskNode> Tasks => _nodes.Values;

    public PipelineTaskNode AddTask(
        string taskId,
        string operatorName,
        int estimatedCost,
        int degreeOfParallelism = 1)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        ArgumentException.ThrowIfNullOrWhiteSpace(operatorName);
        ArgumentOutOfRangeException.ThrowIfNegative(estimatedCost);
        ArgumentOutOfRangeException.ThrowIfLessThan(degreeOfParallelism, 1);

        if (_nodes.ContainsKey(taskId))
        {
            throw new InvalidOperationException($"Task '{taskId}' already exists in the pipeline graph.");
        }

        var node = new PipelineTaskNode(taskId, operatorName, estimatedCost, degreeOfParallelism);
        _nodes[taskId] = node;
        _outgoing[taskId] = [];
        _incoming[taskId] = [];
        return node;
    }

    public PipelineDependencyEdge AddDependency(
        string upstreamTaskId,
        string downstreamTaskId,
        PipelineEdgeKind kind = PipelineEdgeKind.DataStream)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(upstreamTaskId);
        ArgumentException.ThrowIfNullOrWhiteSpace(downstreamTaskId);

        if (!_nodes.ContainsKey(upstreamTaskId))
        {
            throw new KeyNotFoundException($"Upstream task '{upstreamTaskId}' was not found.");
        }

        if (!_nodes.ContainsKey(downstreamTaskId))
        {
            throw new KeyNotFoundException($"Downstream task '{downstreamTaskId}' was not found.");
        }

        if (string.Equals(upstreamTaskId, downstreamTaskId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Task '{upstreamTaskId}' cannot depend on itself.");
        }

        List<PipelineDependencyEdge> existing = _outgoing[upstreamTaskId];
        for (int i = 0; i < existing.Count; i++)
        {
            if (string.Equals(existing[i].DownstreamTaskId, downstreamTaskId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Dependency from '{upstreamTaskId}' to '{downstreamTaskId}' already exists.");
            }
        }

        if (CanReach(downstreamTaskId, upstreamTaskId))
        {
            throw new InvalidOperationException(
                $"Adding dependency '{upstreamTaskId}' -> '{downstreamTaskId}' would introduce a cycle.");
        }

        var edge = new PipelineDependencyEdge(upstreamTaskId, downstreamTaskId, kind);
        existing.Add(edge);
        _incoming[downstreamTaskId].Add(edge);
        return edge;
    }

    public PipelineTaskNode GetTask(string taskId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        if (!_nodes.TryGetValue(taskId, out PipelineTaskNode? node))
        {
            throw new KeyNotFoundException($"Task '{taskId}' was not found.");
        }

        return node;
    }

    public IReadOnlyList<PipelineDependencyEdge> GetUpstreamDependencies(string taskId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        if (!_incoming.TryGetValue(taskId, out List<PipelineDependencyEdge>? edges))
        {
            throw new KeyNotFoundException($"Task '{taskId}' was not found.");
        }

        return edges.ToArray();
    }

    public IReadOnlyList<PipelineDependencyEdge> GetDownstreamDependents(string taskId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        if (!_outgoing.TryGetValue(taskId, out List<PipelineDependencyEdge>? edges))
        {
            throw new KeyNotFoundException($"Task '{taskId}' was not found.");
        }

        return edges.ToArray();
    }

    public IReadOnlyList<PipelineTaskNode> GetRoots()
    {
        return _nodes.Values
            .Where(node => _incoming[node.TaskId].Count == 0)
            .OrderBy(node => node.TaskId, StringComparer.Ordinal)
            .ToArray();
    }

    public IReadOnlyList<PipelineTaskNode> GetSinks()
    {
        return _nodes.Values
            .Where(node => _outgoing[node.TaskId].Count == 0)
            .OrderBy(node => node.TaskId, StringComparer.Ordinal)
            .ToArray();
    }

    public IReadOnlyList<PipelineTaskNode> GetTopologicalOrder()
    {
        var inDegree = new Dictionary<string, int>(_nodes.Count, StringComparer.Ordinal);
        foreach (KeyValuePair<string, List<PipelineDependencyEdge>> kvp in _incoming)
        {
            inDegree[kvp.Key] = kvp.Value.Count;
        }

        var ready = new List<PipelineTaskNode>();
        foreach (PipelineTaskNode node in _nodes.Values)
        {
            if (inDegree[node.TaskId] == 0)
            {
                ready.Add(node);
            }
        }

        var result = new List<PipelineTaskNode>(_nodes.Count);
        while (ready.Count > 0)
        {
            ready.Sort(static (left, right) =>
            {
                int costCompare = right.EstimatedCost.CompareTo(left.EstimatedCost);
                return costCompare != 0 ? costCompare : StringComparer.Ordinal.Compare(left.TaskId, right.TaskId);
            });

            PipelineTaskNode current = ready[0];
            ready.RemoveAt(0);
            result.Add(current);

            foreach (PipelineDependencyEdge edge in _outgoing[current.TaskId])
            {
                int nextDegree = inDegree[edge.DownstreamTaskId] - 1;
                inDegree[edge.DownstreamTaskId] = nextDegree;
                if (nextDegree == 0)
                {
                    ready.Add(_nodes[edge.DownstreamTaskId]);
                }
            }
        }

        if (result.Count != _nodes.Count)
        {
            throw new InvalidOperationException("Pipeline task graph contains a cycle.");
        }

        return result;
    }

    public CriticalPathResult ComputeCriticalPath()
    {
        if (_nodes.Count == 0)
        {
            return new CriticalPathResult([], 0);
        }

        IReadOnlyList<PipelineTaskNode> topo = GetTopologicalOrder();
        var bestCost = new Dictionary<string, int>(topo.Count, StringComparer.Ordinal);
        var predecessor = new Dictionary<string, string?>(topo.Count, StringComparer.Ordinal);

        string? endTaskId = null;
        int maxCost = -1;

        for (int i = 0; i < topo.Count; i++)
        {
            PipelineTaskNode node = topo[i];
            int bestUpstreamCost = 0;
            string? bestUpstreamId = null;

            foreach (PipelineDependencyEdge edge in _incoming[node.TaskId])
            {
                int candidate = bestCost[edge.UpstreamTaskId];
                if (candidate > bestUpstreamCost ||
                    (candidate == bestUpstreamCost &&
                     bestUpstreamId is not null &&
                     StringComparer.Ordinal.Compare(edge.UpstreamTaskId, bestUpstreamId) < 0))
                {
                    bestUpstreamCost = candidate;
                    bestUpstreamId = edge.UpstreamTaskId;
                }
            }

            int total = bestUpstreamCost + node.EstimatedCost;
            bestCost[node.TaskId] = total;
            predecessor[node.TaskId] = bestUpstreamId;

            if (total > maxCost ||
                (total == maxCost && endTaskId is not null &&
                 StringComparer.Ordinal.Compare(node.TaskId, endTaskId) < 0))
            {
                maxCost = total;
                endTaskId = node.TaskId;
            }
        }

        var path = new List<string>();
        string? cursor = endTaskId;
        while (cursor is not null)
        {
            path.Add(cursor);
            cursor = predecessor[cursor];
        }

        path.Reverse();
        return new CriticalPathResult(path, Math.Max(0, maxCost));
    }

    public GraphValidationResult Validate()
    {
        var errors = new List<string>();
        if (_nodes.Count == 0)
        {
            errors.Add("Pipeline task graph contains no tasks.");
            return new GraphValidationResult(false, errors, 0);
        }

        int components = CountConnectedComponents();
        if (components > 1)
        {
            errors.Add($"Pipeline task graph has {components} disconnected components.");
        }

        try
        {
            _ = GetTopologicalOrder();
        }
        catch (InvalidOperationException ex)
        {
            errors.Add(ex.Message);
        }

        return new GraphValidationResult(errors.Count == 0, errors, components);
    }

    private bool CanReach(string sourceTaskId, string targetTaskId)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var stack = new Stack<string>();
        stack.Push(sourceTaskId);

        while (stack.Count > 0)
        {
            string current = stack.Pop();
            if (!visited.Add(current))
            {
                continue;
            }

            if (string.Equals(current, targetTaskId, StringComparison.Ordinal))
            {
                return true;
            }

            foreach (PipelineDependencyEdge edge in _outgoing[current])
            {
                if (!visited.Contains(edge.DownstreamTaskId))
                {
                    stack.Push(edge.DownstreamTaskId);
                }
            }
        }

        return false;
    }

    private int CountConnectedComponents()
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        int components = 0;

        foreach (string taskId in _nodes.Keys)
        {
            if (!visited.Add(taskId))
            {
                continue;
            }

            components++;
            var queue = new Queue<string>();
            queue.Enqueue(taskId);

            while (queue.Count > 0)
            {
                string current = queue.Dequeue();
                foreach (PipelineDependencyEdge edge in _outgoing[current])
                {
                    if (visited.Add(edge.DownstreamTaskId))
                    {
                        queue.Enqueue(edge.DownstreamTaskId);
                    }
                }

                foreach (PipelineDependencyEdge edge in _incoming[current])
                {
                    if (visited.Add(edge.UpstreamTaskId))
                    {
                        queue.Enqueue(edge.UpstreamTaskId);
                    }
                }
            }
        }

        return components;
    }
}
