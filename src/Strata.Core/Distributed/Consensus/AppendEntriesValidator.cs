using System;
using System.Collections.Generic;

namespace Strata.Core.Distributed.Consensus;

public readonly record struct LogEntryHeader(
    long Index,
    long Term,
    int PayloadLength,
    uint Checksum);

public readonly record struct AppendEntriesRequest(
    long Term,
    string LeaderId,
    long PrevLogIndex,
    long PrevLogTerm,
    long LeaderCommit,
    IReadOnlyList<LogEntryHeader> Entries);

public enum AppendRejectionReason
{
    None,
    StaleTerm,
    ConflictingLeader,
    PrevLogMissing,
    PrevLogTermMismatch,
    NonContiguousEntries,
    DecreasingEntryTerm,
    InvalidEntryMetadata,
    CommitIndexRegression
}

public readonly record struct AppendValidationResult(
    bool Accepted,
    long CurrentTerm,
    long MatchIndex,
    long NewCommitIndex,
    long ConflictIndex,
    long ConflictTerm,
    int TruncateFromIndex,
    AppendRejectionReason Reason,
    string Detail);

public sealed class AppendEntriesValidator
{
    public static uint ComputeHeaderChecksum(long index, long term, int payloadLength)
    {
        ulong hash = 14695981039346656037UL;
        hash = Mix(hash, unchecked((ulong)index));
        hash = Mix(hash, unchecked((ulong)term));
        hash = Mix(hash, unchecked((uint)payloadLength));
        return (uint)(hash ^ (hash >> 32));
    }

    public AppendValidationResult Validate(
        AppendEntriesRequest request,
        long localTerm,
        string? knownLeaderForTerm,
        IReadOnlyList<LogEntryHeader> localLog,
        long localCommitIndex,
        bool verifyChecksum = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.LeaderId);
        ArgumentNullException.ThrowIfNull(request.Entries);
        ArgumentNullException.ThrowIfNull(localLog);

        if (localTerm < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(localTerm), "Local term must be non-negative.");
        }

        if (localCommitIndex < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(localCommitIndex), "Local commit index must be non-negative.");
        }

        if (request.Term < 0 || request.PrevLogIndex < 0 || request.PrevLogTerm < 0 || request.LeaderCommit < 0)
        {
            return Reject(localTerm, AppendRejectionReason.InvalidEntryMetadata, "Request contains negative indices or terms.");
        }

        if (request.Term < localTerm)
        {
            return Reject(localTerm, AppendRejectionReason.StaleTerm, $"Request term {request.Term} is older than local term {localTerm}.");
        }

        long effectiveTerm = Math.Max(localTerm, request.Term);
        if (request.Term == localTerm && knownLeaderForTerm is not null &&
            !string.Equals(knownLeaderForTerm, request.LeaderId, StringComparison.Ordinal))
        {
            return Reject(
                effectiveTerm,
                AppendRejectionReason.ConflictingLeader,
                $"Term {localTerm} already recognizes leader '{knownLeaderForTerm}'.");
        }

        if (request.PrevLogIndex > localLog.Count)
        {
            long conflictIdx = localLog.Count + 1;
            return new AppendValidationResult(
                false,
                effectiveTerm,
                localLog.Count,
                localCommitIndex,
                conflictIdx,
                0,
                -1,
                AppendRejectionReason.PrevLogMissing,
                $"Local log length {localLog.Count} is shorter than PrevLogIndex {request.PrevLogIndex}.");
        }

        if (request.PrevLogIndex > 0)
        {
            LogEntryHeader prevEntry = localLog[(int)request.PrevLogIndex - 1];
            if (prevEntry.Term != request.PrevLogTerm)
            {
                long firstIndex = FindFirstIndexOfTerm(localLog, prevEntry.Term, (int)request.PrevLogIndex - 1);
                return new AppendValidationResult(
                    false,
                    effectiveTerm,
                    request.PrevLogIndex - 1,
                    localCommitIndex,
                    firstIndex,
                    prevEntry.Term,
                    -1,
                    AppendRejectionReason.PrevLogTermMismatch,
                    $"Expected term {request.PrevLogTerm} at index {request.PrevLogIndex}, found {prevEntry.Term}.");
            }
        }

        long expectedIndex = request.PrevLogIndex + 1;
        long previousEntryTerm = request.PrevLogTerm;
        foreach (LogEntryHeader entry in request.Entries)
        {
            if (entry.Term < 0 || entry.PayloadLength < 0 || entry.Index <= 0)
            {
                return Reject(effectiveTerm, AppendRejectionReason.InvalidEntryMetadata, "Entry metadata contains invalid values.");
            }

            if (entry.Term > request.Term)
            {
                return Reject(effectiveTerm, AppendRejectionReason.InvalidEntryMetadata, "Entry term exceeds leader request term.");
            }

            if (entry.Index != expectedIndex)
            {
                return Reject(
                    effectiveTerm,
                    AppendRejectionReason.NonContiguousEntries,
                    $"Expected entry index {expectedIndex}, got {entry.Index}.");
            }

            if (entry.Term < previousEntryTerm)
            {
                return Reject(
                    effectiveTerm,
                    AppendRejectionReason.DecreasingEntryTerm,
                    $"Entry term regressed from {previousEntryTerm} to {entry.Term} at index {entry.Index}.");
            }

            if (verifyChecksum && entry.Checksum != ComputeHeaderChecksum(entry.Index, entry.Term, entry.PayloadLength))
            {
                return Reject(
                    effectiveTerm,
                    AppendRejectionReason.InvalidEntryMetadata,
                    $"Checksum mismatch at index {entry.Index}.");
            }

            expectedIndex++;
            previousEntryTerm = entry.Term;
        }

        int truncateFrom = FindTruncationPoint(localLog, request.PrevLogIndex, request.Entries);
        long lastNewIndex = request.PrevLogIndex + request.Entries.Count;
        if (request.LeaderCommit < localCommitIndex)
        {
            return Reject(
                effectiveTerm,
                AppendRejectionReason.CommitIndexRegression,
                $"LeaderCommit {request.LeaderCommit} is below localCommitIndex {localCommitIndex}.");
        }

        long newCommit = Math.Min(request.LeaderCommit, Math.Max(lastNewIndex, localLog.Count));
        if (truncateFrom >= 0)
        {
            newCommit = Math.Min(request.LeaderCommit, lastNewIndex);
        }

        return new AppendValidationResult(
            true,
            effectiveTerm,
            lastNewIndex,
            Math.Max(localCommitIndex, newCommit),
            0,
            0,
            truncateFrom,
            AppendRejectionReason.None,
            request.Entries.Count == 0 ? "Heartbeat accepted." : $"Accepted {request.Entries.Count} entries.");
    }

    public static int FindTruncationPoint(
        IReadOnlyList<LogEntryHeader> localLog,
        long prevLogIndex,
        IReadOnlyList<LogEntryHeader> incomingEntries)
    {
        for (int i = 0; i < incomingEntries.Count; i++)
        {
            int localOffset = (int)prevLogIndex + i;
            if (localOffset >= localLog.Count)
            {
                break;
            }

            if (localLog[localOffset].Term != incomingEntries[i].Term)
            {
                return localOffset;
            }
        }

        return -1;
    }

    public static long FindFirstIndexOfTerm(IReadOnlyList<LogEntryHeader> localLog, long term, int searchEndOffset)
    {
        int offset = Math.Clamp(searchEndOffset, 0, localLog.Count - 1);
        while (offset > 0 && localLog[offset - 1].Term == term)
        {
            offset--;
        }

        return localLog[offset].Index;
    }

    public static AppendEntriesRequest BuildHeartbeat(
        long term,
        string leaderId,
        long prevLogIndex,
        long prevLogTerm,
        long leaderCommit)
    {
        return new AppendEntriesRequest(term, leaderId, prevLogIndex, prevLogTerm, leaderCommit, []);
    }

    private static AppendValidationResult Reject(long currentTerm, AppendRejectionReason reason, string detail)
    {
        return new AppendValidationResult(false, currentTerm, 0, 0, 0, 0, -1, reason, detail);
    }

    private static ulong Mix(ulong hash, ulong value)
    {
        for (int i = 0; i < 8; i++)
        {
            hash ^= (value >> (i * 8)) & 0xFF;
            hash *= 1099511628211UL;
        }

        return hash;
    }
}
