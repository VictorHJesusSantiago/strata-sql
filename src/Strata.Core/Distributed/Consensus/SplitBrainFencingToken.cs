using System;
using System.Buffers.Binary;
using System.Collections.Generic;

namespace Strata.Core.Distributed.Consensus;

public readonly record struct FencingToken(
    long Epoch,
    long Sequence,
    string ShardId,
    string OwnerNodeId,
    long IssuedAtMs,
    long ExpiresAtMs) : IComparable<FencingToken>
{
    public bool IsExpired(long nowMs) => nowMs >= ExpiresAtMs;

    public int CompareTo(FencingToken other)
    {
        int epochCompare = Epoch.CompareTo(other.Epoch);
        return epochCompare != 0 ? epochCompare : Sequence.CompareTo(other.Sequence);
    }
}

public readonly record struct FencingCheckResult(
    bool Allowed,
    long HighWaterEpoch,
    long HighWaterSequence,
    string RejectionReason);

public readonly record struct ShardHighWaterMark(
    long Epoch,
    long Sequence,
    string? LastOwnerNodeId,
    long UpdatedAtMs);

public sealed class SplitBrainFencingToken
{
    public const int EncodedHeaderSize = 40;
    private const uint FrameMagic = 0x53544654U; // "STFT"

    private readonly Dictionary<string, ShardHighWaterMark> _highWater = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<long>> _revokedEpochs = new(StringComparer.Ordinal);

    public FencingToken Issue(
        string shardId,
        string ownerNodeId,
        long epoch,
        long nowMs,
        long leaseDurationMs)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(shardId);
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerNodeId);
        EnsurePositiveOrZero(epoch, nameof(epoch));
        EnsurePositiveOrZero(nowMs, nameof(nowMs));
        if (leaseDurationMs <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(leaseDurationMs), "Lease duration must be positive.");
        }

        if (IsEpochRevoked(shardId, epoch))
        {
            throw new InvalidOperationException($"Epoch {epoch} for shard '{shardId}' has been revoked.");
        }

        long nextSequence = 1;
        if (_highWater.TryGetValue(shardId, out ShardHighWaterMark current))
        {
            if (epoch < current.Epoch)
            {
                throw new InvalidOperationException(
                    $"Cannot issue stale epoch {epoch} for shard '{shardId}'; high-water epoch is {current.Epoch}.");
            }

            if (epoch == current.Epoch)
            {
                nextSequence = checked(current.Sequence + 1);
            }
        }

        _highWater[shardId] = new ShardHighWaterMark(epoch, nextSequence, ownerNodeId, nowMs);
        long expiresAt = checked(nowMs + leaseDurationMs);
        return new FencingToken(epoch, nextSequence, shardId, ownerNodeId, nowMs, expiresAt);
    }

    public FencingCheckResult ValidateAndAdvance(FencingToken token, long nowMs)
    {
        FencingCheckResult check = CheckReadOnly(token, nowMs);
        if (!check.Allowed)
        {
            return check;
        }

        _highWater[token.ShardId] = new ShardHighWaterMark(token.Epoch, token.Sequence, token.OwnerNodeId, nowMs);
        return new FencingCheckResult(true, token.Epoch, token.Sequence, "Token accepted.");
    }

    public FencingCheckResult CheckReadOnly(FencingToken token, long nowMs)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token.ShardId);
        ArgumentException.ThrowIfNullOrWhiteSpace(token.OwnerNodeId);
        EnsurePositiveOrZero(nowMs, nameof(nowMs));

        if (token.Epoch < 0 || token.Sequence <= 0)
        {
            return new FencingCheckResult(false, 0, 0, "Token epoch must be >= 0 and sequence must be > 0.");
        }

        if (token.ExpiresAtMs <= token.IssuedAtMs)
        {
            return new FencingCheckResult(false, 0, 0, "Token expiration must be strictly greater than issue timestamp.");
        }

        ShardHighWaterMark mark = GetHighWaterMark(token.ShardId);
        if (IsEpochRevoked(token.ShardId, token.Epoch))
        {
            return new FencingCheckResult(false, mark.Epoch, mark.Sequence, $"Epoch {token.Epoch} is revoked.");
        }

        if (token.IsExpired(nowMs))
        {
            return new FencingCheckResult(false, mark.Epoch, mark.Sequence, "Fencing token lease has expired.");
        }

        if (token.Epoch < mark.Epoch)
        {
            return new FencingCheckResult(
                false,
                mark.Epoch,
                mark.Sequence,
                $"Stale epoch {token.Epoch}; shard high-water epoch is {mark.Epoch}.");
        }

        if (token.Epoch == mark.Epoch && token.Sequence < mark.Sequence)
        {
            return new FencingCheckResult(
                false,
                mark.Epoch,
                mark.Sequence,
                $"Stale sequence {token.Sequence} in epoch {token.Epoch}; high-water sequence is {mark.Sequence}.");
        }

        return new FencingCheckResult(true, mark.Epoch, mark.Sequence, "Token is valid.");
    }

    public void RevokeEpoch(string shardId, long epoch)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(shardId);
        EnsurePositiveOrZero(epoch, nameof(epoch));

        if (!_revokedEpochs.TryGetValue(shardId, out HashSet<long>? set))
        {
            set = [];
            _revokedEpochs[shardId] = set;
        }

        set.Add(epoch);
    }

    public bool IsEpochRevoked(string shardId, long epoch)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(shardId);
        return _revokedEpochs.TryGetValue(shardId, out HashSet<long>? set) && set.Contains(epoch);
    }

    public int PruneRevocationsBelow(string shardId, long minRetainedEpoch)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(shardId);
        if (!_revokedEpochs.TryGetValue(shardId, out HashSet<long>? set))
        {
            return 0;
        }

        return set.RemoveWhere(epoch => epoch < minRetainedEpoch);
    }

    public ShardHighWaterMark GetHighWaterMark(string shardId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(shardId);
        return _highWater.TryGetValue(shardId, out ShardHighWaterMark mark)
            ? mark
            : new ShardHighWaterMark(0, 0, null, 0);
    }

    public static void EncodeHeader(FencingToken token, Span<byte> destination)
    {
        if (destination.Length < EncodedHeaderSize)
        {
            throw new ArgumentException($"Destination span must be at least {EncodedHeaderSize} bytes.", nameof(destination));
        }

        BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(0, 4), FrameMagic);
        BinaryPrimitives.WriteInt64BigEndian(destination.Slice(4, 8), token.Epoch);
        BinaryPrimitives.WriteInt64BigEndian(destination.Slice(12, 8), token.Sequence);
        BinaryPrimitives.WriteInt64BigEndian(destination.Slice(20, 8), token.IssuedAtMs);
        BinaryPrimitives.WriteInt64BigEndian(destination.Slice(28, 8), token.ExpiresAtMs);
        uint checksum = ComputeChecksum(destination.Slice(0, 36));
        BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(36, 4), checksum);
    }

    public static FencingToken DecodeHeader(ReadOnlySpan<byte> source, string shardId, string ownerNodeId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(shardId);
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerNodeId);

        if (source.Length < EncodedHeaderSize)
        {
            throw new FormatException($"Fencing token header requires {EncodedHeaderSize} bytes.");
        }

        uint magic = BinaryPrimitives.ReadUInt32BigEndian(source.Slice(0, 4));
        if (magic != FrameMagic)
        {
            throw new FormatException("Invalid fencing token magic header.");
        }

        uint expectedChecksum = BinaryPrimitives.ReadUInt32BigEndian(source.Slice(36, 4));
        uint actualChecksum = ComputeChecksum(source.Slice(0, 36));
        if (expectedChecksum != actualChecksum)
        {
            throw new FormatException("Fencing token header checksum mismatch.");
        }

        long epoch = BinaryPrimitives.ReadInt64BigEndian(source.Slice(4, 8));
        long sequence = BinaryPrimitives.ReadInt64BigEndian(source.Slice(12, 8));
        long issuedAt = BinaryPrimitives.ReadInt64BigEndian(source.Slice(20, 8));
        long expiresAt = BinaryPrimitives.ReadInt64BigEndian(source.Slice(28, 8));
        return new FencingToken(epoch, sequence, shardId, ownerNodeId, issuedAt, expiresAt);
    }

    private static uint ComputeChecksum(ReadOnlySpan<byte> data)
    {
        uint crc = 2166136261U;
        foreach (byte b in data)
        {
            crc ^= b;
            crc *= 16777619U;
        }

        return crc;
    }

    private static void EnsurePositiveOrZero(long value, string paramName)
    {
        if (value < 0)
        {
            throw new ArgumentOutOfRangeException(paramName, "Value must be non-negative.");
        }
    }
}
