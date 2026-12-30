using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Strata.Cli.Doctor;

public sealed record BundleFileEntry(
    string ArchivePath,
    long SizeBytes,
    string Sha256Hex,
    bool Redacted);

public sealed record BundleManifest(
    string BundleId,
    DateTimeOffset CreatedUtc,
    string MachineName,
    string RuntimeVersion,
    IReadOnlyList<BundleFileEntry> Entries);

public sealed record BundleVerificationResult(
    bool IsValid,
    IReadOnlyList<string> MissingEntries,
    IReadOnlyList<string> CorruptedEntries,
    IReadOnlyList<string> ExtraEntries);

public sealed class DiagnosticBundleArchiver
{
    public const string ManifestEntryName = "manifest.json";

    private static readonly Regex KeyValueSecretPattern = new(
        @"(?im)^(\s*[^=:\r\n]*(?:password|passwd|secret|token|api[_-]?key|connection[_-]?string)[^=:\r\n]*\s*[=:]\s*).+$",
        RegexOptions.Compiled);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly Dictionary<string, StagedEntry> _staged = new(StringComparer.OrdinalIgnoreCase);

    public int StagedCount => _staged.Count;

    public void AddTextEntry(string archivePath, string content, bool redactSecrets = true)
    {
        string normalized = NormalizeArchivePath(archivePath);
        ArgumentNullException.ThrowIfNull(content);

        bool wasRedacted = false;
        string finalContent = content;
        if (redactSecrets)
        {
            string masked = RedactText(content);
            wasRedacted = !string.Equals(masked, content, StringComparison.Ordinal);
            finalContent = masked;
        }

        byte[] payload = Encoding.UTF8.GetBytes(finalContent);
        _staged[normalized] = new StagedEntry(normalized, payload, wasRedacted);
    }

    public void AddFileEntry(string archivePath, string sourceFilePath, bool redactSecrets = false)
    {
        string normalized = NormalizeArchivePath(archivePath);
        if (string.IsNullOrWhiteSpace(sourceFilePath))
        {
            throw new ArgumentException("Source file path cannot be empty.", nameof(sourceFilePath));
        }

        if (!File.Exists(sourceFilePath))
        {
            throw new FileNotFoundException($"Diagnostic source file not found: '{sourceFilePath}'.", sourceFilePath);
        }

        if (redactSecrets)
        {
            string text = File.ReadAllText(sourceFilePath, Encoding.UTF8);
            AddTextEntry(normalized, text, redactSecrets: true);
            return;
        }

        byte[] bytes = File.ReadAllBytes(sourceFilePath);
        _staged[normalized] = new StagedEntry(normalized, bytes, Redacted: false);
    }

    public void AddKeyValueSnapshot(string archivePath, IReadOnlyDictionary<string, string> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        StringBuilder sb = new();
        foreach (KeyValuePair<string, string> pair in values.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            sb.AppendLine($"{pair.Key}={pair.Value}");
        }

        AddTextEntry(archivePath, sb.ToString(), redactSecrets: true);
    }

    public BundleManifest CreateArchive(string outputZipPath, string? bundleId = null)
    {
        if (string.IsNullOrWhiteSpace(outputZipPath))
        {
            throw new ArgumentException("Output archive path cannot be empty.", nameof(outputZipPath));
        }

        string id = string.IsNullOrWhiteSpace(bundleId) ? Guid.NewGuid().ToString("N") : bundleId.Trim();
        List<BundleFileEntry> manifestEntries = _staged.Values
            .OrderBy(e => e.ArchivePath, StringComparer.OrdinalIgnoreCase)
            .Select(e => new BundleFileEntry(e.ArchivePath, e.Data.LongLength, ComputeSha256Hex(e.Data), e.Redacted))
            .ToList();

        BundleManifest manifest = new(
            id,
            DateTimeOffset.UtcNow,
            Environment.MachineName,
            Environment.Version.ToString(),
            manifestEntries);

        string? parentDir = Path.GetDirectoryName(Path.GetFullPath(outputZipPath));
        if (!string.IsNullOrEmpty(parentDir) && !Directory.Exists(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        string tempZipPath = $"{outputZipPath}.{Guid.NewGuid():N}.tmp";
        using (FileStream fs = new(tempZipPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        using (ZipArchive archive = new(fs, ZipArchiveMode.Create, leaveOpen: false))
        {
            foreach (StagedEntry staged in _staged.Values.OrderBy(e => e.ArchivePath, StringComparer.OrdinalIgnoreCase))
            {
                ZipArchiveEntry entry = archive.CreateEntry(staged.ArchivePath, CompressionLevel.Optimal);
                using Stream entryStream = entry.Open();
                entryStream.Write(staged.Data, 0, staged.Data.Length);
            }

            ZipArchiveEntry manifestEntry = archive.CreateEntry(ManifestEntryName, CompressionLevel.Optimal);
            using Stream manifestStream = manifestEntry.Open();
            JsonSerializer.Serialize(manifestStream, manifest, JsonOptions);
        }

        File.Move(tempZipPath, outputZipPath, overwrite: true);
        return manifest;
    }

    public BundleManifest ReadManifest(string zipPath)
    {
        if (!File.Exists(zipPath))
        {
            throw new FileNotFoundException($"Diagnostic archive not found: '{zipPath}'.", zipPath);
        }

        using ZipArchive archive = ZipFile.OpenRead(zipPath);
        ZipArchiveEntry manifestEntry = archive.GetEntry(ManifestEntryName)
            ?? throw new InvalidDataException($"Archive does not contain '{ManifestEntryName}'.");

        using Stream stream = manifestEntry.Open();
        return JsonSerializer.Deserialize<BundleManifest>(stream, JsonOptions)
            ?? throw new InvalidDataException("Archive manifest could not be deserialized.");
    }

    public BundleVerificationResult VerifyArchive(string zipPath)
    {
        BundleManifest manifest = ReadManifest(zipPath);
        using ZipArchive archive = ZipFile.OpenRead(zipPath);

        Dictionary<string, ZipArchiveEntry> actualEntries = archive.Entries
            .Where(e => !string.Equals(e.FullName, ManifestEntryName, StringComparison.OrdinalIgnoreCase))
            .ToDictionary(e => e.FullName, StringComparer.OrdinalIgnoreCase);

        List<string> missing = new();
        List<string> corrupted = new();
        HashSet<string> expectedNames = new(StringComparer.OrdinalIgnoreCase);

        foreach (BundleFileEntry expected in manifest.Entries)
        {
            expectedNames.Add(expected.ArchivePath);
            if (!actualEntries.TryGetValue(expected.ArchivePath, out ZipArchiveEntry? zipEntry))
            {
                missing.Add(expected.ArchivePath);
                continue;
            }

            using Stream entryStream = zipEntry.Open();
            using MemoryStream ms = new();
            entryStream.CopyTo(ms);
            byte[] data = ms.ToArray();
            string actualHash = ComputeSha256Hex(data);

            if (data.LongLength != expected.SizeBytes || !string.Equals(actualHash, expected.Sha256Hex, StringComparison.OrdinalIgnoreCase))
            {
                corrupted.Add(expected.ArchivePath);
            }
        }

        List<string> extra = actualEntries.Keys
            .Where(k => !expectedNames.Contains(k))
            .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
            .ToList();

        bool isValid = missing.Count == 0 && corrupted.Count == 0 && extra.Count == 0;
        return new BundleVerificationResult(isValid, missing, corrupted, extra);
    }

    public static string RedactText(string input)
    {
        return KeyValueSecretPattern.Replace(input, "$1***");
    }

    public static string ComputeSha256Hex(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        byte[] hash = SHA256.HashData(data);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static string NormalizeArchivePath(string archivePath)
    {
        if (string.IsNullOrWhiteSpace(archivePath))
        {
            throw new ArgumentException("Archive entry path cannot be empty.", nameof(archivePath));
        }

        string normalized = archivePath.Trim().Replace('\\', '/');
        if (normalized.StartsWith('/') || Path.IsPathRooted(normalized))
        {
            throw new ArgumentException($"Archive entry path must be relative: '{archivePath}'.", nameof(archivePath));
        }

        string[] segments = normalized.Split('/');
        if (segments.Any(s => string.IsNullOrEmpty(s) || s == "." || s == ".."))
        {
            throw new ArgumentException($"Archive entry path contains invalid segments: '{archivePath}'.", nameof(archivePath));
        }

        if (string.Equals(normalized, ManifestEntryName, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"'{ManifestEntryName}' is reserved for the archive manifest.", nameof(archivePath));
        }

        return normalized;
    }

    private sealed record StagedEntry(string ArchivePath, byte[] Data, bool Redacted);
}
