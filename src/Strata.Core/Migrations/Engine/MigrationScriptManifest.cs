using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Strata.Core.Migrations.Engine;

public sealed record MigrationScriptEntry(
    string Version,
    string Name,
    string UpSql,
    string DownSql,
    string ChecksumSha256,
    bool Transactional,
    IReadOnlyList<string> Tags);

public sealed class MigrationScriptManifest
{
    private readonly Dictionary<string, MigrationScriptEntry> _entries = new(StringComparer.OrdinalIgnoreCase);

    public int Count => _entries.Count;

    public MigrationScriptEntry Register(
        string version,
        string name,
        string upSql,
        string downSql = "",
        bool transactional = true,
        IEnumerable<string>? tags = null)
    {
        ValidateVersion(version);
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Migration name must not be empty.", nameof(name));
        }

        if (string.IsNullOrWhiteSpace(upSql))
        {
            throw new ArgumentException("Up SQL must not be empty.", nameof(upSql));
        }

        string trimmedVersion = version.Trim();
        if (_entries.ContainsKey(trimmedVersion))
        {
            throw new InvalidOperationException($"Migration version '{trimmedVersion}' is already registered.");
        }

        string normalizedUp = NormalizeSql(upSql);
        string normalizedDown = string.IsNullOrWhiteSpace(downSql) ? string.Empty : NormalizeSql(downSql);
        string checksum = ComputeChecksum(normalizedUp, normalizedDown);
        List<string> tagList = NormalizeTags(tags);

        var entry = new MigrationScriptEntry(
            trimmedVersion,
            name.Trim(),
            normalizedUp,
            normalizedDown,
            checksum,
            transactional,
            tagList.AsReadOnly());

        _entries[trimmedVersion] = entry;
        return entry;
    }

    public MigrationScriptEntry Register(MigrationScriptEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ValidateVersion(entry.Version);
        if (string.IsNullOrWhiteSpace(entry.Name))
        {
            throw new ArgumentException("Migration name must not be empty.", nameof(entry));
        }

        if (string.IsNullOrWhiteSpace(entry.UpSql))
        {
            throw new ArgumentException("Up SQL must not be empty.", nameof(entry));
        }

        string trimmedVersion = entry.Version.Trim();
        if (_entries.ContainsKey(trimmedVersion))
        {
            throw new InvalidOperationException($"Migration version '{trimmedVersion}' is already registered.");
        }

        string expectedChecksum = ComputeChecksum(entry.UpSql, entry.DownSql ?? string.Empty);
        if (!string.IsNullOrWhiteSpace(entry.ChecksumSha256))
        {
            if (entry.ChecksumSha256.Length != 64 || !entry.ChecksumSha256.All(Uri.IsHexDigit))
            {
                throw new ArgumentException("Checksum must be a 64-character hexadecimal SHA-256 string.", nameof(entry));
            }

            if (!string.Equals(entry.ChecksumSha256, expectedChecksum, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Checksum mismatch for migration '{trimmedVersion}': expected '{expectedChecksum}', got '{entry.ChecksumSha256}'.");
            }
        }

        var normalized = new MigrationScriptEntry(
            trimmedVersion,
            entry.Name.Trim(),
            NormalizeSql(entry.UpSql),
            string.IsNullOrWhiteSpace(entry.DownSql) ? string.Empty : NormalizeSql(entry.DownSql),
            expectedChecksum,
            entry.Transactional,
            NormalizeTags(entry.Tags).AsReadOnly());

        _entries[trimmedVersion] = normalized;
        return normalized;
    }

    public MigrationScriptEntry GetByVersion(string version)
    {
        if (TryGetByVersion(version, out MigrationScriptEntry? entry) && entry is not null)
        {
            return entry;
        }

        throw new KeyNotFoundException($"Migration version '{version}' was not found in the manifest.");
    }

    public bool TryGetByVersion(string version, out MigrationScriptEntry? entry)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            entry = null;
            return false;
        }

        return _entries.TryGetValue(version.Trim(), out entry);
    }

    public bool Remove(string version)
    {
        return !string.IsNullOrWhiteSpace(version) && _entries.Remove(version.Trim());
    }

    public IReadOnlyList<MigrationScriptEntry> GetOrdered()
    {
        List<MigrationScriptEntry> list = _entries.Values.ToList();
        list.Sort((a, b) => CompareVersions(a.Version, b.Version));
        return list;
    }

    public IReadOnlyList<MigrationScriptEntry> FilterByTag(string tag)
    {
        if (string.IsNullOrWhiteSpace(tag))
        {
            throw new ArgumentException("Tag must not be empty.", nameof(tag));
        }

        string needle = tag.Trim();
        return GetOrdered()
            .Where(e => e.Tags.Any(t => string.Equals(t, needle, StringComparison.OrdinalIgnoreCase)))
            .ToList();
    }

    public IReadOnlyList<MigrationScriptEntry> GetRange(string? fromExclusiveVersion, string? toInclusiveVersion)
    {
        if (fromExclusiveVersion is not null && toInclusiveVersion is not null &&
            CompareVersions(fromExclusiveVersion, toInclusiveVersion) > 0)
        {
            throw new ArgumentException("fromExclusiveVersion must not be greater than toInclusiveVersion.");
        }

        return GetOrdered()
            .Where(e =>
                (fromExclusiveVersion is null || CompareVersions(e.Version, fromExclusiveVersion) > 0) &&
                (toInclusiveVersion is null || CompareVersions(e.Version, toInclusiveVersion) <= 0))
            .ToList();
    }

    public string? GetLatestVersion()
    {
        IReadOnlyList<MigrationScriptEntry> ordered = GetOrdered();
        return ordered.Count == 0 ? null : ordered[^1].Version;
    }

    public static string ComputeChecksum(string upSql, string downSql)
    {
        string normalizedUp = NormalizeSql(upSql ?? string.Empty);
        string normalizedDown = NormalizeSql(downSql ?? string.Empty);
        string payload = normalizedUp + "\n--DOWN--\n" + normalizedDown;
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(payload));
        return Convert.ToHexStringLower(hash);
    }

    public static string NormalizeSql(string sql)
    {
        return sql.Replace("\r\n", "\n", StringComparison.Ordinal)
                  .Replace("\r", "\n", StringComparison.Ordinal)
                  .Trim();
    }

    public static int CompareVersions(string left, string right)
    {
        string[] leftParts = left.Trim().Split(['.', '-', '_'], StringSplitOptions.RemoveEmptyEntries);
        string[] rightParts = right.Trim().Split(['.', '-', '_'], StringSplitOptions.RemoveEmptyEntries);
        int length = Math.Max(leftParts.Length, rightParts.Length);

        for (int i = 0; i < length; i++)
        {
            if (i >= leftParts.Length)
            {
                return -1;
            }

            if (i >= rightParts.Length)
            {
                return 1;
            }

            bool leftIsNum = long.TryParse(leftParts[i], out long leftNum);
            bool rightIsNum = long.TryParse(rightParts[i], out long rightNum);
            int cmp = (leftIsNum && rightIsNum)
                ? leftNum.CompareTo(rightNum)
                : string.Compare(leftParts[i], rightParts[i], StringComparison.OrdinalIgnoreCase);

            if (cmp != 0)
            {
                return cmp;
            }
        }

        return 0;
    }

    public static void ValidateVersion(string version)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            throw new ArgumentException("Migration version must not be empty.", nameof(version));
        }

        foreach (char c in version.Trim())
        {
            if (!char.IsAsciiLetterOrDigit(c) && c != '.' && c != '-' && c != '_')
            {
                throw new ArgumentException(
                    $"Migration version '{version}' contains invalid character '{c}'.",
                    nameof(version));
            }
        }
    }

    private static List<string> NormalizeTags(IEnumerable<string>? tags)
    {
        if (tags is null)
        {
            return [];
        }

        return tags
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => t.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}
