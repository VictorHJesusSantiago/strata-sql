using System;
using System.Collections.Generic;
using Strata.Core.Storage;

namespace Strata.Core.Transactions.Ssi;

public enum SsiDetectionPolicy
{
    CommitOrderRefined = 1,
    StrictCahillPivot = 2
}

public enum SsiTransactionStatus
{
    Active = 1,
    Committed = 2,
    Aborted = 3
}

public readonly record struct SsiLifecycleInfo(
    SsiTransactionStatus Status,
    long StartTimestamp,
    long? CommitTimestamp);

public sealed record DangerousStructureMatch(
    long T1TransactionId,
    long PivotT2TransactionId,
    long T3TransactionId,
    bool IsTwoCycle,
    string TriggerReason);

public sealed record SsiCommitValidationResult(
    bool AllowedToCommit,
    long CandidateTransactionId,
    long? RecommendedAbortTxId,
    IReadOnlyList<DangerousStructureMatch> DangerousStructures,
    string? RejectionReason);

/// <summary>
/// Detector de estruturas perigosas T1 --rw--&gt; T2 --rw--&gt; T3 (Cahill et al. / Ports &amp; Grittner)
/// para prevenir anomalias de write-skew e ciclos de serialização sob Snapshot Isolation.
/// </summary>
public sealed class DangerousStructureDetector
{
    private readonly record struct TripleKey(long T1, long T2, long T3);

    private readonly object _sync = new();
    private long _totalEvaluations;
    private long _totalDangerousStructuresDetected;
    private long _totalRejectedCommits;

    public DangerousStructureDetector(SsiDetectionPolicy policy = SsiDetectionPolicy.CommitOrderRefined)
    {
        if (!Enum.IsDefined(policy))
        {
            throw new ArgumentOutOfRangeException(nameof(policy), $"Unknown SSI detection policy: {policy}.");
        }
        Policy = policy;
    }

    public SsiDetectionPolicy Policy { get; }

    public long TotalEvaluations
    {
        get
        {
            lock (_sync)
            {
                return _totalEvaluations;
            }
        }
    }

    public long TotalDangerousStructuresDetected
    {
        get
        {
            lock (_sync)
            {
                return _totalDangerousStructuresDetected;
            }
        }
    }

    public long TotalRejectedCommits
    {
        get
        {
            lock (_sync)
            {
                return _totalRejectedCommits;
            }
        }
    }

    public SsiCommitValidationResult EvaluateCommit(
        long candidateTxId,
        RwAntidependencyGraph graph,
        CommitTimestampOracle oracle,
        IReadOnlySet<long>? abortedTxIds = null)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(oracle);

        return EvaluateCommit(
            candidateTxId,
            graph,
            txId => BuildLifecycleFromOracle(txId, oracle, abortedTxIds));
    }

    public SsiCommitValidationResult EvaluateCommit(
        long candidateTxId,
        RwAntidependencyGraph graph,
        Func<long, SsiLifecycleInfo> lifecycleLookup)
    {
        if (candidateTxId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(candidateTxId), $"Transaction ID must be positive (received {candidateTxId}).");
        }
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(lifecycleLookup);

        SsiLifecycleInfo candidateInfo = lifecycleLookup(candidateTxId);
        if (candidateInfo.Status != SsiTransactionStatus.Active)
        {
            throw new StrataStorageException(
                "ST8120",
                $"Candidate transaction {candidateTxId} must be Active to validate commit (status={candidateInfo.Status}).");
        }

        Dictionary<TripleKey, DangerousStructureMatch> matches = new();

        EvaluateCandidateAsPivot(candidateTxId, graph, lifecycleLookup, matches);
        EvaluateCandidateAsUpstreamReader(candidateTxId, graph, lifecycleLookup, matches);

        List<DangerousStructureMatch> ordered = new(matches.Values);
        ordered.Sort(static (a, b) =>
        {
            int cmp = a.PivotT2TransactionId.CompareTo(b.PivotT2TransactionId);
            if (cmp != 0)
            {
                return cmp;
            }
            cmp = a.T1TransactionId.CompareTo(b.T1TransactionId);
            return cmp != 0 ? cmp : a.T3TransactionId.CompareTo(b.T3TransactionId);
        });

        lock (_sync)
        {
            _totalEvaluations += 1;
            if (ordered.Count > 0)
            {
                _totalDangerousStructuresDetected += ordered.Count;
                _totalRejectedCommits += 1;
            }
        }

        if (ordered.Count == 0)
        {
            return new SsiCommitValidationResult(
                true,
                candidateTxId,
                null,
                Array.Empty<DangerousStructureMatch>(),
                null);
        }

        DangerousStructureMatch first = ordered[0];
        string reason = first.IsTwoCycle
            ? $"SSI serialization failure: 2-cycle rw-antidependency involving T{first.T1TransactionId} and T{first.PivotT2TransactionId}."
            : $"SSI serialization failure: dangerous structure T{first.T1TransactionId} -rw-> T{first.PivotT2TransactionId} -rw-> T{first.T3TransactionId} ({first.TriggerReason}).";

        return new SsiCommitValidationResult(
            false,
            candidateTxId,
            candidateTxId,
            ordered,
            reason);
    }

    public IReadOnlyList<DangerousStructureMatch> ScanDangerousStructures(
        RwAntidependencyGraph graph,
        Func<long, SsiLifecycleInfo> lifecycleLookup)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(lifecycleLookup);

        IReadOnlyList<long> tracked = graph.GetAllTrackedTransactions();
        Dictionary<TripleKey, DangerousStructureMatch> matches = new();

        foreach (long pivotId in tracked)
        {
            SsiLifecycleInfo pivotInfo = lifecycleLookup(pivotId);
            if (pivotInfo.Status == SsiTransactionStatus.Aborted)
            {
                continue;
            }

            IReadOnlyList<RwConflictEdge> incoming = graph.GetIncomingEdges(pivotId);
            IReadOnlyList<RwConflictEdge> outgoing = graph.GetOutgoingEdges(pivotId);
            if (incoming.Count == 0 || outgoing.Count == 0)
            {
                continue;
            }

            foreach (RwConflictEdge inEdge in incoming)
            {
                SsiLifecycleInfo t1Info = lifecycleLookup(inEdge.ReaderTxId);
                if (t1Info.Status == SsiTransactionStatus.Aborted)
                {
                    continue;
                }

                foreach (RwConflictEdge outEdge in outgoing)
                {
                    SsiLifecycleInfo t3Info = lifecycleLookup(outEdge.WriterTxId);
                    if (t3Info.Status == SsiTransactionStatus.Aborted)
                    {
                        continue;
                    }

                    bool isTwoCycle = inEdge.ReaderTxId == outEdge.WriterTxId;
                    if (ShouldFlagStructure(pivotInfo, t3Info, isTwoCycle, out string reason))
                    {
                        TripleKey key = new(inEdge.ReaderTxId, pivotId, outEdge.WriterTxId);
                        matches.TryAdd(
                            key,
                            new DangerousStructureMatch(
                                inEdge.ReaderTxId,
                                pivotId,
                                outEdge.WriterTxId,
                                isTwoCycle,
                                reason));
                    }
                }
            }
        }

        List<DangerousStructureMatch> result = new(matches.Values);
        result.Sort(static (a, b) =>
        {
            int cmp = a.PivotT2TransactionId.CompareTo(b.PivotT2TransactionId);
            if (cmp != 0)
            {
                return cmp;
            }
            cmp = a.T1TransactionId.CompareTo(b.T1TransactionId);
            return cmp != 0 ? cmp : a.T3TransactionId.CompareTo(b.T3TransactionId);
        });
        return result;
    }

    public long? SelectVictimForStructure(
        DangerousStructureMatch match,
        Func<long, SsiLifecycleInfo> lifecycleLookup)
    {
        ArgumentNullException.ThrowIfNull(match);
        ArgumentNullException.ThrowIfNull(lifecycleLookup);

        if (lifecycleLookup(match.PivotT2TransactionId).Status == SsiTransactionStatus.Active)
        {
            return match.PivotT2TransactionId;
        }
        if (lifecycleLookup(match.T1TransactionId).Status == SsiTransactionStatus.Active)
        {
            return match.T1TransactionId;
        }
        if (lifecycleLookup(match.T3TransactionId).Status == SsiTransactionStatus.Active)
        {
            return match.T3TransactionId;
        }
        return null;
    }

    public static SsiLifecycleInfo BuildLifecycleFromOracle(
        long txId,
        CommitTimestampOracle oracle,
        IReadOnlySet<long>? abortedTxIds = null)
    {
        if (txId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(txId), "Transaction ID must be positive.");
        }
        ArgumentNullException.ThrowIfNull(oracle);

        if (abortedTxIds is not null && abortedTxIds.Contains(txId))
        {
            return new SsiLifecycleInfo(SsiTransactionStatus.Aborted, 0, null);
        }
        if (oracle.IsAborted(txId))
        {
            return new SsiLifecycleInfo(SsiTransactionStatus.Aborted, 0, null);
        }
        if (oracle.TryGetTimestamps(txId, out long startTs, out long? commitTs))
        {
            SsiTransactionStatus status = commitTs.HasValue
                ? SsiTransactionStatus.Committed
                : SsiTransactionStatus.Active;
            return new SsiLifecycleInfo(status, startTs, commitTs);
        }

        throw new StrataStorageException(
            "ST8121",
            $"Transaction {txId} lifecycle is unknown during SSI dangerous-structure evaluation.");
    }

    private void EvaluateCandidateAsPivot(
        long candidateTxId,
        RwAntidependencyGraph graph,
        Func<long, SsiLifecycleInfo> lifecycleLookup,
        Dictionary<TripleKey, DangerousStructureMatch> matches)
    {
        IReadOnlyList<RwConflictEdge> incoming = graph.GetIncomingEdges(candidateTxId);
        IReadOnlyList<RwConflictEdge> outgoing = graph.GetOutgoingEdges(candidateTxId);
        if (incoming.Count == 0 || outgoing.Count == 0)
        {
            return;
        }

        foreach (RwConflictEdge inEdge in incoming)
        {
            SsiLifecycleInfo t1Info = lifecycleLookup(inEdge.ReaderTxId);
            if (t1Info.Status == SsiTransactionStatus.Aborted)
            {
                continue;
            }

            foreach (RwConflictEdge outEdge in outgoing)
            {
                SsiLifecycleInfo t3Info = lifecycleLookup(outEdge.WriterTxId);
                if (t3Info.Status == SsiTransactionStatus.Aborted)
                {
                    continue;
                }

                bool isTwoCycle = inEdge.ReaderTxId == outEdge.WriterTxId;
                bool triggered = Policy == SsiDetectionPolicy.StrictCahillPivot
                    || t3Info.Status == SsiTransactionStatus.Committed;

                if (!triggered)
                {
                    continue;
                }

                string reason = isTwoCycle
                    ? "pivot_2_cycle"
                    : Policy == SsiDetectionPolicy.StrictCahillPivot
                        ? "strict_pivot_in_out"
                        : "t3_committed_before_pivot_commit";

                TripleKey key = new(inEdge.ReaderTxId, candidateTxId, outEdge.WriterTxId);
                matches.TryAdd(
                    key,
                    new DangerousStructureMatch(
                        inEdge.ReaderTxId,
                        candidateTxId,
                        outEdge.WriterTxId,
                        isTwoCycle,
                        reason));
            }
        }
    }

    private void EvaluateCandidateAsUpstreamReader(
        long candidateTxId,
        RwAntidependencyGraph graph,
        Func<long, SsiLifecycleInfo> lifecycleLookup,
        Dictionary<TripleKey, DangerousStructureMatch> matches)
    {
        IReadOnlyList<RwConflictEdge> candidateOutgoing = graph.GetOutgoingEdges(candidateTxId);
        if (candidateOutgoing.Count == 0)
        {
            return;
        }

        foreach (RwConflictEdge firstHop in candidateOutgoing)
        {
            long pivotT2 = firstHop.WriterTxId;
            SsiLifecycleInfo pivotInfo = lifecycleLookup(pivotT2);
            if (pivotInfo.Status != SsiTransactionStatus.Committed)
            {
                continue;
            }

            IReadOnlyList<RwConflictEdge> pivotOutgoing = graph.GetOutgoingEdges(pivotT2);
            if (pivotOutgoing.Count == 0)
            {
                continue;
            }

            foreach (RwConflictEdge secondHop in pivotOutgoing)
            {
                long t3 = secondHop.WriterTxId;
                SsiLifecycleInfo t3Info = lifecycleLookup(t3);
                if (t3Info.Status == SsiTransactionStatus.Aborted)
                {
                    continue;
                }

                bool isTwoCycle = t3 == candidateTxId;
                if (isTwoCycle && matches.ContainsKey(new TripleKey(t3, pivotT2, candidateTxId)))
                {
                    continue;
                }
                if (isTwoCycle && matches.ContainsKey(new TripleKey(pivotT2, candidateTxId, pivotT2)))
                {
                    continue;
                }
                bool triggered = Policy == SsiDetectionPolicy.StrictCahillPivot
                    || isTwoCycle
                    || (t3Info.Status == SsiTransactionStatus.Committed
                        && t3Info.CommitTimestamp.HasValue
                        && pivotInfo.CommitTimestamp.HasValue
                        && t3Info.CommitTimestamp.Value < pivotInfo.CommitTimestamp.Value);

                if (!triggered)
                {
                    continue;
                }

                string reason = isTwoCycle
                    ? "late_2_cycle_committed_partner"
                    : Policy == SsiDetectionPolicy.StrictCahillPivot
                        ? "late_edge_to_committed_pivot"
                        : "late_edge_with_t3_committed_before_pivot";

                TripleKey key = new(candidateTxId, pivotT2, t3);
                matches.TryAdd(
                    key,
                    new DangerousStructureMatch(
                        candidateTxId,
                        pivotT2,
                        t3,
                        isTwoCycle,
                        reason));
            }
        }
    }

    private bool ShouldFlagStructure(
        SsiLifecycleInfo pivotInfo,
        SsiLifecycleInfo t3Info,
        bool isTwoCycle,
        out string reason)
    {
        if (Policy == SsiDetectionPolicy.StrictCahillPivot)
        {
            reason = isTwoCycle ? "strict_2_cycle" : "strict_pivot_in_out";
            return true;
        }

        if (pivotInfo.Status == SsiTransactionStatus.Active)
        {
            if (t3Info.Status == SsiTransactionStatus.Committed)
            {
                reason = isTwoCycle ? "active_pivot_2_cycle" : "t3_committed_before_active_pivot";
                return true;
            }
            reason = string.Empty;
            return false;
        }

        if (isTwoCycle)
        {
            reason = "committed_pivot_2_cycle";
            return true;
        }

        if (t3Info.Status == SsiTransactionStatus.Committed
            && t3Info.CommitTimestamp.HasValue
            && pivotInfo.CommitTimestamp.HasValue
            && t3Info.CommitTimestamp.Value < pivotInfo.CommitTimestamp.Value)
        {
            reason = "t3_committed_before_committed_pivot";
            return true;
        }

        reason = string.Empty;
        return false;
    }
}
