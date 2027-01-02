using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Storage.Snapshots;

public sealed record OverlayStats(
    int PageSize,
    int LayerDepth,
    int OverlayPageCount,
    int TombstoneCount,
    long ModifiedBytes,
    bool IsFrozen);

public sealed class CopyOnWritePageOverlay
{
    private readonly CopyOnWritePageOverlay? _parent;
    private readonly Func<int, byte[]?>? _baseLoader;
    private readonly Dictionary<int, byte[]> _dirtyPages = new();
    private readonly HashSet<int> _tombstones = new();
    private readonly int? _maxOverlayPages;

    public int PageSize { get; }
    public bool IsFrozen { get; private set; }
    public int LayerDepth => _parent is null ? 1 : _parent.LayerDepth + 1;
    public int OverlayPageCount => _dirtyPages.Count;
    public int TombstoneCount => _tombstones.Count;

    public CopyOnWritePageOverlay(
        int pageSize,
        IReadOnlyDictionary<int, byte[]>? basePages = null,
        int? maxOverlayPages = null)
    {
        if (pageSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(pageSize), "Page size must be positive.");
        }

        if (maxOverlayPages.HasValue && maxOverlayPages.Value <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxOverlayPages), "Max overlay pages must be positive.");
        }

        PageSize = pageSize;
        _maxOverlayPages = maxOverlayPages;

        if (basePages is not null)
        {
            Dictionary<int, byte[]> snapshotCopy = new(basePages.Count);
            foreach (KeyValuePair<int, byte[]> pair in basePages)
            {
                if (pair.Key < 0)
                {
                    throw new ArgumentOutOfRangeException(nameof(basePages), $"Negative page id {pair.Key} is invalid.");
                }

                if (pair.Value is null || pair.Value.Length != pageSize)
                {
                    throw new ArgumentException($"Base page {pair.Key} must have length {pageSize}.", nameof(basePages));
                }

                snapshotCopy[pair.Key] = (byte[])pair.Value.Clone();
            }

            _baseLoader = pageId => snapshotCopy.TryGetValue(pageId, out byte[]? data) ? data : null;
        }
    }

    public CopyOnWritePageOverlay(
        int pageSize,
        Func<int, byte[]?> baseLoader,
        int? maxOverlayPages = null)
    {
        if (pageSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(pageSize), "Page size must be positive.");
        }

        if (maxOverlayPages.HasValue && maxOverlayPages.Value <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxOverlayPages), "Max overlay pages must be positive.");
        }

        ArgumentNullException.ThrowIfNull(baseLoader);
        PageSize = pageSize;
        _baseLoader = baseLoader;
        _maxOverlayPages = maxOverlayPages;
    }

    private CopyOnWritePageOverlay(CopyOnWritePageOverlay frozenParent, int? maxOverlayPages)
    {
        _parent = frozenParent;
        PageSize = frozenParent.PageSize;
        _maxOverlayPages = maxOverlayPages;
    }

    public void WritePage(int pageId, ReadOnlySpan<byte> data)
    {
        EnsureWritable();
        ValidatePageId(pageId);

        if (data.Length != PageSize)
        {
            throw new ArgumentException($"Expected page length {PageSize}, got {data.Length}.", nameof(data));
        }

        bool isNewSlot = !_dirtyPages.ContainsKey(pageId);
        if (isNewSlot && _maxOverlayPages.HasValue && _dirtyPages.Count >= _maxOverlayPages.Value)
        {
            throw new InvalidOperationException($"Overlay capacity limit of {_maxOverlayPages.Value} pages reached.");
        }

        byte[] copy = data.ToArray();
        _dirtyPages[pageId] = copy;
        _tombstones.Remove(pageId);
    }

    public bool DeletePage(int pageId)
    {
        EnsureWritable();
        ValidatePageId(pageId);

        bool existed = ReadPageInternal(pageId) is not null;
        _dirtyPages.Remove(pageId);
        if (existed)
        {
            _tombstones.Add(pageId);
        }

        return existed;
    }

    public byte[]? ReadPage(int pageId)
    {
        ValidatePageId(pageId);
        byte[]? found = ReadPageInternal(pageId);
        return found is null ? null : (byte[])found.Clone();
    }

    public bool TryReadPage(int pageId, Span<byte> destination)
    {
        ValidatePageId(pageId);
        if (destination.Length < PageSize)
        {
            throw new ArgumentException($"Destination span must be at least {PageSize} bytes.", nameof(destination));
        }

        byte[]? found = ReadPageInternal(pageId);
        if (found is null)
        {
            return false;
        }

        found.AsSpan().CopyTo(destination);
        return true;
    }

    public bool ContainsPage(int pageId)
    {
        ValidatePageId(pageId);
        return ReadPageInternal(pageId) is not null;
    }

    public CopyOnWritePageOverlay CreateSnapshot(int? childMaxOverlayPages = null)
    {
        IsFrozen = true;
        return new CopyOnWritePageOverlay(this, childMaxOverlayPages ?? _maxOverlayPages);
    }

    public void DiscardOverlay()
    {
        EnsureWritable();
        _dirtyPages.Clear();
        _tombstones.Clear();
    }

    public IReadOnlyList<int> GetChangedPageIds(bool includeAncestors = false)
    {
        if (!includeAncestors)
        {
            return _dirtyPages.Keys.Concat(_tombstones).Distinct().OrderBy(id => id).ToList();
        }

        HashSet<int> ids = new();
        CopyOnWritePageOverlay? current = this;
        while (current is not null)
        {
            foreach (int id in current._dirtyPages.Keys)
            {
                ids.Add(id);
            }

            foreach (int id in current._tombstones)
            {
                ids.Add(id);
            }

            current = current._parent;
        }

        return ids.OrderBy(id => id).ToList();
    }

    public Dictionary<int, byte[]> Materialize(IEnumerable<int>? knownBasePageIds = null)
    {
        Stack<CopyOnWritePageOverlay> layers = new();
        CopyOnWritePageOverlay? cursor = this;
        while (cursor is not null)
        {
            layers.Push(cursor);
            cursor = cursor._parent;
        }

        Dictionary<int, byte[]> result = new();
        CopyOnWritePageOverlay root = layers.Peek();
        if (knownBasePageIds is not null && root._baseLoader is not null)
        {
            foreach (int pageId in knownBasePageIds)
            {
                ValidatePageId(pageId);
                byte[]? baseData = root._baseLoader(pageId);
                if (baseData is not null)
                {
                    if (baseData.Length != PageSize)
                    {
                        throw new InvalidOperationException($"Base page {pageId} length {baseData.Length} does not match {PageSize}.");
                    }

                    result[pageId] = (byte[])baseData.Clone();
                }
            }
        }

        while (layers.Count > 0)
        {
            CopyOnWritePageOverlay layer = layers.Pop();
            foreach (int removedId in layer._tombstones)
            {
                result.Remove(removedId);
            }

            foreach (KeyValuePair<int, byte[]> dirty in layer._dirtyPages)
            {
                result[dirty.Key] = (byte[])dirty.Value.Clone();
            }
        }

        return result;
    }

    public OverlayStats GetStats()
    {
        long modifiedBytes = (long)_dirtyPages.Count * PageSize;
        return new OverlayStats(PageSize, LayerDepth, _dirtyPages.Count, _tombstones.Count, modifiedBytes, IsFrozen);
    }

    private byte[]? ReadPageInternal(int pageId)
    {
        CopyOnWritePageOverlay? current = this;
        while (current is not null)
        {
            if (current._tombstones.Contains(pageId))
            {
                return null;
            }

            if (current._dirtyPages.TryGetValue(pageId, out byte[]? page))
            {
                return page;
            }

            if (current._parent is null)
            {
                return current._baseLoader?.Invoke(pageId);
            }

            current = current._parent;
        }

        return null;
    }

    private void EnsureWritable()
    {
        if (IsFrozen)
        {
            throw new InvalidOperationException("Cannot mutate a frozen snapshot overlay.");
        }
    }

    private static void ValidatePageId(int pageId)
    {
        if (pageId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(pageId), "Page id must be non-negative.");
        }
    }
}
