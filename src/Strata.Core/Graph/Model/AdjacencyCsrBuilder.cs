using System;
using System.Collections.Generic;

namespace Strata.Core.Graph.Model;

public readonly record struct CsrEdgeInput(
    long SourceVertexId,
    long TargetVertexId,
    long EdgeId = -1,
    double Weight = 1.0,
    int LabelId = 0);

public sealed class CsrGraph
{
    private readonly long[] _vertexIds;
    private readonly Dictionary<long, int> _vertexIndexById;
    private readonly int[] _rowOffsets;
    private readonly int[] _columnIndices;
    private readonly long[] _edgeIds;
    private readonly double[] _weights;
    private readonly int[] _labelIds;

    internal CsrGraph(
        long[] vertexIds,
        Dictionary<long, int> vertexIndexById,
        int[] rowOffsets,
        int[] columnIndices,
        long[] edgeIds,
        double[] weights,
        int[] labelIds)
    {
        _vertexIds = vertexIds;
        _vertexIndexById = vertexIndexById;
        _rowOffsets = rowOffsets;
        _columnIndices = columnIndices;
        _edgeIds = edgeIds;
        _weights = weights;
        _labelIds = labelIds;
    }

    public int VertexCount => _vertexIds.Length;
    public int EdgeCount => _columnIndices.Length;
    public ReadOnlySpan<long> VertexIds => _vertexIds;
    public ReadOnlySpan<int> RowOffsets => _rowOffsets;
    public ReadOnlySpan<int> ColumnIndices => _columnIndices;
    public ReadOnlySpan<long> EdgeIds => _edgeIds;
    public ReadOnlySpan<double> Weights => _weights;
    public ReadOnlySpan<int> LabelIds => _labelIds;

    public bool TryGetVertexIndex(long vertexId, out int index) =>
        _vertexIndexById.TryGetValue(vertexId, out index);

    public int GetVertexIndex(long vertexId) =>
        _vertexIndexById.TryGetValue(vertexId, out int index)
            ? index
            : throw new KeyNotFoundException($"Vertex ID {vertexId} does not exist in CSR graph.");

    public long GetVertexId(int vertexIndex)
    {
        ValidateVertexIndex(vertexIndex);
        return _vertexIds[vertexIndex];
    }

    public int GetOutDegree(int vertexIndex)
    {
        ValidateVertexIndex(vertexIndex);
        return _rowOffsets[vertexIndex + 1] - _rowOffsets[vertexIndex];
    }

    public (int Start, int End) GetEdgeRange(int vertexIndex)
    {
        ValidateVertexIndex(vertexIndex);
        return (_rowOffsets[vertexIndex], _rowOffsets[vertexIndex + 1]);
    }

    public ReadOnlySpan<int> GetNeighborIndices(int vertexIndex)
    {
        ValidateVertexIndex(vertexIndex);
        int start = _rowOffsets[vertexIndex];
        int length = _rowOffsets[vertexIndex + 1] - start;
        return _columnIndices.AsSpan(start, length);
    }

    public ReadOnlySpan<double> GetNeighborWeights(int vertexIndex)
    {
        ValidateVertexIndex(vertexIndex);
        int start = _rowOffsets[vertexIndex];
        int length = _rowOffsets[vertexIndex + 1] - start;
        return _weights.AsSpan(start, length);
    }

    public ReadOnlySpan<long> GetNeighborEdgeIds(int vertexIndex)
    {
        ValidateVertexIndex(vertexIndex);
        int start = _rowOffsets[vertexIndex];
        int length = _rowOffsets[vertexIndex + 1] - start;
        return _edgeIds.AsSpan(start, length);
    }

    public CsrGraph Transpose()
    {
        int n = _vertexIds.Length;
        int m = _columnIndices.Length;
        int[] offsets = new int[n + 1];

        for (int i = 0; i < m; i++)
            offsets[_columnIndices[i] + 1]++;
        for (int v = 0; v < n; v++)
            offsets[v + 1] += offsets[v];

        int[] cursor = (int[])offsets.Clone();
        int[] revCols = new int[m];
        long[] revEdgeIds = new long[m];
        double[] revWeights = new double[m];
        int[] revLabels = new int[m];

        for (int u = 0; u < n; u++)
        {
            for (int e = _rowOffsets[u]; e < _rowOffsets[u + 1]; e++)
            {
                int v = _columnIndices[e];
                int dest = cursor[v]++;
                revCols[dest] = u;
                revEdgeIds[dest] = _edgeIds[e];
                revWeights[dest] = _weights[e];
                revLabels[dest] = _labelIds[e];
            }
        }

        return new CsrGraph(
            (long[])_vertexIds.Clone(),
            new Dictionary<long, int>(_vertexIndexById),
            offsets,
            revCols,
            revEdgeIds,
            revWeights,
            revLabels);
    }

    private void ValidateVertexIndex(int vertexIndex)
    {
        if ((uint)vertexIndex >= (uint)_vertexIds.Length)
            throw new ArgumentOutOfRangeException(nameof(vertexIndex), $"Vertex index {vertexIndex} is out of range [0, {_vertexIds.Length}).");
    }
}

public sealed class AdjacencyCsrBuilder
{
    private readonly List<long> _vertexIds = new();
    private readonly Dictionary<long, int> _vertexIndexById = new();
    private readonly List<CsrEdgeInput> _edges = new();
    private readonly HashSet<(long Source, long Target)> _seenEdges = new();
    private long _nextAutoEdgeId = 1;

    public bool AllowParallelEdges { get; set; } = true;
    public bool AllowSelfLoops { get; set; } = true;
    public bool SortNeighborsByVertexIndex { get; set; } = true;
    public bool AutoRegisterVertices { get; set; } = true;

    public int VertexCount => _vertexIds.Count;
    public int EdgeCount => _edges.Count;

    public AdjacencyCsrBuilder AddVertex(long vertexId)
    {
        if (_vertexIndexById.TryAdd(vertexId, _vertexIds.Count))
            _vertexIds.Add(vertexId);
        return this;
    }

    public AdjacencyCsrBuilder AddVertices(IEnumerable<long> vertexIds)
    {
        ArgumentNullException.ThrowIfNull(vertexIds);
        foreach (long id in vertexIds)
            AddVertex(id);
        return this;
    }

    public AdjacencyCsrBuilder AddEdge(
        long sourceVertexId,
        long targetVertexId,
        long edgeId = -1,
        double weight = 1.0,
        int labelId = 0,
        bool bidirectional = false)
    {
        return AddEdge(new CsrEdgeInput(sourceVertexId, targetVertexId, edgeId, weight, labelId), bidirectional);
    }

    public AdjacencyCsrBuilder AddEdge(CsrEdgeInput edge, bool bidirectional = false)
    {
        if (!double.IsFinite(edge.Weight))
            throw new ArgumentOutOfRangeException(nameof(edge), "Edge weight must be finite.");
        if (!AllowSelfLoops && edge.SourceVertexId == edge.TargetVertexId)
            throw new InvalidOperationException($"Self-loop on vertex {edge.SourceVertexId} is disallowed.");

        RegisterOrVerifyVertex(edge.SourceVertexId);
        RegisterOrVerifyVertex(edge.TargetVertexId);

        long resolvedEdgeId = edge.EdgeId >= 0 ? edge.EdgeId : _nextAutoEdgeId++;
        AddSingleDirected(edge.SourceVertexId, edge.TargetVertexId, resolvedEdgeId, edge.Weight, edge.LabelId);

        if (bidirectional && edge.SourceVertexId != edge.TargetVertexId)
            AddSingleDirected(edge.TargetVertexId, edge.SourceVertexId, resolvedEdgeId, edge.Weight, edge.LabelId);

        return this;
    }

    public CsrGraph Build()
    {
        int n = _vertexIds.Count;
        int m = _edges.Count;
        int[] rowOffsets = new int[n + 1];

        for (int i = 0; i < m; i++)
        {
            int srcIdx = _vertexIndexById[_edges[i].SourceVertexId];
            rowOffsets[srcIdx + 1]++;
        }
        for (int v = 0; v < n; v++)
            rowOffsets[v + 1] += rowOffsets[v];

        int[] cursor = (int[])rowOffsets.Clone();
        int[] colIndices = new int[m];
        long[] edgeIds = new long[m];
        double[] weights = new double[m];
        int[] labelIds = new int[m];

        for (int i = 0; i < m; i++)
        {
            CsrEdgeInput edge = _edges[i];
            int srcIdx = _vertexIndexById[edge.SourceVertexId];
            int dstIdx = _vertexIndexById[edge.TargetVertexId];
            int pos = cursor[srcIdx]++;
            colIndices[pos] = dstIdx;
            edgeIds[pos] = edge.EdgeId;
            weights[pos] = edge.Weight;
            labelIds[pos] = edge.LabelId;
        }

        if (SortNeighborsByVertexIndex)
        {
            for (int v = 0; v < n; v++)
                SortAdjacencySlice(rowOffsets[v], rowOffsets[v + 1], colIndices, edgeIds, weights, labelIds);
        }

        return new CsrGraph(
            _vertexIds.ToArray(),
            new Dictionary<long, int>(_vertexIndexById),
            rowOffsets,
            colIndices,
            edgeIds,
            weights,
            labelIds);
    }

    private void RegisterOrVerifyVertex(long vertexId)
    {
        if (AutoRegisterVertices)
            AddVertex(vertexId);
        else if (!_vertexIndexById.ContainsKey(vertexId))
            throw new KeyNotFoundException($"Vertex ID {vertexId} is not registered and AutoRegisterVertices is false.");
    }

    private void AddSingleDirected(long src, long dst, long edgeId, double weight, int labelId)
    {
        if (!AllowParallelEdges && !_seenEdges.Add((src, dst)))
            throw new InvalidOperationException($"Parallel edge ({src} -> {dst}) is disallowed.");
        _edges.Add(new CsrEdgeInput(src, dst, edgeId, weight, labelId));
    }

    private static void SortAdjacencySlice(
        int start,
        int end,
        int[] colIndices,
        long[] edgeIds,
        double[] weights,
        int[] labelIds)
    {
        for (int i = start + 1; i < end; i++)
        {
            int keyCol = colIndices[i];
            long keyEdge = edgeIds[i];
            double keyWeight = weights[i];
            int keyLabel = labelIds[i];
            int j = i - 1;
            while (j >= start && (colIndices[j] > keyCol || (colIndices[j] == keyCol && edgeIds[j] > keyEdge)))
            {
                colIndices[j + 1] = colIndices[j];
                edgeIds[j + 1] = edgeIds[j];
                weights[j + 1] = weights[j];
                labelIds[j + 1] = labelIds[j];
                j--;
            }
            colIndices[j + 1] = keyCol;
            edgeIds[j + 1] = keyEdge;
            weights[j + 1] = keyWeight;
            labelIds[j + 1] = keyLabel;
        }
    }
}
