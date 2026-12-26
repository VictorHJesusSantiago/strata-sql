using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Strata.Core.Storage;

namespace Strata.Core.Transactions.Distributed;

public enum CrabbingTraversalIntent : byte
{
    Read = 1,
    Insert = 2,
    Delete = 3
}

public enum CrabbingLatchMode : byte
{
    Shared = 1,
    Exclusive = 2
}

public sealed record BTreeLatchNodeSpec(
    PageId PageId,
    bool IsLeaf,
    int KeyCount,
    int MaxKeys,
    int MinKeys,
    IReadOnlyList<long>? SeparatorKeys = null,
    IReadOnlyList<PageId>? ChildPageIds = null);

public sealed record CrabbingHeldNode(
    PageId PageId,
    CrabbingLatchMode Mode,
    bool IsLeaf,
    int KeyCount,
    long StructuralVersion);

public sealed record CrabbingDescentStats(
    int NodesLatched,
    int AncestorsReleasedEarly,
    int RootRetries,
    bool UsedOptimisticPath,
    bool FellBackToPessimistic,
    PageId LeafPageId);

public sealed record CrabbingNodeSnapshot(
    PageId PageId,
    bool IsLeaf,
    int KeyCount,
    int MaxKeys,
    int MinKeys,
    long StructuralVersion,
    IReadOnlyList<long> SeparatorKeys,
    IReadOnlyList<PageId> ChildPageIds,
    SpinGuardSnapshot GuardSnapshot);

public sealed record CrabbingLatchMetrics(
    int RegisteredNodes,
    PageId RootPageId,
    long TreeEpoch,
    long TotalReadTraversals,
    long TotalOptimisticWrites,
    long TotalOptimisticFallbacks,
    long TotalPessimisticWrites,
    long TotalEarlyAncestorReleases,
    long TotalSplitsCoordinated,
    long TotalMutationsRecorded,
    int ActiveLeases);

public sealed class CrabbingLease : IDisposable
{
    private readonly CrabbingBTreeLatchProtocol _protocol;
    private int _released;

    internal CrabbingLease(
        CrabbingBTreeLatchProtocol protocol,
        long leaseId,
        long txId,
        CrabbingTraversalIntent intent,
        CrabbingDescentStats stats)
    {
        _protocol = protocol;
        LeaseId = leaseId;
        TxId = txId;
        Intent = intent;
        Stats = stats;
    }

    public long LeaseId { get; }
    public long TxId { get; }
    public CrabbingTraversalIntent Intent { get; }
    public CrabbingDescentStats Stats { get; }
    public bool IsReleased => Volatile.Read(ref _released) != 0;

    internal bool TryMarkReleased() => Interlocked.Exchange(ref _released, 1) == 0;

    public void Dispose()
    {
        _protocol.ReleaseLease(this);
    }
}

/// <summary>
/// Implements Bayer-Schkolnick pessimistic and optimistic B+Tree latch crabbing
/// over node-level ReaderWriterSpinGuards, including root-split validation,
/// early release of safe ancestors, and parent-held structural split verification.
/// </summary>
public sealed class CrabbingBTreeLatchProtocol
{
    private sealed class BTreeLatchNode
    {
        public BTreeLatchNode(
            PageId pageId,
            bool isLeaf,
            int keyCount,
            int maxKeys,
            int minKeys,
            List<long> separatorKeys,
            List<PageId> childPageIds)
        {
            PageId = pageId;
            IsLeaf = isLeaf;
            KeyCount = keyCount;
            MaxKeys = maxKeys;
            MinKeys = minKeys;
            SeparatorKeys = separatorKeys;
            ChildPageIds = childPageIds;
            Guard = new ReaderWriterSpinGuard();
            StructuralVersion = 1;
        }

        public PageId PageId { get; }
        public ReaderWriterSpinGuard Guard { get; }
        public bool IsLeaf { get; }
        public int MaxKeys { get; }
        public int MinKeys { get; }
        public int KeyCount { get; set; }
        public long StructuralVersion { get; set; }
        public List<long> SeparatorKeys { get; }
        public List<PageId> ChildPageIds { get; }

        public bool IsSafeFor(CrabbingTraversalIntent intent) => intent switch
        {
            CrabbingTraversalIntent.Read => true,
            CrabbingTraversalIntent.Insert => KeyCount < MaxKeys,
            CrabbingTraversalIntent.Delete => KeyCount > MinKeys,
            _ => throw new ArgumentOutOfRangeException(nameof(intent), $"Unknown traversal intent: {intent}.")
        };
    }

    private sealed class ActiveLeaseRecord
    {
        public ActiveLeaseRecord(
            long leaseId,
            long txId,
            CrabbingTraversalIntent intent,
            List<(BTreeLatchNode Node, CrabbingLatchMode Mode)> heldNodes)
        {
            LeaseId = leaseId;
            TxId = txId;
            Intent = intent;
            HeldNodes = heldNodes;
        }

        public long LeaseId { get; }
        public long TxId { get; }
        public CrabbingTraversalIntent Intent { get; }
        public List<(BTreeLatchNode Node, CrabbingLatchMode Mode)> HeldNodes { get; }
    }

    private const int MaxRootRetries = 64;
    private readonly object _topologyLock = new();
    private readonly Dictionary<int, BTreeLatchNode> _nodes = new();
    private readonly Dictionary<long, ActiveLeaseRecord> _activeLeases = new();
    private readonly TimeSpan _defaultTimeout;
    private int _rootPageIdValue;
    private long _treeEpoch;
    private long _nextLeaseId;
    private long _totalReadTraversals;
    private long _totalOptimisticWrites;
    private long _totalOptimisticFallbacks;
    private long _totalPessimisticWrites;
    private long _totalEarlyAncestorReleases;
    private long _totalSplitsCoordinated;
    private long _totalMutationsRecorded;

    public CrabbingBTreeLatchProtocol(
        PageId rootPageId,
        int defaultMaxKeys = 4,
        int defaultMinKeys = 2,
        int initialRootKeys = 0,
        TimeSpan? defaultTimeout = null)
    {
        ValidateNodeBounds(rootPageId, isLeaf: true, initialRootKeys, defaultMaxKeys, defaultMinKeys);
        TimeSpan resolvedTimeout = defaultTimeout ?? TimeSpan.FromSeconds(5);
        if (resolvedTimeout < TimeSpan.Zero && resolvedTimeout != Timeout.InfiniteTimeSpan)
        {
            throw new ArgumentOutOfRangeException(nameof(defaultTimeout), "Default timeout cannot be negative.");
        }

        _defaultTimeout = resolvedTimeout;
        BTreeLatchNode root = new(
            rootPageId,
            isLeaf: true,
            initialRootKeys,
            defaultMaxKeys,
            defaultMinKeys,
            new List<long>(),
            new List<PageId>());
        _nodes[rootPageId.Value] = root;
        _rootPageIdValue = rootPageId.Value;
        _treeEpoch = 1;
    }

    public PageId RootPageId => new(Volatile.Read(ref _rootPageIdValue));

    public void SeedTree(PageId rootPageId, IReadOnlyList<BTreeLatchNodeSpec> specs)
    {
        ArgumentNullException.ThrowIfNull(specs);
        if (!rootPageId.IsValid)
        {
            throw new ArgumentOutOfRangeException(nameof(rootPageId), "Root PageId must be valid.");
        }
        if (specs.Count == 0)
        {
            throw new ArgumentException("At least one node specification is required.", nameof(specs));
        }

        lock (_topologyLock)
        {
            if (_activeLeases.Count > 0)
            {
                throw new StrataStorageException(
                    "ST8208",
                    "Cannot re-seed B-Tree latch topology while active crabbing leases exist.");
            }

            Dictionary<int, BTreeLatchNode> candidate = new(specs.Count);
            foreach (BTreeLatchNodeSpec spec in specs)
            {
                ValidateNodeBounds(spec.PageId, spec.IsLeaf, spec.KeyCount, spec.MaxKeys, spec.MinKeys);
                if (candidate.ContainsKey(spec.PageId.Value))
                {
                    throw new StrataStorageException("ST8202", $"Duplicate node PageId {spec.PageId.Value} in seed specs.");
                }

                List<long> seps = spec.SeparatorKeys is null ? new List<long>() : new List<long>(spec.SeparatorKeys);
                List<PageId> children = spec.ChildPageIds is null ? new List<PageId>() : new List<PageId>(spec.ChildPageIds);
                if (spec.IsLeaf)
                {
                    if (seps.Count > 0 || children.Count > 0)
                    {
                        throw new StrataStorageException(
                            "ST8202",
                            $"Leaf node {spec.PageId.Value} cannot contain separator keys or children.");
                    }
                }
                else
                {
                    if (children.Count != seps.Count + 1)
                    {
                        throw new StrataStorageException(
                            "ST8202",
                            $"Internal node {spec.PageId.Value} must have SeparatorKeys.Count + 1 children.");
                    }
                    for (int i = 1; i < seps.Count; i++)
                    {
                        if (seps[i] <= seps[i - 1])
                        {
                            throw new StrataStorageException(
                                "ST8202",
                                $"Separator keys in node {spec.PageId.Value} must be strictly ascending.");
                        }
                    }
                }

                candidate[spec.PageId.Value] = new BTreeLatchNode(
                    spec.PageId,
                    spec.IsLeaf,
                    spec.KeyCount,
                    spec.MaxKeys,
                    spec.MinKeys,
                    seps,
                    children);
            }

            if (!candidate.ContainsKey(rootPageId.Value))
            {
                throw new StrataStorageException("ST8203", $"Root PageId {rootPageId.Value} was not included in specs.");
            }
            foreach (BTreeLatchNode node in candidate.Values)
            {
                foreach (PageId childId in node.ChildPageIds)
                {
                    if (!candidate.ContainsKey(childId.Value))
                    {
                        throw new StrataStorageException(
                            "ST8203",
                            $"Node {node.PageId.Value} references unregistered child {childId.Value}.");
                    }
                }
            }

            _nodes.Clear();
            foreach (KeyValuePair<int, BTreeLatchNode> kv in candidate)
            {
                _nodes[kv.Key] = kv.Value;
            }
            Volatile.Write(ref _rootPageIdValue, rootPageId.Value);
            Interlocked.Increment(ref _treeEpoch);
        }
    }

    public CrabbingLease TraverseForRead(long searchKey, long txId, TimeSpan? timeout = null)
    {
        ValidateTxId(txId);
        TimeSpan effectiveTimeout = ResolveTimeout(timeout);
        (BTreeLatchNode rootNode, int rootRetries) = AcquireValidatedRootShared(effectiveTimeout);

        BTreeLatchNode current = rootNode;
        int nodesLatched = 1;
        int earlyReleases = 0;

        try
        {
            while (!current.IsLeaf)
            {
                BTreeLatchNode child = ResolveChildNode(current, searchKey);
                child.Guard.AcquireSharedOrThrow(effectiveTimeout);
                nodesLatched += 1;
                current.Guard.ReleaseShared();
                earlyReleases += 1;
                current = child;
            }

            Interlocked.Increment(ref _totalReadTraversals);
            Interlocked.Add(ref _totalEarlyAncestorReleases, earlyReleases);

            CrabbingDescentStats stats = new(
                nodesLatched,
                earlyReleases,
                rootRetries,
                UsedOptimisticPath: false,
                FellBackToPessimistic: false,
                current.PageId);
            return RegisterLease(
                txId,
                CrabbingTraversalIntent.Read,
                new List<(BTreeLatchNode, CrabbingLatchMode)> { (current, CrabbingLatchMode.Shared) },
                stats);
        }
        catch
        {
            current.Guard.ReleaseShared();
            throw;
        }
    }

    public CrabbingLease DescendForWriteOptimistic(
        long targetKey,
        long txId,
        CrabbingTraversalIntent intent,
        TimeSpan? timeout = null)
    {
        ValidateWriteIntent(intent);
        ValidateTxId(txId);
        TimeSpan effectiveTimeout = ResolveTimeout(timeout);

        (BTreeLatchNode rootNode, int rootRetries) = AcquireValidatedRootShared(effectiveTimeout);
        BTreeLatchNode current = rootNode;
        int nodesLatched = 1;
        int earlyReleases = 0;
        bool holdingShared = true;
        bool holdingExclusive = false;

        try
        {
            while (!current.IsLeaf)
            {
                BTreeLatchNode child = ResolveChildNode(current, targetKey);
                child.Guard.AcquireSharedOrThrow(effectiveTimeout);
                nodesLatched += 1;
                current.Guard.ReleaseShared();
                earlyReleases += 1;
                current = child;
            }

            if (current.Guard.TryUpgradeSharedToExclusive(txId))
            {
                holdingShared = false;
                holdingExclusive = true;
                if (current.IsSafeFor(intent))
                {
                    Interlocked.Increment(ref _totalOptimisticWrites);
                    Interlocked.Add(ref _totalEarlyAncestorReleases, earlyReleases);

                    CrabbingDescentStats stats = new(
                        nodesLatched,
                        earlyReleases,
                        rootRetries,
                        UsedOptimisticPath: true,
                        FellBackToPessimistic: false,
                        current.PageId);
                    return RegisterLease(
                        txId,
                        intent,
                        new List<(BTreeLatchNode, CrabbingLatchMode)> { (current, CrabbingLatchMode.Exclusive) },
                        stats);
                }
            }
        }
        catch
        {
            if (holdingExclusive)
            {
                current.Guard.ReleaseExclusive(txId);
            }
            else if (holdingShared)
            {
                current.Guard.ReleaseShared();
            }
            throw;
        }

        if (holdingExclusive)
        {
            current.Guard.ReleaseExclusive(txId);
        }
        else if (holdingShared)
        {
            current.Guard.ReleaseShared();
        }

        Interlocked.Increment(ref _totalOptimisticFallbacks);
        return DescendForWritePessimisticCore(targetKey, txId, intent, effectiveTimeout, fellBackFromOptimistic: true);
    }

    public CrabbingLease DescendForWritePessimistic(
        long targetKey,
        long txId,
        CrabbingTraversalIntent intent,
        TimeSpan? timeout = null)
    {
        ValidateWriteIntent(intent);
        ValidateTxId(txId);
        TimeSpan effectiveTimeout = ResolveTimeout(timeout);
        return DescendForWritePessimisticCore(targetKey, txId, intent, effectiveTimeout, fellBackFromOptimistic: false);
    }

    public void RecordLeafMutation(CrabbingLease lease, int keyCountDelta)
    {
        ArgumentNullException.ThrowIfNull(lease);
        if (lease.Intent == CrabbingTraversalIntent.Read)
        {
            throw new StrataStorageException("ST8201", "Cannot mutate a leaf under a Read crabbing lease.");
        }

        lock (_topologyLock)
        {
            ActiveLeaseRecord record = GetActiveLeaseOrThrow(lease);
            (BTreeLatchNode leaf, CrabbingLatchMode mode) = record.HeldNodes[^1];
            if (!leaf.IsLeaf || mode != CrabbingLatchMode.Exclusive)
            {
                throw new StrataStorageException("ST8204", "Leaf exclusive latch is required to record mutation.");
            }

            int updatedCount = leaf.KeyCount + keyCountDelta;
            if (updatedCount < 0 || updatedCount > leaf.MaxKeys)
            {
                throw new StrataStorageException(
                    "ST8206",
                    $"Leaf {leaf.PageId.Value} key count {updatedCount} exceeds bounds [0..{leaf.MaxKeys}]; split or merge required.");
            }

            leaf.KeyCount = updatedCount;
            leaf.StructuralVersion += 1;
            Interlocked.Increment(ref _totalMutationsRecorded);
        }
    }

    public void ApplyLeafSplit(
        CrabbingLease lease,
        PageId fullLeafId,
        PageId newRightLeafId,
        long separatorKey,
        int leftKeyCount,
        int rightKeyCount,
        PageId? newRootPageId = null)
    {
        ArgumentNullException.ThrowIfNull(lease);
        if (!fullLeafId.IsValid || !newRightLeafId.IsValid)
        {
            throw new ArgumentOutOfRangeException(nameof(fullLeafId), "Leaf PageIds must be valid.");
        }
        if (fullLeafId == newRightLeafId)
        {
            throw new StrataStorageException("ST8202", "Split target right leaf PageId must differ from left leaf.");
        }

        lock (_topologyLock)
        {
            ActiveLeaseRecord record = GetActiveLeaseOrThrow(lease);
            if (_nodes.ContainsKey(newRightLeafId.Value))
            {
                throw new StrataStorageException("ST8202", $"PageId {newRightLeafId.Value} is already registered.");
            }

            int leafIndex = -1;
            for (int i = 0; i < record.HeldNodes.Count; i++)
            {
                if (record.HeldNodes[i].Node.PageId == fullLeafId)
                {
                    leafIndex = i;
                    break;
                }
            }
            if (leafIndex < 0 || record.HeldNodes[leafIndex].Mode != CrabbingLatchMode.Exclusive)
            {
                throw new StrataStorageException(
                    "ST8204",
                    $"Lease {lease.LeaseId} does not hold an exclusive latch on leaf {fullLeafId.Value}.");
            }

            BTreeLatchNode leftLeaf = record.HeldNodes[leafIndex].Node;
            if (!leftLeaf.IsLeaf)
            {
                throw new StrataStorageException("ST8204", $"Node {fullLeafId.Value} is not a leaf node.");
            }
            ValidateNodeBounds(newRightLeafId, isLeaf: true, rightKeyCount, leftLeaf.MaxKeys, leftLeaf.MinKeys);
            if (leftKeyCount < 0 || leftKeyCount > leftLeaf.MaxKeys)
            {
                throw new ArgumentOutOfRangeException(nameof(leftKeyCount), "Left key count out of bounds.");
            }

            BTreeLatchNode rightLeaf = new(
                newRightLeafId,
                isLeaf: true,
                rightKeyCount,
                leftLeaf.MaxKeys,
                leftLeaf.MinKeys,
                new List<long>(),
                new List<PageId>());

            if (fullLeafId.Value == _rootPageIdValue)
            {
                if (!newRootPageId.HasValue || !newRootPageId.Value.IsValid)
                {
                    throw new StrataStorageException(
                        "ST8207",
                        "Splitting the root leaf requires a valid newRootPageId.");
                }
                PageId newRootId = newRootPageId.Value;
                if (newRootId == fullLeafId || newRootId == newRightLeafId || _nodes.ContainsKey(newRootId.Value))
                {
                    throw new StrataStorageException("ST8202", $"Invalid or duplicate new root PageId {newRootId.Value}.");
                }

                BTreeLatchNode newRoot = new(
                    newRootId,
                    isLeaf: false,
                    keyCount: 1,
                    leftLeaf.MaxKeys,
                    leftLeaf.MinKeys,
                    new List<long> { separatorKey },
                    new List<PageId> { fullLeafId, newRightLeafId });

                leftLeaf.KeyCount = leftKeyCount;
                leftLeaf.StructuralVersion += 1;
                _nodes[newRightLeafId.Value] = rightLeaf;
                _nodes[newRootId.Value] = newRoot;
                Volatile.Write(ref _rootPageIdValue, newRootId.Value);
                Interlocked.Increment(ref _treeEpoch);
                Interlocked.Increment(ref _totalSplitsCoordinated);
                return;
            }

            if (leafIndex == 0 || record.HeldNodes[leafIndex - 1].Mode != CrabbingLatchMode.Exclusive)
            {
                throw new StrataStorageException(
                    "ST8204",
                    $"Splitting non-root leaf {fullLeafId.Value} requires exclusive parent latch held by crabbing.");
            }

            BTreeLatchNode parent = record.HeldNodes[leafIndex - 1].Node;
            if (parent.KeyCount >= parent.MaxKeys)
            {
                throw new StrataStorageException(
                    "ST8206",
                    $"Parent internal node {parent.PageId.Value} is full; internal split propagation required.");
            }

            int childPos = parent.ChildPageIds.IndexOf(fullLeafId);
            if (childPos < 0)
            {
                throw new StrataStorageException(
                    "ST8204",
                    $"Node {parent.PageId.Value} is not the topological parent of {fullLeafId.Value}.");
            }

            parent.SeparatorKeys.Insert(childPos, separatorKey);
            parent.ChildPageIds.Insert(childPos + 1, newRightLeafId);
            parent.KeyCount += 1;
            parent.StructuralVersion += 1;
            leftLeaf.KeyCount = leftKeyCount;
            leftLeaf.StructuralVersion += 1;
            _nodes[newRightLeafId.Value] = rightLeaf;
            Interlocked.Increment(ref _totalSplitsCoordinated);
        }
    }

    public IReadOnlyList<CrabbingHeldNode> GetHeldNodes(CrabbingLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        lock (_topologyLock)
        {
            if (lease.IsReleased || !_activeLeases.TryGetValue(lease.LeaseId, out ActiveLeaseRecord? record))
            {
                return Array.Empty<CrabbingHeldNode>();
            }
            return record.HeldNodes
                .Select(static h => new CrabbingHeldNode(
                    h.Node.PageId,
                    h.Mode,
                    h.Node.IsLeaf,
                    h.Node.KeyCount,
                    h.Node.StructuralVersion))
                .ToArray();
        }
    }

    public void ReleaseLease(CrabbingLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        if (!lease.TryMarkReleased())
        {
            return;
        }

        ActiveLeaseRecord? record;
        lock (_topologyLock)
        {
            _activeLeases.Remove(lease.LeaseId, out record);
        }

        if (record is null)
        {
            return;
        }

        for (int i = record.HeldNodes.Count - 1; i >= 0; i--)
        {
            (BTreeLatchNode node, CrabbingLatchMode mode) = record.HeldNodes[i];
            if (mode == CrabbingLatchMode.Shared)
            {
                node.Guard.ReleaseShared();
            }
            else
            {
                node.Guard.ReleaseExclusive(record.TxId);
            }
        }
    }

    public CrabbingNodeSnapshot GetNodeSnapshot(PageId pageId)
    {
        lock (_topologyLock)
        {
            if (!_nodes.TryGetValue(pageId.Value, out BTreeLatchNode? node))
            {
                throw new StrataStorageException("ST8203", $"B-Tree node {pageId.Value} is not registered.");
            }
            return new CrabbingNodeSnapshot(
                node.PageId,
                node.IsLeaf,
                node.KeyCount,
                node.MaxKeys,
                node.MinKeys,
                node.StructuralVersion,
                node.SeparatorKeys.ToArray(),
                node.ChildPageIds.ToArray(),
                node.Guard.GetSnapshot());
        }
    }

    public CrabbingLatchMetrics GetMetrics()
    {
        lock (_topologyLock)
        {
            return new CrabbingLatchMetrics(
                RegisteredNodes: _nodes.Count,
                RootPageId: new PageId(_rootPageIdValue),
                TreeEpoch: Interlocked.Read(ref _treeEpoch),
                TotalReadTraversals: Interlocked.Read(ref _totalReadTraversals),
                TotalOptimisticWrites: Interlocked.Read(ref _totalOptimisticWrites),
                TotalOptimisticFallbacks: Interlocked.Read(ref _totalOptimisticFallbacks),
                TotalPessimisticWrites: Interlocked.Read(ref _totalPessimisticWrites),
                TotalEarlyAncestorReleases: Interlocked.Read(ref _totalEarlyAncestorReleases),
                TotalSplitsCoordinated: Interlocked.Read(ref _totalSplitsCoordinated),
                TotalMutationsRecorded: Interlocked.Read(ref _totalMutationsRecorded),
                ActiveLeases: _activeLeases.Count);
        }
    }

    private CrabbingLease DescendForWritePessimisticCore(
        long targetKey,
        long txId,
        CrabbingTraversalIntent intent,
        TimeSpan timeout,
        bool fellBackFromOptimistic)
    {
        (BTreeLatchNode rootNode, int rootRetries) = AcquireValidatedRootExclusive(txId, timeout);
        List<(BTreeLatchNode Node, CrabbingLatchMode Mode)> held = new() { (rootNode, CrabbingLatchMode.Exclusive) };
        int nodesLatched = 1;
        int earlyReleases = 0;

        try
        {
            BTreeLatchNode current = rootNode;
            while (!current.IsLeaf)
            {
                BTreeLatchNode child = ResolveChildNode(current, targetKey);
                child.Guard.AcquireExclusiveOrThrow(txId, timeout);
                nodesLatched += 1;
                held.Add((child, CrabbingLatchMode.Exclusive));

                if (child.IsSafeFor(intent))
                {
                    int ancestorsToRelease = held.Count - 1;
                    for (int i = 0; i < ancestorsToRelease; i++)
                    {
                        held[i].Node.Guard.ReleaseExclusive(txId);
                        earlyReleases += 1;
                    }
                    held.RemoveRange(0, ancestorsToRelease);
                }
                current = child;
            }

            Interlocked.Increment(ref _totalPessimisticWrites);
            Interlocked.Add(ref _totalEarlyAncestorReleases, earlyReleases);

            CrabbingDescentStats stats = new(
                nodesLatched,
                earlyReleases,
                rootRetries,
                UsedOptimisticPath: false,
                FellBackToPessimistic: fellBackFromOptimistic,
                current.PageId);
            return RegisterLease(txId, intent, held, stats);
        }
        catch
        {
            for (int i = held.Count - 1; i >= 0; i--)
            {
                held[i].Node.Guard.ReleaseExclusive(txId);
            }
            throw;
        }
    }

    private (BTreeLatchNode Root, int Retries) AcquireValidatedRootShared(TimeSpan timeout)
    {
        for (int attempt = 0; attempt < MaxRootRetries; attempt++)
        {
            BTreeLatchNode root = GetCurrentRootNode();
            root.Guard.AcquireSharedOrThrow(timeout);
            if (Volatile.Read(ref _rootPageIdValue) == root.PageId.Value)
            {
                return (root, attempt);
            }
            root.Guard.ReleaseShared();
        }
        throw new StrataStorageException("ST8205", "Exceeded maximum root validation retries during shared crabbing.");
    }

    private (BTreeLatchNode Root, int Retries) AcquireValidatedRootExclusive(long txId, TimeSpan timeout)
    {
        for (int attempt = 0; attempt < MaxRootRetries; attempt++)
        {
            BTreeLatchNode root = GetCurrentRootNode();
            root.Guard.AcquireExclusiveOrThrow(txId, timeout);
            if (Volatile.Read(ref _rootPageIdValue) == root.PageId.Value)
            {
                return (root, attempt);
            }
            root.Guard.ReleaseExclusive(txId);
        }
        throw new StrataStorageException("ST8205", "Exceeded maximum root validation retries during exclusive crabbing.");
    }

    private BTreeLatchNode GetCurrentRootNode()
    {
        lock (_topologyLock)
        {
            return _nodes[_rootPageIdValue];
        }
    }

    private BTreeLatchNode ResolveChildNode(BTreeLatchNode parent, long searchKey)
    {
        lock (_topologyLock)
        {
            int idx = UpperBound(parent.SeparatorKeys, searchKey);
            PageId childId = parent.ChildPageIds[idx];
            if (!_nodes.TryGetValue(childId.Value, out BTreeLatchNode? child))
            {
                throw new StrataStorageException(
                    "ST8203",
                    $"Missing child node {childId.Value} referenced by internal node {parent.PageId.Value}.");
            }
            return child;
        }
    }

    private CrabbingLease RegisterLease(
        long txId,
        CrabbingTraversalIntent intent,
        List<(BTreeLatchNode Node, CrabbingLatchMode Mode)> heldNodes,
        CrabbingDescentStats stats)
    {
        long leaseId = Interlocked.Increment(ref _nextLeaseId);
        CrabbingLease lease = new(this, leaseId, txId, intent, stats);
        lock (_topologyLock)
        {
            _activeLeases[leaseId] = new ActiveLeaseRecord(leaseId, txId, intent, heldNodes);
        }
        return lease;
    }

    private ActiveLeaseRecord GetActiveLeaseOrThrow(CrabbingLease lease)
    {
        if (lease.IsReleased || !_activeLeases.TryGetValue(lease.LeaseId, out ActiveLeaseRecord? record))
        {
            throw new StrataStorageException("ST8204", $"Crabbing lease {lease.LeaseId} is not active.");
        }
        return record;
    }

    private TimeSpan ResolveTimeout(TimeSpan? timeout)
    {
        if (!timeout.HasValue)
        {
            return _defaultTimeout;
        }
        if (timeout.Value < TimeSpan.Zero && timeout.Value != Timeout.InfiniteTimeSpan)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "Timeout cannot be negative.");
        }
        return timeout.Value;
    }

    private static int UpperBound(List<long> keys, long searchKey)
    {
        int low = 0;
        int high = keys.Count;
        while (low < high)
        {
            int mid = low + ((high - low) / 2);
            if (keys[mid] <= searchKey)
            {
                low = mid + 1;
            }
            else
            {
                high = mid;
            }
        }
        return low;
    }

    private static void ValidateNodeBounds(PageId pageId, bool isLeaf, int keyCount, int maxKeys, int minKeys)
    {
        if (!pageId.IsValid)
        {
            throw new ArgumentOutOfRangeException(nameof(pageId), "Node PageId must be valid.");
        }
        if (maxKeys < 2)
        {
            throw new ArgumentOutOfRangeException(nameof(maxKeys), "MaxKeys must be at least 2.");
        }
        if (minKeys < 0 || minKeys > maxKeys / 2)
        {
            throw new ArgumentOutOfRangeException(nameof(minKeys), "MinKeys must be in [0 .. MaxKeys / 2].");
        }
        if (keyCount < 0 || keyCount > maxKeys)
        {
            throw new ArgumentOutOfRangeException(
                nameof(keyCount),
                $"KeyCount {keyCount} for {(isLeaf ? "leaf" : "internal")} node must be in [0..{maxKeys}].");
        }
    }

    private static void ValidateWriteIntent(CrabbingTraversalIntent intent)
    {
        if (intent != CrabbingTraversalIntent.Insert && intent != CrabbingTraversalIntent.Delete)
        {
            throw new StrataStorageException(
                "ST8201",
                $"Write descent requires Insert or Delete intent (received {intent}).");
        }
    }

    private static void ValidateTxId(long txId)
    {
        if (txId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(txId), $"Transaction id must be positive (received {txId}).");
        }
    }
}
