using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace Strata.Core.Tenancy.Isolation;

public sealed record SnapshotObjectPayload(
    string Schema,
    string ObjectName,
    string Kind,
    IReadOnlyList<IReadOnlyDictionary<string, string?>> Rows);

public sealed record TenantSnapshotManifest(
    string SnapshotId,
    string TenantId,
    DateTimeOffset CreatedAtUtc,
    int ObjectCount,
    long TotalRowCount,
    string ChecksumSha256,
    IReadOnlyList<string> IncludedObjects,
    bool IsIncremental,
    string? BaseSnapshotId);

public sealed record TenantSnapshotBundle(
    TenantSnapshotManifest Manifest,
    IReadOnlyList<SnapshotObjectPayload> Payloads);

public sealed record SnapshotDiffResult(
    string BaseSnapshotId,
    string TargetSnapshotId,
    IReadOnlyList<string> AddedObjects,
    IReadOnlyList<string> RemovedObjects,
    IReadOnlyList<string> ModifiedObjects);

public sealed class TenantSnapshotExporter
{
    private const string RedactedPlaceholder = "[REDACTED]";
    private static readonly JsonSerializerOptions SerializerOptions = new() { WriteIndented = true };
    private readonly Lock _gate = new();
    private readonly Dictionary<string, List<TenantSnapshotManifest>> _history =
        new(StringComparer.OrdinalIgnoreCase);

    public TenantSnapshotBundle CreateSnapshot(
        string tenantId,
        IEnumerable<SnapshotObjectPayload> payloads,
        IReadOnlySet<string>? redactedColumns = null,
        DateTimeOffset? createdAtUtc = null,
        string? baseSnapshotId = null)
    {
        var normalizedTenant = NormalizeTenantId(tenantId);
        ArgumentNullException.ThrowIfNull(payloads);

        var sanitizedPayloads = payloads
            .Select(p => SanitizePayload(p, redactedColumns))
            .OrderBy(p => $"{p.Schema}.{p.ObjectName}", StringComparer.OrdinalIgnoreCase)
            .ToList();

        var includedObjects = sanitizedPayloads
            .Select(p => $"{p.Schema}.{p.ObjectName}".ToLowerInvariant())
            .ToList();

        var totalRows = sanitizedPayloads.Sum(p => (long)p.Rows.Count);
        var checksum = ComputePayloadChecksum(normalizedTenant, sanitizedPayloads);
        var snapshotId = $"snap_{normalizedTenant}_{Guid.NewGuid():N}";

        var manifest = new TenantSnapshotManifest(
            snapshotId,
            normalizedTenant,
            createdAtUtc ?? DateTimeOffset.UtcNow,
            sanitizedPayloads.Count,
            totalRows,
            checksum,
            includedObjects,
            !string.IsNullOrWhiteSpace(baseSnapshotId),
            string.IsNullOrWhiteSpace(baseSnapshotId) ? null : baseSnapshotId.Trim());

        lock (_gate)
        {
            if (!_history.TryGetValue(normalizedTenant, out var list))
            {
                list = new List<TenantSnapshotManifest>();
                _history[normalizedTenant] = list;
            }

            list.Add(manifest);
        }

        return new TenantSnapshotBundle(manifest, sanitizedPayloads);
    }

    public bool VerifySnapshot(TenantSnapshotBundle bundle, string expectedTenantId)
    {
        ArgumentNullException.ThrowIfNull(bundle);
        var normalizedExpected = NormalizeTenantId(expectedTenantId);
        if (!string.Equals(bundle.Manifest.TenantId, normalizedExpected, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var computed = ComputePayloadChecksum(normalizedExpected, bundle.Payloads);
        return string.Equals(bundle.Manifest.ChecksumSha256, computed, StringComparison.OrdinalIgnoreCase);
    }

    public string SerializeToJson(TenantSnapshotBundle bundle)
    {
        ArgumentNullException.ThrowIfNull(bundle);
        return JsonSerializer.Serialize(bundle, SerializerOptions);
    }

    public TenantSnapshotBundle DeserializeFromJson(string json, string expectedTenantId)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new ArgumentException("Snapshot JSON cannot be null or whitespace.", nameof(json));
        }

        var normalizedExpected = NormalizeTenantId(expectedTenantId);
        var bundle = JsonSerializer.Deserialize<TenantSnapshotBundle>(json, SerializerOptions)
            ?? throw new InvalidDataException("Snapshot JSON could not be deserialized.");

        if (!string.Equals(bundle.Manifest.TenantId, normalizedExpected, StringComparison.OrdinalIgnoreCase))
        {
            throw new UnauthorizedAccessException(
                $"Snapshot belongs to tenant '{bundle.Manifest.TenantId}', not '{normalizedExpected}'.");
        }

        var computed = ComputePayloadChecksum(normalizedExpected, bundle.Payloads);
        if (!string.Equals(bundle.Manifest.ChecksumSha256, computed, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Snapshot checksum verification failed.");
        }

        return bundle;
    }

    public SnapshotDiffResult DiffSnapshots(TenantSnapshotBundle baseBundle, TenantSnapshotBundle targetBundle)
    {
        ArgumentNullException.ThrowIfNull(baseBundle);
        ArgumentNullException.ThrowIfNull(targetBundle);

        if (!string.Equals(baseBundle.Manifest.TenantId, targetBundle.Manifest.TenantId, StringComparison.OrdinalIgnoreCase))
        {
            throw new UnauthorizedAccessException("Cannot diff snapshots belonging to different tenants.");
        }

        var baseMap = baseBundle.Payloads.ToDictionary(
            p => $"{p.Schema}.{p.ObjectName}".ToLowerInvariant(),
            p => ComputeSingleObjectHash(p),
            StringComparer.OrdinalIgnoreCase);
        var targetMap = targetBundle.Payloads.ToDictionary(
            p => $"{p.Schema}.{p.ObjectName}".ToLowerInvariant(),
            p => ComputeSingleObjectHash(p),
            StringComparer.OrdinalIgnoreCase);

        var added = targetMap.Keys.Except(baseMap.Keys, StringComparer.OrdinalIgnoreCase)
            .OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();
        var removed = baseMap.Keys.Except(targetMap.Keys, StringComparer.OrdinalIgnoreCase)
            .OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();
        var modified = baseMap.Keys.Intersect(targetMap.Keys, StringComparer.OrdinalIgnoreCase)
            .Where(k => !string.Equals(baseMap[k], targetMap[k], StringComparison.Ordinal))
            .OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();

        return new SnapshotDiffResult(
            baseBundle.Manifest.SnapshotId,
            targetBundle.Manifest.SnapshotId,
            added,
            removed,
            modified);
    }

    public IReadOnlyList<TenantSnapshotManifest> GetSnapshotHistory(string tenantId)
    {
        var normalizedTenant = NormalizeTenantId(tenantId);
        lock (_gate)
        {
            return _history.TryGetValue(normalizedTenant, out var list)
                ? list.OrderBy(m => m.CreatedAtUtc).ToList()
                : Array.Empty<TenantSnapshotManifest>();
        }
    }

    public string ComputePayloadChecksum(string tenantId, IReadOnlyList<SnapshotObjectPayload> payloads)
    {
        var normalizedTenant = NormalizeTenantId(tenantId);
        var sb = new StringBuilder();
        sb.Append(normalizedTenant).Append('|');

        foreach (var payload in payloads.OrderBy(p => $"{p.Schema}.{p.ObjectName}", StringComparer.OrdinalIgnoreCase))
        {
            sb.Append(payload.Schema.ToLowerInvariant()).Append('.')
              .Append(payload.ObjectName.ToLowerInvariant()).Append(':')
              .Append(payload.Kind.ToLowerInvariant()).Append('|');
            sb.Append(ComputeSingleObjectHash(payload)).Append(';');
        }

        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hashBytes).ToLowerInvariant();
    }

    private static SnapshotObjectPayload SanitizePayload(
        SnapshotObjectPayload payload,
        IReadOnlySet<string>? redactedColumns)
    {
        var sanitizedRows = new List<IReadOnlyDictionary<string, string?>>(payload.Rows.Count);
        foreach (var row in payload.Rows)
        {
            var copy = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            foreach (var (col, val) in row)
            {
                copy[col] = redactedColumns is not null && redactedColumns.Contains(col) && val is not null
                    ? RedactedPlaceholder
                    : val;
            }

            sanitizedRows.Add(copy);
        }

        return new SnapshotObjectPayload(
            payload.Schema.Trim().ToLowerInvariant(),
            payload.ObjectName.Trim().ToLowerInvariant(),
            payload.Kind.Trim().ToLowerInvariant(),
            sanitizedRows);
    }

    private static string ComputeSingleObjectHash(SnapshotObjectPayload payload)
    {
        var sb = new StringBuilder();
        foreach (var row in payload.Rows)
        {
            foreach (var col in row.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
            {
                sb.Append(col.ToLowerInvariant()).Append('=').Append(row[col] ?? "<null>").Append('&');
            }

            sb.Append('\n');
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()))).ToLowerInvariant();
    }

    private static string NormalizeTenantId(string tenantId)
    {
        if (string.IsNullOrWhiteSpace(tenantId))
        {
            throw new ArgumentException("TenantId cannot be null or whitespace.", nameof(tenantId));
        }

        return tenantId.Trim().ToLowerInvariant();
    }
}
