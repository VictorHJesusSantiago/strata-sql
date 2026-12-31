using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Maintenance.Vacuum;

[Flags]
public enum PageVisibilityFlags : byte
{
    None = 0,
    AllVisible = 1,
    AllFrozen = 2
}

public sealed record VisibilityMapSummary(
    string Relation,
    int TotalPages,
    int AllVisiblePages,
    int AllFrozenPages,
    double AllVisibleRatio,
    double AllFrozenRatio);

public sealed class VisibilityMapTracker
{
    private readonly object _sync = new();
    private readonly Dictionary<string, SortedDictionary<int, PageVisibilityFlags>> _maps =
        new(StringComparer.Ordinal);

    public void EnsurePage(string relation, int pageId)
    {
        ValidateRelationAndPage(relation, pageId);

        lock (_sync)
        {
            var pages = GetOrCreateMap(relation);
            if (!pages.ContainsKey(pageId))
            {
                pages[pageId] = PageVisibilityFlags.None;
            }
        }
    }

    public void SetAllVisible(string relation, int pageId, bool allFrozen = false)
    {
        ValidateRelationAndPage(relation, pageId);

        lock (_sync)
        {
            var pages = GetOrCreateMap(relation);
            PageVisibilityFlags flags = PageVisibilityFlags.AllVisible;
            if (allFrozen)
            {
                flags |= PageVisibilityFlags.AllFrozen;
            }

            pages[pageId] = flags;
        }
    }

    public void SetAllFrozen(string relation, int pageId)
    {
        SetAllVisible(relation, pageId, allFrozen: true);
    }

    public void ClearBits(string relation, int pageId)
    {
        ValidateRelationAndPage(relation, pageId);

        lock (_sync)
        {
            if (_maps.TryGetValue(relation, out var pages))
            {
                pages[pageId] = PageVisibilityFlags.None;
            }
        }
    }

    public void ClearAllFrozen(string relation, int pageId)
    {
        ValidateRelationAndPage(relation, pageId);

        lock (_sync)
        {
            if (_maps.TryGetValue(relation, out var pages) && pages.TryGetValue(pageId, out var flags))
            {
                pages[pageId] = flags & ~PageVisibilityFlags.AllFrozen;
            }
        }
    }

    public bool IsAllVisible(string relation, int pageId)
    {
        return (GetFlags(relation, pageId) & PageVisibilityFlags.AllVisible) != 0;
    }

    public bool IsAllFrozen(string relation, int pageId)
    {
        return (GetFlags(relation, pageId) & PageVisibilityFlags.AllFrozen) != 0;
    }

    public PageVisibilityFlags GetFlags(string relation, int pageId)
    {
        ValidateRelationAndPage(relation, pageId);

        lock (_sync)
        {
            if (_maps.TryGetValue(relation, out var pages) && pages.TryGetValue(pageId, out var flags))
            {
                return flags;
            }

            return PageVisibilityFlags.None;
        }
    }

    public IReadOnlyList<int> GetDirtyPages(string relation)
    {
        ValidateRelation(relation);

        lock (_sync)
        {
            if (!_maps.TryGetValue(relation, out var pages))
            {
                return Array.Empty<int>();
            }

            return pages
                .Where(static kv => (kv.Value & PageVisibilityFlags.AllVisible) == 0)
                .Select(static kv => kv.Key)
                .ToList();
        }
    }

    public IReadOnlyList<int> GetUnfrozenPages(string relation)
    {
        ValidateRelation(relation);

        lock (_sync)
        {
            if (!_maps.TryGetValue(relation, out var pages))
            {
                return Array.Empty<int>();
            }

            return pages
                .Where(static kv => (kv.Value & PageVisibilityFlags.AllFrozen) == 0)
                .Select(static kv => kv.Key)
                .ToList();
        }
    }

    public VisibilityMapSummary GetSummary(string relation)
    {
        ValidateRelation(relation);

        lock (_sync)
        {
            if (!_maps.TryGetValue(relation, out var pages) || pages.Count == 0)
            {
                return new VisibilityMapSummary(relation, 0, 0, 0, 0.0, 0.0);
            }

            int total = pages.Count;
            int allVisible = 0;
            int allFrozen = 0;

            foreach (var flags in pages.Values)
            {
                if ((flags & PageVisibilityFlags.AllVisible) != 0)
                {
                    allVisible++;
                }

                if ((flags & PageVisibilityFlags.AllFrozen) != 0)
                {
                    allFrozen++;
                }
            }

            return new VisibilityMapSummary(
                relation,
                total,
                allVisible,
                allFrozen,
                (double)allVisible / total,
                (double)allFrozen / total);
        }
    }

    public int TruncateRelation(string relation, int maxPageCount)
    {
        ValidateRelation(relation);
        ArgumentOutOfRangeException.ThrowIfNegative(maxPageCount);

        lock (_sync)
        {
            if (!_maps.TryGetValue(relation, out var pages))
            {
                return 0;
            }

            var toRemove = pages.Keys.Where(id => id >= maxPageCount).ToList();
            foreach (int pageId in toRemove)
            {
                pages.Remove(pageId);
            }

            return toRemove.Count;
        }
    }

    public IReadOnlyList<string> GetTrackedRelations()
    {
        lock (_sync)
        {
            return _maps.Keys.OrderBy(static k => k, StringComparer.Ordinal).ToList();
        }
    }

    private SortedDictionary<int, PageVisibilityFlags> GetOrCreateMap(string relation)
    {
        if (!_maps.TryGetValue(relation, out var pages))
        {
            pages = new SortedDictionary<int, PageVisibilityFlags>();
            _maps[relation] = pages;
        }

        return pages;
    }

    private static void ValidateRelation(string relation)
    {
        if (string.IsNullOrWhiteSpace(relation))
        {
            throw new ArgumentException("Relation name cannot be null or whitespace.", nameof(relation));
        }
    }

    private static void ValidateRelationAndPage(string relation, int pageId)
    {
        ValidateRelation(relation);
        ArgumentOutOfRangeException.ThrowIfNegative(pageId);
    }
}
