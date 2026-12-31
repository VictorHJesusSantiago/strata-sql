using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Strata.Cli.Recovery;

public enum DiagnosticCategory
{
    Schema,
    Logs,
    Wal,
    Metrics,
    Config,
    CrashDump,
    Custom
}

public enum ManifestConflictPolicy
{
    Throw,
    Overwrite,
    Skip
}

public sealed record DiagnosticManifestItem(
    string ArchivePath,
    DiagnosticCategory Category,
    long SizeBytes,
    string Sha256Hex,
    bool Redacted,
    string ContentType,
    string? Description);

public sealed record DiagnosticManifestDocument(
    string FormatVersion,
    string ManifestId,
    DateTimeOffset GeneratedUtc,
    string EnvironmentName,
    long TotalBytes,
    IReadOnlyList<DiagnosticManifestItem> Items,
    IReadOnlyDictionary<string, string> Metadata);

public sealed record ManifestDiff(
    IReadOnlyList<DiagnosticManifestItem> Added,
    IReadOnlyList<DiagnosticManifestItem> Removed,
    IReadOnlyList<DiagnosticManifestItem> Modified);

public sealed class DiagnosticsZipManifestBuilder
{
    public const string CurrentFormatVersion = "1.0";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly Dictionary<string, DiagnosticManifestItem> _items = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _metadata = new(StringComparer.OrdinalIgnoreCase);
    private readonly long _maxTotalBytes;
    private readonly ManifestConflictPolicy _conflictPolicy;

    private string _manifestId = $"diag-{Guid.NewGuid():N}";
    private string _environmentName = Environment.MachineName;
    private long _totalBytes;

    public DiagnosticsZipManifestBuilder(
        long maxTotalBytes = 50L * 1024 * 1024,
        ManifestConflictPolicy conflictPolicy = ManifestConflictPolicy.Throw)
    {
        if (maxTotalBytes < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxTotalBytes), "Max total bytes must be at least 1.");
        }

        _maxTotalBytes = maxTotalBytes;
        _conflictPolicy = conflictPolicy;
    }

    public int ItemCount => _items.Count;
    public long TotalBytes => _totalBytes;
    public long MaxTotalBytes => _maxTotalBytes;

    public DiagnosticsZipManifestBuilder WithManifestId(string manifestId)
    {
        if (string.IsNullOrWhiteSpace(manifestId))
        {
            throw new ArgumentException("Manifest ID cannot be empty.", nameof(manifestId));
        }

        _manifestId = manifestId.Trim();
        return this;
    }

    public DiagnosticsZipManifestBuilder WithEnvironment(string environmentName)
    {
        if (string.IsNullOrWhiteSpace(environmentName))
        {
            throw new ArgumentException("Environment name cannot be empty.", nameof(environmentName));
        }

        _environmentName = environmentName.Trim();
        return this;
    }

    public DiagnosticsZipManifestBuilder WithMetadata(string key, string value)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new ArgumentException("Metadata key cannot be empty.", nameof(key));
        }

        ArgumentNullException.ThrowIfNull(value);
        _metadata[key.Trim()] = value;
        return this;
    }

    public DiagnosticsZipManifestBuilder AddBytes(
        string archivePath,
        byte[] data,
        DiagnosticCategory category,
        bool redacted = false,
        string? contentType = null,
        string? description = null)
    {
        string normalized = NormalizeArchivePath(archivePath);
        ArgumentNullException.ThrowIfNull(data);

        long existingBytes = 0;
        if (_items.TryGetValue(normalized, out DiagnosticManifestItem? existing))
        {
            switch (_conflictPolicy)
            {
                case ManifestConflictPolicy.Throw:
                    throw new InvalidOperationException($"Manifest already contains entry '{normalized}'.");
                case ManifestConflictPolicy.Skip:
                    return this;
                case ManifestConflictPolicy.Overwrite:
                    existingBytes = existing.SizeBytes;
                    break;
            }
        }

        long projectedBytes = _totalBytes - existingBytes + data.LongLength;
        if (projectedBytes > _maxTotalBytes)
        {
            throw new InvalidOperationException(
                $"Adding '{normalized}' ({data.LongLength} bytes) exceeds manifest quota of {_maxTotalBytes} bytes.");
        }

        string sha256 = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
        string effectiveContentType = string.IsNullOrWhiteSpace(contentType)
            ? InferContentType(normalized)
            : contentType.Trim();

        DiagnosticManifestItem item = new(
            normalized,
            category,
            data.LongLength,
            sha256,
            redacted,
            effectiveContentType,
            description);

        _items[normalized] = item;
        _totalBytes = projectedBytes;
        return this;
    }

    public DiagnosticsZipManifestBuilder AddText(
        string archivePath,
        string text,
        DiagnosticCategory category,
        bool redacted = false,
        string? description = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        byte[] payload = Encoding.UTF8.GetBytes(text);
        return AddBytes(archivePath, payload, category, redacted, "text/plain; charset=utf-8", description);
    }

    public DiagnosticsZipManifestBuilder AddFile(
        string archivePath,
        string sourceFilePath,
        DiagnosticCategory category,
        bool redacted = false,
        string? description = null)
    {
        if (string.IsNullOrWhiteSpace(sourceFilePath))
        {
            throw new ArgumentException("Source file path cannot be empty.", nameof(sourceFilePath));
        }

        if (!File.Exists(sourceFilePath))
        {
            throw new FileNotFoundException($"Source file not found: '{sourceFilePath}'.", sourceFilePath);
        }

        byte[] data = File.ReadAllBytes(sourceFilePath);
        return AddBytes(archivePath, data, category, redacted, contentType: null, description);
    }

    public bool Remove(string archivePath)
    {
        string normalized = NormalizeArchivePath(archivePath);
        if (!_items.Remove(normalized, out DiagnosticManifestItem? removed))
        {
            return false;
        }

        _totalBytes -= removed.SizeBytes;
        return true;
    }

    public DiagnosticManifestDocument Build(DateTimeOffset? generatedUtc = null)
    {
        List<DiagnosticManifestItem> sortedItems = _items.Values
            .OrderBy(i => i.Category)
            .ThenBy(i => i.ArchivePath, StringComparer.OrdinalIgnoreCase)
            .ToList();

        Dictionary<string, string> sortedMeta = _metadata
            .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);

        return new DiagnosticManifestDocument(
            CurrentFormatVersion,
            _manifestId,
            generatedUtc ?? DateTimeOffset.UtcNow,
            _environmentName,
            _totalBytes,
            sortedItems,
            sortedMeta);
    }

    public static string ToJson(DiagnosticManifestDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return JsonSerializer.Serialize(document, JsonOptions);
    }

    public static DiagnosticManifestDocument FromJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new ArgumentException("Manifest JSON cannot be empty.", nameof(json));
        }

        DiagnosticManifestDocument doc = JsonSerializer.Deserialize<DiagnosticManifestDocument>(json, JsonOptions)
            ?? throw new InvalidDataException("Manifest JSON deserialized to null.");

        if (!string.Equals(doc.FormatVersion, CurrentFormatVersion, StringComparison.Ordinal))
        {
            throw new InvalidDataException($"Unsupported manifest format version '{doc.FormatVersion}'.");
        }

        if (string.IsNullOrWhiteSpace(doc.ManifestId) || doc.Items is null)
        {
            throw new InvalidDataException("Manifest document is missing required fields.");
        }

        return doc;
    }

    public static ManifestDiff Diff(DiagnosticManifestDocument baseline, DiagnosticManifestDocument current)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(current);

        Dictionary<string, DiagnosticManifestItem> baseMap = baseline.Items
            .ToDictionary(i => i.ArchivePath, StringComparer.OrdinalIgnoreCase);
        Dictionary<string, DiagnosticManifestItem> currMap = current.Items
            .ToDictionary(i => i.ArchivePath, StringComparer.OrdinalIgnoreCase);

        List<DiagnosticManifestItem> added = new();
        List<DiagnosticManifestItem> removed = new();
        List<DiagnosticManifestItem> modified = new();

        foreach (DiagnosticManifestItem item in current.Items)
        {
            if (!baseMap.TryGetValue(item.ArchivePath, out DiagnosticManifestItem? oldItem))
            {
                added.Add(item);
            }
            else if (item.SizeBytes != oldItem.SizeBytes ||
                     !string.Equals(item.Sha256Hex, oldItem.Sha256Hex, StringComparison.OrdinalIgnoreCase))
            {
                modified.Add(item);
            }
        }

        foreach (DiagnosticManifestItem oldItem in baseline.Items)
        {
            if (!currMap.ContainsKey(oldItem.ArchivePath))
            {
                removed.Add(oldItem);
            }
        }

        return new ManifestDiff(added, removed, modified);
    }

    public static string FormatSummary(DiagnosticManifestDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        StringBuilder sb = new();
        sb.AppendLine($"Diagnostics Manifest: {document.ManifestId} (v{document.FormatVersion})");
        sb.AppendLine($"Environment: {document.EnvironmentName} | Items: {document.Items.Count} | Total Bytes: {document.TotalBytes}");

        foreach (IGrouping<DiagnosticCategory, DiagnosticManifestItem> group in document.Items.GroupBy(i => i.Category).OrderBy(g => g.Key))
        {
            long catBytes = group.Sum(i => i.SizeBytes);
            double pct = document.TotalBytes == 0 ? 0.0 : (double)catBytes / document.TotalBytes * 100.0;
            sb.AppendLine($"  {group.Key,-10}: {group.Count(),3} item(s), {catBytes,10} bytes ({pct:F1}%)");
        }

        return sb.ToString().TrimEnd();
    }

    private static string NormalizeArchivePath(string archivePath)
    {
        if (string.IsNullOrWhiteSpace(archivePath))
        {
            throw new ArgumentException("Archive path cannot be empty.", nameof(archivePath));
        }

        string normalized = archivePath.Trim().Replace('\\', '/');
        if (normalized.StartsWith('/') || Path.IsPathRooted(normalized))
        {
            throw new ArgumentException($"Archive path must be relative: '{archivePath}'.", nameof(archivePath));
        }

        string[] segments = normalized.Split('/');
        if (segments.Any(s => string.IsNullOrEmpty(s) || s == "." || s == ".."))
        {
            throw new ArgumentException($"Archive path contains invalid segments: '{archivePath}'.", nameof(archivePath));
        }

        return normalized;
    }

    private static string InferContentType(string archivePath)
    {
        string ext = Path.GetExtension(archivePath).ToLowerInvariant();
        return ext switch
        {
            ".json" => "application/json",
            ".log" or ".txt" or ".sql" => "text/plain; charset=utf-8",
            ".csv" => "text/csv",
            ".xml" => "application/xml",
            _ => "application/octet-stream"
        };
    }
}
