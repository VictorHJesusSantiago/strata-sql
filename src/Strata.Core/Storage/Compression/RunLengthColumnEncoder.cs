using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using Strata.Core.Storage;

namespace Strata.Core.Storage.Compression;

public enum RleColumnKind : byte
{
    Int64 = 1,
    Bool = 2
}

public sealed record RleInt64Aggregate(
    int TotalCount,
    int NonNullCount,
    int NullCount,
    int RunCount,
    long Sum,
    long? Min,
    long? Max);

public sealed record RleBoolCounts(
    int TotalCount,
    int TrueCount,
    int FalseCount,
    int NullCount,
    int RunCount);

public sealed record RleRunEntry(
    int StartRow,
    int Length,
    bool IsNull,
    long? Int64Value,
    bool? BoolValue);

/// <summary>
/// Codificador Run-Length Encoding (RLE) para colunas inteiras de 64 bits e booleanas anuláveis,
/// com agregações diretas e filtragem no domínio comprimido sem materialização completa.
/// </summary>
public sealed class RunLengthColumnEncoder
{
    private const int HeaderSize = 14;
    private const int TrailerSize = 4;
    private const byte FormatVersion = 0x01;
    private const byte IntNullFlag = 0x00;
    private const byte IntNonNullFlag = 0x01;
    private const byte BoolNullState = 0x00;
    private const byte BoolFalseState = 0x01;
    private const byte BoolTrueState = 0x02;

    private static readonly byte[] Magic = [0x53, 0x52, 0x4C, 0x45];

    public byte[] EncodeInt64(IReadOnlyList<long?> values)
    {
        ArgumentNullException.ThrowIfNull(values);

        int totalRows = values.Count;
        List<byte> payload = new(Math.Max(16, totalRows / 2));
        int runCount = 0;
        int idx = 0;

        while (idx < totalRows)
        {
            long? current = values[idx];
            int runLen = 1;
            while (idx + runLen < totalRows && values[idx + runLen] == current)
            {
                runLen++;
            }

            runCount++;
            if (current.HasValue)
            {
                payload.Add(IntNonNullFlag);
                WriteVarUInt64(payload, (ulong)runLen);
                WriteVarUInt64(payload, EncodeZigZag64(current.Value));
            }
            else
            {
                payload.Add(IntNullFlag);
                WriteVarUInt64(payload, (ulong)runLen);
            }

            idx += runLen;
        }

        return FinalizeFrame(RleColumnKind.Int64, totalRows, runCount, payload);
    }

    public long?[] DecodeInt64(ReadOnlySpan<byte> encoded)
    {
        ParseAndValidateHeader(
            encoded,
            RleColumnKind.Int64,
            out int totalRows,
            out int runCount,
            out ReadOnlySpan<byte> payload);

        if (totalRows == 0)
        {
            VerifyEmptyPayload(payload, runCount);
            return Array.Empty<long?>();
        }

        long?[] result = new long?[totalRows];
        int pos = 0;
        int rowCursor = 0;

        for (int r = 0; r < runCount; r++)
        {
            ReadInt64Run(payload, ref pos, totalRows - rowCursor, r, out int runLen, out long? value);
            for (int k = 0; k < runLen; k++)
            {
                result[rowCursor + k] = value;
            }
            rowCursor += runLen;
        }

        ValidateEndOfRuns(pos, payload.Length, rowCursor, totalRows);
        return result;
    }

    public long? GetInt64At(ReadOnlySpan<byte> encoded, int rowIndex)
    {
        ParseAndValidateHeader(
            encoded,
            RleColumnKind.Int64,
            out int totalRows,
            out int runCount,
            out ReadOnlySpan<byte> payload);

        if (rowIndex < 0 || rowIndex >= totalRows)
        {
            throw new ArgumentOutOfRangeException(
                nameof(rowIndex),
                $"Row index {rowIndex} is out of bounds for row count {totalRows}.");
        }

        int pos = 0;
        int rowCursor = 0;
        for (int r = 0; r < runCount; r++)
        {
            ReadInt64Run(payload, ref pos, totalRows - rowCursor, r, out int runLen, out long? value);
            if (rowIndex < rowCursor + runLen)
            {
                return value;
            }
            rowCursor += runLen;
        }

        throw new StrataStorageException("ST6633", "RLE stream ended before reaching target row index.");
    }

    public RleInt64Aggregate AggregateInt64(ReadOnlySpan<byte> encoded)
    {
        ParseAndValidateHeader(
            encoded,
            RleColumnKind.Int64,
            out int totalRows,
            out int runCount,
            out ReadOnlySpan<byte> payload);

        if (totalRows == 0)
        {
            VerifyEmptyPayload(payload, runCount);
            return new RleInt64Aggregate(0, 0, 0, 0, 0L, null, null);
        }

        int pos = 0;
        int rowCursor = 0;
        int nonNullCount = 0;
        int nullCount = 0;
        Int128 sum = 0;
        long? min = null;
        long? max = null;

        for (int r = 0; r < runCount; r++)
        {
            ReadInt64Run(payload, ref pos, totalRows - rowCursor, r, out int runLen, out long? value);
            if (value.HasValue)
            {
                long v = value.Value;
                nonNullCount += runLen;
                sum += (Int128)runLen * v;
                min = !min.HasValue || v < min.Value ? v : min;
                max = !max.HasValue || v > max.Value ? v : max;
            }
            else
            {
                nullCount += runLen;
            }
            rowCursor += runLen;
        }

        ValidateEndOfRuns(pos, payload.Length, rowCursor, totalRows);
        if (sum < long.MinValue || sum > long.MaxValue)
        {
            throw new StrataStorageException("ST6636", "Sum overflowed 64-bit signed integer range during RLE aggregation.");
        }

        return new RleInt64Aggregate(totalRows, nonNullCount, nullCount, runCount, (long)sum, min, max);
    }

    public int[] FindInt64MatchingIndices(ReadOnlySpan<byte> encoded, long? targetValue)
    {
        ParseAndValidateHeader(
            encoded,
            RleColumnKind.Int64,
            out int totalRows,
            out int runCount,
            out ReadOnlySpan<byte> payload);

        if (totalRows == 0)
        {
            VerifyEmptyPayload(payload, runCount);
            return Array.Empty<int>();
        }

        List<int> matches = new();
        int pos = 0;
        int rowCursor = 0;

        for (int r = 0; r < runCount; r++)
        {
            ReadInt64Run(payload, ref pos, totalRows - rowCursor, r, out int runLen, out long? value);
            if (value == targetValue)
            {
                for (int k = 0; k < runLen; k++)
                {
                    matches.Add(rowCursor + k);
                }
            }
            rowCursor += runLen;
        }

        ValidateEndOfRuns(pos, payload.Length, rowCursor, totalRows);
        return matches.ToArray();
    }

    public byte[] EncodeBool(IReadOnlyList<bool?> values)
    {
        ArgumentNullException.ThrowIfNull(values);

        int totalRows = values.Count;
        List<byte> payload = new(Math.Max(16, totalRows / 4));
        int runCount = 0;
        int idx = 0;

        while (idx < totalRows)
        {
            bool? current = values[idx];
            int runLen = 1;
            while (idx + runLen < totalRows && values[idx + runLen] == current)
            {
                runLen++;
            }

            runCount++;
            byte state = current switch
            {
                null => BoolNullState,
                false => BoolFalseState,
                true => BoolTrueState
            };
            payload.Add(state);
            WriteVarUInt64(payload, (ulong)runLen);
            idx += runLen;
        }

        return FinalizeFrame(RleColumnKind.Bool, totalRows, runCount, payload);
    }

    public bool?[] DecodeBool(ReadOnlySpan<byte> encoded)
    {
        ParseAndValidateHeader(
            encoded,
            RleColumnKind.Bool,
            out int totalRows,
            out int runCount,
            out ReadOnlySpan<byte> payload);

        if (totalRows == 0)
        {
            VerifyEmptyPayload(payload, runCount);
            return Array.Empty<bool?>();
        }

        bool?[] result = new bool?[totalRows];
        int pos = 0;
        int rowCursor = 0;

        for (int r = 0; r < runCount; r++)
        {
            ReadBoolRun(payload, ref pos, totalRows - rowCursor, r, out int runLen, out bool? value);
            for (int k = 0; k < runLen; k++)
            {
                result[rowCursor + k] = value;
            }
            rowCursor += runLen;
        }

        ValidateEndOfRuns(pos, payload.Length, rowCursor, totalRows);
        return result;
    }

    public RleBoolCounts CountBoolValues(ReadOnlySpan<byte> encoded)
    {
        ParseAndValidateHeader(
            encoded,
            RleColumnKind.Bool,
            out int totalRows,
            out int runCount,
            out ReadOnlySpan<byte> payload);

        if (totalRows == 0)
        {
            VerifyEmptyPayload(payload, runCount);
            return new RleBoolCounts(0, 0, 0, 0, 0);
        }

        int pos = 0;
        int rowCursor = 0;
        int trueCount = 0;
        int falseCount = 0;
        int nullCount = 0;

        for (int r = 0; r < runCount; r++)
        {
            ReadBoolRun(payload, ref pos, totalRows - rowCursor, r, out int runLen, out bool? value);
            if (!value.HasValue)
            {
                nullCount += runLen;
            }
            else if (value.Value)
            {
                trueCount += runLen;
            }
            else
            {
                falseCount += runLen;
            }
            rowCursor += runLen;
        }

        ValidateEndOfRuns(pos, payload.Length, rowCursor, totalRows);
        return new RleBoolCounts(totalRows, trueCount, falseCount, nullCount, runCount);
    }

    public IReadOnlyList<RleRunEntry> InspectRuns(ReadOnlySpan<byte> encoded)
    {
        ParseHeaderAnyKind(
            encoded,
            out RleColumnKind kind,
            out int totalRows,
            out int runCount,
            out ReadOnlySpan<byte> payload);

        if (totalRows == 0)
        {
            VerifyEmptyPayload(payload, runCount);
            return Array.Empty<RleRunEntry>();
        }

        List<RleRunEntry> runs = new(runCount);
        int pos = 0;
        int rowCursor = 0;

        for (int r = 0; r < runCount; r++)
        {
            if (kind == RleColumnKind.Int64)
            {
                ReadInt64Run(payload, ref pos, totalRows - rowCursor, r, out int runLen, out long? val);
                runs.Add(new RleRunEntry(rowCursor, runLen, !val.HasValue, val, null));
                rowCursor += runLen;
            }
            else
            {
                ReadBoolRun(payload, ref pos, totalRows - rowCursor, r, out int runLen, out bool? val);
                runs.Add(new RleRunEntry(rowCursor, runLen, !val.HasValue, null, val));
                rowCursor += runLen;
            }
        }

        ValidateEndOfRuns(pos, payload.Length, rowCursor, totalRows);
        return runs;
    }

    public double EstimateInt64CompressionRatio(IReadOnlyList<long?> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (values.Count == 0)
        {
            return 1.0;
        }

        int rawBytes = values.Count * 9;
        byte[] encoded = EncodeInt64(values);
        return (double)rawBytes / encoded.Length;
    }

    public static ulong EncodeZigZag64(long value)
    {
        return unchecked((ulong)((value << 1) ^ (value >> 63)));
    }

    public static long DecodeZigZag64(ulong encoded)
    {
        return (long)(encoded >> 1) ^ -(long)(encoded & 1UL);
    }

    private static byte[] FinalizeFrame(RleColumnKind kind, int totalRows, int runCount, List<byte> payload)
    {
        byte[] frame = new byte[HeaderSize + payload.Count + TrailerSize];
        Magic.AsSpan().CopyTo(frame.AsSpan(0, 4));
        frame[4] = FormatVersion;
        frame[5] = (byte)kind;
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(6, 4), totalRows);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(10, 4), runCount);
        payload.CopyTo(frame, HeaderSize);

        int trailerOffset = HeaderSize + payload.Count;
        uint crc = ComputeFnv1a32(frame.AsSpan(0, trailerOffset));
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(trailerOffset, 4), crc);
        return frame;
    }

    private static void ParseAndValidateHeader(
        ReadOnlySpan<byte> encoded,
        RleColumnKind expectedKind,
        out int totalRows,
        out int runCount,
        out ReadOnlySpan<byte> payload)
    {
        ParseHeaderAnyKind(encoded, out RleColumnKind actualKind, out totalRows, out runCount, out payload);
        if (actualKind != expectedKind)
        {
            throw new StrataStorageException(
                "ST6631",
                $"RLE column kind mismatch: expected {expectedKind}, found {actualKind}.");
        }
    }

    private static void ParseHeaderAnyKind(
        ReadOnlySpan<byte> encoded,
        out RleColumnKind kind,
        out int totalRows,
        out int runCount,
        out ReadOnlySpan<byte> payload)
    {
        if (encoded.Length < HeaderSize + TrailerSize)
        {
            throw new StrataStorageException("ST6630", "RLE-encoded buffer is truncated.");
        }

        if (!encoded[..4].SequenceEqual(Magic))
        {
            throw new StrataStorageException("ST6630", "Invalid RLE magic header.");
        }

        if (encoded[4] != FormatVersion)
        {
            throw new StrataStorageException("ST6630", $"Unsupported RLE version {encoded[4]}.");
        }

        byte rawKind = encoded[5];
        if (rawKind != (byte)RleColumnKind.Int64 && rawKind != (byte)RleColumnKind.Bool)
        {
            throw new StrataStorageException("ST6630", $"Unknown RLE column kind {rawKind}.");
        }
        kind = (RleColumnKind)rawKind;

        totalRows = BinaryPrimitives.ReadInt32LittleEndian(encoded.Slice(6, 4));
        runCount = BinaryPrimitives.ReadInt32LittleEndian(encoded.Slice(10, 4));
        if (totalRows < 0 || runCount < 0)
        {
            throw new StrataStorageException("ST6630", "Negative counts in RLE header.");
        }

        int trailerOffset = encoded.Length - TrailerSize;
        uint storedCrc = BinaryPrimitives.ReadUInt32LittleEndian(encoded.Slice(trailerOffset, 4));
        uint computedCrc = ComputeFnv1a32(encoded[..trailerOffset]);
        if (storedCrc != computedCrc)
        {
            throw new StrataStorageException(
                "ST6632",
                $"RLE FNV-1a checksum mismatch (expected 0x{storedCrc:X8}, got 0x{computedCrc:X8}).");
        }

        payload = encoded.Slice(HeaderSize, trailerOffset - HeaderSize);
    }

    private static void ReadInt64Run(
        ReadOnlySpan<byte> payload,
        ref int pos,
        int remainingRows,
        int runIndex,
        out int runLen,
        out long? value)
    {
        if (pos >= payload.Length)
        {
            throw new StrataStorageException("ST6633", $"Truncated Int64 RLE run at index {runIndex}.");
        }

        byte flag = payload[pos++];
        if (flag != IntNullFlag && flag != IntNonNullFlag)
        {
            throw new StrataStorageException("ST6633", $"Invalid Int64 RLE flag 0x{flag:X2} at run {runIndex}.");
        }

        ulong lenU = ReadVarUInt64(payload, ref pos);
        if (lenU == 0 || lenU > (ulong)remainingRows)
        {
            throw new StrataStorageException(
                "ST6634",
                $"Invalid RLE run length ({lenU}) at run {runIndex} with {remainingRows} remaining rows.");
        }
        runLen = (int)lenU;

        if (flag == IntNullFlag)
        {
            value = null;
            return;
        }

        ulong encodedVal = ReadVarUInt64(payload, ref pos);
        value = DecodeZigZag64(encodedVal);
    }

    private static void ReadBoolRun(
        ReadOnlySpan<byte> payload,
        ref int pos,
        int remainingRows,
        int runIndex,
        out int runLen,
        out bool? value)
    {
        if (pos >= payload.Length)
        {
            throw new StrataStorageException("ST6633", $"Truncated Bool RLE run at index {runIndex}.");
        }

        byte state = payload[pos++];
        value = state switch
        {
            BoolNullState => (bool?)null,
            BoolFalseState => false,
            BoolTrueState => true,
            _ => throw new StrataStorageException("ST6633", $"Invalid Bool RLE state 0x{state:X2} at run {runIndex}.")
        };

        ulong lenU = ReadVarUInt64(payload, ref pos);
        if (lenU == 0 || lenU > (ulong)remainingRows)
        {
            throw new StrataStorageException(
                "ST6634",
                $"Invalid Bool RLE run length ({lenU}) at run {runIndex} with {remainingRows} remaining rows.");
        }
        runLen = (int)lenU;
    }

    private static void VerifyEmptyPayload(ReadOnlySpan<byte> payload, int runCount)
    {
        if (runCount != 0 || !payload.IsEmpty)
        {
            throw new StrataStorageException("ST6635", "Empty RLE column cannot contain run entries or payload bytes.");
        }
    }

    private static void ValidateEndOfRuns(int pos, int payloadLength, int rowCursor, int totalRows)
    {
        if (rowCursor != totalRows || pos != payloadLength)
        {
            throw new StrataStorageException(
                "ST6635",
                $"RLE payload size or row total mismatch (rows {rowCursor}/{totalRows}, bytes {pos}/{payloadLength}).");
        }
    }

    private static void WriteVarUInt64(List<byte> output, ulong value)
    {
        while (value >= 0x80UL)
        {
            output.Add((byte)((value & 0x7FUL) | 0x80UL));
            value >>= 7;
        }
        output.Add((byte)value);
    }

    private static ulong ReadVarUInt64(ReadOnlySpan<byte> data, ref int pos)
    {
        ulong result = 0;
        int shift = 0;
        for (int i = 0; i < 10; i++)
        {
            if (pos >= data.Length)
            {
                throw new StrataStorageException("ST6633", "Truncated 64-bit varint in RLE stream.");
            }
            byte b = data[pos++];
            if (i == 9 && (b > 0x01 || (b & 0x80) != 0))
            {
                throw new StrataStorageException("ST6633", "Malformed 64-bit varint in RLE stream.");
            }
            result |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                return result;
            }
            shift += 7;
        }
        throw new StrataStorageException("ST6633", "Overlong 64-bit varint in RLE stream.");
    }

    private static uint ComputeFnv1a32(ReadOnlySpan<byte> data)
    {
        uint hash = 2166136261U;
        for (int i = 0; i < data.Length; i++)
        {
            hash ^= data[i];
            hash *= 16777619U;
        }
        return hash;
    }
}
