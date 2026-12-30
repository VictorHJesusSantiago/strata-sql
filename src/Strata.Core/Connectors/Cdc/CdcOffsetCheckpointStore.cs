using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Strata.Core.Connectors.Cdc;

public sealed record CdcCheckpointEntry(
    string ConnectorId,
    string PartitionKey,
    long CommittedLsn,
    long CommittedOffset,
    long EventCount,
    string Checksum,
    DateTimeOffset UpdatedAtUtc,
    int Version);

public sealed class CdcOffsetCheckpointStore
{
    private readonly object _sync = new();
    private readonly int _maxHistoryPerPartition;
    private readonly Dictionary<string, CdcCheckpointEntry> _current = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<CdcCheckpointEntry>> _history = new(StringComparer.Ordinal);

    public CdcOffsetCheckpointStore(int maxHistoryPerPartition = 16)
    {
        if (maxHistoryPerPartition < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxHistoryPerPartition), "History limit must be at least 1.");
        }

        _maxHistoryPerPartition = maxHistoryPerPartition;
    }

    public CdcCheckpointEntry Commit(
        string connectorId,
        string partitionKey,
        long lsn,
        long offset,
        long eventCountDelta = 1,
        bool allowRegression = false,
        DateTimeOffset? updatedAtUtc = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectorId);
        ArgumentException.ThrowIfNullOrWhiteSpace(partitionKey);
        if (lsn < 0 || offset < 0)
        {
            throw new ArgumentOutOfRangeException(lsn < 0 ? nameof(lsn) : nameof(offset), "LSN and offset must be non-negative.");
        }

        if (eventCountDelta < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(eventCountDelta), "Event count delta cannot be negative.");
        }

        string key = BuildCompositeKey(connectorId, partitionKey);
        lock (_sync)
        {
            _current.TryGetValue(key, out CdcCheckpointEntry? existing);
            if (existing is not null && !allowRegression)
            {
                if (lsn < existing.CommittedLsn)
                {
                    throw new InvalidOperationException(
                        $"Checkpoint LSN regression rejected for '{key}': {lsn} < {existing.CommittedLsn}.");
                }

                if (lsn == existing.CommittedLsn && offset < existing.CommittedOffset)
                {
                    throw new InvalidOperationException(
                        $"Checkpoint offset regression rejected for '{key}': {offset} < {existing.CommittedOffset}.");
                }
            }

            int nextVersion = existing is null ? 1 : existing.Version + 1;
            long totalEvents = existing is null ? eventCountDelta : existing.EventCount + eventCountDelta;
            DateTimeOffset timestamp = updatedAtUtc ?? DateTimeOffset.UtcNow;
            string checksum = ComputeChecksum(connectorId, partitionKey, lsn, offset, totalEvents, nextVersion);

            var entry = new CdcCheckpointEntry(
                connectorId,
                partitionKey,
                lsn,
                offset,
                totalEvents,
                checksum,
                timestamp,
                nextVersion);

            SaveEntryLocked(key, entry);
            return entry;
        }
    }

    public bool CompareAndSwap(
        string connectorId,
        string partitionKey,
        int expectedVersion,
        long newLsn,
        long newOffset,
        long eventCountDelta = 1)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectorId);
        ArgumentException.ThrowIfNullOrWhiteSpace(partitionKey);
        string key = BuildCompositeKey(connectorId, partitionKey);
        lock (_sync)
        {
            int currentVersion = _current.TryGetValue(key, out CdcCheckpointEntry? existing) ? existing.Version : 0;
            if (currentVersion != expectedVersion)
            {
                return false;
            }

            int nextVersion = currentVersion + 1;
            long totalEvents = (existing?.EventCount ?? 0) + Math.Max(0, eventCountDelta);
            string checksum = ComputeChecksum(connectorId, partitionKey, newLsn, newOffset, totalEvents, nextVersion);
            var updated = new CdcCheckpointEntry(
                connectorId,
                partitionKey,
                newLsn,
                newOffset,
                totalEvents,
                checksum,
                DateTimeOffset.UtcNow,
                nextVersion);
            SaveEntryLocked(key, updated);
            return true;
        }
    }

    public bool TryGetCheckpoint(string connectorId, string partitionKey, out CdcCheckpointEntry? entry)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectorId);
        ArgumentException.ThrowIfNullOrWhiteSpace(partitionKey);
        lock (_sync)
        {
            return _current.TryGetValue(BuildCompositeKey(connectorId, partitionKey), out entry);
        }
    }

    public CdcCheckpointEntry GetCheckpoint(string connectorId, string partitionKey)
    {
        if (TryGetCheckpoint(connectorId, partitionKey, out CdcCheckpointEntry? entry) && entry is not null)
        {
            return entry;
        }

        throw new KeyNotFoundException($"Checkpoint not found for '{connectorId}/{partitionKey}'.");
    }

    public IReadOnlyList<CdcCheckpointEntry> ListCheckpoints(string? connectorId = null)
    {
        lock (_sync)
        {
            IEnumerable<CdcCheckpointEntry> query = _current.Values;
            if (!string.IsNullOrWhiteSpace(connectorId))
            {
                query = query.Where(e => string.Equals(e.ConnectorId, connectorId, StringComparison.Ordinal));
            }

            return query
                .OrderBy(e => e.ConnectorId, StringComparer.Ordinal)
                .ThenBy(e => e.PartitionKey, StringComparer.Ordinal)
                .ToList();
        }
    }

    public IReadOnlyList<CdcCheckpointEntry> GetHistory(string connectorId, string partitionKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectorId);
        ArgumentException.ThrowIfNullOrWhiteSpace(partitionKey);
        lock (_sync)
        {
            return _history.TryGetValue(BuildCompositeKey(connectorId, partitionKey), out List<CdcCheckpointEntry>? list)
                ? list.ToList()
                : Array.Empty<CdcCheckpointEntry>();
        }
    }

    public bool RemoveCheckpoint(string connectorId, string partitionKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectorId);
        ArgumentException.ThrowIfNullOrWhiteSpace(partitionKey);
        string key = BuildCompositeKey(connectorId, partitionKey);
        lock (_sync)
        {
            _history.Remove(key);
            return _current.Remove(key);
        }
    }

    public int PruneStale(TimeSpan maxAge, DateTimeOffset nowUtc)
    {
        if (maxAge < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(maxAge), "Max age cannot be negative.");
        }

        DateTimeOffset cutoff = nowUtc - maxAge;
        lock (_sync)
        {
            List<string> staleKeys = _current
                .Where(pair => pair.Value.UpdatedAtUtc < cutoff)
                .Select(pair => pair.Key)
                .ToList();

            foreach (string key in staleKeys)
            {
                _current.Remove(key);
                _history.Remove(key);
            }

            return staleKeys.Count;
        }
    }

    public static bool VerifyIntegrity(CdcCheckpointEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        string expected = ComputeChecksum(
            entry.ConnectorId,
            entry.PartitionKey,
            entry.CommittedLsn,
            entry.CommittedOffset,
            entry.EventCount,
            entry.Version);
        return string.Equals(expected, entry.Checksum, StringComparison.OrdinalIgnoreCase);
    }

    public bool VerifyAll()
    {
        lock (_sync)
        {
            return _current.Values.All(VerifyIntegrity);
        }
    }

    public void SaveToFile(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        string? dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        List<CdcCheckpointEntry> snapshot;
        lock (_sync)
        {
            snapshot = _current.Values.ToList();
        }

        string tempPath = filePath + ".tmp";
        string json = JsonSerializer.Serialize(snapshot, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(tempPath, json, Encoding.UTF8);
        File.Move(tempPath, filePath, overwrite: true);
    }

    public int LoadFromFile(string filePath, bool validateChecksums = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        if (!File.Exists(filePath))
        {
            throw new FileNotFoundException("Checkpoint store file does not exist.", filePath);
        }

        string json = File.ReadAllText(filePath, Encoding.UTF8);
        List<CdcCheckpointEntry>? entries = JsonSerializer.Deserialize<List<CdcCheckpointEntry>>(json);
        if (entries is null)
        {
            throw new InvalidDataException("Checkpoint file did not contain a valid JSON array.");
        }

        if (validateChecksums)
        {
            foreach (CdcCheckpointEntry entry in entries)
            {
                if (!VerifyIntegrity(entry))
                {
                    throw new InvalidDataException(
                        $"Checksum mismatch for checkpoint '{entry.ConnectorId}/{entry.PartitionKey}'.");
                }
            }
        }

        lock (_sync)
        {
            _current.Clear();
            _history.Clear();
            foreach (CdcCheckpointEntry entry in entries)
            {
                SaveEntryLocked(BuildCompositeKey(entry.ConnectorId, entry.PartitionKey), entry);
            }

            return entries.Count;
        }
    }

    private void SaveEntryLocked(string key, CdcCheckpointEntry entry)
    {
        _current[key] = entry;
        if (!_history.TryGetValue(key, out List<CdcCheckpointEntry>? list))
        {
            list = new List<CdcCheckpointEntry>();
            _history[key] = list;
        }

        list.Add(entry);
        while (list.Count > _maxHistoryPerPartition)
        {
            list.RemoveAt(0);
        }
    }

    private static string BuildCompositeKey(string connectorId, string partitionKey) =>
        $"{connectorId}\u001f{partitionKey}";

    private static string ComputeChecksum(
        string connectorId,
        string partitionKey,
        long lsn,
        long offset,
        long eventCount,
        int version)
    {
        string payload = $"{connectorId}|{partitionKey}|{lsn}|{offset}|{eventCount}|{version}";
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(payload));
        return Convert.ToHexString(hash);
    }
}
