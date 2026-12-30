using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Strata.Cli.BulkIo;

public enum ParquetLiteColumnType : byte
{
    Int64 = 1,
    Double = 2,
    Bool = 3,
    Utf8String = 4,
    Binary = 5
}

public enum ParquetLiteEncoding : byte
{
    Plain = 0,
    Dictionary = 1
}

public sealed record ParquetLiteColumnSchema(string Name, ParquetLiteColumnType Type);

public sealed record ParquetLiteWriteOptions
{
    public int RowGroupSize { get; init; } = 1024;
    public bool EnableDictionaryEncoding { get; init; } = true;
    public double DictionaryCardinalityThreshold { get; init; } = 0.5;
}

public sealed record ParquetLiteChunkMetadata(
    int ColumnIndex,
    ParquetLiteEncoding Encoding,
    int RowCount,
    int NullCount,
    long Offset,
    int ByteLength,
    uint Crc32);

public sealed record ParquetLiteRowGroupMetadata(
    int RowCount,
    IReadOnlyList<ParquetLiteChunkMetadata> Chunks);

public sealed record ParquetLiteFileMetadata(
    ushort Version,
    long TotalRows,
    IReadOnlyList<ParquetLiteColumnSchema> Schema,
    IReadOnlyList<ParquetLiteRowGroupMetadata> RowGroups);

public sealed record ParquetLiteWriteSummary(
    long BytesWritten,
    long TotalRows,
    int RowGroupCount,
    int DictionaryEncodedChunks);

public sealed class ParquetLiteColumnarWriter
{
    private static readonly byte[] MagicBytes = "PRQL"u8.ToArray();
    private const ushort FormatVersion = 1;
    private static readonly uint[] CrcTable = BuildCrc32Table();

    public ParquetLiteWriteSummary Write(
        Stream output,
        IReadOnlyList<ParquetLiteColumnSchema> schema,
        IReadOnlyList<object?[]> rows,
        ParquetLiteWriteOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(rows);
        if (schema.Count == 0)
        {
            throw new ArgumentException("Schema must contain at least one column.", nameof(schema));
        }

        ParquetLiteWriteOptions cfg = options ?? new ParquetLiteWriteOptions();
        ArgumentOutOfRangeException.ThrowIfLessThan(cfg.RowGroupSize, 1);

        long startPosition = output.Position;
        using var writer = new BinaryWriter(output, Encoding.UTF8, leaveOpen: true);

        writer.Write(MagicBytes);
        writer.Write(FormatVersion);

        var rowGroups = new List<ParquetLiteRowGroupMetadata>();
        int dictionaryChunks = 0;

        for (int offset = 0; offset < rows.Count; offset += cfg.RowGroupSize)
        {
            int count = Math.Min(cfg.RowGroupSize, rows.Count - offset);
            var chunks = new List<ParquetLiteChunkMetadata>(schema.Count);

            for (int colIdx = 0; colIdx < schema.Count; colIdx++)
            {
                byte[] payload = EncodeColumnChunk(
                    schema[colIdx].Type,
                    rows,
                    offset,
                    count,
                    colIdx,
                    cfg,
                    out ParquetLiteEncoding encoding,
                    out int nullCount);

                if (encoding == ParquetLiteEncoding.Dictionary)
                {
                    dictionaryChunks++;
                }

                uint crc = ComputeCrc32(payload);
                long chunkOffset = output.Position;
                writer.Write(payload);

                chunks.Add(new ParquetLiteChunkMetadata(
                    colIdx,
                    encoding,
                    count,
                    nullCount,
                    chunkOffset,
                    payload.Length,
                    crc));
            }

            rowGroups.Add(new ParquetLiteRowGroupMetadata(count, chunks));
        }

        long footerOffset = output.Position;
        WriteFooter(writer, schema, rowGroups, rows.Count);
        int footerLength = (int)(output.Position - footerOffset);
        writer.Write(footerLength);
        writer.Write(MagicBytes);
        writer.Flush();

        return new ParquetLiteWriteSummary(
            output.Position - startPosition,
            rows.Count,
            rowGroups.Count,
            dictionaryChunks);
    }

    public ParquetLiteFileMetadata ReadMetadata(Stream input)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!input.CanSeek)
        {
            throw new ArgumentException("Input stream must be seekable.", nameof(input));
        }

        if (input.Length < MagicBytes.Length * 2 + sizeof(ushort) + sizeof(int))
        {
            throw new InvalidDataException("Stream is too short to be a valid ParquetLite file.");
        }

        using var reader = new BinaryReader(input, Encoding.UTF8, leaveOpen: true);
        input.Position = 0;
        byte[] headerMagic = reader.ReadBytes(MagicBytes.Length);
        if (!headerMagic.AsSpan().SequenceEqual(MagicBytes))
        {
            throw new InvalidDataException("Invalid ParquetLite header magic.");
        }

        ushort version = reader.ReadUInt16();
        input.Position = input.Length - MagicBytes.Length - sizeof(int);
        int footerLength = reader.ReadInt32();
        byte[] trailerMagic = reader.ReadBytes(MagicBytes.Length);
        if (!trailerMagic.AsSpan().SequenceEqual(MagicBytes))
        {
            throw new InvalidDataException("Invalid ParquetLite trailer magic.");
        }

        long footerPos = input.Length - MagicBytes.Length - sizeof(int) - footerLength;
        if (footerPos < MagicBytes.Length + sizeof(ushort))
        {
            throw new InvalidDataException("Corrupted ParquetLite footer length.");
        }

        input.Position = footerPos;
        long totalRows = reader.ReadInt64();
        int colCount = reader.ReadInt32();
        var schema = new List<ParquetLiteColumnSchema>(colCount);
        for (int i = 0; i < colCount; i++)
        {
            string name = reader.ReadString();
            var type = (ParquetLiteColumnType)reader.ReadByte();
            schema.Add(new ParquetLiteColumnSchema(name, type));
        }

        int groupCount = reader.ReadInt32();
        var groups = new List<ParquetLiteRowGroupMetadata>(groupCount);
        for (int g = 0; g < groupCount; g++)
        {
            int groupRows = reader.ReadInt32();
            int chunkCount = reader.ReadInt32();
            var chunks = new List<ParquetLiteChunkMetadata>(chunkCount);
            for (int c = 0; c < chunkCount; c++)
            {
                chunks.Add(new ParquetLiteChunkMetadata(
                    reader.ReadInt32(),
                    (ParquetLiteEncoding)reader.ReadByte(),
                    reader.ReadInt32(),
                    reader.ReadInt32(),
                    reader.ReadInt64(),
                    reader.ReadInt32(),
                    reader.ReadUInt32()));
            }

            groups.Add(new ParquetLiteRowGroupMetadata(groupRows, chunks));
        }

        return new ParquetLiteFileMetadata(version, totalRows, schema, groups);
    }

    public IReadOnlyList<object?[]> ReadAllRows(Stream input)
    {
        ParquetLiteFileMetadata metadata = ReadMetadata(input);
        var result = new List<object?[]>((int)metadata.TotalRows);

        foreach (ParquetLiteRowGroupMetadata group in metadata.RowGroups)
        {
            var groupRows = new object?[group.RowCount][];
            for (int r = 0; r < group.RowCount; r++)
            {
                groupRows[r] = new object?[metadata.Schema.Count];
            }

            foreach (ParquetLiteChunkMetadata chunk in group.Chunks)
            {
                input.Position = chunk.Offset;
                byte[] buffer = new byte[chunk.ByteLength];
                int read = input.Read(buffer, 0, buffer.Length);
                if (read != buffer.Length)
                {
                    throw new InvalidDataException("Unexpected end of stream reading column chunk.");
                }

                uint actualCrc = ComputeCrc32(buffer);
                if (actualCrc != chunk.Crc32)
                {
                    throw new InvalidDataException($"CRC mismatch in column chunk {chunk.ColumnIndex}.");
                }

                object?[] values = DecodeColumnChunk(
                    metadata.Schema[chunk.ColumnIndex].Type,
                    chunk.Encoding,
                    chunk.RowCount,
                    buffer);

                for (int r = 0; r < chunk.RowCount; r++)
                {
                    groupRows[r][chunk.ColumnIndex] = values[r];
                }
            }

            result.AddRange(groupRows);
        }

        return result;
    }

    private static byte[] EncodeColumnChunk(
        ParquetLiteColumnType type,
        IReadOnlyList<object?[]> rows,
        int offset,
        int count,
        int colIdx,
        ParquetLiteWriteOptions cfg,
        out ParquetLiteEncoding encoding,
        out int nullCount)
    {
        using var ms = new MemoryStream();
        using var writer = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        int bitmapBytes = (count + 7) / 8;
        byte[] validity = new byte[bitmapBytes];
        nullCount = 0;

        for (int i = 0; i < count; i++)
        {
            object? val = colIdx < rows[offset + i].Length ? rows[offset + i][colIdx] : null;
            if (val is null)
            {
                nullCount++;
            }
            else
            {
                validity[i / 8] |= (byte)(1 << (i % 8));
            }
        }

        writer.Write(validity);

        if (type == ParquetLiteColumnType.Utf8String && cfg.EnableDictionaryEncoding && count > 0)
        {
            var dict = new Dictionary<string, int>(StringComparer.Ordinal);
            var dictList = new List<string>();
            int nonNullCount = count - nullCount;

            for (int i = 0; i < count; i++)
            {
                object? val = rows[offset + i][colIdx];
                if (val is string s && dict.TryAdd(s, dictList.Count))
                {
                    dictList.Add(s);
                }
            }

            if (nonNullCount > 0 && (double)dictList.Count / nonNullCount <= cfg.DictionaryCardinalityThreshold)
            {
                encoding = ParquetLiteEncoding.Dictionary;
                writer.Write(dictList.Count);
                foreach (string entry in dictList)
                {
                    writer.Write(entry);
                }

                for (int i = 0; i < count; i++)
                {
                    if (rows[offset + i][colIdx] is string s)
                    {
                        writer.Write(dict[s]);
                    }
                }

                writer.Flush();
                return ms.ToArray();
            }
        }

        encoding = ParquetLiteEncoding.Plain;
        for (int i = 0; i < count; i++)
        {
            object? val = colIdx < rows[offset + i].Length ? rows[offset + i][colIdx] : null;
            if (val is null)
            {
                continue;
            }

            switch (type)
            {
                case ParquetLiteColumnType.Int64:
                    writer.Write(Convert.ToInt64(val));
                    break;
                case ParquetLiteColumnType.Double:
                    writer.Write(Convert.ToDouble(val));
                    break;
                case ParquetLiteColumnType.Bool:
                    writer.Write(Convert.ToBoolean(val));
                    break;
                case ParquetLiteColumnType.Utf8String:
                    writer.Write((string)val);
                    break;
                case ParquetLiteColumnType.Binary:
                    byte[] bytes = (byte[])val;
                    writer.Write(bytes.Length);
                    writer.Write(bytes);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(type), type, "Unsupported column type.");
            }
        }

        writer.Flush();
        return ms.ToArray();
    }

    private static object?[] DecodeColumnChunk(
        ParquetLiteColumnType type,
        ParquetLiteEncoding encoding,
        int rowCount,
        byte[] buffer)
    {
        using var ms = new MemoryStream(buffer, writable: false);
        using var reader = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);

        int bitmapBytes = (rowCount + 7) / 8;
        byte[] validity = reader.ReadBytes(bitmapBytes);
        var values = new object?[rowCount];

        if (encoding == ParquetLiteEncoding.Dictionary && type == ParquetLiteColumnType.Utf8String)
        {
            int dictSize = reader.ReadInt32();
            var dict = new string[dictSize];
            for (int i = 0; i < dictSize; i++)
            {
                dict[i] = reader.ReadString();
            }

            for (int i = 0; i < rowCount; i++)
            {
                bool isValid = (validity[i / 8] & (1 << (i % 8))) != 0;
                if (isValid)
                {
                    values[i] = dict[reader.ReadInt32()];
                }
            }

            return values;
        }

        for (int i = 0; i < rowCount; i++)
        {
            bool isValid = (validity[i / 8] & (1 << (i % 8))) != 0;
            if (!isValid)
            {
                continue;
            }

            values[i] = type switch
            {
                ParquetLiteColumnType.Int64 => reader.ReadInt64(),
                ParquetLiteColumnType.Double => reader.ReadDouble(),
                ParquetLiteColumnType.Bool => reader.ReadBoolean(),
                ParquetLiteColumnType.Utf8String => reader.ReadString(),
                ParquetLiteColumnType.Binary => reader.ReadBytes(reader.ReadInt32()),
                _ => throw new InvalidDataException($"Unsupported column type: {type}")
            };
        }

        return values;
    }

    private static void WriteFooter(
        BinaryWriter writer,
        IReadOnlyList<ParquetLiteColumnSchema> schema,
        List<ParquetLiteRowGroupMetadata> rowGroups,
        long totalRows)
    {
        writer.Write(totalRows);
        writer.Write(schema.Count);
        foreach (ParquetLiteColumnSchema col in schema)
        {
            writer.Write(col.Name);
            writer.Write((byte)col.Type);
        }

        writer.Write(rowGroups.Count);
        foreach (ParquetLiteRowGroupMetadata group in rowGroups)
        {
            writer.Write(group.RowCount);
            writer.Write(group.Chunks.Count);
            foreach (ParquetLiteChunkMetadata chunk in group.Chunks)
            {
                writer.Write(chunk.ColumnIndex);
                writer.Write((byte)chunk.Encoding);
                writer.Write(chunk.RowCount);
                writer.Write(chunk.NullCount);
                writer.Write(chunk.Offset);
                writer.Write(chunk.ByteLength);
                writer.Write(chunk.Crc32);
            }
        }
    }

    private static uint[] BuildCrc32Table()
    {
        const uint poly = 0xEDB88320u;
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint crc = i;
            for (int j = 0; j < 8; j++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ poly : crc >> 1;
            }

            table[i] = crc;
        }

        return table;
    }

    private static uint ComputeCrc32(byte[] data)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in data)
        {
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }

        return ~crc;
    }
}
