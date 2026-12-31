using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Strata.Core.Distributed.Routing;

public enum CatalogChangeKind
{
    ShardAdded,
    ShardUpdated,
    ShardRemoved,
    TableCreated,
    TableDropped,
    EpochAdvanced
}

public sealed record CatalogDeltaEntry(
    long Version,
    CatalogChangeKind Kind,
    string TableName,
    string? ShardId,
    string Payload,
    long TimestampMs,
    ulong Checksum);

public sealed record CatalogDeltaBatch(
    long FromVersion,
    long CurrentVersion,
    bool RequiresFullSnapshot,
    IReadOnlyList<CatalogDeltaEntry> Entries);

public sealed record CatalogSnapshot(
    long Version,
    string SourceNodeId,
    IReadOnlyList<CatalogDeltaEntry> Entries,
    ulong SnapshotChecksum,
    long CreatedAtMs);

public sealed record SyncAckResult(
    string SourceNodeId,
    long PreviousVersion,
    long AppliedVersion,
    int AppliedCount,
    int SkippedDuplicateCount,
    bool ConflictDetected,
    string? ConflictReason);

public sealed class GlobalCatalogSync
{
    private readonly string _localNodeId;
    private readonly int _maxRetainedDeltas;
    private readonly List<CatalogDeltaEntry> _deltaLog = new();
    private readonly Dictionary<string, Dictionary<string, string>> _catalogState = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _peerVersions = new(StringComparer.Ordinal);
    private long _version;
    private long _retainedFloorVersion;

    public GlobalCatalogSync(string localNodeId, int maxRetainedDeltas = 512)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(localNodeId);
        if (maxRetainedDeltas < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxRetainedDeltas), "MaxRetainedDeltas must be positive.");
        }
        _localNodeId = localNodeId;
        _maxRetainedDeltas = maxRetainedDeltas;
    }

    public string LocalNodeId => _localNodeId;
    public long CurrentVersion => _version;
    public long RetainedFloorVersion => _retainedFloorVersion;
    public int RetainedDeltaCount => _deltaLog.Count;

    public CatalogDeltaEntry AppendChange(
        CatalogChangeKind kind,
        string tableName,
        string? shardId,
        string payload,
        long timestampMs)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        ArgumentNullException.ThrowIfNull(payload);

        long nextVersion = _version + 1;
        ulong checksum = ComputeEntryChecksum(nextVersion, kind, tableName, shardId, payload, timestampMs);
        CatalogDeltaEntry entry = new(nextVersion, kind, tableName, shardId, payload, timestampMs, checksum);

        ApplyEntryToState(entry);
        _deltaLog.Add(entry);
        _version = nextVersion;
        _peerVersions[_localNodeId] = _version;
        TrimLogIfNeeded();
        return entry;
    }

    public CatalogDeltaBatch BuildDeltaSince(long knownVersion)
    {
        if (knownVersion < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(knownVersion), "Known version cannot be negative.");
        }
        if (knownVersion < _retainedFloorVersion)
        {
            return new CatalogDeltaBatch(knownVersion, _version, RequiresFullSnapshot: true, []);
        }

        List<CatalogDeltaEntry> entries = _deltaLog
            .Where(e => e.Version > knownVersion)
            .OrderBy(e => e.Version)
            .ToList();

        return new CatalogDeltaBatch(knownVersion, _version, RequiresFullSnapshot: false, entries);
    }

    public SyncAckResult ApplyDelta(
        long peerReportedVersion,
        IReadOnlyList<CatalogDeltaEntry> deltas,
        string sourceNodeId)
    {
        ArgumentNullException.ThrowIfNull(deltas);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceNodeId);

        long previous = _version;
        int applied = 0;
        int skipped = 0;

        foreach (CatalogDeltaEntry entry in deltas.OrderBy(e => e.Version))
        {
            if (!VerifyEntryChecksum(entry))
            {
                throw new InvalidOperationException(
                    $"Checksum mismatch detected for catalog delta version {entry.Version} from '{sourceNodeId}'.");
            }

            if (entry.Version <= _version)
            {
                CatalogDeltaEntry? existing = _deltaLog.FirstOrDefault(e => e.Version == entry.Version);
                if (existing is not null && existing.Checksum != entry.Checksum)
                {
                    return new SyncAckResult(
                        sourceNodeId,
                        previous,
                        _version,
                        applied,
                        skipped,
                        ConflictDetected: true,
                        ConflictReason: $"Conflicting checksum at version {entry.Version}.");
                }

                skipped++;
                continue;
            }

            if (entry.Version > _version + 1)
            {
                return new SyncAckResult(
                    sourceNodeId,
                    previous,
                    _version,
                    applied,
                    skipped,
                    ConflictDetected: true,
                    ConflictReason: $"Version gap detected: expected {_version + 1}, received {entry.Version}.");
            }

            ApplyEntryToState(entry);
            _deltaLog.Add(entry);
            _version = entry.Version;
            applied++;
            TrimLogIfNeeded();
        }

        _peerVersions[_localNodeId] = _version;
        _peerVersions[sourceNodeId] = Math.Max(_peerVersions.GetValueOrDefault(sourceNodeId), peerReportedVersion);
        return new SyncAckResult(sourceNodeId, previous, _version, applied, skipped, false, null);
    }

    public CatalogSnapshot CreateSnapshot(long createdAtMs)
    {
        List<CatalogDeltaEntry> entries = new();
        long snapVersion = _version;

        foreach (var (tableName, shards) in _catalogState.OrderBy(kvp => kvp.Key, StringComparer.Ordinal))
        {
            ulong tblChecksum = ComputeEntryChecksum(snapVersion, CatalogChangeKind.TableCreated, tableName, null, "", createdAtMs);
            entries.Add(new CatalogDeltaEntry(snapVersion, CatalogChangeKind.TableCreated, tableName, null, "", createdAtMs, tblChecksum));

            foreach (var (shardId, payload) in shards.OrderBy(kvp => kvp.Key, StringComparer.Ordinal))
            {
                ulong checksum = ComputeEntryChecksum(snapVersion, CatalogChangeKind.ShardAdded, tableName, shardId, payload, createdAtMs);
                entries.Add(new CatalogDeltaEntry(snapVersion, CatalogChangeKind.ShardAdded, tableName, shardId, payload, createdAtMs, checksum));
            }
        }

        ulong snapshotChecksum = ComputeSnapshotChecksum(snapVersion, entries);
        return new CatalogSnapshot(snapVersion, _localNodeId, entries, snapshotChecksum, createdAtMs);
    }

    public void InstallSnapshot(CatalogSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (!VerifySnapshotChecksum(snapshot))
        {
            throw new InvalidOperationException(
                $"Snapshot checksum verification failed for version {snapshot.Version} from '{snapshot.SourceNodeId}'.");
        }
        if (snapshot.Version < _version)
        {
            throw new InvalidOperationException(
                $"Cannot install stale snapshot version {snapshot.Version} over current version {_version}.");
        }

        _catalogState.Clear();
        foreach (CatalogDeltaEntry entry in snapshot.Entries)
        {
            if (!VerifyEntryChecksum(entry))
            {
                throw new InvalidOperationException($"Corrupt entry inside snapshot for table '{entry.TableName}'.");
            }
            ApplyEntryToState(entry);
        }

        _deltaLog.Clear();
        _version = snapshot.Version;
        _retainedFloorVersion = snapshot.Version;
        _peerVersions[_localNodeId] = _version;
        _peerVersions[snapshot.SourceNodeId] = Math.Max(
            _peerVersions.GetValueOrDefault(snapshot.SourceNodeId),
            snapshot.Version);
    }

    public string? GetShardPayload(string tableName, string shardId)
    {
        if (!_catalogState.TryGetValue(tableName, out Dictionary<string, string>? shards))
        {
            return null;
        }
        return shards.TryGetValue(shardId, out string? payload) ? payload : null;
    }

    public bool HasTable(string tableName) => _catalogState.ContainsKey(tableName);

    public long GetQuorumVersion(int quorumSize)
    {
        if (quorumSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(quorumSize), "Quorum size must be positive.");
        }
        if (_peerVersions.Count < quorumSize)
        {
            return 0;
        }

        return _peerVersions.Values
            .OrderByDescending(v => v)
            .ElementAt(quorumSize - 1);
    }

    public static bool VerifyEntryChecksum(CatalogDeltaEntry entry)
    {
        ulong expected = ComputeEntryChecksum(
            entry.Version, entry.Kind, entry.TableName, entry.ShardId, entry.Payload, entry.TimestampMs);
        return entry.Checksum == expected;
    }

    public static bool VerifySnapshotChecksum(CatalogSnapshot snapshot)
    {
        ulong expected = ComputeSnapshotChecksum(snapshot.Version, snapshot.Entries);
        return snapshot.SnapshotChecksum == expected;
    }

    private void ApplyEntryToState(CatalogDeltaEntry entry)
    {
        switch (entry.Kind)
        {
            case CatalogChangeKind.TableCreated:
                if (!_catalogState.ContainsKey(entry.TableName))
                {
                    _catalogState[entry.TableName] = new Dictionary<string, string>(StringComparer.Ordinal);
                }
                break;
            case CatalogChangeKind.TableDropped:
                _catalogState.Remove(entry.TableName);
                break;
            case CatalogChangeKind.ShardAdded:
            case CatalogChangeKind.ShardUpdated:
                if (string.IsNullOrWhiteSpace(entry.ShardId))
                {
                    throw new InvalidOperationException($"ShardId is required for {entry.Kind}.");
                }
                if (!_catalogState.TryGetValue(entry.TableName, out Dictionary<string, string>? shards))
                {
                    shards = new Dictionary<string, string>(StringComparer.Ordinal);
                    _catalogState[entry.TableName] = shards;
                }
                shards[entry.ShardId] = entry.Payload;
                break;
            case CatalogChangeKind.ShardRemoved:
                if (entry.ShardId is not null && _catalogState.TryGetValue(entry.TableName, out Dictionary<string, string>? existing))
                {
                    existing.Remove(entry.ShardId);
                }
                break;
            case CatalogChangeKind.EpochAdvanced:
                break;
        }
    }

    private void TrimLogIfNeeded()
    {
        while (_deltaLog.Count > _maxRetainedDeltas)
        {
            CatalogDeltaEntry removed = _deltaLog[0];
            _deltaLog.RemoveAt(0);
            _retainedFloorVersion = removed.Version;
        }
    }

    private static ulong ComputeEntryChecksum(
        long version,
        CatalogChangeKind kind,
        string tableName,
        string? shardId,
        string payload,
        long timestampMs)
    {
        string canonical = $"{version}|{(int)kind}|{tableName}|{shardId ?? ""}|{payload}|{timestampMs}";
        return Fnv1a64(canonical);
    }

    private static ulong ComputeSnapshotChecksum(long version, IReadOnlyList<CatalogDeltaEntry> entries)
    {
        StringBuilder sb = new();
        sb.Append(version).Append('|');
        foreach (CatalogDeltaEntry entry in entries)
        {
            sb.Append(entry.Checksum).Append(';');
        }
        return Fnv1a64(sb.ToString());
    }

    private static ulong Fnv1a64(string text)
    {
        const ulong offsetBasis = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;
        ulong hash = offsetBasis;
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        foreach (byte b in bytes)
        {
            hash ^= b;
            hash *= prime;
        }
        return hash;
    }
}
