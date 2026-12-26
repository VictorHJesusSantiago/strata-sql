using System;
using System.Collections.Generic;
using Strata.Core.Storage;

namespace Strata.Core.Buffer;

public sealed class BufferFrame
{
    public PageId PageId { get; set; } = PageId.Invalid;
    public byte[] Data { get; } = new byte[PageManager.PageSize];
    public bool IsDirty { get; set; }
    public int PinCount { get; set; }
    public long LastAccessTick { get; set; }
}

/// <summary>
/// Gerenciador de Buffer Pool em memória com política LRU, controle de pin/unpin e flush seletivo.
/// </summary>
public sealed class BufferPoolManager
{
    private readonly PageManager _pages;
    private readonly int _capacity;
    private readonly BufferFrame[] _frames;
    private readonly Dictionary<int, int> _pageTable = new();
    private long _tick;

    public BufferPoolManager(PageManager pages, int capacity = 64)
    {
        ArgumentNullException.ThrowIfNull(pages);
        if (capacity < 2)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), "Buffer pool deve ter capacidade >= 2.");
        }
        _pages = pages;
        _capacity = capacity;
        _frames = new BufferFrame[capacity];
        for (int i = 0; i < capacity; i++)
        {
            _frames[i] = new BufferFrame();
        }
    }

    public int Capacity => _capacity;
    public long CacheHits { get; private set; }
    public long CacheMisses { get; private set; }

    public BufferFrame FetchPage(PageId pageId)
    {
        if (!pageId.IsValid)
        {
            throw new StrataStorageException("ST0301", $"PageId inválido no BufferPool: {pageId}.");
        }

        _tick += 1;
        if (_pageTable.TryGetValue(pageId.Value, out int frameIdx))
        {
            CacheHits += 1;
            BufferFrame hit = _frames[frameIdx];
            hit.PinCount += 1;
            hit.LastAccessTick = _tick;
            return hit;
        }

        CacheMisses += 1;
        int victimIdx = FindVictimFrame();
        BufferFrame victim = _frames[victimIdx];
        if (victim.PageId.IsValid)
        {
            if (victim.IsDirty)
            {
                _pages.WritePage(victim.PageId, victim.Data);
                victim.IsDirty = false;
            }
            _pageTable.Remove(victim.PageId.Value);
        }

        _pages.ReadPage(pageId, victim.Data);
        victim.PageId = pageId;
        victim.PinCount = 1;
        victim.IsDirty = false;
        victim.LastAccessTick = _tick;
        _pageTable[pageId.Value] = victimIdx;
        return victim;
    }

    public void UnpinPage(PageId pageId, bool isDirty)
    {
        if (!_pageTable.TryGetValue(pageId.Value, out int frameIdx))
        {
            return;
        }
        BufferFrame frame = _frames[frameIdx];
        if (isDirty)
        {
            frame.IsDirty = true;
        }
        if (frame.PinCount > 0)
        {
            frame.PinCount -= 1;
        }
    }

    public void FlushPage(PageId pageId)
    {
        if (!_pageTable.TryGetValue(pageId.Value, out int frameIdx))
        {
            return;
        }
        BufferFrame frame = _frames[frameIdx];
        if (frame.IsDirty && frame.PageId.IsValid)
        {
            _pages.WritePage(frame.PageId, frame.Data);
            frame.IsDirty = false;
        }
    }

    public void FlushAll()
    {
        foreach (BufferFrame frame in _frames)
        {
            if (frame.IsDirty && frame.PageId.IsValid)
            {
                _pages.WritePage(frame.PageId, frame.Data);
                frame.IsDirty = false;
            }
        }
        _pages.Flush();
    }

    public void InvalidateAll()
    {
        _pageTable.Clear();
        foreach (BufferFrame frame in _frames)
        {
            frame.PageId = PageId.Invalid;
            frame.IsDirty = false;
            frame.PinCount = 0;
        }
    }

    private int FindVictimFrame()
    {
        for (int i = 0; i < _capacity; i++)
        {
            if (!_frames[i].PageId.IsValid)
            {
                return i;
            }
        }

        int bestIdx = -1;
        long oldestTick = long.MaxValue;
        for (int i = 0; i < _capacity; i++)
        {
            if (_frames[i].PinCount == 0 && _frames[i].LastAccessTick < oldestTick)
            {
                oldestTick = _frames[i].LastAccessTick;
                bestIdx = i;
            }
        }

        if (bestIdx < 0)
        {
            throw new StrataStorageException("ST0302", "Todos os frames do BufferPool estão fixados (pinned); não é possível despejar página.");
        }
        return bestIdx;
    }
}
