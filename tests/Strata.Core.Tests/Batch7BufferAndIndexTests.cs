using System;
using System.Collections.Generic;
using System.IO;
using Strata.Core.Buffer;
using Strata.Core.Index;
using Strata.Core.Storage;
using Xunit;

namespace Strata.Core.Tests;

public sealed class Batch7BufferAndIndexTests
{
    [Fact]
    public void ClockReplacer_DeveRespeitarPinESegundaChance()
    {
        ClockReplacer clock = new(frameCount: 3);
        clock.Pin(0);
        clock.RecordAccess(1);
        clock.RecordAccess(2);

        Assert.Equal(2, clock.EvictableCount);

        // Primeira passada limpa bits de referência de 1 e 2 e seleciona 1 na segunda passada.
        Assert.True(clock.TryPickVictim(out int victim1));
        Assert.Equal(1, victim1);

        Assert.True(clock.TryPickVictim(out int victim2));
        Assert.Equal(2, victim2);

        // Somente o frame 0 está restante e fixado -> não há vítima.
        Assert.False(clock.TryPickVictim(out _));

        clock.Unpin(0);
        Assert.True(clock.TryPickVictim(out int victim0));
        Assert.Equal(0, victim0);
    }

    [Fact]
    public void BufferPoolTelemetry_DeveCalcularHitRatioEFormatarRelatorio()
    {
        BufferPoolTelemetry telemetry = new();
        telemetry.RecordHit();
        telemetry.RecordHit();
        telemetry.RecordHit();
        telemetry.RecordMiss();
        telemetry.RecordDirtyFlush(2);
        telemetry.RecordEviction();

        BufferPoolMetricsSnapshot snap = telemetry.CaptureSnapshot(capacity: 32);
        Assert.Equal(3, snap.Hits);
        Assert.Equal(1, snap.Misses);
        Assert.Equal(75.0, snap.HitRatioPercent, 4);
        Assert.Equal(2, snap.DirtyFlushes);
        Assert.Equal(1, snap.Evictions);

        string report = BufferPoolTelemetry.FormatReport(snap);
        Assert.Contains("Hit Ratio      : 75.00%", report);
        Assert.Contains("Dirty Flushes  : 2", report);

        telemetry.Reset();
        Assert.Equal(100.0, telemetry.CaptureSnapshot(32).HitRatioPercent, 4);
    }

    [Fact]
    public void BPlusTreeIntegrityVerifierERangeScanCursor_DeveValidarArvoreEPaginarResultados()
    {
        BPlusTreeIndex index = new(order: 8);
        for (int i = 1; i <= 250; i++)
        {
            index.Insert(i * 5L, new RecordPointer(i / 10 + 1, i % 10));
        }

        IndexVerificationReport report = BPlusTreeIntegrityVerifier.Verify(index);
        Assert.True(report.IsValid);
        Assert.Equal(250, report.KeysVerified);
        Assert.Equal(5L, report.MinKey);
        Assert.Equal(1250L, report.MaxKey);
        BPlusTreeIntegrityVerifier.AssertValid(index);

        RangeScanCursor ascCursor = new(index, 50L, 150L, descending: false, offset: 2, limit: 4);
        IReadOnlyList<(long Key, RecordPointer Pointer)> page1 = ascCursor.DrainAll();
        Assert.Equal(4, page1.Count);
        Assert.Equal(60L, page1[0].Key);
        Assert.Equal(75L, page1[^1].Key);

        RangeScanCursor descCursor = new(index, 50L, 80L, descending: true);
        IReadOnlyList<(long Key, RecordPointer Pointer)> descItems = descCursor.DrainAll();
        Assert.Equal(7, descItems.Count);
        Assert.Equal(80L, descItems[0].Key);
        Assert.Equal(50L, descItems[^1].Key);

        ascCursor.Reset();
        Assert.True(ascCursor.TryPeekNext(out var peeked));
        Assert.Equal(60L, peeked.Key);
        Assert.True(ascCursor.SeekToKey(70L));
        var restKeys = ascCursor.DrainKeysOnly();
        Assert.Equal(new[] { 70L, 75L }, restKeys);

        string formatted = BPlusTreeIntegrityVerifier.FormatReport(report);
        Assert.Contains("ÍNTEGRO", formatted);

        ClockReplacer localClock = new(frameCount: 4);
        localClock.Pin(0);
        Assert.True(localClock.IsOccupied(0));
        Assert.True(localClock.IsPinned(0));
        localClock.ResetAll();
        Assert.False(localClock.IsOccupied(0));

        BufferPoolTelemetry localTelemetry = new();
        localTelemetry.RecordReadLatencyMicros(120);
        localTelemetry.RecordWriteLatencyMicros(340);
        var updatedSnap = localTelemetry.CaptureSnapshot(16);
        Assert.Equal(120.0, updatedSnap.AvgReadMicros, 3);
        Assert.Equal(340.0, updatedSnap.AvgWriteMicros, 3);
        Assert.Empty(BufferPoolTelemetry.EvaluateHealthWarnings(updatedSnap));

        string parityPath = Path.Combine(Path.GetTempPath(), $"parity_{Guid.NewGuid():N}.idx");
        try
        {
            Assert.True(BPlusTreeIntegrityVerifier.VerifyPersistenceParity(index, parityPath));
            Assert.False(BPlusTreeIntegrityVerifier.ContainsDuplicateKeys(index));
        }
        finally
        {
            if (File.Exists(parityPath))
            {
                File.Delete(parityPath);
            }
        }
    }
}
