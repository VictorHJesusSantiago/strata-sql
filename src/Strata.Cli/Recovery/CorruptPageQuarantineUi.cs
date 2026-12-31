using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Strata.Cli.Recovery;

public enum QuarantineStatus
{
    Quarantined,
    Restored,
    Purged
}

public sealed record QuarantinedPageEntry(
    string QuarantineId,
    string TableName,
    long PageNumber,
    long OriginalOffset,
    long SizeBytes,
    string Sha256Hex,
    string Reason,
    DateTimeOffset QuarantinedUtc,
    QuarantineStatus Status,
    string PayloadFileName);

public sealed record QuarantineStats(
    int TotalEntries,
    int QuarantinedCount,
    int RestoredCount,
    int PurgedCount,
    long ActiveQuarantinedBytes,
    int AffectedTableCount);

public sealed class CorruptPageQuarantineUi
{
    private const string IndexFileName = "quarantine-index.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly string _quarantineDirectory;
    private readonly string _indexPath;

    public CorruptPageQuarantineUi(string quarantineDirectory)
    {
        if (string.IsNullOrWhiteSpace(quarantineDirectory))
        {
            throw new ArgumentException("Quarantine directory cannot be empty.", nameof(quarantineDirectory));
        }

        _quarantineDirectory = Path.GetFullPath(quarantineDirectory);
        _indexPath = Path.Combine(_quarantineDirectory, IndexFileName);
    }

    public string QuarantineDirectory => _quarantineDirectory;

    public QuarantinedPageEntry QuarantinePage(
        string tableName,
        long pageNumber,
        long originalOffset,
        byte[] payload,
        string reason)
    {
        if (string.IsNullOrWhiteSpace(tableName))
        {
            throw new ArgumentException("Table name cannot be empty.", nameof(tableName));
        }

        if (pageNumber < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(pageNumber), "Page number cannot be negative.");
        }

        if (originalOffset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(originalOffset), "Original offset cannot be negative.");
        }

        ArgumentNullException.ThrowIfNull(payload);
        if (payload.Length == 0)
        {
            throw new ArgumentException("Payload cannot be empty.", nameof(payload));
        }

        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new ArgumentException("Quarantine reason cannot be empty.", nameof(reason));
        }

        Directory.CreateDirectory(_quarantineDirectory);

        string id = $"qp-{Guid.NewGuid():N}";
        string payloadFileName = $"{id}.qpage";
        string payloadPath = Path.Combine(_quarantineDirectory, payloadFileName);
        string tempPath = $"{payloadPath}.tmp";

        File.WriteAllBytes(tempPath, payload);
        File.Move(tempPath, payloadPath, overwrite: true);

        string sha256 = ComputeSha256Hex(payload);
        QuarantinedPageEntry entry = new(
            id,
            tableName.Trim(),
            pageNumber,
            originalOffset,
            payload.LongLength,
            sha256,
            reason.Trim(),
            DateTimeOffset.UtcNow,
            QuarantineStatus.Quarantined,
            payloadFileName);

        List<QuarantinedPageEntry> entries = LoadEntries();
        entries.Add(entry);
        SaveEntries(entries);
        return entry;
    }

    public IReadOnlyList<QuarantinedPageEntry> ListEntries(
        QuarantineStatus? statusFilter = null,
        string? tableFilter = null)
    {
        IEnumerable<QuarantinedPageEntry> query = LoadEntries();
        if (statusFilter.HasValue)
        {
            query = query.Where(e => e.Status == statusFilter.Value);
        }

        if (!string.IsNullOrWhiteSpace(tableFilter))
        {
            string normalized = tableFilter.Trim();
            query = query.Where(e => string.Equals(e.TableName, normalized, StringComparison.OrdinalIgnoreCase));
        }

        return query
            .OrderByDescending(e => e.QuarantinedUtc)
            .ThenBy(e => e.PageNumber)
            .ToList();
    }

    public bool VerifyEntryIntegrity(string quarantineId)
    {
        QuarantinedPageEntry entry = GetRequiredEntry(quarantineId);
        if (entry.Status == QuarantineStatus.Purged)
        {
            return false;
        }

        string payloadPath = Path.Combine(_quarantineDirectory, entry.PayloadFileName);
        if (!File.Exists(payloadPath))
        {
            return false;
        }

        byte[] data = File.ReadAllBytes(payloadPath);
        if (data.LongLength != entry.SizeBytes)
        {
            return false;
        }

        string actualHash = ComputeSha256Hex(data);
        return string.Equals(actualHash, entry.Sha256Hex, StringComparison.OrdinalIgnoreCase);
    }

    public byte[] ReadPayload(string quarantineId)
    {
        QuarantinedPageEntry entry = GetRequiredEntry(quarantineId);
        if (entry.Status == QuarantineStatus.Purged)
        {
            throw new InvalidOperationException($"Quarantined page '{quarantineId}' has been purged.");
        }

        string payloadPath = Path.Combine(_quarantineDirectory, entry.PayloadFileName);
        if (!File.Exists(payloadPath))
        {
            throw new FileNotFoundException($"Quarantine payload file not found for '{quarantineId}'.", payloadPath);
        }

        byte[] data = File.ReadAllBytes(payloadPath);
        string actualHash = ComputeSha256Hex(data);
        if (data.LongLength != entry.SizeBytes || !string.Equals(actualHash, entry.Sha256Hex, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"Quarantine payload integrity check failed for '{quarantineId}'.");
        }

        return data;
    }

    public QuarantinedPageEntry RestorePage(string quarantineId, Stream destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (!destination.CanWrite)
        {
            throw new ArgumentException("Destination stream must be writable.", nameof(destination));
        }

        List<QuarantinedPageEntry> entries = LoadEntries();
        int idx = entries.FindIndex(e => string.Equals(e.QuarantineId, quarantineId, StringComparison.OrdinalIgnoreCase));
        if (idx < 0)
        {
            throw new KeyNotFoundException($"Quarantine entry '{quarantineId}' not found.");
        }

        byte[] payload = ReadPayload(quarantineId);
        if (destination.CanSeek)
        {
            destination.Seek(entries[idx].OriginalOffset, SeekOrigin.Begin);
        }

        destination.Write(payload, 0, payload.Length);
        destination.Flush();

        QuarantinedPageEntry updated = entries[idx] with { Status = QuarantineStatus.Restored };
        entries[idx] = updated;
        SaveEntries(entries);
        return updated;
    }

    public QuarantinedPageEntry PurgeEntry(string quarantineId)
    {
        List<QuarantinedPageEntry> entries = LoadEntries();
        int idx = entries.FindIndex(e => string.Equals(e.QuarantineId, quarantineId, StringComparison.OrdinalIgnoreCase));
        if (idx < 0)
        {
            throw new KeyNotFoundException($"Quarantine entry '{quarantineId}' not found.");
        }

        QuarantinedPageEntry entry = entries[idx];
        string payloadPath = Path.Combine(_quarantineDirectory, entry.PayloadFileName);
        if (File.Exists(payloadPath))
        {
            File.Delete(payloadPath);
        }

        QuarantinedPageEntry updated = entry with { Status = QuarantineStatus.Purged };
        entries[idx] = updated;
        SaveEntries(entries);
        return updated;
    }

    public QuarantineStats ComputeStats()
    {
        List<QuarantinedPageEntry> entries = LoadEntries();
        int quarantined = entries.Count(e => e.Status == QuarantineStatus.Quarantined);
        int restored = entries.Count(e => e.Status == QuarantineStatus.Restored);
        int purged = entries.Count(e => e.Status == QuarantineStatus.Purged);
        long activeBytes = entries
            .Where(e => e.Status == QuarantineStatus.Quarantined)
            .Sum(e => e.SizeBytes);
        int tables = entries
            .Select(e => e.TableName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();

        return new QuarantineStats(entries.Count, quarantined, restored, purged, activeBytes, tables);
    }

    public string RenderTable(QuarantineStatus? statusFilter = null)
    {
        IReadOnlyList<QuarantinedPageEntry> entries = ListEntries(statusFilter);
        StringBuilder sb = new();
        sb.AppendLine("ID                                  | TABLE           | PAGE   | BYTES   | STATUS      | REASON");
        sb.AppendLine(new string('-', 104));

        if (entries.Count == 0)
        {
            sb.AppendLine("(no quarantined pages found)");
            return sb.ToString().TrimEnd();
        }

        foreach (QuarantinedPageEntry entry in entries)
        {
            string table = Truncate(entry.TableName, 15).PadRight(15);
            string reason = Truncate(entry.Reason, 28);
            sb.AppendLine(
                $"{entry.QuarantineId.PadRight(35)} | {table} | {entry.PageNumber,6} | {entry.SizeBytes,7} | {entry.Status.ToString().PadRight(11)} | {reason}");
        }

        QuarantineStats stats = ComputeStats();
        sb.AppendLine(new string('-', 104));
        sb.AppendLine(
            $"Total: {stats.TotalEntries} | Quarantined: {stats.QuarantinedCount} | Restored: {stats.RestoredCount} | Purged: {stats.PurgedCount} | Active Bytes: {stats.ActiveQuarantinedBytes}");
        return sb.ToString().TrimEnd();
    }

    public string RenderEntryDetail(string quarantineId)
    {
        QuarantinedPageEntry entry = GetRequiredEntry(quarantineId);
        bool intact = VerifyEntryIntegrity(quarantineId);

        StringBuilder sb = new();
        sb.AppendLine($"Quarantine ID:   {entry.QuarantineId}");
        sb.AppendLine($"Table:           {entry.TableName}");
        sb.AppendLine($"Page Number:     {entry.PageNumber}");
        sb.AppendLine($"Original Offset: {entry.OriginalOffset}");
        sb.AppendLine($"Size Bytes:      {entry.SizeBytes}");
        sb.AppendLine($"SHA-256:         {entry.Sha256Hex}");
        sb.AppendLine($"Status:          {entry.Status}");
        sb.AppendLine($"Integrity OK:    {(intact ? "YES" : "NO")}");
        sb.AppendLine($"Quarantined UTC: {entry.QuarantinedUtc:O}");
        sb.Append($"Reason:          {entry.Reason}");
        return sb.ToString();
    }

    private QuarantinedPageEntry GetRequiredEntry(string quarantineId)
    {
        if (string.IsNullOrWhiteSpace(quarantineId))
        {
            throw new ArgumentException("Quarantine ID cannot be empty.", nameof(quarantineId));
        }

        List<QuarantinedPageEntry> entries = LoadEntries();
        return entries.FirstOrDefault(e => string.Equals(e.QuarantineId, quarantineId, StringComparison.OrdinalIgnoreCase))
            ?? throw new KeyNotFoundException($"Quarantine entry '{quarantineId}' not found.");
    }

    private List<QuarantinedPageEntry> LoadEntries()
    {
        if (!File.Exists(_indexPath))
        {
            return new List<QuarantinedPageEntry>();
        }

        string json = File.ReadAllText(_indexPath, Encoding.UTF8);
        return JsonSerializer.Deserialize<List<QuarantinedPageEntry>>(json, JsonOptions)
            ?? new List<QuarantinedPageEntry>();
    }

    private void SaveEntries(List<QuarantinedPageEntry> entries)
    {
        Directory.CreateDirectory(_quarantineDirectory);
        string tempIndex = $"{_indexPath}.tmp";
        string json = JsonSerializer.Serialize(entries, JsonOptions);
        File.WriteAllText(tempIndex, json, Encoding.UTF8);
        File.Move(tempIndex, _indexPath, overwrite: true);
    }

    private static string ComputeSha256Hex(byte[] data)
    {
        return Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
    }

    private static string Truncate(string value, int maxLength)
    {
        if (value.Length <= maxLength)
        {
            return value;
        }

        return maxLength <= 3 ? value[..maxLength] : $"{value[..(maxLength - 3)]}...";
    }
}
