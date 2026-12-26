using System;
using System.Collections.Generic;

namespace Strata.Core.Wal.Pitr;

public enum WalRotationReason : byte
{
    None = 0,
    CapacityReached = 1,
    RecordLimitReached = 2,
    ArchiveTimeoutElapsed = 3,
    ManualSwitch = 4,
    TimelineSwitch = 5
}

public sealed record WalRotationPolicy
{
    public WalRotationPolicy(
        long segmentCapacityBytes = 16L * 1024L * 1024L,
        int? maxRecordsPerSegment = null,
        TimeSpan? maxSegmentAge = null,
        int recyclePoolMaxSegments = 8,
        int recordHeaderOverheadBytes = 24)
    {
        if (segmentCapacityBytes < 512)
        {
            throw new ArgumentOutOfRangeException(
                nameof(segmentCapacityBytes),
                "Segment capacity must be at least 512 bytes.");
        }
        if (maxRecordsPerSegment is < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxRecordsPerSegment),
                "Max records per segment must be at least 1.");
        }
        if (maxSegmentAge.HasValue && maxSegmentAge.Value <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxSegmentAge),
                "Max segment age must be positive when specified.");
        }
        if (recyclePoolMaxSegments < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(recyclePoolMaxSegments),
                "Recycle pool capacity cannot be negative.");
        }
        if (recordHeaderOverheadBytes < 0 || recordHeaderOverheadBytes >= segmentCapacityBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(recordHeaderOverheadBytes),
                "Record header overhead must be in [0, segmentCapacityBytes).");
        }

        SegmentCapacityBytes = segmentCapacityBytes;
        MaxRecordsPerSegment = maxRecordsPerSegment;
        MaxSegmentAge = maxSegmentAge;
        RecyclePoolMaxSegments = recyclePoolMaxSegments;
        RecordHeaderOverheadBytes = recordHeaderOverheadBytes;
    }

    public long SegmentCapacityBytes { get; }
    public int? MaxRecordsPerSegment { get; }
    public TimeSpan? MaxSegmentAge { get; }
    public int RecyclePoolMaxSegments { get; }
    public int RecordHeaderOverheadBytes { get; }
}

public sealed record SealedWalSegmentInfo(
    string SegmentName,
    int TimelineId,
    long SegmentSequence,
    long StartLsn,
    long EndLsn,
    long BytesWritten,
    long WastedTailBytes,
    int RecordCount,
    DateTimeOffset OpenedAtUtc,
    DateTimeOffset SealedAtUtc,
    WalRotationReason Reason,
    bool FromRecyclePool);

public sealed record ActiveWalSegmentState(
    string SegmentName,
    int TimelineId,
    long SegmentSequence,
    long StartLsn,
    long NextExpectedMinLsn,
    long BytesWritten,
    long RemainingBytes,
    int RecordCount,
    DateTimeOffset OpenedAtUtc,
    DateTimeOffset LastWriteAtUtc,
    bool FromRecyclePool);

public sealed record WalAppendResult(
    bool RotatedBeforeAppend,
    WalRotationReason RotationReason,
    SealedWalSegmentInfo? SealedSegment,
    string ActiveSegmentName,
    int TimelineId,
    long SegmentSequence,
    long RecordLsn,
    long SegmentByteOffset,
    int RecordBytesConsumed);

public sealed record WalRotatorTelemetry(
    long TotalRecordsAppended,
    long TotalPayloadBytesWritten,
    long TotalRotations,
    long CapacityRotations,
    long RecordLimitRotations,
    long TimeoutRotations,
    long ManualRotations,
    long TimelineSwitches,
    long RecycledAllocations,
    long FreshAllocations,
    long DiscardedRecycleOffers,
    long WastedTailBytesTotal,
    int CurrentRecyclePoolCount);

/// <summary>
/// Manages active WAL segment borders, capacity/record-count/timeout rotation policies,
/// pre-allocated segment recycling, timeline switches, and ready-to-archive sealing.
/// </summary>
public sealed class WalSegmentRotator
{
    private readonly WalRotationPolicy _policy;
    private readonly Queue<long> _recyclePool = new();
    private readonly HashSet<long> _recyclePoolSet = new();
    private readonly List<SealedWalSegmentInfo> _readyForArchive = new();

    private int _timelineId;
    private long _currentSegmentSequence;
    private long _segmentStartLsn;
    private long _lastRecordLsn;
    private bool _hasAnyRecordEver;
    private long _bytesWritten;
    private int _recordCount;
    private DateTimeOffset _openedAtUtc;
    private DateTimeOffset _lastWriteAtUtc;
    private bool _activeFromRecyclePool;

    private long _totalRecordsAppended;
    private long _totalPayloadBytesWritten;
    private long _totalRotations;
    private long _capacityRotations;
    private long _recordLimitRotations;
    private long _timeoutRotations;
    private long _manualRotations;
    private long _timelineSwitches;
    private long _recycledAllocations;
    private long _freshAllocations = 1;
    private long _discardedRecycleOffers;
    private long _wastedTailBytesTotal;

    public WalSegmentRotator(
        WalRotationPolicy? policy = null,
        int initialTimelineId = 1,
        long initialSegmentSequence = 0,
        long initialStartLsn = 1,
        DateTimeOffset? openedAtUtc = null)
    {
        if (initialTimelineId < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(initialTimelineId), "TimelineId must be at least 1.");
        }
        if (initialSegmentSequence < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(initialSegmentSequence), "Segment sequence cannot be negative.");
        }
        if (initialStartLsn < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(initialStartLsn), "Initial start LSN cannot be negative.");
        }

        _policy = policy ?? new WalRotationPolicy();
        _timelineId = initialTimelineId;
        _currentSegmentSequence = initialSegmentSequence;
        _segmentStartLsn = initialStartLsn;
        _lastRecordLsn = initialStartLsn;
        _openedAtUtc = openedAtUtc ?? DateTimeOffset.UnixEpoch;
        _lastWriteAtUtc = _openedAtUtc;
    }

    public WalRotationPolicy Policy => _policy;
    public int PendingArchiveCount => _readyForArchive.Count;

    public ActiveWalSegmentState GetActiveState()
    {
        long nextMinLsn = _hasAnyRecordEver ? Math.Max(_lastRecordLsn + 1, _segmentStartLsn) : _segmentStartLsn;
        long remaining = Math.Max(0L, _policy.SegmentCapacityBytes - _bytesWritten);
        return new ActiveWalSegmentState(
            WalArchiveSegmentManager.FormatSegmentName(_timelineId, _currentSegmentSequence),
            _timelineId,
            _currentSegmentSequence,
            _segmentStartLsn,
            nextMinLsn,
            _bytesWritten,
            remaining,
            _recordCount,
            _openedAtUtc,
            _lastWriteAtUtc,
            _activeFromRecyclePool);
    }

    public double GetActiveUtilizationRatio()
    {
        return (double)_bytesWritten / _policy.SegmentCapacityBytes;
    }

    public WalRotationReason PreviewRotationTrigger(int incomingPayloadBytes, DateTimeOffset timestampUtc)
    {
        int recordFrameBytes = ValidateRecordBytes(incomingPayloadBytes);
        if (_recordCount == 0)
        {
            return WalRotationReason.None;
        }

        if (_bytesWritten + recordFrameBytes > _policy.SegmentCapacityBytes)
        {
            return WalRotationReason.CapacityReached;
        }

        if (_policy.MaxRecordsPerSegment.HasValue && _recordCount >= _policy.MaxRecordsPerSegment.Value)
        {
            return WalRotationReason.RecordLimitReached;
        }

        if (_policy.MaxSegmentAge.HasValue && (timestampUtc - _openedAtUtc) >= _policy.MaxSegmentAge.Value)
        {
            return WalRotationReason.ArchiveTimeoutElapsed;
        }

        return WalRotationReason.None;
    }

    public WalAppendResult AppendRecord(long recordLsn, int payloadBytes, DateTimeOffset timestampUtc)
    {
        int recordFrameBytes = ValidateRecordBytes(payloadBytes);
        if (recordLsn < _segmentStartLsn)
        {
            throw new InvalidOperationException(
                $"WAL record LSN {recordLsn} cannot be less than active segment start LSN {_segmentStartLsn}.");
        }
        if (_hasAnyRecordEver && recordLsn <= _lastRecordLsn)
        {
            throw new InvalidOperationException(
                $"WAL record LSN {recordLsn} must be strictly greater than last written LSN {_lastRecordLsn}.");
        }

        if (timestampUtc < _lastWriteAtUtc)
        {
            throw new ArgumentOutOfRangeException(
                nameof(timestampUtc),
                $"Record timestamp {timestampUtc:O} cannot precede last write timestamp {_lastWriteAtUtc:O}.");
        }

        WalRotationReason reason = PreviewRotationTrigger(payloadBytes, timestampUtc);
        SealedWalSegmentInfo? sealedSegment = null;
        if (reason != WalRotationReason.None)
        {
            sealedSegment = RotateActiveSegment(reason, recordLsn, timestampUtc);
        }
        else if (_recordCount == 0 && !_hasAnyRecordEver && recordLsn > _segmentStartLsn)
        {
            _segmentStartLsn = recordLsn;
        }

        long writeOffset = _bytesWritten;
        _bytesWritten += recordFrameBytes;
        _recordCount += 1;
        _lastRecordLsn = recordLsn;
        _hasAnyRecordEver = true;
        _lastWriteAtUtc = timestampUtc;

        _totalRecordsAppended += 1;
        _totalPayloadBytesWritten += payloadBytes;

        return new WalAppendResult(
            sealedSegment is not null,
            reason,
            sealedSegment,
            WalArchiveSegmentManager.FormatSegmentName(_timelineId, _currentSegmentSequence),
            _timelineId,
            _currentSegmentSequence,
            recordLsn,
            writeOffset,
            recordFrameBytes);
    }

    public SealedWalSegmentInfo? RotateIfTimedOut(DateTimeOffset currentUtc)
    {
        if (currentUtc < _openedAtUtc)
        {
            throw new ArgumentOutOfRangeException(
                nameof(currentUtc),
                "Evaluation timestamp cannot precede segment open timestamp.");
        }

        if (_recordCount == 0 || !_policy.MaxSegmentAge.HasValue)
        {
            return null;
        }

        if ((currentUtc - _openedAtUtc) < _policy.MaxSegmentAge.Value)
        {
            return null;
        }

        long nextStart = _lastRecordLsn + 1;
        return RotateActiveSegment(WalRotationReason.ArchiveTimeoutElapsed, nextStart, currentUtc);
    }

    public SealedWalSegmentInfo? ForceRotate(
        DateTimeOffset timestampUtc,
        bool allowEmptySegment = false,
        WalRotationReason reason = WalRotationReason.ManualSwitch)
    {
        if (reason is WalRotationReason.None or WalRotationReason.TimelineSwitch)
        {
            throw new ArgumentOutOfRangeException(
                nameof(reason),
                "ForceRotate cannot use None or TimelineSwitch; use SwitchTimeline for timeline changes.");
        }
        if (timestampUtc < _lastWriteAtUtc)
        {
            throw new ArgumentOutOfRangeException(
                nameof(timestampUtc),
                "Rotation timestamp cannot precede last write timestamp.");
        }
        if (_recordCount == 0 && !allowEmptySegment)
        {
            return null;
        }

        long nextStart = _hasAnyRecordEver ? Math.Max(_lastRecordLsn + 1, _segmentStartLsn) : _segmentStartLsn;
        return RotateActiveSegment(reason, nextStart, timestampUtc);
    }

    public SealedWalSegmentInfo? SwitchTimeline(
        int newTimelineId,
        long branchStartLsn,
        DateTimeOffset timestampUtc)
    {
        if (newTimelineId <= _timelineId)
        {
            throw new ArgumentOutOfRangeException(
                nameof(newTimelineId),
                $"New timeline {newTimelineId} must be greater than current timeline {_timelineId}.");
        }

        long minBranchLsn = _hasAnyRecordEver ? Math.Max(_lastRecordLsn + 1, _segmentStartLsn) : _segmentStartLsn;
        if (branchStartLsn < minBranchLsn)
        {
            throw new ArgumentOutOfRangeException(
                nameof(branchStartLsn),
                $"Branch start LSN {branchStartLsn} cannot precede next valid LSN {minBranchLsn}.");
        }
        if (timestampUtc < _lastWriteAtUtc)
        {
            throw new ArgumentOutOfRangeException(
                nameof(timestampUtc),
                "Timeline switch timestamp cannot precede last write timestamp.");
        }

        SealedWalSegmentInfo? sealedSegment = null;
        if (_recordCount > 0)
        {
            sealedSegment = SealCurrentSegment(WalRotationReason.TimelineSwitch, branchStartLsn, timestampUtc);
            _currentSegmentSequence += 1;
            _timelineSwitches += 1;
            _totalRotations += 1;
            AcquireNewSegmentBacking();
        }
        else
        {
            _timelineSwitches += 1;
        }

        _timelineId = newTimelineId;
        _segmentStartLsn = branchStartLsn;
        _bytesWritten = 0;
        _recordCount = 0;
        _openedAtUtc = timestampUtc;
        _lastWriteAtUtc = timestampUtc;

        return sealedSegment;
    }

    public bool OfferSegmentForRecycle(long obsoleteSegmentSequence)
    {
        if (obsoleteSegmentSequence < 0 || obsoleteSegmentSequence >= _currentSegmentSequence)
        {
            throw new ArgumentOutOfRangeException(
                nameof(obsoleteSegmentSequence),
                "Only strictly older completed segment sequences can be recycled.");
        }

        if (_recyclePoolSet.Contains(obsoleteSegmentSequence))
        {
            return false;
        }

        if (_recyclePool.Count >= _policy.RecyclePoolMaxSegments)
        {
            _discardedRecycleOffers += 1;
            return false;
        }

        _recyclePool.Enqueue(obsoleteSegmentSequence);
        _recyclePoolSet.Add(obsoleteSegmentSequence);
        return true;
    }

    public IReadOnlyList<SealedWalSegmentInfo> DrainReadyForArchive()
    {
        if (_readyForArchive.Count == 0)
        {
            return Array.Empty<SealedWalSegmentInfo>();
        }

        SealedWalSegmentInfo[] drained = _readyForArchive.ToArray();
        _readyForArchive.Clear();
        return drained;
    }

    public WalRotatorTelemetry GetTelemetry()
    {
        return new WalRotatorTelemetry(
            _totalRecordsAppended,
            _totalPayloadBytesWritten,
            _totalRotations,
            _capacityRotations,
            _recordLimitRotations,
            _timeoutRotations,
            _manualRotations,
            _timelineSwitches,
            _recycledAllocations,
            _freshAllocations,
            _discardedRecycleOffers,
            _wastedTailBytesTotal,
            _recyclePool.Count);
    }

    private int ValidateRecordBytes(int payloadBytes)
    {
        if (payloadBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(payloadBytes), "Payload bytes must be positive.");
        }

        long totalBytes = (long)payloadBytes + _policy.RecordHeaderOverheadBytes;
        if (totalBytes > _policy.SegmentCapacityBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(payloadBytes),
                $"Record frame size ({totalBytes} bytes) exceeds segment capacity ({_policy.SegmentCapacityBytes} bytes).");
        }

        return (int)totalBytes;
    }

    private SealedWalSegmentInfo RotateActiveSegment(
        WalRotationReason reason,
        long nextStartLsn,
        DateTimeOffset timestampUtc)
    {
        SealedWalSegmentInfo sealedSegment = SealCurrentSegment(reason, nextStartLsn, timestampUtc);

        _totalRotations += 1;
        switch (reason)
        {
            case WalRotationReason.CapacityReached:
                _capacityRotations += 1;
                break;
            case WalRotationReason.RecordLimitReached:
                _recordLimitRotations += 1;
                break;
            case WalRotationReason.ArchiveTimeoutElapsed:
                _timeoutRotations += 1;
                break;
            case WalRotationReason.ManualSwitch:
                _manualRotations += 1;
                break;
        }

        _currentSegmentSequence += 1;
        _segmentStartLsn = nextStartLsn;
        _bytesWritten = 0;
        _recordCount = 0;
        _openedAtUtc = timestampUtc;
        _lastWriteAtUtc = timestampUtc;
        AcquireNewSegmentBacking();

        return sealedSegment;
    }

    private SealedWalSegmentInfo SealCurrentSegment(
        WalRotationReason reason,
        long nextStartLsn,
        DateTimeOffset timestampUtc)
    {
        long endLsn = _recordCount == 0
            ? _segmentStartLsn
            : Math.Max(_lastRecordLsn + 1, nextStartLsn);
        long wasted = Math.Max(0L, _policy.SegmentCapacityBytes - _bytesWritten);
        _wastedTailBytesTotal += wasted;

        SealedWalSegmentInfo sealedInfo = new(
            WalArchiveSegmentManager.FormatSegmentName(_timelineId, _currentSegmentSequence),
            _timelineId,
            _currentSegmentSequence,
            _segmentStartLsn,
            endLsn,
            _bytesWritten,
            wasted,
            _recordCount,
            _openedAtUtc,
            timestampUtc,
            reason,
            _activeFromRecyclePool);

        _readyForArchive.Add(sealedInfo);
        return sealedInfo;
    }

    private void AcquireNewSegmentBacking()
    {
        if (_recyclePool.Count > 0)
        {
            long recycledSeq = _recyclePool.Dequeue();
            _recyclePoolSet.Remove(recycledSeq);
            _activeFromRecyclePool = true;
            _recycledAllocations += 1;
            return;
        }

        _activeFromRecyclePool = false;
        _freshAllocations += 1;
    }
}
