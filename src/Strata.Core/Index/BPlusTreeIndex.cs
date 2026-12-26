using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using Strata.Core.Storage;

namespace Strata.Core.Index;

public readonly record struct RecordPointer(int PageId, int SlotIndex);

/// <summary>
/// Índice em árvore B+ (ordem configurável) com suporte a busca exata, varredura por faixa
/// e persistência binária versionada em disco.
/// </summary>
public sealed class BPlusTreeIndex
{
    private const int FormatMagic = 0x58444953; // "SIDX"
    private const int FormatVersion = 1;
    private readonly int _order;
    private Node _root;

    public BPlusTreeIndex(int order = 32)
    {
        if (order < 4)
        {
            throw new ArgumentOutOfRangeException(nameof(order), "Ordem da árvore B+ deve ser >= 4.");
        }
        _order = order;
        _root = new LeafNode();
    }

    public int Count { get; private set; }
    public int Height { get; private set; } = 1;

    public void Insert(long key, RecordPointer pointer)
    {
        SplitResult? split = InsertRecursive(_root, key, pointer);
        if (split is not null)
        {
            InternalNode newRoot = new();
            newRoot.Keys.Add(split.PromotedKey);
            newRoot.Children.Add(_root);
            newRoot.Children.Add(split.RightNode);
            _root = newRoot;
            Height += 1;
        }
    }

    public bool TryFind(long key, out RecordPointer pointer, out int nodesVisited)
    {
        nodesVisited = 0;
        Node current = _root;
        while (current is InternalNode internalNode)
        {
            nodesVisited += 1;
            int idx = UpperBound(internalNode.Keys, key);
            current = internalNode.Children[idx];
        }

        nodesVisited += 1;
        LeafNode leaf = (LeafNode)current;
        int pos = leaf.Keys.BinarySearch(key);
        if (pos >= 0)
        {
            pointer = leaf.Values[pos];
            return true;
        }
        pointer = default;
        return false;
    }

    public IReadOnlyList<(long Key, RecordPointer Pointer)> RangeSearch(long minKey, long maxKey)
    {
        List<(long, RecordPointer)> results = new();
        if (minKey > maxKey)
        {
            return results;
        }

        Node current = _root;
        while (current is InternalNode internalNode)
        {
            int idx = UpperBound(internalNode.Keys, minKey);
            current = internalNode.Children[idx];
        }

        LeafNode? leaf = (LeafNode)current;
        while (leaf is not null)
        {
            for (int i = 0; i < leaf.Keys.Count; i++)
            {
                long k = leaf.Keys[i];
                if (k > maxKey)
                {
                    return results;
                }
                if (k >= minKey)
                {
                    results.Add((k, leaf.Values[i]));
                }
            }
            leaf = leaf.Next;
        }
        return results;
    }

    public void SaveToFile(string path)
    {
        List<(long Key, RecordPointer Ptr)> all = new(Count);
        Node current = _root;
        while (current is InternalNode internalNode)
        {
            current = internalNode.Children[0];
        }
        LeafNode? leaf = (LeafNode)current;
        while (leaf is not null)
        {
            for (int i = 0; i < leaf.Keys.Count; i++)
            {
                all.Add((leaf.Keys[i], leaf.Values[i]));
            }
            leaf = leaf.Next;
        }

        byte[] bytes = new byte[16 + all.Count * 16];
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(0, 4), FormatMagic);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4, 4), FormatVersion);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(8, 4), _order);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(12, 4), all.Count);

        int offset = 16;
        foreach ((long key, RecordPointer ptr) in all)
        {
            BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(offset, 8), key);
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(offset + 8, 4), ptr.PageId);
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(offset + 12, 4), ptr.SlotIndex);
            offset += 16;
        }

        File.WriteAllBytes(path, bytes);
    }

    public static BPlusTreeIndex LoadFromFile(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        if (bytes.Length < 16)
        {
            throw new StrataStorageException("ST0601", "Arquivo de índice B+ truncado.");
        }
        int magic = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(0, 4));
        int version = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(4, 4));
        if (magic != FormatMagic || version != FormatVersion)
        {
            throw new StrataStorageException("ST0602", "Cabeçalho ou versão incompatível no índice B+.");
        }

        int order = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(8, 4));
        int count = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(12, 4));
        if (bytes.Length < 16 + count * 16)
        {
            throw new StrataStorageException("ST0603", "Dados do índice B+ corrompidos.");
        }

        BPlusTreeIndex tree = new(order);
        int offset = 16;
        for (int i = 0; i < count; i++)
        {
            long key = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(offset, 8));
            int pageId = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(offset + 8, 4));
            int slotIdx = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(offset + 12, 4));
            tree.Insert(key, new RecordPointer(pageId, slotIdx));
            offset += 16;
        }
        return tree;
    }

    private SplitResult? InsertRecursive(Node node, long key, RecordPointer pointer)
    {
        if (node is LeafNode leaf)
        {
            int idx = leaf.Keys.BinarySearch(key);
            if (idx >= 0)
            {
                leaf.Values[idx] = pointer;
                return null;
            }
            int insertPos = ~idx;
            leaf.Keys.Insert(insertPos, key);
            leaf.Values.Insert(insertPos, pointer);
            Count += 1;

            if (leaf.Keys.Count < _order)
            {
                return null;
            }

            int mid = leaf.Keys.Count / 2;
            LeafNode right = new();
            right.Keys.AddRange(leaf.Keys.GetRange(mid, leaf.Keys.Count - mid));
            right.Values.AddRange(leaf.Values.GetRange(mid, leaf.Values.Count - mid));
            leaf.Keys.RemoveRange(mid, leaf.Keys.Count - mid);
            leaf.Values.RemoveRange(mid, leaf.Values.Count - mid);
            right.Next = leaf.Next;
            leaf.Next = right;
            return new SplitResult(right.Keys[0], right);
        }

        InternalNode internalNode = (InternalNode)node;
        int childIdx = UpperBound(internalNode.Keys, key);
        SplitResult? childSplit = InsertRecursive(internalNode.Children[childIdx], key, pointer);
        if (childSplit is null)
        {
            return null;
        }

        internalNode.Keys.Insert(childIdx, childSplit.PromotedKey);
        internalNode.Children.Insert(childIdx + 1, childSplit.RightNode);
        if (internalNode.Keys.Count < _order)
        {
            return null;
        }

        int splitIdx = internalNode.Keys.Count / 2;
        long promoted = internalNode.Keys[splitIdx];
        InternalNode rightInternal = new();
        rightInternal.Keys.AddRange(internalNode.Keys.GetRange(splitIdx + 1, internalNode.Keys.Count - splitIdx - 1));
        rightInternal.Children.AddRange(internalNode.Children.GetRange(splitIdx + 1, internalNode.Children.Count - splitIdx - 1));
        internalNode.Keys.RemoveRange(splitIdx, internalNode.Keys.Count - splitIdx);
        internalNode.Children.RemoveRange(splitIdx + 1, internalNode.Children.Count - splitIdx - 1);
        return new SplitResult(promoted, rightInternal);
    }

    private static int UpperBound(List<long> keys, long key)
    {
        int lo = 0;
        int hi = keys.Count;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (keys[mid] <= key)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }
        return lo;
    }

    private abstract class Node { }

    private sealed class LeafNode : Node
    {
        public List<long> Keys { get; } = new();
        public List<RecordPointer> Values { get; } = new();
        public LeafNode? Next { get; set; }
    }

    private sealed class InternalNode : Node
    {
        public List<long> Keys { get; } = new();
        public List<Node> Children { get; } = new();
    }

    private sealed record SplitResult(long PromotedKey, Node RightNode);
}
