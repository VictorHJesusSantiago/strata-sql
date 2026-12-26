using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using Strata.Core.Storage;

namespace Strata.Core.Wal.Replication;

public enum SynchronousCommitMode : byte
{
    AsyncLocal = 0,
    RemoteWrite = 1,
    RemoteFlush = 2,
    RemoteApply = 3,
    QuorumAny = 4
}

public sealed record TimelineTransition(
    int TimelineId,
    int PreviousTimelineId,
    long SwitchLsn,
    long RecordedAtTick);

public sealed record StandbyReplicationCursor(
    string SlotName,
    int TimelineId,
    long NextSendSequence,
    long SentThroughLsn,
    long ReceivedLsn,
    long FlushedLsn,
    long AppliedLsn,
    long LastFeedbackTick,
    long PacketsShipped,
    long BytesShipped);

public sealed record ShippedWalPacket(
    string SlotName,
    WalFrameKind FrameKind,
    int TimelineId,
    long SequenceNumber,
    long FromLsn,
    long ThroughLsn,
    int RecordCount,
    byte[] WireFrame,
    bool CaughtUp);

public sealed record SynchronousCommitStatus(
    long CommitLsn,
    SynchronousCommitMode Mode,
    bool IsSatisfied,
    int RequiredConfirmations,
    int CurrentConfirmations,
    IReadOnlyList<string> ConfirmedStandbys);

/// <summary>
/// Primary-side WAL log-shipping publisher that retains a bounded LSN window,
/// emits checksum-framed WAL batches per replication slot, tracks timeline switches,
/// evaluates synchronous commit quorums, and prunes segments below slot horizons.
/// </summary>
public sealed class WalReplicationPublisher
{
    private sealed class StandbyCursorState
    {
        public StandbyCursorState(string slotName, int timelineId, long baseSentLsn, long initialTick)
        {
            SlotName = slotName;
            TimelineId = timelineId;
            SentThroughLsn = baseSentLsn;
            ReceivedLsn = baseSentLsn;
            FlushedLsn = baseSentLsn;
            AppliedLsn = baseSentLsn;
            LastFeedbackTick = initialTick;
        }

        public string SlotName { get; }
        public int TimelineId { get; set; }
        public long NextSendSequence { get; set; }
        public long SentThroughLsn { get; set; }
        public long ReceivedLsn { get; set; }
        public long FlushedLsn { get; set; }
        public long AppliedLsn { get; set; }
        public long LastFeedbackTick { get; set; }
        public long PacketsShipped { get; set; }
        public long BytesShipped { get; set; }

        public StandbyReplicationCursor ToSnapshot() => new(
            SlotName,
            TimelineId,
            NextSendSequence,
            SentThroughLsn,
            ReceivedLsn,
            FlushedLsn,
            AppliedLsn,
            LastFeedbackTick,
            PacketsShipped,
            BytesShipped);
    }

    private readonly ReplicationSlotTracker _slotTracker;
    private readonly WalStreamChecksumFraming _framing;
    private readonly List<WalRecord> _publishedWindow = new();
    private readonly List<TimelineTransition> _timelineHistory = new();
    private readonly Dictionary<string, StandbyCursorState> _cursors = new(StringComparer.Ordinal);
    private int _currentTimelineId;
    private long _oldestRetainedLsn;
    private long _lastPublishedLsn;
    private long _totalRecordsPublished;
    private long _totalRecordsPruned;

    public WalReplicationPublisher(
        ReplicationSlotTracker? slotTracker = null,
        WalStreamChecksumFraming? framing = null,
        int initialTimelineId = 1)
    {
        if (initialTimelineId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(initialTimelineId), "Initial timeline ID must be positive.");
        }

        _slotTracker = slotTracker ?? new ReplicationSlotTracker();
        _framing = framing ?? new WalStreamChecksumFraming();
        _currentTimelineId = initialTimelineId;
        _timelineHistory.Add(new TimelineTransition(initialTimelineId, 0, 0L, 0L));
    }

    public ReplicationSlotTracker SlotTracker => _slotTracker;
    public WalStreamChecksumFraming Framing => _framing;
    public int CurrentTimelineId => _currentTimelineId;
    public long OldestRetainedLsn => _oldestRetainedLsn;
    public long LastPublishedLsn => _lastPublishedLsn;
    public int RetainedRecordCount => _publishedWindow.Count;
    public long TotalRecordsPublished => _totalRecordsPublished;
    public long TotalRecordsPruned => _totalRecordsPruned;

    public void PublishRecord(WalRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (record.Lsn <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(record), "WAL record LSN must be positive.");
        }
        if (record.Lsn <= _lastPublishedLsn)
        {
            throw new StrataStorageException(
                "ST7421",
                $"Cannot publish out-of-order or duplicate WAL LSN {record.Lsn} (last published {_lastPublishedLsn}).");
        }

        _publishedWindow.Add(record);
        if (_oldestRetainedLsn == 0)
        {
            _oldestRetainedLsn = record.Lsn;
        }
        _lastPublishedLsn = record.Lsn;
        _totalRecordsPublished++;
    }

    public int PublishBatch(IEnumerable<WalRecord> records)
    {
        ArgumentNullException.ThrowIfNull(records);

        List<WalRecord> validated = new();
        long expectedFloor = _lastPublishedLsn;
        foreach (WalRecord record in records)
        {
            if (record is null)
            {
                throw new ArgumentException("Batch cannot contain null WAL records.", nameof(records));
            }
            if (record.Lsn <= 0 || record.Lsn <= expectedFloor)
            {
                throw new StrataStorageException(
                    "ST7421",
                    $"Invalid WAL batch LSN sequence: {record.Lsn} must exceed {expectedFloor}.");
            }
            expectedFloor = record.Lsn;
            validated.Add(record);
        }

        if (validated.Count == 0)
        {
            return 0;
        }

        foreach (WalRecord record in validated)
        {
            _publishedWindow.Add(record);
            if (_oldestRetainedLsn == 0)
            {
                _oldestRetainedLsn = record.Lsn;
            }
            _lastPublishedLsn = record.Lsn;
            _totalRecordsPublished++;
        }

        return validated.Count;
    }

    public int PublishFromWal(WriteAheadLog wal)
    {
        ArgumentNullException.ThrowIfNull(wal);
        IReadOnlyList<WalRecord> allRecords = wal.ReadAllRecords();
        List<WalRecord> delta = new();
        foreach (WalRecord record in allRecords)
        {
            if (record.Lsn > _lastPublishedLsn)
            {
                delta.Add(record);
            }
        }
        return PublishBatch(delta);
    }

    public TimelineTransition SwitchTimeline(int newTimelineId, long currentTick = 0)
    {
        if (currentTick < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(currentTick), "Current tick cannot be negative.");
        }
        if (newTimelineId <= _currentTimelineId)
        {
            throw new StrataStorageException(
                "ST7422",
                $"New timeline {newTimelineId} must be greater than current timeline {_currentTimelineId}.");
        }

        TimelineTransition transition = new(newTimelineId, _currentTimelineId, _lastPublishedLsn, currentTick);
        _timelineHistory.Add(transition);
        _currentTimelineId = newTimelineId;
        return transition;
    }

    public ReplicationSlotSnapshot RegisterStandby(
        string slotName,
        long startFromLsn = 1,
        ReplicationSlotType slotType = ReplicationSlotType.Physical,
        long currentTick = 0)
    {
        if (startFromLsn <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(startFromLsn), "Start LSN must be positive.");
        }
        if (currentTick < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(currentTick), "Current tick cannot be negative.");
        }
        if (_oldestRetainedLsn > 0 && startFromLsn < _oldestRetainedLsn && startFromLsn <= _lastPublishedLsn)
        {
            throw new StrataStorageException(
                "ST7423",
                $"Requested start LSN {startFromLsn} has already been pruned (oldest retained LSN is {_oldestRetainedLsn}).");
        }

        ReplicationSlotSnapshot slot = _slotTracker.CreateSlot(
            slotName,
            slotType,
            initialRestartLsn: startFromLsn,
            timelineId: _currentTimelineId,
            currentTick: currentTick,
            activateImmediately: true);

        long baseWatermark = startFromLsn - 1;
        _cursors[slot.SlotName] = new StandbyCursorState(slot.SlotName, _currentTimelineId, baseWatermark, currentTick);
        return slot;
    }

    public ShippedWalPacket ShipNextBatch(
        string slotName,
        int maxRecords = 128,
        long? overrideFromLsn = null)
    {
        if (maxRecords <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxRecords), "Max records per packet must be positive.");
        }

        ReplicationSlotSnapshot slot = _slotTracker.GetSlotOrThrow(slotName);
        if (slot.State != ReplicationSlotState.Active)
        {
            throw new StrataStorageException(
                "ST7424",
                $"Cannot ship WAL to slot '{slot.SlotName}' because its state is {slot.State}.");
        }

        if (!_cursors.TryGetValue(slot.SlotName, out StandbyCursorState? cursor))
        {
            long initialBase = Math.Max(0L, slot.ConfirmedFlushLsn - 1);
            cursor = new StandbyCursorState(slot.SlotName, slot.TimelineId, initialBase, slot.LastHeartbeatTick);
            _cursors.Add(slot.SlotName, cursor);
        }

        if (cursor.TimelineId != _currentTimelineId)
        {
            long switchSeq = cursor.NextSendSequence++;
            byte[] switchWire = _framing.EncodeTimelineSwitchFrame(
                _currentTimelineId,
                switchSeq,
                cursor.TimelineId,
                _lastPublishedLsn);
            cursor.TimelineId = _currentTimelineId;
            cursor.PacketsShipped++;
            cursor.BytesShipped += switchWire.Length;
            return new ShippedWalPacket(
                slot.SlotName,
                WalFrameKind.TimelineSwitch,
                _currentTimelineId,
                switchSeq,
                _lastPublishedLsn,
                _lastPublishedLsn,
                0,
                switchWire,
                _lastPublishedLsn <= cursor.SentThroughLsn);
        }

        long fromLsn = overrideFromLsn ?? (cursor.SentThroughLsn + 1);
        if (fromLsn <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(overrideFromLsn), "Target shipping LSN must be positive.");
        }

        if (_oldestRetainedLsn > 0 && fromLsn < _oldestRetainedLsn && fromLsn <= _lastPublishedLsn)
        {
            throw new StrataStorageException(
                "ST7423",
                $"WAL segment starting at LSN {fromLsn} is no longer retained (oldest retained {_oldestRetainedLsn}).");
        }

        int startIdx = FindFirstIndexAtOrAfter(fromLsn);
        if (startIdx < 0)
        {
            long keepaliveSeq = cursor.NextSendSequence++;
            byte[] keepaliveWire = _framing.EncodeKeepaliveFrame(
                _currentTimelineId,
                keepaliveSeq,
                _lastPublishedLsn,
                requestAck: true);
            cursor.PacketsShipped++;
            cursor.BytesShipped += keepaliveWire.Length;
            return new ShippedWalPacket(
                slot.SlotName,
                WalFrameKind.Keepalive,
                _currentTimelineId,
                keepaliveSeq,
                _lastPublishedLsn,
                _lastPublishedLsn,
                0,
                keepaliveWire,
                true);
        }

        int count = Math.Min(maxRecords, _publishedWindow.Count - startIdx);
        List<WalRecord> slice = new(count);
        for (int i = 0; i < count; i++)
        {
            slice.Add(_publishedWindow[startIdx + i]);
        }

        long seq = cursor.NextSendSequence++;
        long firstLsn = slice[0].Lsn;
        long throughLsn = slice[slice.Count - 1].Lsn;
        bool caughtUp = throughLsn >= _lastPublishedLsn;
        byte flags = caughtUp
            ? (byte)(WalStreamChecksumFraming.FlagEndOfBatch | WalStreamChecksumFraming.FlagRequiresAck)
            : WalStreamChecksumFraming.FlagEndOfBatch;

        byte[] wireFrame = _framing.EncodeRecordsFrame(_currentTimelineId, seq, slice, flags);
        cursor.SentThroughLsn = Math.Max(cursor.SentThroughLsn, throughLsn);
        cursor.PacketsShipped++;
        cursor.BytesShipped += wireFrame.Length;

        return new ShippedWalPacket(
            slot.SlotName,
            WalFrameKind.DataBatch,
            _currentTimelineId,
            seq,
            firstLsn,
            throughLsn,
            slice.Count,
            wireFrame,
            caughtUp);
    }

    public StandbyReplicationCursor AcknowledgeFeedback(
        string slotName,
        long receivedLsn,
        long flushedLsn,
        long appliedLsn,
        long currentTick)
    {
        if (receivedLsn < 0 || flushedLsn < 0 || appliedLsn < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(receivedLsn), "Feedback LSN watermarks cannot be negative.");
        }
        if (currentTick < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(currentTick), "Current tick cannot be negative.");
        }
        if (appliedLsn > flushedLsn || flushedLsn > receivedLsn)
        {
            throw new StrataStorageException(
                "ST7425",
                $"Invalid standby watermark ordering: applied ({appliedLsn}) <= flushed ({flushedLsn}) <= received ({receivedLsn}) violated.");
        }
        if (receivedLsn > _lastPublishedLsn)
        {
            throw new StrataStorageException(
                "ST7425",
                $"Standby feedback LSN {receivedLsn} exceeds primary last published LSN {_lastPublishedLsn}.");
        }

        ReplicationSlotSnapshot slot = _slotTracker.GetSlotOrThrow(slotName);
        if (!_cursors.TryGetValue(slot.SlotName, out StandbyCursorState? cursor))
        {
            cursor = new StandbyCursorState(slot.SlotName, slot.TimelineId, 0L, currentTick);
            _cursors.Add(slot.SlotName, cursor);
        }

        if (receivedLsn < cursor.ReceivedLsn || flushedLsn < cursor.FlushedLsn || appliedLsn < cursor.AppliedLsn)
        {
            throw new StrataStorageException(
                "ST7425",
                $"Standby feedback LSN regression detected on slot '{slot.SlotName}'.");
        }

        cursor.ReceivedLsn = receivedLsn;
        cursor.FlushedLsn = flushedLsn;
        cursor.AppliedLsn = appliedLsn;
        cursor.LastFeedbackTick = Math.Max(cursor.LastFeedbackTick, currentTick);

        if (flushedLsn >= slot.ConfirmedFlushLsn && flushedLsn > 0)
        {
            long nextRestart = Math.Max(slot.RestartLsn, flushedLsn);
            _slotTracker.AdvanceSlot(
                slot.SlotName,
                restartLsn: nextRestart,
                confirmedFlushLsn: flushedLsn,
                currentTick: currentTick,
                timelineId: _currentTimelineId);
        }

        return cursor.ToSnapshot();
    }

    public SynchronousCommitStatus EvaluateSynchronousCommit(
        long commitLsn,
        SynchronousCommitMode mode,
        int requiredSyncStandbys = 1,
        IReadOnlyCollection<string>? syncStandbyNames = null)
    {
        if (commitLsn <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(commitLsn), "Commit LSN must be positive.");
        }
        if (!Enum.IsDefined<SynchronousCommitMode>(mode))
        {
            throw new ArgumentOutOfRangeException(nameof(mode), $"Unsupported synchronous commit mode: {mode}.");
        }
        if (requiredSyncStandbys < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(requiredSyncStandbys), "Required sync standbys cannot be negative.");
        }

        if (mode == SynchronousCommitMode.AsyncLocal || requiredSyncStandbys == 0)
        {
            return new SynchronousCommitStatus(
                commitLsn,
                mode,
                true,
                0,
                0,
                Array.Empty<string>());
        }

        HashSet<string>? allowedNames = syncStandbyNames is { Count: > 0 }
            ? new HashSet<string>(syncStandbyNames, StringComparer.Ordinal)
            : null;

        List<string> confirmed = new();
        foreach (ReplicationSlotSnapshot slot in _slotTracker.ListSlots(ReplicationSlotState.Active))
        {
            if (allowedNames is not null && !allowedNames.Contains(slot.SlotName))
            {
                continue;
            }
            if (!_cursors.TryGetValue(slot.SlotName, out StandbyCursorState? cursor))
            {
                continue;
            }

            long observedLsn = mode switch
            {
                SynchronousCommitMode.RemoteWrite => cursor.ReceivedLsn,
                SynchronousCommitMode.RemoteFlush => cursor.FlushedLsn,
                SynchronousCommitMode.QuorumAny => cursor.FlushedLsn,
                SynchronousCommitMode.RemoteApply => cursor.AppliedLsn,
                _ => throw new StrataStorageException("ST7426", $"Unhandled commit mode {mode}.")
            };

            if (observedLsn >= commitLsn)
            {
                confirmed.Add(slot.SlotName);
            }
        }

        confirmed.Sort(StringComparer.Ordinal);
        bool satisfied = confirmed.Count >= requiredSyncStandbys;
        return new SynchronousCommitStatus(
            commitLsn,
            mode,
            satisfied,
            requiredSyncStandbys,
            confirmed.Count,
            confirmed);
    }

    public int PruneShippedWindow()
    {
        if (_publishedWindow.Count == 0)
        {
            return 0;
        }

        WalRetentionHorizon horizon = _slotTracker.ComputeWalRetentionHorizon(_lastPublishedLsn);
        long safeTruncate = horizon.SafeTruncateUpToLsn;
        int removeCount = 0;
        while (removeCount < _publishedWindow.Count && _publishedWindow[removeCount].Lsn <= safeTruncate)
        {
            removeCount++;
        }

        if (removeCount == 0)
        {
            return 0;
        }

        _publishedWindow.RemoveRange(0, removeCount);
        _totalRecordsPruned += removeCount;
        _oldestRetainedLsn = _publishedWindow.Count > 0
            ? _publishedWindow[0].Lsn
            : _lastPublishedLsn + 1;
        return removeCount;
    }

    public bool TryGetStandbyCursor(string slotName, [NotNullWhen(true)] out StandbyReplicationCursor? cursor)
    {
        cursor = null;
        if (string.IsNullOrWhiteSpace(slotName))
        {
            return false;
        }

        if (!_cursors.TryGetValue(slotName.Trim(), out StandbyCursorState? state))
        {
            return false;
        }

        cursor = state.ToSnapshot();
        return true;
    }

    public IReadOnlyList<StandbyReplicationCursor> ListStandbyCursors()
    {
        return _cursors.Values
            .OrderBy(static c => c.SlotName, StringComparer.Ordinal)
            .Select(static c => c.ToSnapshot())
            .ToArray();
    }

    public IReadOnlyList<TimelineTransition> GetTimelineHistory()
    {
        return _timelineHistory.ToArray();
    }

    private int FindFirstIndexAtOrAfter(long targetLsn)
    {
        int low = 0;
        int high = _publishedWindow.Count - 1;
        int candidate = -1;

        while (low <= high)
        {
            int mid = low + ((high - low) / 2);
            long midLsn = _publishedWindow[mid].Lsn;
            if (midLsn >= targetLsn)
            {
                candidate = mid;
                high = mid - 1;
            }
            else
            {
                low = mid + 1;
            }
        }

        return candidate;
    }
}
