using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using Strata.Core.Storage;

namespace Strata.Core.DataTypes.Misc;

public enum UuidVariant
{
    Ncs = 0,
    Rfc9562 = 1,
    Microsoft = 2,
    FutureReserved = 3
}

public readonly record struct UuidMetadata(
    Guid Value,
    int Version,
    UuidVariant Variant,
    long? UnixTimestampMs,
    int? SubMillisecondSequence,
    bool IsNil,
    bool IsMax);

/// <summary>
/// Gerador e codec RFC 9562 para UUIDv4 aleatório e UUIDv7 ordenável no tempo,
/// com contador monotônico intra-milissegundo e serialização big-endian para índices B+.
/// </summary>
public sealed class UuidGeneratorV4AndV7
{
    public const int ByteLength = 16;
    private const long Max48BitTimestampMs = 0x0000_FFFF_FFFF_FFFFL;
    private const int Max12BitSequence = 0x0FFF;

    public static readonly Guid NilUuid = Guid.Empty;
    public static readonly Guid MaxUuid = Guid.ParseExact("ffffffff-ffff-ffff-ffff-ffffffffffff", "D");

    private static readonly string[] AcceptedFormats = ["D", "N", "B", "P"];

    private readonly object _sync = new();
    private readonly Func<long> _utcMillisecondsProvider;
    private long _lastTimestampMs = -1L;
    private int _sequenceCounter;

    public UuidGeneratorV4AndV7()
        : this(() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
    {
    }

    public UuidGeneratorV4AndV7(Func<long> utcMillisecondsProvider)
    {
        _utcMillisecondsProvider = utcMillisecondsProvider ?? throw new ArgumentNullException(nameof(utcMillisecondsProvider));
    }

    public Guid GenerateV4()
    {
        Span<byte> bytes = stackalloc byte[ByteLength];
        RandomNumberGenerator.Fill(bytes);
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x40);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid((ReadOnlySpan<byte>)bytes, true);
    }

    public Guid GenerateV7()
    {
        return GenerateV7(_utcMillisecondsProvider());
    }

    public Guid GenerateV7(long unixTimestampMs)
    {
        if (unixTimestampMs < 0 || unixTimestampMs > Max48BitTimestampMs)
        {
            throw new StrataStorageException(
                "ST3401",
                $"Timestamp Unix em milissegundos ({unixTimestampMs}) fora da faixa de 48 bits para UUIDv7.");
        }

        long effectiveMs;
        int sequence;
        lock (_sync)
        {
            if (unixTimestampMs > _lastTimestampMs)
            {
                _lastTimestampMs = unixTimestampMs;
                _sequenceCounter = RandomNumberGenerator.GetInt32(0, 1024);
            }
            else
            {
                _sequenceCounter++;
                if (_sequenceCounter > Max12BitSequence)
                {
                    if (_lastTimestampMs >= Max48BitTimestampMs)
                    {
                        throw new StrataStorageException(
                            "ST3401",
                            "Overflow do contador monotônico no limite máximo de timestamp UUIDv7.");
                    }

                    _lastTimestampMs++;
                    _sequenceCounter = 0;
                }
            }

            effectiveMs = _lastTimestampMs;
            sequence = _sequenceCounter;
        }

        Span<byte> bytes = stackalloc byte[ByteLength];
        Write48BitTimestamp(bytes, effectiveMs);
        bytes[6] = (byte)(0x70 | ((sequence >> 8) & 0x0F));
        bytes[7] = (byte)(sequence & 0xFF);
        RandomNumberGenerator.Fill(bytes.Slice(8, 8));
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid((ReadOnlySpan<byte>)bytes, true);
    }

    public IReadOnlyList<Guid> GenerateBatchV7(int count)
    {
        if (count < 0 || count > 1_000_000)
        {
            throw new StrataStorageException("ST3406", $"Quantidade de UUIDs inválida para lote: {count}.");
        }

        Guid[] results = new Guid[count];
        for (int i = 0; i < count; i++)
        {
            results[i] = GenerateV7();
        }
        return results;
    }

    public static byte[] ToBigEndianBytes(Guid value)
    {
        byte[] buffer = new byte[ByteLength];
        WriteBigEndianBytes(value, buffer);
        return buffer;
    }

    public static void WriteBigEndianBytes(Guid value, Span<byte> destination)
    {
        if (destination.Length < ByteLength)
        {
            throw new StrataStorageException(
                "ST3402",
                $"Buffer de destino deve possuir ao menos {ByteLength} bytes para UUID.");
        }

        value.TryWriteBytes(destination, true, out _);
    }

    public static Guid FromBigEndianBytes(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != ByteLength)
        {
            throw new StrataStorageException(
                "ST3403",
                $"UUID em formato binário exige exatamente {ByteLength} bytes, recebido {bytes.Length}.");
        }

        return new Guid(bytes, true);
    }

    public static int CompareBigEndian(Guid left, Guid right)
    {
        Span<byte> leftBytes = stackalloc byte[ByteLength];
        Span<byte> rightBytes = stackalloc byte[ByteLength];
        left.TryWriteBytes(leftBytes, true, out _);
        right.TryWriteBytes(rightBytes, true, out _);
        return leftBytes.SequenceCompareTo(rightBytes);
    }

    public static int GetVersion(Guid value)
    {
        Span<byte> bytes = stackalloc byte[ByteLength];
        value.TryWriteBytes(bytes, true, out _);
        return (bytes[6] >> 4) & 0x0F;
    }

    public static UuidVariant GetVariant(Guid value)
    {
        Span<byte> bytes = stackalloc byte[ByteLength];
        value.TryWriteBytes(bytes, true, out _);
        return DecodeVariant(bytes[8]);
    }

    public static bool TryExtractUnixTimestampMs(Guid value, out long unixTimestampMs)
    {
        Span<byte> bytes = stackalloc byte[ByteLength];
        value.TryWriteBytes(bytes, true, out _);
        int version = (bytes[6] >> 4) & 0x0F;
        if (version != 7 || DecodeVariant(bytes[8]) != UuidVariant.Rfc9562)
        {
            unixTimestampMs = 0L;
            return false;
        }

        unixTimestampMs = Read48BitTimestamp(bytes);
        return true;
    }

    public static UuidMetadata Inspect(Guid value)
    {
        Span<byte> bytes = stackalloc byte[ByteLength];
        value.TryWriteBytes(bytes, true, out _);
        int version = (bytes[6] >> 4) & 0x0F;
        UuidVariant variant = DecodeVariant(bytes[8]);
        long? ts = null;
        int? seq = null;
        if (version == 7 && variant == UuidVariant.Rfc9562)
        {
            ts = Read48BitTimestamp(bytes);
            seq = ((bytes[6] & 0x0F) << 8) | bytes[7];
        }

        return new UuidMetadata(
            value,
            version,
            variant,
            ts,
            seq,
            value == NilUuid,
            value == MaxUuid);
    }

    public static Guid Parse(string input, int? requiredVersion = null)
    {
        if (!TryParse(input, out Guid parsed))
        {
            throw new StrataStorageException("ST3404", $"Literal UUID inválido: '{input}'.");
        }

        if (requiredVersion.HasValue)
        {
            int actualVersion = GetVersion(parsed);
            if (actualVersion != requiredVersion.Value)
            {
                throw new StrataStorageException(
                    "ST3405",
                    $"UUID esperava versão v{requiredVersion.Value}, mas recebeu v{actualVersion}.");
            }
        }

        return parsed;
    }

    public static bool TryParse(string? input, out Guid result)
    {
        result = Guid.Empty;
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        ReadOnlySpan<char> span = input.AsSpan().Trim();
        if (span.StartsWith("urn:uuid:", StringComparison.OrdinalIgnoreCase))
        {
            ReadOnlySpan<char> urnBody = span.Slice(9);
            return Guid.TryParseExact(urnBody, "D", out result);
        }

        foreach (string fmt in AcceptedFormats)
        {
            if (Guid.TryParseExact(span, fmt, out result))
            {
                return true;
            }
        }

        return false;
    }

    public static string FormatCanonical(Guid value)
    {
        return value.ToString("D");
    }

    private static UuidVariant DecodeVariant(byte byte8)
    {
        if ((byte8 & 0x80) == 0)
        {
            return UuidVariant.Ncs;
        }
        if ((byte8 & 0xC0) == 0x80)
        {
            return UuidVariant.Rfc9562;
        }
        if ((byte8 & 0xE0) == 0xC0)
        {
            return UuidVariant.Microsoft;
        }
        return UuidVariant.FutureReserved;
    }

    private static void Write48BitTimestamp(Span<byte> target, long timestampMs)
    {
        target[0] = (byte)(timestampMs >> 40);
        target[1] = (byte)(timestampMs >> 32);
        target[2] = (byte)(timestampMs >> 24);
        target[3] = (byte)(timestampMs >> 16);
        target[4] = (byte)(timestampMs >> 8);
        target[5] = (byte)timestampMs;
    }

    private static long Read48BitTimestamp(ReadOnlySpan<byte> source)
    {
        return ((long)source[0] << 40)
            | ((long)source[1] << 32)
            | ((long)source[2] << 24)
            | ((long)source[3] << 16)
            | ((long)source[4] << 8)
            | source[5];
    }
}
