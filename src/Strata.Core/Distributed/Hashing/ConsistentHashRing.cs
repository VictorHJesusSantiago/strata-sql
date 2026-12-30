using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Strata.Core.Distributed.Hashing;

public sealed record RingNodeInfo(
    string NodeId,
    int Weight,
    int VirtualNodeCount,
    string? Zone,
    string? Rack);

public sealed record VirtualNodeEntry(
    ulong Token,
    string NodeId,
    int VirtualIndex);

public sealed class ConsistentHashRing
{
    private readonly int _defaultVirtualNodesPerUnitWeight;
    private readonly Dictionary<string, MutableRingNode> _nodes = new(StringComparer.Ordinal);
    private ulong[] _tokens = Array.Empty<ulong>();
    private string[] _tokenNodeIds = Array.Empty<string>();
    private int[] _tokenVirtualIndices = Array.Empty<int>();
    private bool _isDirty;

    public ConsistentHashRing(int defaultVirtualNodesPerUnitWeight = 64)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(defaultVirtualNodesPerUnitWeight);
        _defaultVirtualNodesPerUnitWeight = defaultVirtualNodesPerUnitWeight;
    }

    public int DefaultVirtualNodesPerUnitWeight => _defaultVirtualNodesPerUnitWeight;

    public int NodeCount => _nodes.Count;

    public int RingSize
    {
        get
        {
            EnsureBuilt();
            return _tokens.Length;
        }
    }

    public void AddNode(string nodeId, int weight = 1, string? zone = null, string? rack = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(weight);

        if (_nodes.ContainsKey(nodeId))
        {
            throw new InvalidOperationException($"Node '{nodeId}' already exists in the hash ring.");
        }

        int virtualNodes = checked(weight * _defaultVirtualNodesPerUnitWeight);
        _nodes[nodeId] = new MutableRingNode(nodeId, weight, virtualNodes, NormalizeOptional(zone), NormalizeOptional(rack));
        _isDirty = true;
    }

    public bool RemoveNode(string nodeId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeId);
        if (!_nodes.Remove(nodeId))
        {
            return false;
        }

        _isDirty = true;
        return true;
    }

    public bool ContainsNode(string nodeId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeId);
        return _nodes.ContainsKey(nodeId);
    }

    public RingNodeInfo GetNodeInfo(string nodeId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeId);
        if (!_nodes.TryGetValue(nodeId, out MutableRingNode? node))
        {
            throw new KeyNotFoundException($"Node '{nodeId}' was not found in the hash ring.");
        }

        return node.ToInfo();
    }

    public bool TryGetNodeInfo(string nodeId, out RingNodeInfo? info)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeId);
        if (_nodes.TryGetValue(nodeId, out MutableRingNode? node))
        {
            info = node.ToInfo();
            return true;
        }

        info = null;
        return false;
    }

    public void UpdateWeight(string nodeId, int newWeight)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(newWeight);

        if (!_nodes.TryGetValue(nodeId, out MutableRingNode? node))
        {
            throw new KeyNotFoundException($"Node '{nodeId}' was not found in the hash ring.");
        }

        int virtualNodes = checked(newWeight * _defaultVirtualNodesPerUnitWeight);
        node.Weight = newWeight;
        node.VirtualNodeCount = virtualNodes;
        _isDirty = true;
    }

    public void UpdateVirtualNodeCount(string nodeId, int newVirtualNodeCount)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(newVirtualNodeCount);

        if (!_nodes.TryGetValue(nodeId, out MutableRingNode? node))
        {
            throw new KeyNotFoundException($"Node '{nodeId}' was not found in the hash ring.");
        }

        node.VirtualNodeCount = newVirtualNodeCount;
        _isDirty = true;
    }

    public string GetNode(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return GetNodeForToken(ComputeHash(key));
    }

    public string GetNode(ReadOnlySpan<byte> keyBytes)
    {
        return GetNodeForToken(ComputeHash(keyBytes));
    }

    public string GetNodeForToken(ulong token)
    {
        EnsureBuilt();
        if (_tokens.Length == 0)
        {
            throw new InvalidOperationException("Cannot route a key on an empty hash ring.");
        }

        int index = FindCeilingIndex(token);
        return _tokenNodeIds[index];
    }

    public IReadOnlyList<string> GetReplicaNodes(string key, int replicaCount)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(replicaCount);
        EnsureBuilt();

        if (_tokens.Length == 0)
        {
            throw new InvalidOperationException("Cannot select replica nodes from an empty hash ring.");
        }

        int targetCount = Math.Min(replicaCount, _nodes.Count);
        List<string> replicas = new(targetCount);
        HashSet<string> seen = new(StringComparer.Ordinal);
        int startIndex = FindCeilingIndex(ComputeHash(key));

        for (int offset = 0; offset < _tokens.Length && replicas.Count < targetCount; offset++)
        {
            int idx = (startIndex + offset) % _tokens.Length;
            string nodeId = _tokenNodeIds[idx];
            if (seen.Add(nodeId))
            {
                replicas.Add(nodeId);
            }
        }

        return replicas;
    }

    public IReadOnlyList<RingNodeInfo> GetNodes()
    {
        return _nodes.Values
            .OrderBy(static n => n.NodeId, StringComparer.Ordinal)
            .Select(static n => n.ToInfo())
            .ToArray();
    }

    public IReadOnlyList<VirtualNodeEntry> GetTokens()
    {
        EnsureBuilt();
        VirtualNodeEntry[] result = new VirtualNodeEntry[_tokens.Length];
        for (int i = 0; i < _tokens.Length; i++)
        {
            result[i] = new VirtualNodeEntry(_tokens[i], _tokenNodeIds[i], _tokenVirtualIndices[i]);
        }

        return result;
    }

    public IReadOnlyList<(ulong StartExclusive, ulong EndInclusive)> GetTokenRanges(string nodeId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeId);
        if (!_nodes.ContainsKey(nodeId))
        {
            throw new KeyNotFoundException($"Node '{nodeId}' was not found in the hash ring.");
        }

        EnsureBuilt();
        List<(ulong StartExclusive, ulong EndInclusive)> ranges = new();
        for (int i = 0; i < _tokens.Length; i++)
        {
            if (!StringComparer.Ordinal.Equals(_tokenNodeIds[i], nodeId))
            {
                continue;
            }

            ulong startExclusive = i == 0 ? _tokens[^1] : _tokens[i - 1];
            ulong endInclusive = _tokens[i];
            ranges.Add((startExclusive, endInclusive));
        }

        return ranges;
    }

    public ConsistentHashRing Clone()
    {
        ConsistentHashRing clone = new(_defaultVirtualNodesPerUnitWeight);
        foreach (MutableRingNode node in _nodes.Values)
        {
            clone._nodes[node.NodeId] = new MutableRingNode(
                node.NodeId,
                node.Weight,
                node.VirtualNodeCount,
                node.Zone,
                node.Rack);
        }

        clone._isDirty = true;
        return clone;
    }

    public static ulong ComputeHash(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        int maxBytes = Encoding.UTF8.GetMaxByteCount(key.Length);
        if (maxBytes <= 256)
        {
            Span<byte> buffer = stackalloc byte[maxBytes];
            int written = Encoding.UTF8.GetBytes(key.AsSpan(), buffer);
            return ComputeHash(buffer[..written]);
        }

        byte[] utf8 = Encoding.UTF8.GetBytes(key);
        return ComputeHash(utf8);
    }

    public static ulong ComputeHash(ReadOnlySpan<byte> bytes)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(bytes, hash);
        return BinaryPrimitives.ReadUInt64LittleEndian(hash);
    }

    internal int FindCeilingIndex(ulong token)
    {
        int index = Array.BinarySearch(_tokens, token);
        if (index < 0)
        {
            index = ~index;
            if (index >= _tokens.Length)
            {
                index = 0;
            }
        }

        return index;
    }

    internal void EnsureBuilt()
    {
        if (!_isDirty)
        {
            return;
        }

        List<VirtualNodeEntry> entries = new();
        Dictionary<ulong, string> usedTokens = new();

        foreach (MutableRingNode node in _nodes.Values.OrderBy(static n => n.NodeId, StringComparer.Ordinal))
        {
            for (int v = 0; v < node.VirtualNodeCount; v++)
            {
                ulong token = ComputeVirtualNodeToken(node.NodeId, v);
                while (usedTokens.ContainsKey(token))
                {
                    token = unchecked(token + 0x9E3779B97F4A7C15UL);
                }

                usedTokens[token] = node.NodeId;
                entries.Add(new VirtualNodeEntry(token, node.NodeId, v));
            }
        }

        entries.Sort(static (a, b) => a.Token.CompareTo(b.Token));

        _tokens = new ulong[entries.Count];
        _tokenNodeIds = new string[entries.Count];
        _tokenVirtualIndices = new int[entries.Count];

        for (int i = 0; i < entries.Count; i++)
        {
            _tokens[i] = entries[i].Token;
            _tokenNodeIds[i] = entries[i].NodeId;
            _tokenVirtualIndices[i] = entries[i].VirtualIndex;
        }

        _isDirty = false;
    }

    private static ulong ComputeVirtualNodeToken(string nodeId, int virtualIndex)
    {
        return ComputeHash($"{nodeId}#vnode:{virtualIndex}");
    }

    private static string? NormalizeOptional(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private sealed class MutableRingNode(string nodeId, int weight, int virtualNodeCount, string? zone, string? rack)
    {
        public string NodeId { get; } = nodeId;
        public int Weight { get; set; } = weight;
        public int VirtualNodeCount { get; set; } = virtualNodeCount;
        public string? Zone { get; } = zone;
        public string? Rack { get; } = rack;

        public RingNodeInfo ToInfo() => new(NodeId, Weight, VirtualNodeCount, Zone, Rack);
    }
}
