using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;

namespace Strata.Core.Distributed.Wire;

public readonly record struct PgWireFrame(byte Type, ReadOnlyMemory<byte> Payload);

public enum PgWireDecodeStatus
{
    Complete = 0,
    NeedMoreData = 1,
    InvalidFrame = 2
}

public sealed class PgWireFrameCodec
{
    public const int HeaderSize = 5;
    public const int LengthFieldSize = 4;
    public const int DefaultMaxFrameLength = 64 * 1024 * 1024;
    public const int StartupProtocolVersion30 = 196608;
    public const int SslRequestCode = 80877103;
    public const int CancelRequestCode = 80877102;

    public int MaxFrameLength { get; }

    public PgWireFrameCodec(int maxFrameLength = DefaultMaxFrameLength)
    {
        if (maxFrameLength < LengthFieldSize)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxFrameLength),
                maxFrameLength,
                $"Maximum frame length must be at least {LengthFieldSize} bytes.");
        }

        MaxFrameLength = maxFrameLength;
    }

    public byte[] Encode(byte messageType, ReadOnlySpan<byte> payload)
    {
        int totalLength = checked(LengthFieldSize + payload.Length);
        if (totalLength > MaxFrameLength)
        {
            throw new ArgumentOutOfRangeException(
                nameof(payload),
                payload.Length,
                $"Encoded frame length {totalLength} exceeds maximum {MaxFrameLength}.");
        }

        byte[] buffer = new byte[HeaderSize + payload.Length];
        buffer[0] = messageType;
        BinaryPrimitives.WriteInt32BigEndian(buffer.AsSpan(1, LengthFieldSize), totalLength);
        payload.CopyTo(buffer.AsSpan(HeaderSize));
        return buffer;
    }

    public bool TryEncode(byte messageType, ReadOnlySpan<byte> payload, Span<byte> destination, out int bytesWritten)
    {
        int totalLength = checked(LengthFieldSize + payload.Length);
        int required = HeaderSize + payload.Length;
        if (totalLength > MaxFrameLength || destination.Length < required)
        {
            bytesWritten = 0;
            return false;
        }

        destination[0] = messageType;
        BinaryPrimitives.WriteInt32BigEndian(destination.Slice(1, LengthFieldSize), totalLength);
        payload.CopyTo(destination.Slice(HeaderSize));
        bytesWritten = required;
        return true;
    }

    public byte[] EncodeStartupMessage(IReadOnlyDictionary<string, string> parameters, int protocolVersion = StartupProtocolVersion30)
    {
        ArgumentNullException.ThrowIfNull(parameters);

        int payloadBytes = LengthFieldSize + 1;
        foreach (KeyValuePair<string, string> pair in parameters)
        {
            if (string.IsNullOrEmpty(pair.Key))
            {
                throw new ArgumentException("Startup parameter keys must be non-empty.", nameof(parameters));
            }

            if (pair.Key.Contains('\0', StringComparison.Ordinal) || pair.Value.Contains('\0', StringComparison.Ordinal))
            {
                throw new ArgumentException("Startup parameter keys and values cannot contain null bytes.", nameof(parameters));
            }

            payloadBytes = checked(payloadBytes + Encoding.UTF8.GetByteCount(pair.Key) + 1 + Encoding.UTF8.GetByteCount(pair.Value) + 1);
        }

        int totalLength = checked(LengthFieldSize + payloadBytes);
        if (totalLength > MaxFrameLength)
        {
            throw new ArgumentOutOfRangeException(
                nameof(parameters),
                totalLength,
                $"Startup message length {totalLength} exceeds maximum {MaxFrameLength}.");
        }

        byte[] buffer = new byte[totalLength];
        BinaryPrimitives.WriteInt32BigEndian(buffer.AsSpan(0, LengthFieldSize), totalLength);
        BinaryPrimitives.WriteInt32BigEndian(buffer.AsSpan(LengthFieldSize, LengthFieldSize), protocolVersion);

        int offset = LengthFieldSize * 2;
        foreach (KeyValuePair<string, string> pair in parameters)
        {
            offset += Encoding.UTF8.GetBytes(pair.Key.AsSpan(), buffer.AsSpan(offset));
            buffer[offset++] = 0;
            offset += Encoding.UTF8.GetBytes(pair.Value.AsSpan(), buffer.AsSpan(offset));
            buffer[offset++] = 0;
        }

        buffer[offset] = 0;
        return buffer;
    }

    public bool TryDecode(
        ReadOnlyMemory<byte> buffer,
        out PgWireFrame frame,
        out int bytesConsumed,
        out PgWireDecodeStatus status,
        out string? error)
    {
        frame = default;
        bytesConsumed = 0;
        error = null;

        if (buffer.Length < HeaderSize)
        {
            status = PgWireDecodeStatus.NeedMoreData;
            return false;
        }

        ReadOnlySpan<byte> span = buffer.Span;
        byte messageType = span[0];
        int lengthField = BinaryPrimitives.ReadInt32BigEndian(span.Slice(1, LengthFieldSize));

        if (lengthField < LengthFieldSize)
        {
            status = PgWireDecodeStatus.InvalidFrame;
            error = $"Invalid frame length {lengthField}: must be at least {LengthFieldSize}.";
            return false;
        }

        if (lengthField > MaxFrameLength)
        {
            status = PgWireDecodeStatus.InvalidFrame;
            error = $"Frame length {lengthField} exceeds configured maximum {MaxFrameLength}.";
            return false;
        }

        int totalFrameSize = 1 + lengthField;
        if (buffer.Length < totalFrameSize)
        {
            status = PgWireDecodeStatus.NeedMoreData;
            return false;
        }

        ReadOnlyMemory<byte> payload = buffer.Slice(HeaderSize, lengthField - LengthFieldSize);
        frame = new PgWireFrame(messageType, payload);
        bytesConsumed = totalFrameSize;
        status = PgWireDecodeStatus.Complete;
        return true;
    }

    public bool DecodeAll(
        ReadOnlyMemory<byte> buffer,
        out List<PgWireFrame> frames,
        out ReadOnlyMemory<byte> remainder,
        out string? error)
    {
        frames = new List<PgWireFrame>();
        remainder = buffer;
        error = null;

        while (!remainder.IsEmpty)
        {
            if (TryDecode(remainder, out PgWireFrame frame, out int consumed, out PgWireDecodeStatus status, out string? decodeError))
            {
                frames.Add(frame);
                remainder = remainder.Slice(consumed);
                continue;
            }

            if (status == PgWireDecodeStatus.NeedMoreData)
            {
                return true;
            }

            error = decodeError;
            return false;
        }

        return true;
    }

    public bool TryDecodeStartupMessage(
        ReadOnlyMemory<byte> buffer,
        out int protocolVersion,
        out Dictionary<string, string> parameters,
        out int bytesConsumed,
        out PgWireDecodeStatus status,
        out string? error)
    {
        protocolVersion = 0;
        parameters = new Dictionary<string, string>(StringComparer.Ordinal);
        bytesConsumed = 0;
        error = null;

        if (buffer.Length < LengthFieldSize * 2)
        {
            status = PgWireDecodeStatus.NeedMoreData;
            return false;
        }

        ReadOnlySpan<byte> span = buffer.Span;
        int totalLength = BinaryPrimitives.ReadInt32BigEndian(span.Slice(0, LengthFieldSize));
        if (totalLength < LengthFieldSize * 2)
        {
            status = PgWireDecodeStatus.InvalidFrame;
            error = $"Invalid startup length {totalLength}.";
            return false;
        }

        if (totalLength > MaxFrameLength)
        {
            status = PgWireDecodeStatus.InvalidFrame;
            error = $"Startup length {totalLength} exceeds maximum {MaxFrameLength}.";
            return false;
        }

        if (buffer.Length < totalLength)
        {
            status = PgWireDecodeStatus.NeedMoreData;
            return false;
        }

        protocolVersion = BinaryPrimitives.ReadInt32BigEndian(span.Slice(LengthFieldSize, LengthFieldSize));
        bytesConsumed = totalLength;

        if (protocolVersion is SslRequestCode or CancelRequestCode)
        {
            status = PgWireDecodeStatus.Complete;
            return true;
        }

        ReadOnlySpan<byte> body = span.Slice(LengthFieldSize * 2, totalLength - (LengthFieldSize * 2));
        if (body.IsEmpty || body[^1] != 0)
        {
            status = PgWireDecodeStatus.InvalidFrame;
            error = "Startup message parameters must end with a null terminator byte.";
            return false;
        }

        int cursor = 0;
        while (cursor < body.Length - 1)
        {
            int keyEnd = body.Slice(cursor).IndexOf((byte)0);
            if (keyEnd <= 0)
            {
                status = PgWireDecodeStatus.InvalidFrame;
                error = "Startup parameter key is missing terminator or empty.";
                return false;
            }

            string key = Encoding.UTF8.GetString(body.Slice(cursor, keyEnd));
            cursor += keyEnd + 1;

            int valueEnd = body.Slice(cursor).IndexOf((byte)0);
            if (valueEnd < 0)
            {
                status = PgWireDecodeStatus.InvalidFrame;
                error = $"Startup parameter '{key}' value is missing null terminator.";
                return false;
            }

            string value = Encoding.UTF8.GetString(body.Slice(cursor, valueEnd));
            cursor += valueEnd + 1;
            parameters[key] = value;
        }

        status = PgWireDecodeStatus.Complete;
        return true;
    }
}
