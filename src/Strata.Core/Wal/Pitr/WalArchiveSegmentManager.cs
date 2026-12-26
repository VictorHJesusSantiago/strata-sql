using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;

namespace Strata.Core.Wal.Pitr;

public enum ArchivedSegmentStatus : byte
{
    PendingArchive = 0,
    Archived = 1,
    Verified = 2,
    Corrupted = 3,
    Expired = 4
}

public sealed record ArchivedWalSegment(
    string SegmentName,
    int TimelineId,
    long SegmentSequence,
    long StartLsn,
    long EndLsn,
    long SizeBytes,
    string Sha256Hex,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? ArchivedAtUtc,
    ArchivedSegmentStatus Status);

public sealed record WalLsnGap(
    int TimelineId,
    long GapStartLsn,
    long GapEndLsn,
    long? MissingSequenceStart,
    long? MissingSequenceEnd);

public sealed record ArchiveRetentionHold(
    string HoldId,
    int TimelineId,
    long MinRetainedLsn,
    DateTimeOffset CreatedAtUtc,
    string Reason);

public sealed record ArchivePruneResult(
    int TimelineId,
    long EffectiveFloorLsn,
    int PrunedCount,
    long ReclaimedBytes,
    int SkippedByHoldCount,
    IReadOnlyList<string> PrunedSegmentNames);

public sealed record ArchiveInventorySummary(
    int TotalSegments,
    int PendingCount,
    int ArchivedCount,
    int VerifiedCount,
    int CorruptedCount,
    int ActiveHoldsCount,
    long TotalBytes,
    long? EarliestStartLsn,
    long? LatestEndLsn);

/// <summary>
/// Manages archived WAL segment catalogs per timeline, enforces contiguous LSN invariants,
/// verifies SHA-256 segment integrity, and enforces retention holds before archive pruning.
/// </summary>
public sealed class WalArchiveSegmentManager
{
    public const int SegmentNameLength = 24;
    public const int Sha256HexLength = 64;

    private readonly Dictionary<string, ArchivedWalSegment> _segmentsByName = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, List<ArchivedWalSegment>> _segmentsByTimeline = new();
    private readonly Dictionary<string, ArchiveRetentionHold> _retentionHolds = new(StringComparer.Ordinal);

    public int SegmentCount => _segmentsByName.Count;
    public int RetentionHoldCount => _retentionHolds.Count;

    public static string FormatSegmentName(int timelineId, long segmentSequence)
    {
        if (timelineId < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(timelineId), "TimelineId must be at least 1.");
        }
        if (segmentSequence < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(segmentSequence), "Segment sequence cannot be negative.");
        }

        return string.Create(
            CultureInfo.InvariantCulture,
            $"{(uint)timelineId:X8}{segmentSequence:X16}");
    }

    public static bool TryParseSegmentName(string? segmentName, out int timelineId, out long segmentSequence)
    {
        timelineId = 0;
        segmentSequence = 0;

        if (string.IsNullOrWhiteSpace(segmentName) || segmentName.Length != SegmentNameLength)
        {
            return false;
        }

        ReadOnlySpan<char> span = segmentName.AsSpan();
        if (!uint.TryParse(span.Slice(0, 8), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint rawTimeline))
        {
            return false;
        }
        if (rawTimeline < 1 || rawTimeline > int.MaxValue)
        {
            return false;
        }

        if (!ulong.TryParse(span.Slice(8, 16), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong rawSeq))
        {
            return false;
        }
        if (rawSeq > long.MaxValue)
        {
            return false;
        }

        timelineId = (int)rawTimeline;
        segmentSequence = (long)rawSeq;
        return true;
    }

    public static string ComputeSha256Hex(ReadOnlySpan<byte> payload)
    {
        byte[] hash = SHA256.HashData(payload);
        return Convert.ToHexString(hash);
    }

    public static bool IsValidSha256Hex(string? hex)
    {
        if (string.IsNullOrEmpty(hex) || hex.Length != Sha256HexLength)
        {
            return false;
        }

        for (int i = 0; i < hex.Length; i++)
        {
            char c = hex[i];
            bool isHex = (c >= '0' && c <= '9')
                || (c >= 'a' && c <= 'f')
                || (c >= 'A' && c <= 'F');
            if (!isHex)
            {
                return false;
            }
        }

        return true;
    }

    public ArchivedWalSegment RegisterPendingSegment(
        int timelineId,
        long segmentSequence,
        long startLsn,
        long endLsn,
        long sizeBytes,
        string sha256Hex,
        DateTimeOffset createdAtUtc)
    {
        return InsertSegment(
            timelineId,
            segmentSequence,
            startLsn,
            endLsn,
            sizeBytes,
            sha256Hex,
            createdAtUtc,
            archivedAtUtc: null,
            ArchivedSegmentStatus.PendingArchive);
    }

    public ArchivedWalSegment ArchiveSegment(
        int timelineId,
        long segmentSequence,
        long startLsn,
        long endLsn,
        long sizeBytes,
        string sha256Hex,
        DateTimeOffset createdAtUtc,
        DateTimeOffset archivedAtUtc)
    {
        if (archivedAtUtc < createdAtUtc)
        {
            throw new ArgumentOutOfRangeException(
                nameof(archivedAtUtc),
                "Archive timestamp cannot precede segment creation timestamp.");
        }

        return InsertSegment(
            timelineId,
            segmentSequence,
            startLsn,
            endLsn,
            sizeBytes,
            sha256Hex,
            createdAtUtc,
            archivedAtUtc,
            ArchivedSegmentStatus.Archived);
    }

    public ArchivedWalSegment ArchiveSegmentWithPayload(
        int timelineId,
        long segmentSequence,
        long startLsn,
        long endLsn,
        ReadOnlySpan<byte> payload,
        DateTimeOffset createdAtUtc,
        DateTimeOffset archivedAtUtc,
        bool markVerified = true)
    {
        if (payload.IsEmpty)
        {
            throw new ArgumentException("Segment payload cannot be empty.", nameof(payload));
        }
        if (archivedAtUtc < createdAtUtc)
        {
            throw new ArgumentOutOfRangeException(
                nameof(archivedAtUtc),
                "Archive timestamp cannot precede segment creation timestamp.");
        }

        string sha256 = ComputeSha256Hex(payload);
        ArchivedSegmentStatus status = markVerified
            ? ArchivedSegmentStatus.Verified
            : ArchivedSegmentStatus.Archived;

        return InsertSegment(
            timelineId,
            segmentSequence,
            startLsn,
            endLsn,
            payload.Length,
            sha256,
            createdAtUtc,
            archivedAtUtc,
            status);
    }

    public ArchivedWalSegment MarkSegmentArchived(string segmentName, DateTimeOffset archivedAtUtc)
    {
        ArchivedWalSegment existing = GetRequiredSegment(segmentName);
        if (existing.Status == ArchivedSegmentStatus.Corrupted)
        {
            throw new InvalidOperationException($"Cannot archive corrupted segment '{existing.SegmentName}'.");
        }
        if (existing.Status == ArchivedSegmentStatus.Expired)
        {
            throw new InvalidOperationException($"Cannot archive expired segment '{existing.SegmentName}'.");
        }
        if (archivedAtUtc < existing.CreatedAtUtc)
        {
            throw new ArgumentOutOfRangeException(
                nameof(archivedAtUtc),
                "Archive timestamp cannot precede segment creation timestamp.");
        }

        ArchivedWalSegment updated = existing with
        {
            ArchivedAtUtc = archivedAtUtc,
            Status = existing.Status == ArchivedSegmentStatus.Verified
                ? ArchivedSegmentStatus.Verified
                : ArchivedSegmentStatus.Archived
        };
        ReplaceSegmentRecord(updated);
        return updated;
    }

    public bool VerifySegmentPayload(string segmentName, ReadOnlySpan<byte> payload)
    {
        ArchivedWalSegment existing = GetRequiredSegment(segmentName);
        if (existing.Status == ArchivedSegmentStatus.Expired)
        {
            throw new InvalidOperationException($"Segment '{existing.SegmentName}' is expired and cannot be verified.");
        }

        bool sizeMatches = payload.Length == existing.SizeBytes;
        string actualDigest = ComputeSha256Hex(payload);
        bool digestMatches = string.Equals(actualDigest, existing.Sha256Hex, StringComparison.OrdinalIgnoreCase);

        if (!sizeMatches || !digestMatches)
        {
            ArchivedWalSegment corrupted = existing with { Status = ArchivedSegmentStatus.Corrupted };
            ReplaceSegmentRecord(corrupted);
            return false;
        }

        ArchivedWalSegment verified = existing with { Status = ArchivedSegmentStatus.Verified };
        ReplaceSegmentRecord(verified);
        return true;
    }

    public bool TryGetSegment(string segmentName, [NotNullWhen(true)] out ArchivedWalSegment? segment)
    {
        if (string.IsNullOrWhiteSpace(segmentName))
        {
            segment = null;
            return false;
        }

        return _segmentsByName.TryGetValue(segmentName, out segment);
    }

    public bool TryFindSegmentCoveringLsn(
        int timelineId,
        long lsn,
        [NotNullWhen(true)] out ArchivedWalSegment? segment)
    {
        if (timelineId < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(timelineId), "TimelineId must be at least 1.");
        }
        if (lsn < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(lsn), "LSN cannot be negative.");
        }

        segment = null;
        if (!_segmentsByTimeline.TryGetValue(timelineId, out List<ArchivedWalSegment>? list) || list.Count == 0)
        {
            return false;
        }

        int lo = 0;
        int hi = list.Count - 1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) / 2);
            ArchivedWalSegment candidate = list[mid];
            if (lsn < candidate.StartLsn)
            {
                hi = mid - 1;
            }
            else if (lsn >= candidate.EndLsn)
            {
                lo = mid + 1;
            }
            else
            {
                segment = candidate;
                return true;
            }
        }

        return false;
    }

    public IReadOnlyList<ArchivedWalSegment> GetTimelineSegments(int timelineId)
    {
        if (timelineId < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(timelineId), "TimelineId must be at least 1.");
        }

        if (!_segmentsByTimeline.TryGetValue(timelineId, out List<ArchivedWalSegment>? list) || list.Count == 0)
        {
            return Array.Empty<ArchivedWalSegment>();
        }

        return list.ToArray();
    }

    public IReadOnlyList<WalLsnGap> FindGaps(int timelineId, long fromLsn, long toLsn)
    {
        if (timelineId < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(timelineId), "TimelineId must be at least 1.");
        }
        if (fromLsn < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(fromLsn), "Start LSN cannot be negative.");
        }
        if (toLsn < fromLsn)
        {
            throw new ArgumentOutOfRangeException(nameof(toLsn), "End LSN must be >= start LSN.");
        }
        if (fromLsn == toLsn)
        {
            return Array.Empty<WalLsnGap>();
        }

        if (!_segmentsByTimeline.TryGetValue(timelineId, out List<ArchivedWalSegment>? segments) || segments.Count == 0)
        {
            return new[] { new WalLsnGap(timelineId, fromLsn, toLsn, null, null) };
        }

        List<WalLsnGap> gaps = new();
        long cursorLsn = fromLsn;
        long? expectedSequence = null;

        for (int i = 0; i < segments.Count; i++)
        {
            ArchivedWalSegment seg = segments[i];
            if (seg.EndLsn <= fromLsn)
            {
                continue;
            }
            if (seg.StartLsn >= toLsn)
            {
                break;
            }

            bool hasLsnGap = seg.StartLsn > cursorLsn;
            bool hasSeqGap = expectedSequence.HasValue && seg.SegmentSequence > expectedSequence.Value;
            if (hasLsnGap || hasSeqGap)
            {
                long gapEnd = Math.Max(cursorLsn, Math.Min(seg.StartLsn, toLsn));
                long? missingStart = expectedSequence;
                long? missingEnd = expectedSequence.HasValue && seg.SegmentSequence > expectedSequence.Value
                    ? seg.SegmentSequence - 1
                    : null;
                gaps.Add(new WalLsnGap(timelineId, cursorLsn, gapEnd, missingStart, missingEnd));
            }

            cursorLsn = Math.Max(cursorLsn, Math.Min(seg.EndLsn, toLsn));
            expectedSequence = seg.SegmentSequence + 1;

            if (cursorLsn >= toLsn)
            {
                break;
            }
        }

        if (cursorLsn < toLsn)
        {
            gaps.Add(new WalLsnGap(timelineId, cursorLsn, toLsn, expectedSequence, null));
        }

        return gaps;
    }

    public IReadOnlyList<ArchivedWalSegment> GetContiguousRange(
        int timelineId,
        long fromLsn,
        long toLsn,
        bool requireArchivedOrVerified = true)
    {
        IReadOnlyList<WalLsnGap> gaps = FindGaps(timelineId, fromLsn, toLsn);
        if (gaps.Count > 0)
        {
            WalLsnGap first = gaps[0];
            throw new InvalidOperationException(
                $"WAL archive gap detected on timeline {timelineId} over LSN [{first.GapStartLsn}, {first.GapEndLsn}).");
        }

        if (fromLsn == toLsn || !_segmentsByTimeline.TryGetValue(timelineId, out List<ArchivedWalSegment>? segments))
        {
            return Array.Empty<ArchivedWalSegment>();
        }

        List<ArchivedWalSegment> selected = new();
        for (int i = 0; i < segments.Count; i++)
        {
            ArchivedWalSegment seg = segments[i];
            if (seg.EndLsn <= fromLsn)
            {
                continue;
            }
            if (seg.StartLsn >= toLsn)
            {
                break;
            }

            if (seg.Status == ArchivedSegmentStatus.Corrupted)
            {
                throw new InvalidOperationException(
                    $"WAL segment '{seg.SegmentName}' covering LSN [{seg.StartLsn}, {seg.EndLsn}) is corrupted.");
            }
            if (seg.Status == ArchivedSegmentStatus.Expired)
            {
                throw new InvalidOperationException(
                    $"WAL segment '{seg.SegmentName}' covering LSN [{seg.StartLsn}, {seg.EndLsn}) has expired.");
            }
            if (requireArchivedOrVerified && seg.Status == ArchivedSegmentStatus.PendingArchive)
            {
                throw new InvalidOperationException(
                    $"WAL segment '{seg.SegmentName}' covering LSN [{seg.StartLsn}, {seg.EndLsn}) is not yet archived.");
            }

            selected.Add(seg);
        }

        return selected;
    }

    public ArchiveRetentionHold AddRetentionHold(
        string holdId,
        int timelineId,
        long minRetainedLsn,
        DateTimeOffset createdAtUtc,
        string reason = "")
    {
        if (string.IsNullOrWhiteSpace(holdId))
        {
            throw new ArgumentException("Hold identifier cannot be empty.", nameof(holdId));
        }
        if (timelineId < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(timelineId), "TimelineId must be at least 1.");
        }
        if (minRetainedLsn < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(minRetainedLsn), "Retained LSN cannot be negative.");
        }
        if (_retentionHolds.ContainsKey(holdId))
        {
            throw new InvalidOperationException($"Retention hold '{holdId}' already exists.");
        }

        ArchiveRetentionHold hold = new(holdId, timelineId, minRetainedLsn, createdAtUtc, reason ?? string.Empty);
        _retentionHolds.Add(holdId, hold);
        return hold;
    }

    public bool ReleaseRetentionHold(string holdId)
    {
        if (string.IsNullOrWhiteSpace(holdId))
        {
            return false;
        }

        return _retentionHolds.Remove(holdId);
    }

    public long ComputeRetentionFloorLsn(int timelineId, long requestedFloorLsn)
    {
        if (timelineId < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(timelineId), "TimelineId must be at least 1.");
        }
        if (requestedFloorLsn < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(requestedFloorLsn), "Requested floor LSN cannot be negative.");
        }

        long floor = requestedFloorLsn;
        foreach (ArchiveRetentionHold hold in _retentionHolds.Values)
        {
            if (hold.TimelineId == timelineId && hold.MinRetainedLsn < floor)
            {
                floor = hold.MinRetainedLsn;
            }
        }

        return floor;
    }

    public ArchivePruneResult PruneSegments(
        int timelineId,
        long upToExclusiveLsn,
        DateTimeOffset asOfUtc,
        TimeSpan? minRetentionAge = null,
        int keepLatestSegments = 1)
    {
        if (timelineId < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(timelineId), "TimelineId must be at least 1.");
        }
        if (upToExclusiveLsn < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(upToExclusiveLsn), "Prune LSN boundary cannot be negative.");
        }
        if (minRetentionAge.HasValue && minRetentionAge.Value < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(minRetentionAge), "Minimum retention age cannot be negative.");
        }
        if (keepLatestSegments < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(keepLatestSegments), "Keep latest segments cannot be negative.");
        }

        long effectiveFloor = ComputeRetentionFloorLsn(timelineId, upToExclusiveLsn);
        if (!_segmentsByTimeline.TryGetValue(timelineId, out List<ArchivedWalSegment>? segments) || segments.Count == 0)
        {
            return new ArchivePruneResult(timelineId, effectiveFloor, 0, 0L, 0, Array.Empty<string>());
        }

        int pruneLimitIndex = Math.Max(0, segments.Count - keepLatestSegments);
        List<ArchivedWalSegment> remaining = new(segments.Count);
        List<string> prunedNames = new();
        long reclaimedBytes = 0L;
        int skippedByHold = 0;

        for (int i = 0; i < segments.Count; i++)
        {
            ArchivedWalSegment seg = segments[i];
            bool inProtectedTail = i >= pruneLimitIndex;
            bool ageSatisfied = !minRetentionAge.HasValue || (asOfUtc - seg.CreatedAtUtc) >= minRetentionAge.Value;

            if (!inProtectedTail && seg.EndLsn <= effectiveFloor && ageSatisfied)
            {
                _segmentsByName.Remove(seg.SegmentName);
                prunedNames.Add(seg.SegmentName);
                reclaimedBytes += seg.SizeBytes;
                continue;
            }

            if (!inProtectedTail && ageSatisfied && seg.EndLsn <= upToExclusiveLsn && seg.EndLsn > effectiveFloor)
            {
                skippedByHold += 1;
            }

            remaining.Add(seg);
        }

        if (remaining.Count == 0)
        {
            _segmentsByTimeline.Remove(timelineId);
        }
        else
        {
            _segmentsByTimeline[timelineId] = remaining;
        }

        return new ArchivePruneResult(
            timelineId,
            effectiveFloor,
            prunedNames.Count,
            reclaimedBytes,
            skippedByHold,
            prunedNames);
    }

    public ArchiveInventorySummary GetSummary(int? timelineId = null)
    {
        if (timelineId.HasValue && timelineId.Value < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(timelineId), "TimelineId must be at least 1.");
        }

        IEnumerable<ArchivedWalSegment> source = timelineId.HasValue
            ? GetTimelineSegments(timelineId.Value)
            : _segmentsByName.Values;

        int total = 0;
        int pending = 0;
        int archived = 0;
        int verified = 0;
        int corrupted = 0;
        long totalBytes = 0L;
        long? earliestStart = null;
        long? latestEnd = null;

        foreach (ArchivedWalSegment seg in source)
        {
            total += 1;
            totalBytes += seg.SizeBytes;
            earliestStart = earliestStart.HasValue ? Math.Min(earliestStart.Value, seg.StartLsn) : seg.StartLsn;
            latestEnd = latestEnd.HasValue ? Math.Max(latestEnd.Value, seg.EndLsn) : seg.EndLsn;

            switch (seg.Status)
            {
                case ArchivedSegmentStatus.PendingArchive:
                    pending += 1;
                    break;
                case ArchivedSegmentStatus.Archived:
                    archived += 1;
                    break;
                case ArchivedSegmentStatus.Verified:
                    verified += 1;
                    break;
                case ArchivedSegmentStatus.Corrupted:
                    corrupted += 1;
                    break;
            }
        }

        int holdsCount = timelineId.HasValue
            ? _retentionHolds.Values.Count(h => h.TimelineId == timelineId.Value)
            : _retentionHolds.Count;

        return new ArchiveInventorySummary(
            total,
            pending,
            archived,
            verified,
            corrupted,
            holdsCount,
            totalBytes,
            earliestStart,
            latestEnd);
    }

    private ArchivedWalSegment InsertSegment(
        int timelineId,
        long segmentSequence,
        long startLsn,
        long endLsn,
        long sizeBytes,
        string sha256Hex,
        DateTimeOffset createdAtUtc,
        DateTimeOffset? archivedAtUtc,
        ArchivedSegmentStatus status)
    {
        if (startLsn < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(startLsn), "Start LSN cannot be negative.");
        }
        if (endLsn <= startLsn)
        {
            throw new ArgumentOutOfRangeException(nameof(endLsn), "End LSN must be strictly greater than start LSN.");
        }
        if (sizeBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sizeBytes), "Segment size must be positive.");
        }
        if (!IsValidSha256Hex(sha256Hex))
        {
            throw new ArgumentException("SHA-256 digest must be a 64-character hexadecimal string.", nameof(sha256Hex));
        }

        string segmentName = FormatSegmentName(timelineId, segmentSequence);
        if (_segmentsByName.ContainsKey(segmentName))
        {
            throw new InvalidOperationException($"WAL segment '{segmentName}' is already registered.");
        }

        ArchivedWalSegment segment = new(
            segmentName,
            timelineId,
            segmentSequence,
            startLsn,
            endLsn,
            sizeBytes,
            sha256Hex.ToUpperInvariant(),
            createdAtUtc,
            archivedAtUtc,
            status);

        if (!_segmentsByTimeline.TryGetValue(timelineId, out List<ArchivedWalSegment>? list))
        {
            list = new List<ArchivedWalSegment>();
            _segmentsByTimeline.Add(timelineId, list);
        }

        int insertIdx = FindInsertIndex(list, startLsn);
        if (insertIdx > 0)
        {
            ArchivedWalSegment prev = list[insertIdx - 1];
            if (prev.EndLsn > segment.StartLsn)
            {
                throw new InvalidOperationException(
                    $"WAL segment '{segment.SegmentName}' LSN [{segment.StartLsn}, {segment.EndLsn}) overlaps predecessor '{prev.SegmentName}' [{prev.StartLsn}, {prev.EndLsn}).");
            }
            if (prev.SegmentSequence >= segment.SegmentSequence)
            {
                throw new InvalidOperationException(
                    $"WAL segment sequence {segment.SegmentSequence} must exceed predecessor sequence {prev.SegmentSequence} for LSN {segment.StartLsn}.");
            }
        }
        if (insertIdx < list.Count)
        {
            ArchivedWalSegment next = list[insertIdx];
            if (segment.EndLsn > next.StartLsn)
            {
                throw new InvalidOperationException(
                    $"WAL segment '{segment.SegmentName}' LSN [{segment.StartLsn}, {segment.EndLsn}) overlaps successor '{next.SegmentName}' [{next.StartLsn}, {next.EndLsn}).");
            }
            if (segment.SegmentSequence >= next.SegmentSequence)
            {
                throw new InvalidOperationException(
                    $"WAL segment sequence {segment.SegmentSequence} must precede successor sequence {next.SegmentSequence} for LSN {segment.StartLsn}.");
            }
        }

        list.Insert(insertIdx, segment);
        _segmentsByName.Add(segment.SegmentName, segment);
        return segment;
    }

    private ArchivedWalSegment GetRequiredSegment(string segmentName)
    {
        if (string.IsNullOrWhiteSpace(segmentName))
        {
            throw new ArgumentException("Segment name cannot be empty.", nameof(segmentName));
        }

        if (!_segmentsByName.TryGetValue(segmentName, out ArchivedWalSegment? existing))
        {
            throw new KeyNotFoundException($"WAL segment '{segmentName}' was not found in archive.");
        }

        return existing;
    }

    private void ReplaceSegmentRecord(ArchivedWalSegment updated)
    {
        _segmentsByName[updated.SegmentName] = updated;
        if (_segmentsByTimeline.TryGetValue(updated.TimelineId, out List<ArchivedWalSegment>? list))
        {
            int idx = FindInsertIndex(list, updated.StartLsn);
            if (idx < list.Count && string.Equals(list[idx].SegmentName, updated.SegmentName, StringComparison.OrdinalIgnoreCase))
            {
                list[idx] = updated;
                return;
            }
            for (int i = 0; i < list.Count; i++)
            {
                if (string.Equals(list[i].SegmentName, updated.SegmentName, StringComparison.OrdinalIgnoreCase))
                {
                    list[i] = updated;
                    return;
                }
            }
        }
    }

    private static int FindInsertIndex(List<ArchivedWalSegment> sorted, long startLsn)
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
