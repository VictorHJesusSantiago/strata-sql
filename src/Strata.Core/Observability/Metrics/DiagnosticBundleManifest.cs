using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Strata.Core.Observability.Metrics;

public sealed record DiagnosticBundleEntry(
    string RelativePath,
    string Category,
    long SizeBytes,
    string Sha256Hex,
    bool Redacted,
    DateTimeOffset CreatedUtc);

public sealed class DiagnosticBundleManifest
{
    public const int CurrentSchemaVersion = 1;

    private static readonly string[] SensitiveKeyFragments =
    {
        "password",
        "secret",
        "token",
        "api_key",
        "apikey",
        "authorization",
        "connection_string",
        "private_key"
    };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly Dictionary<string, DiagnosticBundleEntry> _entries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _metadata = new(StringComparer.Ordinal);

    public DiagnosticBundleManifest(
        string bundleId,
        string engineVersion,
        string hostIdentifier,
        DateTimeOffset? createdUtc = null)
    {
        if (string.IsNullOrWhiteSpace(bundleId))
        {
            throw new ArgumentException("Bundle ID cannot be null or whitespace.", nameof(bundleId));
        }

        if (string.IsNullOrWhiteSpace(engineVersion))
        {
            throw new ArgumentException("Engine version cannot be null or whitespace.", nameof(engineVersion));
        }

        if (string.IsNullOrWhiteSpace(hostIdentifier))
        {
            throw new ArgumentException("Host identifier cannot be null or whitespace.", nameof(hostIdentifier));
        }

        BundleId = bundleId.Trim();
        SchemaVersion = CurrentSchemaVersion;
        EngineVersion = engineVersion.Trim();
        HostIdentifier = hostIdentifier.Trim();
        CreatedUtc = createdUtc ?? DateTimeOffset.UtcNow;
    }

    public string BundleId { get; }

    public int SchemaVersion { get; }

    public string EngineVersion { get; }

    public string HostIdentifier { get; }

    public DateTimeOffset CreatedUtc { get; }

    public int EntryCount => _entries.Count;

    public long TotalSizeBytes => _entries.Values.Sum(e => e.SizeBytes);

    public IReadOnlyDictionary<string, string> Metadata =>
        new Dictionary<string, string>(_metadata, StringComparer.Ordinal);

    public IReadOnlyList<DiagnosticBundleEntry> Entries =>
        _entries.Values.OrderBy(e => e.RelativePath, StringComparer.Ordinal).ToList();

    public void SetMetadata(string key, string value)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new ArgumentException("Metadata key cannot be null or whitespace.", nameof(key));
        }

        ArgumentNullException.ThrowIfNull(value);
        string normalizedKey = key.Trim();
        _metadata[normalizedKey] = IsSensitiveKey(normalizedKey) ? "[REDACTED]" : value;
    }

    public DiagnosticBundleEntry AddEntryFromBytes(
        string relativePath,
        string category,
        byte[] content,
        bool redacted = false,
        DateTimeOffset? createdUtc = null)
    {
        ArgumentNullException.ThrowIfNull(content);
        string normalizedPath = NormalizeRelativePath(relativePath);
        string hashHex = ComputeSha256Hex(content);
        DiagnosticBundleEntry entry = new(
            normalizedPath,
            ValidateCategory(category),
            content.LongLength,
            hashHex,
            redacted,
            createdUtc ?? CreatedUtc);
        AddEntry(entry);
        return entry;
    }

    public void AddEntry(DiagnosticBundleEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        string normalizedPath = NormalizeRelativePath(entry.RelativePath);
        string category = ValidateCategory(entry.Category);
        if (entry.SizeBytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(entry), "Entry size cannot be negative.");
        }

        if (!IsValidSha256Hex(entry.Sha256Hex))
        {
            throw new ArgumentException("SHA-256 checksum must be a 64-character hexadecimal string.", nameof(entry));
        }

        if (_entries.ContainsKey(normalizedPath))
        {
            throw new InvalidOperationException($"Manifest already contains an entry at '{normalizedPath}'.");
        }

        _entries[normalizedPath] = entry with
        {
            RelativePath = normalizedPath,
            Category = category,
            Sha256Hex = entry.Sha256Hex.ToLowerInvariant()
        };
    }

    public bool VerifyEntry(string relativePath, byte[] content)
    {
        ArgumentNullException.ThrowIfNull(content);
        string normalizedPath = NormalizeRelativePath(relativePath);
        if (!_entries.TryGetValue(normalizedPath, out DiagnosticBundleEntry? entry))
        {
            return false;
        }

        if (entry.SizeBytes != content.LongLength)
        {
            return false;
        }

        string actualHash = ComputeSha256Hex(content);
        return string.Equals(entry.Sha256Hex, actualHash, StringComparison.OrdinalIgnoreCase);
    }

    public string ComputeManifestDigest()
    {
        StringBuilder canonical = new(512);
        canonical.Append(BundleId).Append('|')
            .Append(SchemaVersion).Append('|')
            .Append(EngineVersion).Append('|')
            .Append(HostIdentifier).Append('\n');

        foreach (KeyValuePair<string, string> pair in _metadata.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            canonical.Append("M:").Append(pair.Key).Append('=').Append(pair.Value).Append('\n');
        }

        foreach (DiagnosticBundleEntry entry in Entries)
        {
            canonical.Append("E:")
                .Append(entry.RelativePath).Append('|')
                .Append(entry.Category).Append('|')
                .Append(entry.SizeBytes).Append('|')
                .Append(entry.Sha256Hex).Append('|')
                .Append(entry.Redacted ? "1" : "0").Append('\n');
        }

        byte[] bytes = Encoding.UTF8.GetBytes(canonical.ToString());
        return ComputeSha256Hex(bytes);
    }

    public string ToJson()
    {
        ManifestDocument doc = new(
            BundleId,
            SchemaVersion,
            EngineVersion,
            HostIdentifier,
            CreatedUtc,
            ComputeManifestDigest(),
            _metadata.OrderBy(p => p.Key, StringComparer.Ordinal)
                .ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal),
            Entries.ToList());
        return JsonSerializer.Serialize(doc, JsonOptions);
    }

    public static DiagnosticBundleManifest FromJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new ArgumentException("Manifest JSON cannot be null or whitespace.", nameof(json));
        }

        ManifestDocument doc = JsonSerializer.Deserialize<ManifestDocument>(json, JsonOptions)
            ?? throw new InvalidOperationException("Failed to deserialize diagnostic bundle manifest.");

        if (doc.SchemaVersion != CurrentSchemaVersion)
        {
            throw new InvalidOperationException($"Unsupported manifest schema version {doc.SchemaVersion}.");
        }

        DiagnosticBundleManifest manifest = new(
            doc.BundleId,
            doc.EngineVersion,
            doc.HostIdentifier,
            doc.CreatedUtc);

        if (doc.Metadata is not null)
        {
            foreach (KeyValuePair<string, string> pair in doc.Metadata)
            {
                manifest.SetMetadata(pair.Key, pair.Value);
            }
        }

        if (doc.Entries is not null)
        {
            foreach (DiagnosticBundleEntry entry in doc.Entries)
            {
                manifest.AddEntry(entry);
            }
        }

        if (!string.IsNullOrEmpty(doc.ManifestDigest))
        {
            string recomputed = manifest.ComputeManifestDigest();
            if (!string.Equals(doc.ManifestDigest, recomputed, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Manifest digest verification failed.");
            }
        }

        return manifest;
    }

    public static string NormalizeRelativePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("Entry relative path cannot be null or whitespace.", nameof(path));
        }

        if (path.Contains('\0'))
        {
            throw new ArgumentException("Entry relative path cannot contain null characters.", nameof(path));
        }

        string unified = path.Trim().Replace('\\', '/');
        if (unified.StartsWith('/') || (unified.Length >= 2 && unified[1] == ':'))
        {
            throw new ArgumentException($"Entry path '{path}' must be relative, not rooted.", nameof(path));
        }

        string[] segments = unified.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            throw new ArgumentException($"Entry path '{path}' is invalid.", nameof(path));
        }

        foreach (string segment in segments)
        {
            if (segment == "." || segment == "..")
            {
                throw new ArgumentException($"Entry path '{path}' must not contain relative traversal segments.", nameof(path));
            }
        }

        return string.Join("/", segments);
    }

    public static bool IsSensitiveKey(string key)
    {
        string lower = key.ToLowerInvariant();
        foreach (string fragment in SensitiveKeyFragments)
        {
            if (lower.Contains(fragment, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static string ValidateCategory(string category)
    {
        if (string.IsNullOrWhiteSpace(category))
        {
            throw new ArgumentException("Entry category cannot be null or whitespace.", nameof(category));
        }

        return category.Trim().ToLowerInvariant();
    }

    private static string ComputeSha256Hex(byte[] data)
    {
        byte[] hash = SHA256.HashData(data);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static bool IsValidSha256Hex(string value)
    {
        if (string.IsNullOrEmpty(value) || value.Length != 64)
        {
            return false;
        }

        foreach (char c in value)
        {
            bool isHex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
            if (!isHex)
            {
                return false;
            }
        }

        return true;
    }

    private sealed record ManifestDocument(
        string BundleId,
        int SchemaVersion,
        string EngineVersion,
        string HostIdentifier,
        DateTimeOffset CreatedUtc,
        string ManifestDigest,
        Dictionary<string, string>? Metadata,
        List<DiagnosticBundleEntry>? Entries);
}
