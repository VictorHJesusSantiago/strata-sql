using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using Strata.Core.Storage;

namespace Strata.Core.Wal.Replication;

public enum StandbyIngestDisposition : byte
{
    AppliedOrBuffered = 0,
    DuplicateIgnored = 1,
    BufferedOutOfOrder = 2,
    KeepaliveProcessed = 3,
    TimelineSwitched = 4,
    EndOfStreamReceived = 5
}

public sealed record StandbyApplyResult(
    StandbyIngestDisposition Disposition,
    int TimelineId,
    long SequenceNumber,
    long ReceivedLsn,
    long FlushedLsn,
    long AppliedLsn,
    int NewlyAppliedRecords,
    bool IsConsistentForReads);

public sealed record StandbyFeedbackSnapshot(
    string StandbyName,
    int TimelineId,
    long ReceivedLsn,
    long FlushedLsn,
    long AppliedLsn,
    bool IsReplayPaused,
    string? PauseReason,
    bool IsConsistentForReads,
    long ConsistentRecoveryLsn,
    int ActiveTransactionCount,
    int BufferedOutOfOrderFrames);

/// <summary>
/// Standby-side WAL receiver and redo applier coordinator: verifies incoming framed packets,
/// reorders out-of-order sequences within a bounded window, separates receive/flush/apply
/// watermarks, supports hot-standby replay pause/resume, and tracks consistency points.
/// </summary>
public sealed class StandbyApplyCoordinator
{
    private readonly string _standbyName;
    private readonly WalStreamChecksumFraming _framing;
    private readonly int _maxReorderBufferFrames;
    private readonly Dictionary<long, DecodedWalFrame> _reorderBuffer = new();
    private readonly Queue<WalRecord> _pendingFlushQueue = new();
    private readonly Queue<WalRecord> _pendingApplyQueue = new();
    private readonly List<WalRecord> _appliedRecords = new();
    private readonly HashSet<long> _activeTxIds = new();
    private readonly HashSet<long> _committedTxIds = new();
    private readonly HashSet<long> _abortedTxIds = new();

    private int _currentTimelineId;
    private long _nextExpectedSequence;
    private long _receivedLsn;
    private long _flushedLsn;
    private long _appliedLsn;
    private long _minConsistencyLsn;
    private long _consistentRecoveryLsn;
    private bool _isConsistentForReads;
    private bool _isReplayPaused;
    private string? _pauseReason;
    private long _duplicateFramesIgnored;
    private long _outOfOrderFramesBuffered;
    private bool _endOfStreamSeen;

    public StandbyApplyCoordinator(
        string standbyName,
        int initialTimelineId = 1,
        long initialAppliedLsn = 0,
        long nextExpectedSequence = 0,
        long minConsistencyLsn = 0,
        int maxReorderBufferFrames = 64,
        WalStreamChecksumFraming? framing = null)
    {
        if (string.IsNullOrWhiteSpace(standbyName))
        {
            throw new ArgumentException("Standby name cannot be empty or whitespace.", nameof(standbyName));
        }
        if (initialTimelineId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(initialTimelineId), "Initial timeline ID must be positive.");
        }
        if (initialAppliedLsn < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(initialAppliedLsn), "Initial applied LSN cannot be negative.");
        }
        if (nextExpectedSequence < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(nextExpectedSequence), "Next expected sequence cannot be negative.");
        }
        if (minConsistencyLsn < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(minConsistencyLsn), "Minimum consistency LSN cannot be negative.");
        }
        if (maxReorderBufferFrames < 1 || maxReorderBufferFrames > 4096)
        {
            throw new ArgumentOutOfRangeException(nameof(maxReorderBufferFrames), "Reorder buffer capacity must be between 1 and 4096.");
        }

        _standbyName = standbyName.Trim();
        _currentTimelineId = initialTimelineId;
        _receivedLsn = initialAppliedLsn;
        _flushedLsn = initialAppliedLsn;
        _appliedLsn = initialAppliedLsn;
        _nextExpectedSequence = nextExpectedSequence;
        _minConsistencyLsn = minConsistencyLsn;
        _maxReorderBufferFrames = maxReorderBufferFrames;
        _framing = framing ?? new WalStreamChecksumFraming();
        _isConsistentForReads = minConsistencyLsn > 0 && initialAppliedLsn >= minConsistencyLsn;
        _consistentRecoveryLsn = _isConsistentForReads ? initialAppliedLsn : 0L;
    }

    public string StandbyName => _standbyName;
    public int CurrentTimelineId => _currentTimelineId;
    public long NextExpectedSequence => _nextExpectedSequence;
    public long ReceivedLsn => _receivedLsn;
    public long FlushedLsn => _flushedLsn;
    public long AppliedLsn => _appliedLsn;
    public bool IsConsistentForReads => _isConsistentForReads;
    public long ConsistentRecoveryLsn => _consistentRecoveryLsn;
    public bool IsReplayPaused => _isReplayPaused;
    public string? PauseReason => _pauseReason;
    public long DuplicateFramesIgnored => _duplicateFramesIgnored;
    public long OutOfOrderFramesBuffered => _outOfOrderFramesBuffered;
    public bool EndOfStreamSeen => _endOfStreamSeen;
    public int PendingFlushCount => _pendingFlushQueue.Count;
    public int PendingApplyCount => _pendingApplyQueue.Count;
    public int BufferedOutOfOrderCount => _reorderBuffer.Count;

    public StandbyApplyResult IngestWireFrame(
        ReadOnlySpan<byte> wireFrame,
        bool autoFlush = true,
        bool autoApply = true,
        Action<WalRecord>? applyHandler = null)
    {
        DecodedWalFrame decoded = _framing.DecodeSingleFrameOrThrow(wireFrame);
        return ProcessDecodedFrame(decoded, autoFlush, autoApply, applyHandler);
    }

    public IReadOnlyList<StandbyApplyResult> IngestStreamChunk(
        ReadOnlySpan<byte> chunk,
        bool autoFlush = true,
        bool autoApply = true,
        Action<WalRecord>? applyHandler = null)
    {
        _framing.AppendIncomingChunk(chunk);
        List<StandbyApplyResult> results = new();
        while (true)
        {
            WalFrameReadStatus status = _framing.TryReadNextFrame(out DecodedWalFrame? frame, out string? errorMessage);
            if (status == WalFrameReadStatus.NeedMoreData)
            {
                break;
            }
            if (status != WalFrameReadStatus.Ok)
            {
                throw new StrataStorageException(
                    "ST7431",
                    errorMessage ?? $"Standby '{_standbyName}' rejected corrupted WAL stream frame ({status}).");
            }

            results.Add(ProcessDecodedFrame(frame!, autoFlush, autoApply, applyHandler));
        }

        return results;
    }

    public int FlushPendingToDisk()
    {
        int flushed = 0;
        while (_pendingFlushQueue.Count > 0)
        {
            WalRecord rec = _pendingFlushQueue.Dequeue();
            _pendingApplyQueue.Enqueue(rec);
            if (rec.Lsn > _flushedLsn)
            {
                _flushedLsn = rec.Lsn;
            }
            flushed++;
        }
        return flushed;
    }

    public int ReplayPending(int maxRecords = int.MaxValue, Action<WalRecord>? applyHandler = null)
    {
        if (maxRecords <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxRecords), "Max records to replay must be positive.");
        }
        if (_isReplayPaused)
        {
            return 0;
        }

        int applied = 0;
        while (applied < maxRecords && _pendingApplyQueue.Count > 0)
        {
            WalRecord rec = _pendingApplyQueue.Dequeue();
            if (rec.Lsn <= _appliedLsn)
            {
                continue;
            }

            ApplySingleRecord(rec, applyHandler);
            applied++;
        }

        return applied;
    }

    public void PauseReplay(string reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new ArgumentException("Pause reason must be specified.", nameof(reason));
        }

        _isReplayPaused = true;
        _pauseReason = reason.Trim();
    }

    public void ResumeReplay()
    {
        _isReplayPaused = false;
        _pauseReason = null;
    }

    public StandbyFeedbackSnapshot GetFeedbackSnapshot()
    {
        return new StandbyFeedbackSnapshot(
            _standbyName,
            _currentTimelineId,
            _receivedLsn,
            _flushedLsn,
            _appliedLsn,
            _isReplayPaused,
            _pauseReason,
            _isConsistentForReads,
            _consistentRecoveryLsn,
            _activeTxIds.Count,
            _reorderBuffer.Count);
    }

    public IReadOnlyList<WalRecord> GetAppliedRecords() => _appliedRecords.ToArray();
    public IReadOnlySet<long> GetActiveTransactions() => new HashSet<long>(_activeTxIds);
    public IReadOnlySet<long> GetCommittedTransactions() => new HashSet<long>(_committedTxIds);
    public IReadOnlySet<long> GetAbortedTransactions() => new HashSet<long>(_abortedTxIds);

    private StandbyApplyResult ProcessDecodedFrame(
        DecodedWalFrame frame,
        bool autoFlush,
        bool autoApply,
        Action<WalRecord>? applyHandler)
    {
        WalFrameHeader header = frame.Header;
        if (header.Kind != WalFrameKind.TimelineSwitch && header.TimelineId != _currentTimelineId)
        {
            throw new StrataStorageException(
                "ST7433",
                $"Standby '{_standbyName}' timeline mismatch: expected {_currentTimelineId}, got {header.TimelineId}.");
        }

        if (header.SequenceNumber < _nextExpectedSequence)
        {
            _duplicateFramesIgnored++;
            return new StandbyApplyResult(
                StandbyIngestDisposition.DuplicateIgnored,
                _currentTimelineId,
                header.SequenceNumber,
                _receivedLsn,
                _flushedLsn,
                _appliedLsn,
                0,
                _isConsistentForReads);
        }

        if (header.SequenceNumber > _nextExpectedSequence)
        {
            if (_reorderBuffer.ContainsKey(header.SequenceNumber))
            {
                _duplicateFramesIgnored++;
                return new StandbyApplyResult(
                    StandbyIngestDisposition.DuplicateIgnored,
                    _currentTimelineId,
                    header.SequenceNumber,
                    _receivedLsn,
                    _flushedLsn,
                    _appliedLsn,
                    0,
                    _isConsistentForReads);
            }

            if (_reorderBuffer.Count >= _maxReorderBufferFrames)
            {
                throw new StrataStorageException(
                    "ST7432",
                    $"Standby '{_standbyName}' reorder buffer overflow ({_maxReorderBufferFrames} frames) waiting for sequence {_nextExpectedSequence}.");
            }

            _reorderBuffer.Add(header.SequenceNumber, frame);
            _outOfOrderFramesBuffered++;
            return new StandbyApplyResult(
                StandbyIngestDisposition.BufferedOutOfOrder,
                _currentTimelineId,
                header.SequenceNumber,
                _receivedLsn,
                _flushedLsn,
                _appliedLsn,
                0,
                _isConsistentForReads);
        }

        StandbyIngestDisposition lastDisposition = ApplyOrderedFrame(frame);
        _nextExpectedSequence++;

        while (_reorderBuffer.Remove(_nextExpectedSequence, out DecodedWalFrame? queuedFrame))
        {
            lastDisposition = ApplyOrderedFrame(queuedFrame);
            _nextExpectedSequence++;
        }

        if (autoFlush)
        {
            FlushPendingToDisk();
        }

        int newlyApplied = 0;
        if (autoApply && autoFlush)
        {
            newlyApplied = ReplayPending(int.MaxValue, applyHandler);
        }

        return new StandbyApplyResult(
            lastDisposition,
            _currentTimelineId,
            header.SequenceNumber,
            _receivedLsn,
            _flushedLsn,
            _appliedLsn,
            newlyApplied,
            _isConsistentForReads);
    }

    private StandbyIngestDisposition ApplyOrderedFrame(DecodedWalFrame frame)
    {
        WalFrameHeader header = frame.Header;
        switch (header.Kind)
        {
            case WalFrameKind.Keepalive:
                return StandbyIngestDisposition.KeepaliveProcessed;

            case WalFrameKind.EndOfStream:
                _endOfStreamSeen = true;
                return StandbyIngestDisposition.EndOfStreamReceived;

            case WalFrameKind.TimelineSwitch:
                ValidateAndApplyTimelineSwitch(frame);
                return StandbyIngestDisposition.TimelineSwitched;

            case WalFrameKind.CheckpointMarker:
                if (header.EndLsn > _receivedLsn)
                {
                    _receivedLsn = header.EndLsn;
                }
                return StandbyIngestDisposition.AppliedOrBuffered;

            case WalFrameKind.DataBatch:
                foreach (WalRecord rec in frame.Records)
                {
                    if (rec.Lsn <= _receivedLsn)
                    {
                        continue;
                    }
                    _pendingFlushQueue.Enqueue(rec);
                    _receivedLsn = rec.Lsn;
                }
                return StandbyIngestDisposition.AppliedOrBuffered;

            default:
                throw new StrataStorageException("ST7434", $"Unsupported WAL frame kind {header.Kind}.");
        }
    }

    private void ValidateAndApplyTimelineSwitch(DecodedWalFrame frame)
    {
        if (frame.Payload.Length < 12)
        {
            throw new StrataStorageException("ST7433", "Corrupted timeline-switch payload on standby.");
        }

        int previousTimeline = BinaryPrimitives.ReadInt32LittleEndian(frame.Payload.AsSpan(0, 4));
        long switchLsn = BinaryPrimitives.ReadInt64LittleEndian(frame.Payload.AsSpan(4, 8));
        if (previousTimeline != _currentTimelineId || frame.Header.TimelineId <= _currentTimelineId)
        {
            throw new StrataStorageException(
                "ST7433",
                $"Timeline divergence on standby '{_standbyName}': expected prev={_currentTimelineId}->{frame.Header.TimelineId}, got prev={previousTimeline}.");
        }
        if (switchLsn < _appliedLsn)
        {
            throw new StrataStorageException(
                "ST7433",
                $"Timeline switch LSN {switchLsn} precedes standby applied LSN {_appliedLsn}.");
        }

        _currentTimelineId = frame.Header.TimelineId;
    }

    private void ApplySingleRecord(WalRecord rec, Action<WalRecord>? applyHandler)
    {
        if (rec.Lsn <= _appliedLsn)
        {
            throw new StrataStorageException(
                "ST7434",
                $"Non-monotonic apply LSN {rec.Lsn} <= {_appliedLsn} on standby '{_standbyName}'.");
        }

        switch (rec.Type)
        {
            case WalRecordType.Begin:
                if (rec.TransactionId > 0)
                {
                    _activeTxIds.Add(rec.TransactionId);
                }
                break;

            case WalRecordType.Commit:
                if (rec.TransactionId > 0)
                {
                    _activeTxIds.Remove(rec.TransactionId);
                    _committedTxIds.Add(rec.TransactionId);
                }
                break;

            case WalRecordType.Abort:
                if (rec.TransactionId > 0)
                {
                    _activeTxIds.Remove(rec.TransactionId);
                    _abortedTxIds.Add(rec.TransactionId);
                }
                break;
        }

        applyHandler?.Invoke(rec);
        _appliedRecords.Add(rec);
        _appliedLsn = rec.Lsn;

        if (!_isConsistentForReads)
        {
            bool reachedMinLsn = _minConsistencyLsn > 0 && _appliedLsn >= _minConsistencyLsn;
            bool reachedCleanBoundary = _minConsistencyLsn == 0
                && _activeTxIds.Count == 0
                && (rec.Type == WalRecordType.Checkpoint
                    || rec.Type == WalRecordType.Commit
                    || rec.Type == WalRecordType.Abort);

            if (reachedMinLsn || reachedCleanBoundary)
            {
                _isConsistentForReads = true;
                _consistentRecoveryLsn = _appliedLsn;
            }
        }
    }
}
