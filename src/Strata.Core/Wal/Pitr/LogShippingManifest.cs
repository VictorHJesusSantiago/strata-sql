using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Strata.Core.Wal.Pitr;

public enum ShippingWatermarkKind : byte
{
    Sent = 0,
    Written = 1,
    Flushed = 2,
    Replayed = 3
}

public enum ReplicaHealthStatus : byte
{
    Healthy = 0,
    Lagging = 1,
    StaleHeartbeat = 2,
    TimelineDiverged = 3
}

public sealed record LogShippingSegmentEntry(
    string SegmentName,
    int TimelineId,
    long SegmentSequence,
    long StartLsn,
    long EndLsn,
    long SizeBytes,
    string Sha256Hex,
    DateTimeOffset ShippedAtUtc);

public sealed record LogShippingReplicaProgress(
    string ReplicaId,
    int TimelineId,
    long SentLsn,
    long WrittenLsn,
    long FlushedLsn,
    long ReplayedLsn,
    DateTimeOffset LastHeartbeatUtc);

public sealed record ReplicaLagReport(
    string ReplicaId,
    ReplicaHealthStatus Health,
    long SentLagLsn,
    long FlushLagLsn,
    long ReplayLagLsn,
    TimeSpan HeartbeatAge,
    int PendingSegmentCount,
    long PendingBytes);

public sealed record ShippingContinuityReport(
    int TimelineId,
    bool IsContiguous,
    int SegmentCount,
    long? EarliestLsn,
    long? LatestEndLsn,
    IReadOnlyList<WalLsnGap> Gaps);

/// <summary>
/// Maintains an integrity-sealed manifest for continuous WAL log shipping, tracking
/// primary segment digests, per-replica replication watermarks, lag telemetry, and JSON persistence.
/// </summary>
public sealed class LogShippingManifest
{
    public const int CurrentFormatVersion = 1;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private sealed class ManifestDocument
    {
        public int FormatVersion { get; set; }
        public string PrimaryClusterId { get; set; } = string.Empty;
        public int ActiveTimelineId { get; set; }
        public long PrimaryHeadLsn { get; set; }
        public DateTimeOffset GeneratedAtUtc { get; set; }
        public List<LogShippingSegmentEntry>? Segments { get; set; }
        public List<LogShippingReplicaProgress>? Replicas { get; set; }
        public string ManifestSha256 { get; set; } = string.Empty;
    }

    private readonly Dictionary<string, LogShippingSegmentEntry> _segmentsByName = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, List<LogShippingSegmentEntry>> _segmentsByTimeline = new();
    private readonly Dictionary<string, LogShippingReplicaProgress> _replicas = new(StringComparer.Ordinal);

    private int _activeTimelineId;
    private long _primaryHeadLsn;
    private DateTimeOffset _generatedAtUtc;

    public LogShippingManifest(
        string primaryClusterId,
        int activeTimelineId = 1,
        long primaryHeadLsn = 0,
        DateTimeOffset? generatedAtUtc = null)
    {
        if (string.IsNullOrWhiteSpace(primaryClusterId))
        {
            throw new ArgumentException("Primary cluster identifier cannot be empty.", nameof(primaryClusterId));
        }
        if (activeTimelineId < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(activeTimelineId), "Active timeline ID must be at least 1.");
        }
        if (primaryHeadLsn < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(primaryHeadLsn), "Primary head LSN cannot be negative.");
        }

        PrimaryClusterId = primaryClusterId.Trim();
        _activeTimelineId = activeTimelineId;
        _primaryHeadLsn = primaryHeadLsn;
        _generatedAtUtc = generatedAtUtc ?? DateTimeOffset.UnixEpoch;
    }

    public string PrimaryClusterId { get; }
    public int ActiveTimelineId => _activeTimelineId;
    public long PrimaryHeadLsn => _primaryHeadLsn;
    public DateTimeOffset GeneratedAtUtc => _generatedAtUtc;
    public int SegmentCount => _segmentsByName.Count;
    public int ReplicaCount => _replicas.Count;

    public void AdvancePrimaryState(int timelineId, long primaryHeadLsn, DateTimeOffset observedAtUtc)
    {
        if (timelineId < _activeTimelineId)
        {
            throw new ArgumentOutOfRangeException(
                nameof(timelineId),
                $"Timeline {timelineId} cannot regress below active timeline {_activeTimelineId}.");
        }
        if (primaryHeadLsn < _primaryHeadLsn)
        {
            throw new ArgumentOutOfRangeException(
                nameof(primaryHeadLsn),
                $"Primary head LSN {primaryHeadLsn} cannot regress below {_primaryHeadLsn}.");
        }

        _activeTimelineId = timelineId;
        _primaryHeadLsn = primaryHeadLsn;
        _generatedAtUtc = observedAtUtc;
    }

    public LogShippingSegmentEntry PublishSegment(LogShippingSegmentEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (!WalArchiveSegmentManager.TryParseSegmentName(entry.SegmentName, out int parsedTimeline, out long parsedSequence))
        {
            throw new ArgumentException($"Invalid WAL segment name '{entry.SegmentName}'.", nameof(entry));
        }
        if (parsedTimeline != entry.TimelineId || parsedSequence != entry.SegmentSequence)
        {
            throw new ArgumentException(
                $"Segment name '{entry.SegmentName}' does not match timeline {entry.TimelineId} and sequence {entry.SegmentSequence}.",
                nameof(entry));
        }
        if (entry.StartLsn < 0 || entry.EndLsn <= entry.StartLsn)
        {
            throw new ArgumentOutOfRangeException(nameof(entry), "Segment LSN span must satisfy 0 <= StartLsn < EndLsn.");
        }
        if (entry.SizeBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(entry), "Segment size must be positive.");
        }
        if (!WalArchiveSegmentManager.IsValidSha256Hex(entry.Sha256Hex))
        {
            throw new ArgumentException("Segment SHA-256 digest must be 64 hex characters.", nameof(entry));
        }

        string canonicalName = WalArchiveSegmentManager.FormatSegmentName(entry.TimelineId, entry.SegmentSequence);
        if (_segmentsByName.ContainsKey(canonicalName))
        {
            throw new InvalidOperationException($"Segment '{canonicalName}' is already published in the manifest.");
        }

        LogShippingSegmentEntry normalized = entry with
        {
            SegmentName = canonicalName,
            Sha256Hex = entry.Sha256Hex.ToUpperInvariant()
        };

        if (!_segmentsByTimeline.TryGetValue(normalized.TimelineId, out List<LogShippingSegmentEntry>? timelineList))
        {
            timelineList = new List<LogShippingSegmentEntry>();
            _segmentsByTimeline.Add(normalized.TimelineId, timelineList);
        }

        int insertIdx = FindInsertIndex(timelineList, normalized.StartLsn);
        if (insertIdx > 0)
        {
            LogShippingSegmentEntry prev = timelineList[insertIdx - 1];
            if (prev.EndLsn > normalized.StartLsn || prev.SegmentSequence >= normalized.SegmentSequence)
            {
                throw new InvalidOperationException(
                    $"Segment '{normalized.SegmentName}' conflicts with predecessor '{prev.SegmentName}' on timeline {normalized.TimelineId}.");
            }
        }
        if (insertIdx < timelineList.Count)
        {
            LogShippingSegmentEntry next = timelineList[insertIdx];
            if (normalized.EndLsn > next.StartLsn || normalized.SegmentSequence >= next.SegmentSequence)
            {
                throw new InvalidOperationException(
                    $"Segment '{normalized.SegmentName}' conflicts with successor '{next.SegmentName}' on timeline {normalized.TimelineId}.");
            }
        }

        timelineList.Insert(insertIdx, normalized);
        _segmentsByName.Add(normalized.SegmentName, normalized);
        _primaryHeadLsn = Math.Max(_primaryHeadLsn, normalized.EndLsn);
        if (normalized.ShippedAtUtc > _generatedAtUtc)
        {
            _generatedAtUtc = normalized.ShippedAtUtc;
        }

        return normalized;
    }

    public LogShippingSegmentEntry PublishArchivedSegment(ArchivedWalSegment archived, DateTimeOffset shippedAtUtc)
    {
        ArgumentNullException.ThrowIfNull(archived);
        if (archived.Status is ArchivedSegmentStatus.Corrupted or ArchivedSegmentStatus.Expired)
        {
            throw new InvalidOperationException(
                $"Cannot ship WAL segment '{archived.SegmentName}' in status {archived.Status}.");
        }

        return PublishSegment(new LogShippingSegmentEntry(
            archived.SegmentName,
            archived.TimelineId,
            archived.SegmentSequence,
            archived.StartLsn,
            archived.EndLsn,
            archived.SizeBytes,
            archived.Sha256Hex,
            shippedAtUtc));
    }

    public bool TryGetSegment(string segmentName, [NotNullWhen(true)] out LogShippingSegmentEntry? entry)
    {
        if (string.IsNullOrWhiteSpace(segmentName))
        {
            entry = null;
            return false;
        }

        return _segmentsByName.TryGetValue(segmentName, out entry);
    }

    public bool VerifySegmentPayload(string segmentName, ReadOnlySpan<byte> payload)
    {
        if (!TryGetSegment(segmentName, out LogShippingSegmentEntry? entry))
        {
            throw new KeyNotFoundException($"Segment '{segmentName}' is not registered in the shipping manifest.");
        }

        if (payload.Length != entry.SizeBytes)
        {
            return false;
        }

        string actualDigest = WalArchiveSegmentManager.ComputeSha256Hex(payload);
        return string.Equals(actualDigest, entry.Sha256Hex, StringComparison.OrdinalIgnoreCase);
    }

    public LogShippingReplicaProgress UpdateReplicaProgress(
        string replicaId,
        int timelineId,
        long sentLsn,
        long writtenLsn,
        long flushedLsn,
        long replayedLsn,
        DateTimeOffset heartbeatUtc)
    {
        if (string.IsNullOrWhiteSpace(replicaId))
        {
            throw new ArgumentException("Replica identifier cannot be empty.", nameof(replicaId));
        }
        if (timelineId < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(timelineId), "Timeline ID must be at least 1.");
        }
        if (replayedLsn < 0 || flushedLsn < replayedLsn || writtenLsn < flushedLsn || sentLsn < writtenLsn)
        {
            throw new ArgumentOutOfRangeException(
                nameof(sentLsn),
                "Replica watermarks must satisfy 0 <= ReplayedLsn <= FlushedLsn <= WrittenLsn <= SentLsn.");
        }
        if (timelineId == _activeTimelineId && sentLsn > _primaryHeadLsn)
        {
            throw new ArgumentOutOfRangeException(
                nameof(sentLsn),
                $"Replica SentLsn {sentLsn} cannot exceed primary head LSN {_primaryHeadLsn} on active timeline {_activeTimelineId}.");
        }

        string normalizedId = replicaId.Trim();
        if (_replicas.TryGetValue(normalizedId, out LogShippingReplicaProgress? previous))
        {
            if (timelineId < previous.TimelineId)
            {
                throw new InvalidOperationException(
                    $"Replica '{normalizedId}' timeline {timelineId} cannot regress below {previous.TimelineId}.");
            }
            if (timelineId == previous.TimelineId
                && (sentLsn < previous.SentLsn
                    || writtenLsn < previous.WrittenLsn
                    || flushedLsn < previous.FlushedLsn
                    || replayedLsn < previous.ReplayedLsn))
            {
                throw new InvalidOperationException(
                    $"Replica '{normalizedId}' LSN watermarks cannot regress on timeline {timelineId}.");
            }
            if (heartbeatUtc < previous.LastHeartbeatUtc)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(heartbeatUtc),
                    $"Replica '{normalizedId}' heartbeat timestamp cannot move backwards.");
            }
        }

        LogShippingReplicaProgress progress = new(
            normalizedId,
            timelineId,
            sentLsn,
            writtenLsn,
            flushedLsn,
            replayedLsn,
            heartbeatUtc);
        _replicas[normalizedId] = progress;
        return progress;
    }

    public bool RemoveReplica(string replicaId)
    {
        if (string.IsNullOrWhiteSpace(replicaId))
        {
            return false;
        }

        return _replicas.Remove(replicaId.Trim());
    }

    public IReadOnlyList<LogShippingSegmentEntry> GetPendingSegmentsForReplica(
        string replicaId,
        ShippingWatermarkKind watermark = ShippingWatermarkKind.Flushed)
    {
        LogShippingReplicaProgress replica = GetRequiredReplica(replicaId);
        if (!_segmentsByTimeline.TryGetValue(replica.TimelineId, out List<LogShippingSegmentEntry>? segments)
            || segments.Count == 0)
        {
            return Array.Empty<LogShippingSegmentEntry>();
        }

        long floorLsn = watermark switch
        {
            ShippingWatermarkKind.Sent => replica.SentLsn,
            ShippingWatermarkKind.Written => replica.WrittenLsn,
            ShippingWatermarkKind.Flushed => replica.FlushedLsn,
            ShippingWatermarkKind.Replayed => replica.ReplayedLsn,
            _ => throw new ArgumentOutOfRangeException(nameof(watermark), "Unknown shipping watermark kind.")
        };

        List<LogShippingSegmentEntry> pending = new();
        for (int i = 0; i < segments.Count; i++)
        {
            if (segments[i].EndLsn > floorLsn)
            {
                pending.Add(segments[i]);
            }
        }

        return pending;
    }

    public ReplicaLagReport EvaluateReplicaLag(
        string replicaId,
        DateTimeOffset asOfUtc,
        long maxHealthyReplayLagLsn = 64 * 1024,
        TimeSpan? maxHealthyHeartbeatAge = null)
    {
        if (maxHealthyReplayLagLsn < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxHealthyReplayLagLsn), "Max healthy replay lag cannot be negative.");
        }
        if (maxHealthyHeartbeatAge.HasValue && maxHealthyHeartbeatAge.Value <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(maxHealthyHeartbeatAge), "Max heartbeat age must be positive.");
        }

        LogShippingReplicaProgress replica = GetRequiredReplica(replicaId);
        IReadOnlyList<LogShippingSegmentEntry> pendingSegments = GetPendingSegmentsForReplica(
            replica.ReplicaId,
            ShippingWatermarkKind.Replayed);

        long sentLag = Math.Max(0L, _primaryHeadLsn - replica.SentLsn);
        long flushLag = Math.Max(0L, _primaryHeadLsn - replica.FlushedLsn);
        long replayLag = Math.Max(0L, _primaryHeadLsn - replica.ReplayedLsn);
        TimeSpan heartbeatAge = asOfUtc >= replica.LastHeartbeatUtc
            ? asOfUtc - replica.LastHeartbeatUtc
            : TimeSpan.Zero;

        ReplicaHealthStatus health;
        if (replica.TimelineId != _activeTimelineId)
        {
            health = ReplicaHealthStatus.TimelineDiverged;
        }
        else if (maxHealthyHeartbeatAge.HasValue && heartbeatAge > maxHealthyHeartbeatAge.Value)
        {
            health = ReplicaHealthStatus.StaleHeartbeat;
        }
        else if (replayLag > maxHealthyReplayLagLsn)
        {
            health = ReplicaHealthStatus.Lagging;
        }
        else
        {
            health = ReplicaHealthStatus.Healthy;
        }

        long pendingBytes = pendingSegments.Sum(static s => s.SizeBytes);
        return new ReplicaLagReport(
            replica.ReplicaId,
            health,
            sentLag,
            flushLag,
            replayLag,
            heartbeatAge,
            pendingSegments.Count,
            pendingBytes);
    }

    public ShippingContinuityReport VerifyContinuity(int timelineId, long expectedStartLsn)
    {
        if (timelineId < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(timelineId), "Timeline ID must be at least 1.");
        }
        if (expectedStartLsn < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(expectedStartLsn), "Expected start LSN cannot be negative.");
        }

        if (!_segmentsByTimeline.TryGetValue(timelineId, out List<LogShippingSegmentEntry>? segments) || segments.Count == 0)
        {
            WalLsnGap[] emptyGap = _primaryHeadLsn > expectedStartLsn
                ? new[] { new WalLsnGap(timelineId, expectedStartLsn, _primaryHeadLsn, null, null) }
                : Array.Empty<WalLsnGap>();
            return new ShippingContinuityReport(timelineId, emptyGap.Length == 0, 0, null, null, emptyGap);
        }

        List<WalLsnGap> gaps = new();
        long cursor = expectedStartLsn;
        long? expectedSeq = null;

        for (int i = 0; i < segments.Count; i++)
        {
            LogShippingSegmentEntry seg = segments[i];
            if (seg.EndLsn <= expectedStartLsn)
            {
                continue;
            }

            if (seg.StartLsn > cursor || (expectedSeq.HasValue && seg.SegmentSequence > expectedSeq.Value))
            {
                long? missEnd = expectedSeq.HasValue && seg.SegmentSequence > expectedSeq.Value
                    ? seg.SegmentSequence - 1
                    : null;
                gaps.Add(new WalLsnGap(timelineId, cursor, seg.StartLsn, expectedSeq, missEnd));
            }

            cursor = Math.Max(cursor, seg.EndLsn);
            expectedSeq = seg.SegmentSequence + 1;
        }

        return new ShippingContinuityReport(
            timelineId,
            gaps.Count == 0,
            segments.Count,
            segments[0].StartLsn,
            segments[segments.Count - 1].EndLsn,
            gaps);
    }

    public int PruneShippedSegmentsBeforeFloor(int timelineId, bool requireAllReplicasReplayed = false)
    {
        if (timelineId < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(timelineId), "Timeline ID must be at least 1.");
        }

        if (!_segmentsByTimeline.TryGetValue(timelineId, out List<LogShippingSegmentEntry>? segments) || segments.Count == 0)
        {
            return 0;
        }

        List<LogShippingReplicaProgress> onTimeline = _replicas.Values
            .Where(r => r.TimelineId == timelineId)
            .ToList();
        if (onTimeline.Count == 0)
        {
            return 0;
        }

        long safeFloor = onTimeline.Min(r => requireAllReplicasReplayed ? r.ReplayedLsn : r.FlushedLsn);
        List<LogShippingSegmentEntry> retained = new(segments.Count);
        int removed = 0;

        for (int i = 0; i < segments.Count; i++)
        {
            LogShippingSegmentEntry seg = segments[i];
            if (seg.EndLsn <= safeFloor)
            {
                _segmentsByName.Remove(seg.SegmentName);
                removed += 1;
                continue;
            }

            retained.Add(seg);
        }

        if (retained.Count == 0)
        {
            _segmentsByTimeline.Remove(timelineId);
        }
        else
        {
            _segmentsByTimeline[timelineId] = retained;
        }

        return removed;
    }

    public string ComputeCanonicalDigest()
    {
        StringBuilder sb = new();
        sb.Append(CurrentFormatVersion.ToString(CultureInfo.InvariantCulture)).Append('|');
        sb.Append(PrimaryClusterId).Append('|');
        sb.Append(_activeTimelineId.ToString(CultureInfo.InvariantCulture)).Append('|');
        sb.Append(_primaryHeadLsn.ToString(CultureInfo.InvariantCulture)).Append('|');
        sb.Append(_generatedAtUtc.UtcTicks.ToString(CultureInfo.InvariantCulture)).Append('\n');

        foreach (LogShippingSegmentEntry seg in _segmentsByName.Values
            .OrderBy(static s => s.TimelineId)
            .ThenBy(static s => s.SegmentSequence))
        {
            sb.Append("S|")
              .Append(seg.SegmentName).Append('|')
              .Append(seg.StartLsn.ToString(CultureInfo.InvariantCulture)).Append('|')
              .Append(seg.EndLsn.ToString(CultureInfo.InvariantCulture)).Append('|')
              .Append(seg.SizeBytes.ToString(CultureInfo.InvariantCulture)).Append('|')
              .Append(seg.Sha256Hex).Append('|')
              .Append(seg.ShippedAtUtc.UtcTicks.ToString(CultureInfo.InvariantCulture)).Append('\n');
        }

        foreach (LogShippingReplicaProgress rep in _replicas.Values
            .OrderBy(static r => r.ReplicaId, StringComparer.Ordinal))
        {
            sb.Append("R|")
              .Append(rep.ReplicaId).Append('|')
              .Append(rep.TimelineId.ToString(CultureInfo.InvariantCulture)).Append('|')
              .Append(rep.SentLsn.ToString(CultureInfo.InvariantCulture)).Append('|')
              .Append(rep.WrittenLsn.ToString(CultureInfo.InvariantCulture)).Append('|')
              .Append(rep.FlushedLsn.ToString(CultureInfo.InvariantCulture)).Append('|')
              .Append(rep.ReplayedLsn.ToString(CultureInfo.InvariantCulture)).Append('|')
              .Append(rep.LastHeartbeatUtc.UtcTicks.ToString(CultureInfo.InvariantCulture)).Append('\n');
        }

        byte[] utf8 = Encoding.UTF8.GetBytes(sb.ToString());
        return Convert.ToHexString(SHA256.HashData(utf8));
    }

    public string ToJson()
    {
        ManifestDocument doc = new()
        {
            FormatVersion = CurrentFormatVersion,
            PrimaryClusterId = PrimaryClusterId,
            ActiveTimelineId = _activeTimelineId,
            PrimaryHeadLsn = _primaryHeadLsn,
            GeneratedAtUtc = _generatedAtUtc,
            Segments = _segmentsByName.Values
                .OrderBy(static s => s.TimelineId)
                .ThenBy(static s => s.SegmentSequence)
                .ToList(),
            Replicas = _replicas.Values
                .OrderBy(static r => r.ReplicaId, StringComparer.Ordinal)
                .ToList(),
            ManifestSha256 = ComputeCanonicalDigest()
        };

        return JsonSerializer.Serialize(doc, JsonOptions);
    }

    public static LogShippingManifest FromJson(string json, bool verifyIntegrityDigest = true)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new ArgumentException("Manifest JSON cannot be empty.", nameof(json));
        }

        ManifestDocument? doc;
        try
        {
            doc = JsonSerializer.Deserialize<ManifestDocument>(json, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException("Failed to deserialize log shipping manifest JSON.", ex);
        }

        if (doc is null || doc.FormatVersion != CurrentFormatVersion)
        {
            throw new InvalidOperationException(
                $"Unsupported or null log shipping manifest version ({doc?.FormatVersion}).");
        }

        LogShippingManifest manifest = new(
            doc.PrimaryClusterId,
            doc.ActiveTimelineId,
            doc.PrimaryHeadLsn,
            doc.GeneratedAtUtc);

        if (doc.Segments is not null)
        {
            foreach (LogShippingSegmentEntry seg in doc.Segments)
            {
                manifest.PublishSegment(seg);
            }
        }

        if (doc.Replicas is not null)
        {
            foreach (LogShippingReplicaProgress rep in doc.Replicas)
            {
                manifest.UpdateReplicaProgress(
                    rep.ReplicaId,
                    rep.TimelineId,
                    rep.SentLsn,
                    rep.WrittenLsn,
                    rep.FlushedLsn,
                    rep.ReplayedLsn,
                    rep.LastHeartbeatUtc);
            }
        }

        manifest.AdvancePrimaryState(doc.ActiveTimelineId, Math.Max(manifest.PrimaryHeadLsn, doc.PrimaryHeadLsn), doc.GeneratedAtUtc);

        if (verifyIntegrityDigest)
        {
            string recomputed = manifest.ComputeCanonicalDigest();
            if (!string.Equals(recomputed, doc.ManifestSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    "Log shipping manifest integrity check failed: SHA-256 digest mismatch.");
            }
        }

        return manifest;
    }

    private LogShippingReplicaProgress GetRequiredReplica(string replicaId)
    {
        if (string.IsNullOrWhiteSpace(replicaId))
        {
            throw new ArgumentException("Replica identifier cannot be empty.", nameof(replicaId));
        }

        if (!_replicas.TryGetValue(replicaId.Trim(), out LogShippingReplicaProgress? progress))
        {
            throw new KeyNotFoundException($"Replica '{replicaId}' is not registered in manifest.");
        }

        return progress;
    }

    private static int FindInsertIndex(List<LogShippingSegmentEntry> sorted, long startLsn)
    {
        int lo = 0;
        int hi = sorted.Count;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) / 2);
            if (sorted[mid].StartLsn < startLsn)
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
}
