using System;
using System.Collections.Generic;
using Strata.Core.Catalog;
using Strata.Core.Storage;

namespace Strata.Core.Buffer;

public sealed record CacheWarmupResult(
    int PagesPreloaded,
    int PagesSkippedByCapacity,
    long ElapsedMicros);

/// <summary>
/// Pré-carregador de páginas quentes (aquecimento de cache) no BufferPoolManager
/// para reduzir falhas frias na inicialização do banco.
/// </summary>
public static class PageCacheWarmer
{
    public static CacheWarmupResult WarmDatabasePages(
        PageManager pages,
        BufferPoolManager bufferPool,
        SchemaCatalog catalog,
        int maxPagesToWarm = 32)
    {
        ArgumentNullException.ThrowIfNull(pages);
        ArgumentNullException.ThrowIfNull(bufferPool);
        ArgumentNullException.ThrowIfNull(catalog);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        int budget = Math.Min(Math.Max(0, maxPagesToWarm), bufferPool.Capacity);
        int preloaded = 0;
        int skipped = 0;

        void TryWarm(PageId pid)
        {
            if (!pid.IsValid || pid.Value >= pages.PageCount)
            {
                return;
            }
            if (preloaded >= budget)
            {
                skipped += 1;
                return;
            }
            _ = bufferPool.FetchPage(pid);
            bufferPool.UnpinPage(pid, isDirty: false);
            preloaded += 1;
        }

        if (pages.CatalogRootPage.IsValid)
        {
            TryWarm(pages.CatalogRootPage);
        }

        byte[] scratch = new byte[PageManager.PageSize];
        foreach (TableSchema table in catalog.Tables)
        {
            PageId curr = new(table.FirstDataPageId);
            HashSet<int> seen = new();
            while (curr.IsValid && curr.Value < pages.PageCount && seen.Add(curr.Value))
            {
                if (preloaded >= budget)
                {
                    skipped += 1;
                    break;
                }
                BufferFrame frame = bufferPool.FetchPage(curr);
                frame.Data.CopyTo(scratch, 0);
                bufferPool.UnpinPage(curr, isDirty: false);
                preloaded += 1;

                SlottedPage slotted = new(scratch);
                curr = slotted.NextPageId;
            }
        }

        sw.Stop();
        long micros = (long)(sw.Elapsed.TotalMilliseconds * 1000.0);
        return new CacheWarmupResult(preloaded, skipped, micros);
    }

    public static CacheWarmupResult WarmSequentialRange(
        PageManager pages,
        BufferPoolManager bufferPool,
        int startPageId,
        int count)
    {
        ArgumentNullException.ThrowIfNull(pages);
        ArgumentNullException.ThrowIfNull(bufferPool);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        int preloaded = 0;
        int skipped = 0;
        int limit = Math.Min(startPageId + Math.Max(0, count), pages.PageCount);

        for (int p = Math.Max(0, startPageId); p < limit; p++)
        {
            if (preloaded >= bufferPool.Capacity)
            {
                skipped += 1;
                continue;
            }
            PageId pid = new(p);
            _ = bufferPool.FetchPage(pid);
            bufferPool.UnpinPage(pid, isDirty: false);
            preloaded += 1;
        }

        sw.Stop();
        return new CacheWarmupResult(preloaded, skipped, (long)(sw.Elapsed.TotalMilliseconds * 1000.0));
    }

    public static string FormatWarmupSummary(CacheWarmupResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return $"Aquecimento do BufferPool: {result.PagesPreloaded} página(s) carregada(s), {result.PagesSkippedByCapacity} ignorada(s) por capacidade em {result.ElapsedMicros}us.";
    }

    public static int EstimateWarmupBudget(int totalPages, int poolCapacity, double reserveRatio = 0.25)
    {
        double usable = Math.Max(0.0, 1.0 - Math.Clamp(reserveRatio, 0.0, 0.9));
        int maxByPool = (int)Math.Floor(poolCapacity * usable);
        return Math.Min(Math.Max(0, totalPages), Math.Max(1, maxByPool));
    }
}
