using System;
using System.Text;

namespace Strata.Core.Buffer;

public sealed record BufferPoolMetricsSnapshot(
    int Capacity,
    long Hits,
    long Misses,
    long DirtyFlushes,
    long Evictions,
    double HitRatioPercent,
    double AvgReadMicros,
    double AvgWriteMicros);

/// <summary>
/// Coletor de telemetria do Buffer Pool para monitorar taxa de acertos (cache hit ratio),
/// despejos LRU/Clock, latências de E/S e gravações de páginas sujas.
/// </summary>
public sealed class BufferPoolTelemetry
{
    private long _hits;
    private long _misses;
    private long _dirtyFlushes;
    private long _evictions;
    private long _readSamples;
    private long _totalReadMicros;
    private long _writeSamples;
    private long _totalWriteMicros;

    public void RecordHit() => _hits += 1;

    public void RecordMiss() => _misses += 1;

    public void RecordReadLatencyMicros(long micros)
    {
        if (micros >= 0)
        {
            _readSamples += 1;
            _totalReadMicros += micros;
        }
    }

    public void RecordWriteLatencyMicros(long micros)
    {
        if (micros >= 0)
        {
            _writeSamples += 1;
            _totalWriteMicros += micros;
        }
    }

    public void RecordDirtyFlush(int count = 1)
    {
        if (count > 0)
        {
            _dirtyFlushes += count;
        }
    }

    public void RecordEviction() => _evictions += 1;

    public void Reset()
    {
        _hits = 0;
        _misses = 0;
        _dirtyFlushes = 0;
        _evictions = 0;
        _readSamples = 0;
        _totalReadMicros = 0;
        _writeSamples = 0;
        _totalWriteMicros = 0;
    }

    public BufferPoolMetricsSnapshot CaptureSnapshot(int capacity)
    {
        long total = _hits + _misses;
        double ratio = total == 0 ? 100.0 : (_hits * 100.0) / total;
        double avgRead = _readSamples == 0 ? 0.0 : (double)_totalReadMicros / _readSamples;
        double avgWrite = _writeSamples == 0 ? 0.0 : (double)_totalWriteMicros / _writeSamples;
        return new BufferPoolMetricsSnapshot(capacity, _hits, _misses, _dirtyFlushes, _evictions, ratio, avgRead, avgWrite);
    }

    public static BufferPoolMetricsSnapshot CaptureFromPool(BufferPoolManager pool)
    {
        ArgumentNullException.ThrowIfNull(pool);
        long total = pool.CacheHits + pool.CacheMisses;
        double ratio = total == 0 ? 100.0 : (pool.CacheHits * 100.0) / total;
        return new BufferPoolMetricsSnapshot(pool.Capacity, pool.CacheHits, pool.CacheMisses, 0, 0, ratio, 0.0, 0.0);
    }

    public static System.Collections.Generic.IReadOnlyList<string> EvaluateHealthWarnings(BufferPoolMetricsSnapshot snap, double minHitRatioPercent = 60.0)
    {
        ArgumentNullException.ThrowIfNull(snap);
        System.Collections.Generic.List<string> warnings = new();
        long total = snap.Hits + snap.Misses;
        if (total >= 10 && snap.HitRatioPercent < minHitRatioPercent)
        {
            warnings.Add($"Hit ratio baixo ({snap.HitRatioPercent:F1}% < {minHitRatioPercent:F1}%): considere aumentar capacidade do buffer pool.");
        }
        if (snap.Evictions > snap.Capacity * 4L && snap.Capacity > 0)
        {
            warnings.Add($"Pressão elevada de despejos ({snap.Evictions} evictions para {snap.Capacity} frames).");
        }
        return warnings;
    }

    public static string FormatReport(BufferPoolMetricsSnapshot snap)
    {
        ArgumentNullException.ThrowIfNull(snap);
        StringBuilder sb = new();
        sb.AppendLine("=== Telemetria do Buffer Pool ===");
        sb.AppendLine($"Capacidade     : {snap.Capacity} frames");
        sb.AppendLine($"Hits / Misses  : {snap.Hits} / {snap.Misses}");
        sb.AppendLine($"Hit Ratio      : {snap.HitRatioPercent:F2}%");
        sb.AppendLine($"Dirty Flushes  : {snap.DirtyFlushes}");
        sb.AppendLine($"Evictions      : {snap.Evictions}");
        sb.AppendLine($"Latência Média : Leitura={snap.AvgReadMicros:F1}us, Escrita={snap.AvgWriteMicros:F1}us");
        return sb.ToString().TrimEnd();
    }
}
