using System;
using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Numerics;

namespace Strata.Core.Storage.Checksums;

public readonly record struct XxHash64VerificationResult(
    bool IsValid,
    ulong ExpectedDigest,
    ulong ActualDigest,
    long BytesVerified);

/// <summary>
/// Implementa verificação e cálculo de digest xxHash64 conforme a especificação oficial,
/// com suporte a streaming sem alocações adicionais, streams de disco e quadros com campo embutido.
/// </summary>
public sealed class XxHash64Verifier
{
    private const ulong Prime64_1 = 0x9E3779B185EBCA87UL;
    private const ulong Prime64_2 = 0xC2B2AE3D27D4EB4FUL;
    private const ulong Prime64_3 = 0x165667B19E3779F9UL;
    private const ulong Prime64_4 = 0x85EBCA77C2B2AE63UL;
    private const ulong Prime64_5 = 0x27D4EB2F165667C5UL;

    private readonly byte[] _buffer = new byte[32];
    private ulong _seed;
    private ulong _totalLength;
    private ulong _v1;
    private ulong _v2;
    private ulong _v3;
    private ulong _v4;
    private int _bufferCount;

    public XxHash64Verifier()
        : this(0UL)
    {
    }

    public XxHash64Verifier(ulong seed)
    {
        InitializeSeed(seed);
    }

    public ulong Seed => _seed;

    public long TotalBytesProcessed => checked((long)_totalLength);

    public void Reset(ulong? newSeed = null)
    {
        InitializeSeed(newSeed ?? _seed);
    }

    public void Append(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
        {
            return;
        }

        int offset = 0;
        int remaining = data.Length;
        _totalLength += (ulong)remaining;

        if (_bufferCount > 0)
        {
            int toCopy = Math.Min(32 - _bufferCount, remaining);
            data.Slice(0, toCopy).CopyTo(_buffer.AsSpan(_bufferCount));
            _bufferCount += toCopy;
            offset += toCopy;
            remaining -= toCopy;

            if (_bufferCount == 32)
            {
                FoldStripe(_buffer);
                _bufferCount = 0;
            }
        }

        while (remaining >= 32)
        {
            FoldStripe(data.Slice(offset, 32));
            offset += 32;
            remaining -= 32;
        }

        if (remaining > 0)
        {
            data.Slice(offset, remaining).CopyTo(_buffer.AsSpan(0, remaining));
            _bufferCount = remaining;
        }
    }

    public void AppendZeroes(int count)
    {
        if (count < 0)
        {
            throw new StrataStorageException("ST6204", $"Contagem de bytes nulos inválida para xxHash64: {count}.");
        }
        if (count == 0)
        {
            return;
        }

        Span<byte> zeroes = stackalloc byte[64];
        zeroes.Clear();
        int remaining = count;
        while (remaining > 0)
        {
            int step = Math.Min(remaining, zeroes.Length);
            Append(zeroes.Slice(0, step));
            remaining -= step;
        }
    }

    public ulong GetCurrentDigest()
    {
        ulong hash;
        if (_totalLength >= 32UL)
        {
            hash = BitOperations.RotateLeft(_v1, 1)
                + BitOperations.RotateLeft(_v2, 7)
                + BitOperations.RotateLeft(_v3, 12)
                + BitOperations.RotateLeft(_v4, 18);
            hash = MergeRound(hash, _v1);
            hash = MergeRound(hash, _v2);
            hash = MergeRound(hash, _v3);
            hash = MergeRound(hash, _v4);
        }
        else
        {
            hash = _seed + Prime64_5;
        }

        hash += _totalLength;
        return FinalizeTail(hash, _buffer.AsSpan(0, _bufferCount));
    }

    public bool TryWriteDigest(Span<byte> destination)
    {
        if (destination.Length < sizeof(ulong))
        {
            return false;
        }

        BinaryPrimitives.WriteUInt64LittleEndian(destination, GetCurrentDigest());
        return true;
    }

    public static ulong Compute(ReadOnlySpan<byte> data, ulong seed = 0UL)
    {
        int length = data.Length;
        int offset = 0;
        ulong hash;

        if (length >= 32)
        {
            ulong v1 = seed + Prime64_1 + Prime64_2;
            ulong v2 = seed + Prime64_2;
            ulong v3 = seed;
            ulong v4 = seed - Prime64_1;

            int limit = length - 32;
            while (offset <= limit)
            {
                v1 = Round(v1, BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(offset, 8)));
                v2 = Round(v2, BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(offset + 8, 8)));
                v3 = Round(v3, BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(offset + 16, 8)));
                v4 = Round(v4, BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(offset + 24, 8)));
                offset += 32;
            }

            hash = BitOperations.RotateLeft(v1, 1)
                + BitOperations.RotateLeft(v2, 7)
                + BitOperations.RotateLeft(v3, 12)
                + BitOperations.RotateLeft(v4, 18);
            hash = MergeRound(hash, v1);
            hash = MergeRound(hash, v2);
            hash = MergeRound(hash, v3);
            hash = MergeRound(hash, v4);
        }
        else
        {
            hash = seed + Prime64_5;
        }

        hash += (ulong)length;
        return FinalizeTail(hash, data.Slice(offset));
    }

    public static ulong ComputeWithZeroedSlice(
        ReadOnlySpan<byte> data,
        int zeroOffset,
        int zeroLength,
        ulong seed = 0UL)
    {
        if (zeroOffset < 0 || zeroLength < 0 || zeroOffset > data.Length || zeroLength > data.Length - zeroOffset)
        {
            throw new StrataStorageException(
                "ST6204",
                $"Fatia zerada inválida (offset={zeroOffset}, length={zeroLength}) para buffer de {data.Length} bytes.");
        }

        XxHash64Verifier verifier = new(seed);
        verifier.Append(data.Slice(0, zeroOffset));
        verifier.AppendZeroes(zeroLength);
        verifier.Append(data.Slice(zeroOffset + zeroLength));
        return verifier.GetCurrentDigest();
    }

    public static ulong ComputeStream(Stream stream, ulong seed = 0UL, int bufferSize = 8192)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanRead)
        {
            throw new StrataStorageException("ST6203", "Stream fornecido para xxHash64 não suporta leitura.");
        }
        if (bufferSize < 64)
        {
            throw new StrataStorageException("ST6204", $"Tamanho de buffer inválido para xxHash64: {bufferSize}.");
        }

        byte[] buffer = new byte[bufferSize];
        XxHash64Verifier verifier = new(seed);
        int bytesRead;
        while ((bytesRead = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            verifier.Append(buffer.AsSpan(0, bytesRead));
        }

        return verifier.GetCurrentDigest();
    }

    public static string ComputeHex(ReadOnlySpan<byte> data, ulong seed = 0UL, bool uppercase = false)
    {
        return FormatHexDigest(Compute(data, seed), uppercase);
    }

    public static string FormatHexDigest(ulong digest, bool uppercase = false)
    {
        return digest.ToString(uppercase ? "X16" : "x16", CultureInfo.InvariantCulture);
    }

    public static ulong ParseHexDigest(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex) || hex.Length != 16)
        {
            throw new StrataStorageException(
                "ST6202",
                "Digest xxHash64 em hexadecimal deve possuir exatamente 16 caracteres.");
        }

        for (int i = 0; i < hex.Length; i++)
        {
            if (!char.IsAsciiHexDigit(hex[i]))
            {
                throw new StrataStorageException(
                    "ST6202",
                    $"Caractere hexadecimal inválido no digest xxHash64 na posição {i}.");
            }
        }

        return ulong.Parse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
    }

    public static bool Verify(ReadOnlySpan<byte> data, ulong expectedDigest, ulong seed = 0UL)
    {
        return Compute(data, seed) == expectedDigest;
    }

    public static bool VerifyHex(ReadOnlySpan<byte> data, string expectedHex, ulong seed = 0UL)
    {
        ulong expected = ParseHexDigest(expectedHex);
        return Compute(data, seed) == expected;
    }

    public static void VerifyOrThrow(
        ReadOnlySpan<byte> data,
        ulong expectedDigest,
        ulong seed = 0UL,
        string? context = null)
    {
        ulong actual = Compute(data, seed);
        if (actual != expectedDigest)
        {
            string label = string.IsNullOrWhiteSpace(context) ? "bloco" : context.Trim();
            throw new StrataStorageException(
                "ST6201",
                $"Falha de verificação xxHash64 em {label}: esperado 0x{expectedDigest:X16}, obtido 0x{actual:X16}.");
        }
    }

    public static XxHash64VerificationResult VerifyStream(
        Stream stream,
        ulong expectedDigest,
        ulong seed = 0UL,
        int bufferSize = 8192)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanRead)
        {
            throw new StrataStorageException("ST6203", "Stream fornecido para verificação xxHash64 não suporta leitura.");
        }
        if (bufferSize < 64)
        {
            throw new StrataStorageException("ST6204", $"Tamanho de buffer inválido para xxHash64: {bufferSize}.");
        }

        byte[] buffer = new byte[bufferSize];
        XxHash64Verifier verifier = new(seed);
        int bytesRead;
        while ((bytesRead = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            verifier.Append(buffer.AsSpan(0, bytesRead));
        }

        ulong actual = verifier.GetCurrentDigest();
        return new XxHash64VerificationResult(actual == expectedDigest, expectedDigest, actual, verifier.TotalBytesProcessed);
    }

    public static ulong StampFrameDigest(Span<byte> frameBuffer, int digestOffset, ulong seed = 0UL)
    {
        ValidateDigestOffset(frameBuffer.Length, digestOffset);
        ulong digest = ComputeWithZeroedSlice(frameBuffer, digestOffset, sizeof(ulong), seed);
        BinaryPrimitives.WriteUInt64LittleEndian(frameBuffer.Slice(digestOffset, sizeof(ulong)), digest);
        return digest;
    }

    public static XxHash64VerificationResult VerifyFrameDigest(
        ReadOnlySpan<byte> frameBuffer,
        int digestOffset,
        ulong seed = 0UL)
    {
        ValidateDigestOffset(frameBuffer.Length, digestOffset);
        ulong expected = BinaryPrimitives.ReadUInt64LittleEndian(frameBuffer.Slice(digestOffset, sizeof(ulong)));
        ulong actual = ComputeWithZeroedSlice(frameBuffer, digestOffset, sizeof(ulong), seed);
        return new XxHash64VerificationResult(expected == actual, expected, actual, frameBuffer.Length);
    }

    private void InitializeSeed(ulong seed)
    {
        _seed = seed;
        _totalLength = 0UL;
        _v1 = seed + Prime64_1 + Prime64_2;
        _v2 = seed + Prime64_2;
        _v3 = seed;
        _v4 = seed - Prime64_1;
        _bufferCount = 0;
        Array.Clear(_buffer, 0, _buffer.Length);
    }

    private void FoldStripe(ReadOnlySpan<byte> stripe)
    {
        _v1 = Round(_v1, BinaryPrimitives.ReadUInt64LittleEndian(stripe.Slice(0, 8)));
        _v2 = Round(_v2, BinaryPrimitives.ReadUInt64LittleEndian(stripe.Slice(8, 8)));
        _v3 = Round(_v3, BinaryPrimitives.ReadUInt64LittleEndian(stripe.Slice(16, 8)));
        _v4 = Round(_v4, BinaryPrimitives.ReadUInt64LittleEndian(stripe.Slice(24, 8)));
    }

    private static ulong Round(ulong acc, ulong input)
    {
        acc += input * Prime64_2;
        acc = BitOperations.RotateLeft(acc, 31);
        acc *= Prime64_1;
        return acc;
    }

    private static ulong MergeRound(ulong acc, ulong value)
    {
        ulong val = Round(0UL, value);
        acc ^= val;
        acc = acc * Prime64_1 + Prime64_4;
        return acc;
    }

    private static ulong FinalizeTail(ulong hash, ReadOnlySpan<byte> tail)
    {
        int offset = 0;
        int remaining = tail.Length;

        while (remaining >= 8)
        {
            ulong k1 = Round(0UL, BinaryPrimitives.ReadUInt64LittleEndian(tail.Slice(offset, 8)));
            hash ^= k1;
            hash = BitOperations.RotateLeft(hash, 27) * Prime64_1 + Prime64_4;
            offset += 8;
            remaining -= 8;
        }

        if (remaining >= 4)
        {
            hash ^= (ulong)BinaryPrimitives.ReadUInt32LittleEndian(tail.Slice(offset, 4)) * Prime64_1;
            hash = BitOperations.RotateLeft(hash, 23) * Prime64_2 + Prime64_3;
            offset += 4;
            remaining -= 4;
        }

        while (remaining > 0)
        {
            hash ^= tail[offset] * Prime64_5;
            hash = BitOperations.RotateLeft(hash, 11) * Prime64_1;
            offset++;
            remaining--;
        }

        hash ^= hash >> 33;
        hash *= Prime64_2;
        hash ^= hash >> 29;
        hash *= Prime64_3;
        hash ^= hash >> 32;
        return hash;
    }

    private static void ValidateDigestOffset(int bufferLength, int digestOffset)
    {
        if (digestOffset < 0 || digestOffset > bufferLength - sizeof(ulong))
        {
            throw new StrataStorageException(
                "ST6205",
                $"Offset de digest xxHash64 inválido ({digestOffset}) para quadro de {bufferLength} bytes.");
        }
    }
}
