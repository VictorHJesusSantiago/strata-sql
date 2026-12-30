using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Strata.Cli.Doctor;

public sealed record HistoryEntry(
    long SequenceId,
    DateTimeOffset TimestampUtc,
    string Command,
    bool Succeeded,
    long DurationMs);

public sealed record HistorySearchOptions(
    string? Substring = null,
    string? Prefix = null,
    bool CaseSensitive = false,
    bool OnlySucceeded = false,
    int MaxResults = 50);

public sealed class HistoryPersistenceStore
{
    private static readonly Regex SecretLiteralPattern = new(
        @"(?i)\b(password|passwd|secret|token|api_key|apikey)\s*(=|is)\s*'[^']*'",
        RegexOptions.Compiled);

    private static readonly Regex IdentifiedByPattern = new(
        @"(?i)\b(identified\s+by)\s+'[^']*'",
        RegexOptions.Compiled);

    private readonly string _filePath;
    private readonly int _maxEntries;
    private readonly bool _deduplicateConsecutive;
    private readonly bool _redactSecrets;
    private readonly List<HistoryEntry> _entries = new();
    private long _nextSequenceId = 1;

    public HistoryPersistenceStore(
        string filePath,
        int maxEntries = 1000,
        bool deduplicateConsecutive = true,
        bool redactSecrets = true)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("History file path cannot be empty.", nameof(filePath));
        }

        if (maxEntries < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxEntries), "Maximum entries must be at least 1.");
        }

        _filePath = filePath;
        _maxEntries = maxEntries;
        _deduplicateConsecutive = deduplicateConsecutive;
        _redactSecrets = redactSecrets;
    }

    public string FilePath => _filePath;

    public IReadOnlyList<HistoryEntry> Entries => _entries.AsReadOnly();

    public void Load()
    {
        _entries.Clear();
        _nextSequenceId = 1;

        if (!File.Exists(_filePath))
        {
            return;
        }

        string[] lines = File.ReadAllLines(_filePath, Encoding.UTF8);
        foreach (string line in lines)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            HistoryEntry? entry = ParseLine(line);
            if (entry is not null)
            {
                _entries.Add(entry);
                if (entry.SequenceId >= _nextSequenceId)
                {
                    _nextSequenceId = entry.SequenceId + 1;
                }
            }
        }

        TrimToCapacity();
    }

    public HistoryEntry Append(
        string command,
        bool succeeded = true,
        long durationMs = 0,
        DateTimeOffset? timestampUtc = null)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            throw new ArgumentException("Command cannot be empty or whitespace.", nameof(command));
        }

        if (durationMs < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(durationMs), "Duration cannot be negative.");
        }

        string normalized = _redactSecrets ? RedactSensitiveLiterals(command.Trim()) : command.Trim();
        DateTimeOffset stamp = (timestampUtc ?? DateTimeOffset.UtcNow).ToUniversalTime();

        if (_deduplicateConsecutive && _entries.Count > 0)
        {
            HistoryEntry last = _entries[^1];
            if (string.Equals(last.Command, normalized, StringComparison.Ordinal))
            {
                HistoryEntry updated = last with
                {
                    TimestampUtc = stamp,
                    Succeeded = succeeded,
                    DurationMs = durationMs
                };
                _entries[^1] = updated;
                return updated;
            }
        }

        HistoryEntry entry = new(_nextSequenceId++, stamp, normalized, succeeded, durationMs);
        _entries.Add(entry);
        TrimToCapacity();
        return entry;
    }

    public void Save()
    {
        string? directory = Path.GetDirectoryName(Path.GetFullPath(_filePath));
        if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string tempPath = $"{_filePath}.{Guid.NewGuid():N}.tmp";
        List<string> lines = new(_entries.Count);
        foreach (HistoryEntry entry in _entries)
        {
            lines.Add(SerializeEntry(entry));
        }

        File.WriteAllLines(tempPath, lines, new UTF8Encoding(false));
        File.Move(tempPath, _filePath, overwrite: true);
    }

    public IReadOnlyList<HistoryEntry> Search(HistorySearchOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.MaxResults < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxResults must be at least 1.");
        }

        StringComparison comparison = options.CaseSensitive
            ? StringComparison.Ordinal
            : StringComparison.OrdinalIgnoreCase;

        List<HistoryEntry> matches = new();
        for (int i = _entries.Count - 1; i >= 0 && matches.Count < options.MaxResults; i--)
        {
            HistoryEntry entry = _entries[i];
            if (options.OnlySucceeded && !entry.Succeeded)
            {
                continue;
            }

            if (!string.IsNullOrEmpty(options.Prefix) && !entry.Command.StartsWith(options.Prefix, comparison))
            {
                continue;
            }

            if (!string.IsNullOrEmpty(options.Substring) && !entry.Command.Contains(options.Substring, comparison))
            {
                continue;
            }

            matches.Add(entry);
        }

        return matches;
    }

    public IReadOnlyList<HistoryEntry> GetRecent(int count)
    {
        if (count < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(count), "Count cannot be negative.");
        }

        if (count == 0 || _entries.Count == 0)
        {
            return Array.Empty<HistoryEntry>();
        }

        int take = Math.Min(count, _entries.Count);
        return _entries.Skip(_entries.Count - take).Reverse().ToList();
    }

    public bool RemoveEntry(long sequenceId)
    {
        int index = _entries.FindIndex(e => e.SequenceId == sequenceId);
        if (index < 0)
        {
            return false;
        }

        _entries.RemoveAt(index);
        return true;
    }

    public void Clear()
    {
        _entries.Clear();
    }

    public static string RedactSensitiveLiterals(string command)
    {
        string redacted = SecretLiteralPattern.Replace(command, "$1 $2 '***'");
        return IdentifiedByPattern.Replace(redacted, "$1 '***'");
    }

    private void TrimToCapacity()
    {
        if (_entries.Count > _maxEntries)
        {
            _entries.RemoveRange(0, _entries.Count - _maxEntries);
        }
    }

    private static string SerializeEntry(HistoryEntry entry)
    {
        string stamp = entry.TimestampUtc.ToString("O", CultureInfo.InvariantCulture);
        string status = entry.Succeeded ? "1" : "0";
        return $"{entry.SequenceId}\t{stamp}\t{status}\t{entry.DurationMs}\t{Escape(entry.Command)}";
    }

    private HistoryEntry? ParseLine(string line)
    {
        string[] parts = line.Split('\t', 5);
        if (parts.Length == 5
            && long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out long seq)
            && DateTimeOffset.TryParse(parts[1], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset stamp)
            && long.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out long duration))
        {
            bool succeeded = parts[2] == "1";
            string command = Unescape(parts[4]);
            if (string.IsNullOrWhiteSpace(command))
            {
                return null;
            }

            return new HistoryEntry(seq, stamp.ToUniversalTime(), command, succeeded, Math.Max(0, duration));
        }

        string legacy = Unescape(line.Trim());
        if (string.IsNullOrWhiteSpace(legacy))
        {
            return null;
        }

        return new HistoryEntry(_nextSequenceId++, DateTimeOffset.UnixEpoch, legacy, true, 0);
    }

    private static string Escape(string value)
    {
        return value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\r", "\\r", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal)
            .Replace("\t", "\\t", StringComparison.Ordinal);
    }

    private static string Unescape(string value)
    {
        StringBuilder sb = new(value.Length);
        for (int i = 0; i < value.Length; i++)
        {
            if (value[i] == '\\' && i + 1 < value.Length)
            {
                char next = value[++i];
                sb.Append(next switch
                {
                    'r' => '\r',
                    'n' => '\n',
                    't' => '\t',
                    '\\' => '\\',
                    _ => next
                });
            }
            else
            {
                sb.Append(value[i]);
            }
        }

        return sb.ToString();
    }
}
