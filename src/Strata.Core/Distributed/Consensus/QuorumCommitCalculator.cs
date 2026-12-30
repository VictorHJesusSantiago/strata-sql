using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Distributed.Consensus;

public readonly record struct PeerReplicationState(
    string NodeId,
    long MatchIndex,
    long NextIndex,
    bool IsVotingMember,
    bool IsReachable);

public readonly record struct QuorumStatus(
    long CommitIndex,
    int QuorumRequired,
    int VotingMembers,
    int ReachableVoters,
    bool HasQuorum,
    IReadOnlyList<string> LaggingPeers);

public readonly record struct JointCommitResult(
    long CommitIndex,
    long OldCommitIndex,
    long NewCommitIndex,
    bool HasOldQuorum,
    bool HasNewQuorum,
    int OldQuorumRequired,
    int NewQuorumRequired);

public sealed class QuorumCommitCalculator
{
    private readonly Dictionary<string, PeerReplicationState> _peers = new(StringComparer.Ordinal);

    public int PeerCount => _peers.Count;

    public static int ComputeMajoritySize(int totalVoters)
    {
        if (totalVoters <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(totalVoters), "Total voter count must be positive.");
        }

        return (totalVoters / 2) + 1;
    }

    public static long ComputeMajorityIndex(IReadOnlyList<long> matchIndices)
    {
        ArgumentNullException.ThrowIfNull(matchIndices);
        if (matchIndices.Count == 0)
        {
            return 0;
        }

        long[] sorted = matchIndices.ToArray();
        Array.Sort(sorted);
        int quorumPosition = (sorted.Length - 1) / 2;
        return sorted[quorumPosition];
    }

    public void RegisterPeer(string nodeId, long initialMatchIndex = 0, bool isVotingMember = true, bool isReachable = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeId);
        if (initialMatchIndex < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(initialMatchIndex), "Match index must be non-negative.");
        }

        _peers[nodeId] = new PeerReplicationState(
            nodeId,
            initialMatchIndex,
            initialMatchIndex + 1,
            isVotingMember,
            isReachable);
    }

    public bool RemovePeer(string nodeId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeId);
        return _peers.Remove(nodeId);
    }

    public PeerReplicationState UpdateMatchIndex(string nodeId, long matchIndex)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeId);
        if (matchIndex < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(matchIndex), "Match index must be non-negative.");
        }

        if (!_peers.TryGetValue(nodeId, out PeerReplicationState existing))
        {
            throw new KeyNotFoundException($"Peer '{nodeId}' is not registered.");
        }

        long monotonicMatch = Math.Max(existing.MatchIndex, matchIndex);
        PeerReplicationState updated = existing with
        {
            MatchIndex = monotonicMatch,
            NextIndex = Math.Max(existing.NextIndex, monotonicMatch + 1),
            IsReachable = true
        };
        _peers[nodeId] = updated;
        return updated;
    }

    public PeerReplicationState SetReachability(string nodeId, bool isReachable)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeId);
        if (!_peers.TryGetValue(nodeId, out PeerReplicationState existing))
        {
            throw new KeyNotFoundException($"Peer '{nodeId}' is not registered.");
        }

        PeerReplicationState updated = existing with { IsReachable = isReachable };
        _peers[nodeId] = updated;
        return updated;
    }

    public IReadOnlyList<PeerReplicationState> GetSnapshot()
    {
        return _peers.Values.OrderBy(p => p.NodeId, StringComparer.Ordinal).ToArray();
    }

    public long CalculateCommitIndex(long currentTerm, long currentCommitIndex, Func<long, long> termOfIndex)
    {
        ArgumentNullException.ThrowIfNull(termOfIndex);
        if (currentTerm < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(currentTerm), "Current term must be non-negative.");
        }

        if (currentCommitIndex < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(currentCommitIndex), "Current commit index must be non-negative.");
        }

        List<long> voterIndices = [];
        foreach (PeerReplicationState peer in _peers.Values)
        {
            if (peer.IsVotingMember)
            {
                voterIndices.Add(peer.MatchIndex);
            }
        }

        if (voterIndices.Count == 0)
        {
            return currentCommitIndex;
        }

        long majorityCandidate = ComputeMajorityIndex(voterIndices);
        if (majorityCandidate <= currentCommitIndex)
        {
            return currentCommitIndex;
        }

        // Raft §5.4.2: only advance commit index directly for entries from the current term.
        return termOfIndex(majorityCandidate) == currentTerm ? majorityCandidate : currentCommitIndex;
    }

    public JointCommitResult CalculateJointCommit(
        IReadOnlyCollection<string> oldConfigVoters,
        IReadOnlyCollection<string> newConfigVoters,
        long currentTerm,
        long currentCommitIndex,
        Func<long, long> termOfIndex)
    {
        ArgumentNullException.ThrowIfNull(oldConfigVoters);
        ArgumentNullException.ThrowIfNull(newConfigVoters);
        ArgumentNullException.ThrowIfNull(termOfIndex);

        (long oldCommit, bool hasOldQuorum, int oldRequired) = EvaluateConfigQuorum(oldConfigVoters);
        (long newCommit, bool hasNewQuorum, int newRequired) = EvaluateConfigQuorum(newConfigVoters);

        long candidate = Math.Min(oldCommit, newCommit);
        long committed = candidate > currentCommitIndex && termOfIndex(candidate) == currentTerm
            ? candidate
            : currentCommitIndex;

        return new JointCommitResult(committed, oldCommit, newCommit, hasOldQuorum, hasNewQuorum, oldRequired, newRequired);
    }

    public QuorumStatus GetStatus(long currentCommitIndex)
    {
        if (currentCommitIndex < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(currentCommitIndex), "Commit index must be non-negative.");
        }

        int voting = 0;
        int reachable = 0;
        List<string> lagging = [];
        foreach (PeerReplicationState peer in _peers.Values)
        {
            if (peer.MatchIndex < currentCommitIndex)
            {
                lagging.Add(peer.NodeId);
            }

            if (peer.IsVotingMember)
            {
                voting++;
                if (peer.IsReachable)
                {
                    reachable++;
                }
            }
        }

        lagging.Sort(StringComparer.Ordinal);
        int required = voting > 0 ? ComputeMajoritySize(voting) : 0;
        bool hasQuorum = voting > 0 && reachable >= required;
        return new QuorumStatus(currentCommitIndex, required, voting, reachable, hasQuorum, lagging);
    }

    private (long CommitIndex, bool HasQuorum, int Required) EvaluateConfigQuorum(IReadOnlyCollection<string> configVoters)
    {
        if (configVoters.Count == 0)
        {
            return (0, false, 0);
        }

        List<long> indices = new(configVoters.Count);
        int reachable = 0;
        foreach (string nodeId in configVoters)
        {
            if (_peers.TryGetValue(nodeId, out PeerReplicationState peer))
            {
                indices.Add(peer.MatchIndex);
                if (peer.IsReachable)
                {
                    reachable++;
                }
            }
            else
            {
                indices.Add(0);
            }
        }

        int required = ComputeMajoritySize(configVoters.Count);
        long majorityIndex = ComputeMajorityIndex(indices);
        return (majorityIndex, reachable >= required, required);
    }
}
