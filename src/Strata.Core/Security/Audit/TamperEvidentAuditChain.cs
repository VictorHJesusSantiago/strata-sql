using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Strata.Core.Security.Audit;

public sealed record AuditChainEntry(
    long Sequence,
    DateTimeOffset TimestampUtc,
    string Actor,
    string Action,
    string Resource,
    string Payload,
    string PreviousHash,
    string EntryHash);

public sealed record ChainVerificationResult(
    bool IsValid,
    int VerifiedCount,
    long? BrokenSequence,
    string? FailureReason);

public sealed class TamperEvidentAuditChain
{
    public const string GenesisHash =
        "0000000000000000000000000000000000000000000000000000000000000000";

    private readonly object _sync = new();
    private readonly List<AuditChainEntry> _entries = new();
    private readonly string _expectedGenesisHash;

    public TamperEvidentAuditChain(string? genesisHash = null)
    {
        if (genesisHash is not null && string.IsNullOrWhiteSpace(genesisHash))
        {
            throw new ArgumentException("Genesis hash cannot be empty or whitespace.", nameof(genesisHash));
        }

        _expectedGenesisHash = genesisHash ?? GenesisHash;
    }

    public int Count
    {
        get
        {
            lock (_sync)
            {
                return _entries.Count;
            }
        }
    }

    public string HeadHash
    {
        get
        {
            lock (_sync)
            {
                return _entries.Count == 0 ? _expectedGenesisHash : _entries[^1].EntryHash;
            }
        }
    }

    public string ExpectedGenesisHash => _expectedGenesisHash;

    public AuditChainEntry Append(
        string actor,
        string action,
        string resource,
        string payload,
        DateTimeOffset? timestampUtc = null)
    {
        ValidateRequired(actor, nameof(actor));
        ValidateRequired(action, nameof(action));
        ValidateRequired(resource, nameof(resource));
        ArgumentNullException.ThrowIfNull(payload);

        var normalizedTimestamp = (timestampUtc ?? DateTimeOffset.UtcNow).ToUniversalTime();

        lock (_sync)
        {
            long sequence = _entries.Count + 1;
            string previousHash = _entries.Count == 0 ? _expectedGenesisHash : _entries[^1].EntryHash;
            string entryHash = ComputeEntryHash(
                sequence,
                normalizedTimestamp,
                actor,
                action,
                resource,
                payload,
                previousHash);

            var entry = new AuditChainEntry(
                sequence,
                normalizedTimestamp,
                actor,
                action,
                resource,
                payload,
                previousHash,
                entryHash);

            _entries.Add(entry);
            return entry;
        }
    }

    public IReadOnlyList<AuditChainEntry> GetEntries()
    {
        lock (_sync)
        {
            return _entries.ToArray();
        }
    }

    public IReadOnlyList<AuditChainEntry> GetRange(long fromSequence, long toSequence)
    {
        if (fromSequence < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(fromSequence), "Sequence numbers start at 1.");
        }

        if (toSequence < fromSequence)
        {
            throw new ArgumentOutOfRangeException(nameof(toSequence), "End sequence must be greater than or equal to start sequence.");
        }

        lock (_sync)
        {
            return _entries
                .Where(e => e.Sequence >= fromSequence && e.Sequence <= toSequence)
                .ToArray();
        }
    }

    public AuditChainEntry? FindBySequence(long sequence)
    {
        if (sequence < 1)
        {
            return null;
        }

        lock (_sync)
        {
            int index = (int)(sequence - 1);
            if (index >= 0 && index < _entries.Count && _entries[index].Sequence == sequence)
            {
                return _entries[index];
            }

            return _entries.FirstOrDefault(e => e.Sequence == sequence);
        }
    }

    public ChainVerificationResult Verify(bool requireMonotonicTimestamps = false)
    {
        IReadOnlyList<AuditChainEntry> snapshot = GetEntries();
        return VerifyChain(snapshot, _expectedGenesisHash, requireMonotonicTimestamps);
    }

    public static ChainVerificationResult VerifyChain(
        IReadOnlyList<AuditChainEntry> entries,
        string? expectedGenesisHash = null,
        bool requireMonotonicTimestamps = false)
    {
        ArgumentNullException.ThrowIfNull(entries);

        string expectedPrevious = expectedGenesisHash ?? GenesisHash;
        if (string.IsNullOrWhiteSpace(expectedPrevious))
        {
            throw new ArgumentException("Expected genesis hash cannot be empty or whitespace.", nameof(expectedGenesisHash));
        }

        if (entries.Count == 0)
        {
            return new ChainVerificationResult(true, 0, null, null);
        }

        DateTimeOffset? previousTimestamp = null;

        for (int i = 0; i < entries.Count; i++)
        {
            AuditChainEntry entry = entries[i]
                ?? throw new ArgumentException($"Audit entry at index {i} is null.", nameof(entries));

            long expectedSequence = i + 1;
            if (entry.Sequence != expectedSequence)
            {
                return new ChainVerificationResult(
                    false,
                    i,
                    entry.Sequence,
                    $"Sequence mismatch at index {i}: expected {expectedSequence}, found {entry.Sequence}.");
            }

            if (!FixedTimeEqualsHex(entry.PreviousHash, expectedPrevious))
            {
                return new ChainVerificationResult(
                    false,
                    i,
                    entry.Sequence,
                    $"Previous hash mismatch at sequence {entry.Sequence}.");
            }

            if (requireMonotonicTimestamps && previousTimestamp.HasValue && entry.TimestampUtc < previousTimestamp.Value)
            {
                return new ChainVerificationResult(
                    false,
                    i,
                    entry.Sequence,
                    $"Timestamp regression detected at sequence {entry.Sequence}.");
            }

            string recomputedHash = ComputeEntryHash(
                entry.Sequence,
                entry.TimestampUtc.ToUniversalTime(),
                entry.Actor,
                entry.Action,
                entry.Resource,
                entry.Payload,
                entry.PreviousHash);

            if (!FixedTimeEqualsHex(entry.EntryHash, recomputedHash))
            {
                return new ChainVerificationResult(
                    false,
                    i,
                    entry.Sequence,
                    $"Entry hash verification failed at sequence {entry.Sequence}.");
            }

            expectedPrevious = entry.EntryHash;
            previousTimestamp = entry.TimestampUtc;
        }

        return new ChainVerificationResult(true, entries.Count, null, null);
    }

    public string ComputeMerkleRoot()
    {
        lock (_sync)
        {
            if (_entries.Count == 0)
            {
                return _expectedGenesisHash;
            }

            var currentLevel = _entries.Select(e => e.EntryHash).ToList();
            while (currentLevel.Count > 1)
            {
                var nextLevel = new List<string>((currentLevel.Count + 1) / 2);
                for (int i = 0; i < currentLevel.Count; i += 2)
                {
                    string left = currentLevel[i];
                    string right = (i + 1 < currentLevel.Count) ? currentLevel[i + 1] : left;
                    nextLevel.Add(HashPair(left, right));
                }

                currentLevel = nextLevel;
            }

            return currentLevel[0];
        }
    }

    public static string ComputeEntryHash(
        long sequence,
        DateTimeOffset timestampUtc,
        string actor,
        string action,
        string resource,
        string payload,
        string previousHash)
    {
        using var buffer = new MemoryStream();
        WriteInt64BigEndian(buffer, sequence);
        WriteLengthPrefixed(buffer, timestampUtc.ToUniversalTime().ToString("O"));
        WriteLengthPrefixed(buffer, actor);
        WriteLengthPrefixed(buffer, action);
        WriteLengthPrefixed(buffer, resource);
        WriteLengthPrefixed(buffer, payload);
        WriteLengthPrefixed(buffer, previousHash);

        byte[] digest = SHA256.HashData(buffer.ToArray());
        return Convert.ToHexStringLower(digest);
    }

    private static string HashPair(string left, string right)
    {
        using var buffer = new MemoryStream();
        WriteLengthPrefixed(buffer, left);
        WriteLengthPrefixed(buffer, right);
        return Convert.ToHexStringLower(SHA256.HashData(buffer.ToArray()));
    }

    private static void WriteInt64BigEndian(Stream stream, long value)
    {
        Span<byte> bytes = stackalloc byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(bytes, value);
        stream.Write(bytes);
    }

    private static void WriteLengthPrefixed(Stream stream, string value)
    {
        byte[] encoded = Encoding.UTF8.GetBytes(value ?? string.Empty);
        Span<byte> lenBytes = stackalloc byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(lenBytes, encoded.Length);
        stream.Write(lenBytes);
        stream.Write(encoded);
    }

    private static bool FixedTimeEqualsHex(string? actual, string? expected)
    {
        if (actual is null || expected is null)
        {
            return false;
        }

        byte[] actualBytes = Encoding.UTF8.GetBytes(actual.ToLowerInvariant());
        byte[] expectedBytes = Encoding.UTF8.GetBytes(expected.ToLowerInvariant());
        return CryptographicOperations.FixedTimeEquals(actualBytes, expectedBytes);
    }

    private static void ValidateRequired(string value, string paramName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException($"{paramName} cannot be null, empty, or whitespace.", paramName);
        }
    }
}
