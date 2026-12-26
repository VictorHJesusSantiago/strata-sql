using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;
using Strata.Core.Catalog;
using Strata.Core.Engine;
using Strata.Core.Storage;

namespace Strata.Core.Storage.Codecs;

public sealed record TupleCodecOptions(
    bool OmitNullBitmapWhenNoNulls = true,
    bool CompactSignedInts = true,
    bool AppendChecksum = false);

public sealed record EncodedTupleInfo(
    byte Version,
    bool HasNullBitmap,
    bool UsesCompactInts,
    bool HasChecksum,
    int ColumnCount,
    int NullBitmapOffset,
    int NullBitmapBytes,
    int PayloadOffset,
    int PayloadBytes,
    int TotalBytes);

/// <summary>
/// Codec binário compacto para linhas de tabela (tuplas), integrando cabeçalho versionado,
/// bitmap de nulidade opcional via NullBitmapPacker, varints ZigZag LEB128, texto UTF-8 prefixado,
/// projeção seletiva sem alocação de colunas ignoradas e verificação opcional FNV-1a.
/// </summary>
public sealed class RowTupleBinaryCodec
{
    public const byte TupleMagic = 0x54;
    public const byte CurrentFormatVersion = 2;
    public const int MaxColumnsPerTuple = 4096;

    private const byte FlagHasNullBitmap = 0x01;
    private const byte FlagCompactInts = 0x02;
    private const byte FlagHasChecksum = 0x04;
    private const byte KnownFlagsMask = FlagHasNullBitmap | FlagCompactInts | FlagHasChecksum;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly TupleCodecOptions _options;

    public RowTupleBinaryCodec(TupleCodecOptions? options = null)
    {
        _options = options ?? new TupleCodecOptions();
    }

    public TupleCodecOptions Options => _options;

    public int EstimateEncodedSize(TableSchema schema, IReadOnlyList<DbValue> values)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(values);
        ValidateRow(schema, values, out bool hasAnyNull);

        bool emitNullBitmap = hasAnyNull || !_options.OmitNullBitmapWhenNoNulls;
        int total = 2 + VarIntLeb128Serializer.GetEncodedLength((uint)values.Count);
        if (emitNullBitmap)
        {
            total += NullBitmapPacker.GetRequiredByteCount(values.Count);
        }

        for (int i = 0; i < values.Count; i++)
        {
            DbValue val = values[i];
            if (val.IsNull)
            {
                continue;
            }
            total += MeasureColumnPayloadSize(schema.Columns[i], val, _options.CompactSignedInts);
        }

        if (_options.AppendChecksum)
        {
            total += 4;
        }
        return total;
    }

    public byte[] Encode(TableSchema schema, IReadOnlyList<DbValue> values)
    {
        int size = EstimateEncodedSize(schema, values);
        byte[] buffer = new byte[size];
        int written = EncodeCore(schema, values, buffer, size);
        if (written != size)
        {
            throw new StrataStorageException("ST6069", "Tamanho codificado divergiu da estimativa calculada.");
        }
        return buffer;
    }

    public int Encode(TableSchema schema, IReadOnlyList<DbValue> values, Span<byte> destination)
    {
        int size = EstimateEncodedSize(schema, values);
        if (destination.Length < size)
        {
            throw new StrataStorageException(
                "ST6062",
                $"Buffer de destino insuficiente para codificar tupla: necessário {size} byte(s), disponível {destination.Length}.");
        }
        return EncodeCore(schema, values, destination, size);
    }

    public bool TryEncode(TableSchema schema, IReadOnlyList<DbValue> values, Span<byte> destination, out int bytesWritten)
    {
        int size = EstimateEncodedSize(schema, values);
        if (destination.Length < size)
        {
            bytesWritten = 0;
            return false;
        }
        bytesWritten = EncodeCore(schema, values, destination, size);
        return true;
    }

    public DbValue[] Decode(TableSchema schema, ReadOnlySpan<byte> buffer)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ValidateSchemaColumns(schema);

        EncodedTupleInfo info = InspectHeader(buffer);
        if (info.ColumnCount != schema.Columns.Count)
        {
            throw new StrataStorageException(
                "ST6063",
                $"Contagem de colunas da tupla ({info.ColumnCount}) diverge do esquema '{schema.Name}' ({schema.Columns.Count}).");
        }

        ReadOnlySpan<byte> nullBitmap = info.HasNullBitmap
            ? buffer.Slice(info.NullBitmapOffset, info.NullBitmapBytes)
            : ReadOnlySpan<byte>.Empty;

        DbValue[] result = new DbValue[info.ColumnCount];
        int cursor = info.PayloadOffset;
        int payloadEnd = info.PayloadOffset + info.PayloadBytes;

        for (int i = 0; i < info.ColumnCount; i++)
        {
            ColumnDefinition col = schema.Columns[i];
            bool isNull = info.HasNullBitmap && NullBitmapPacker.IsNull(nullBitmap, i, info.ColumnCount, validateTail: false);
            if (isNull)
            {
                if (!col.IsNullable)
                {
                    throw new StrataStorageException("ST6061", $"Tupla contém NULL inválido na coluna NOT NULL '{col.Name}'.");
                }
                result[i] = DbValue.Null(col.Type);
                continue;
            }

            result[i] = ReadColumnValue(col, buffer[cursor..payloadEnd], info.UsesCompactInts, out int consumed);
            cursor += consumed;
        }

        if (cursor != payloadEnd)
        {
            throw new StrataStorageException(
                "ST6064",
                $"Tupla binária possui {payloadEnd - cursor} byte(s) excedentes não consumidos.");
        }

        return result;
    }

    public DbValue DecodeColumn(TableSchema schema, ReadOnlySpan<byte> buffer, int columnIndex)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ValidateSchemaColumns(schema);

        if (columnIndex < 0 || columnIndex >= schema.Columns.Count)
        {
            throw new StrataStorageException(
                "ST6067",
                $"Índice de coluna {columnIndex} fora dos limites do esquema '{schema.Name}'.");
        }

        EncodedTupleInfo info = InspectHeader(buffer);
        if (info.ColumnCount != schema.Columns.Count)
        {
            throw new StrataStorageException(
                "ST6063",
                $"Contagem de colunas da tupla ({info.ColumnCount}) diverge do esquema '{schema.Name}' ({schema.Columns.Count}).");
        }

        ReadOnlySpan<byte> nullBitmap = info.HasNullBitmap
            ? buffer.Slice(info.NullBitmapOffset, info.NullBitmapBytes)
            : ReadOnlySpan<byte>.Empty;

        ColumnDefinition targetCol = schema.Columns[columnIndex];
        if (info.HasNullBitmap && NullBitmapPacker.IsNull(nullBitmap, columnIndex, info.ColumnCount, validateTail: false))
        {
            if (!targetCol.IsNullable)
            {
                throw new StrataStorageException("ST6061", $"Tupla contém NULL inválido na coluna NOT NULL '{targetCol.Name}'.");
            }
            return DbValue.Null(targetCol.Type);
        }

        int cursor = info.PayloadOffset;
        int payloadEnd = info.PayloadOffset + info.PayloadBytes;
        for (int i = 0; i < columnIndex; i++)
        {
            bool prevNull = info.HasNullBitmap && NullBitmapPacker.IsNull(nullBitmap, i, info.ColumnCount, validateTail: false);
            if (!prevNull)
            {
                cursor += SkipColumnPayload(schema.Columns[i], buffer[cursor..payloadEnd], info.UsesCompactInts);
            }
        }

        return ReadColumnValue(targetCol, buffer[cursor..payloadEnd], info.UsesCompactInts, out _);
    }

    public DbValue[] DecodeProjection(TableSchema schema, ReadOnlySpan<byte> buffer, ReadOnlySpan<int> columnIndices)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ValidateSchemaColumns(schema);

        int colCount = schema.Columns.Count;
        bool[] needed = new bool[colCount];
        int maxRequested = -1;
        for (int i = 0; i < columnIndices.Length; i++)
        {
            int idx = columnIndices[i];
            if (idx < 0 || idx >= colCount)
            {
                throw new StrataStorageException(
                    "ST6067",
                    $"Índice de projeção {idx} fora dos limites do esquema '{schema.Name}'.");
            }
            needed[idx] = true;
            if (idx > maxRequested)
            {
                maxRequested = idx;
            }
        }

        EncodedTupleInfo info = InspectHeader(buffer);
        if (info.ColumnCount != colCount)
        {
            throw new StrataStorageException(
                "ST6063",
                $"Contagem de colunas da tupla ({info.ColumnCount}) diverge do esquema '{schema.Name}' ({colCount}).");
        }

        if (columnIndices.IsEmpty)
        {
            return Array.Empty<DbValue>();
        }

        ReadOnlySpan<byte> nullBitmap = info.HasNullBitmap
            ? buffer.Slice(info.NullBitmapOffset, info.NullBitmapBytes)
            : ReadOnlySpan<byte>.Empty;

        DbValue?[] decoded = new DbValue?[colCount];
        int cursor = info.PayloadOffset;
        int payloadEnd = info.PayloadOffset + info.PayloadBytes;

        for (int i = 0; i <= maxRequested; i++)
        {
            ColumnDefinition col = schema.Columns[i];
            bool isNull = info.HasNullBitmap && NullBitmapPacker.IsNull(nullBitmap, i, colCount, validateTail: false);
            if (isNull)
            {
                if (!col.IsNullable)
                {
                    throw new StrataStorageException("ST6061", $"Tupla contém NULL inválido na coluna NOT NULL '{col.Name}'.");
                }
                if (needed[i])
                {
                    decoded[i] = DbValue.Null(col.Type);
                }
                continue;
            }

            if (needed[i])
            {
                decoded[i] = ReadColumnValue(col, buffer[cursor..payloadEnd], info.UsesCompactInts, out int consumed);
                cursor += consumed;
            }
            else
            {
                cursor += SkipColumnPayload(col, buffer[cursor..payloadEnd], info.UsesCompactInts);
            }
        }

        DbValue[] projected = new DbValue[columnIndices.Length];
        for (int i = 0; i < columnIndices.Length; i++)
        {
            projected[i] = decoded[columnIndices[i]]!;
        }
        return projected;
    }

    public static EncodedTupleInfo InspectHeader(ReadOnlySpan<byte> buffer)
    {
        if (buffer.Length < 3)
        {
            throw new StrataStorageException("ST6064", "Buffer de tupla binária truncado antes do cabeçalho completo.");
        }

        if (buffer[0] != TupleMagic)
        {
            throw new StrataStorageException("ST6062", $"Magic byte inválido de tupla binária: 0x{buffer[0]:X2}.");
        }

        byte meta = buffer[1];
        byte version = (byte)(meta >> 4);
        byte flags = (byte)(meta & 0x0F);
        if (version != CurrentFormatVersion)
        {
            throw new StrataStorageException("ST6062", $"Versão de tupla binária não suportada: v{version}.");
        }
        if ((flags & ~KnownFlagsMask) != 0)
        {
            throw new StrataStorageException("ST6062", $"Flags desconhecidas no cabeçalho da tupla: 0x{flags:X2}.");
        }

        bool hasNullBitmap = (flags & FlagHasNullBitmap) != 0;
        bool usesCompactInts = (flags & FlagCompactInts) != 0;
        bool hasChecksum = (flags & FlagHasChecksum) != 0;

        uint rawColCount = VarIntLeb128Serializer.ReadUInt32(buffer[2..], out int colVarIntBytes);
        if (rawColCount == 0 || rawColCount > MaxColumnsPerTuple)
        {
            throw new StrataStorageException("ST6063", $"Contagem de colunas inválida no cabeçalho da tupla: {rawColCount}.");
        }

        int colCount = (int)rawColCount;
        int nullBitmapOffset = 2 + colVarIntBytes;
        int nullBitmapBytes = hasNullBitmap ? NullBitmapPacker.GetRequiredByteCount(colCount) : 0;
        int payloadOffset = nullBitmapOffset + nullBitmapBytes;
        int checksumBytes = hasChecksum ? 4 : 0;

        if (buffer.Length < payloadOffset + checksumBytes)
        {
            throw new StrataStorageException("ST6064", "Buffer de tupla binária truncado antes do payload.");
        }

        if (hasNullBitmap)
        {
            NullBitmapPacker.Validate(buffer.Slice(nullBitmapOffset, nullBitmapBytes), colCount);
        }

        if (hasChecksum)
        {
            int dataLen = buffer.Length - 4;
            uint stored = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(dataLen, 4));
            uint computed = ComputeFnv1a32(buffer[..dataLen]);
            if (stored != computed)
            {
                throw new StrataStorageException(
                    "ST6065",
                    $"Checksum FNV-1a da tupla inválido (esperado 0x{stored:X8}, calculado 0x{computed:X8}).");
            }
        }

        int payloadBytes = buffer.Length - payloadOffset - checksumBytes;
        return new EncodedTupleInfo(
            version,
            hasNullBitmap,
            usesCompactInts,
            hasChecksum,
            colCount,
            nullBitmapOffset,
            nullBitmapBytes,
            payloadOffset,
            payloadBytes,
            buffer.Length);
    }

    public static uint ComputeFnv1a32(ReadOnlySpan<byte> data)
    {
        const uint offsetBasis = 2166136261U;
        const uint prime = 16777619U;
        uint hash = offsetBasis;
        for (int i = 0; i < data.Length; i++)
        {
            hash ^= data[i];
            hash *= prime;
        }
        return hash;
    }

    private int EncodeCore(TableSchema schema, IReadOnlyList<DbValue> values, Span<byte> destination, int expectedSize)
    {
        bool hasAnyNull = false;
        for (int i = 0; i < values.Count; i++)
        {
            if (values[i].IsNull)
            {
                hasAnyNull = true;
                break;
            }
        }

        bool emitNullBitmap = hasAnyNull || !_options.OmitNullBitmapWhenNoNulls;
        byte flags = 0;
        if (emitNullBitmap)
        {
            flags |= FlagHasNullBitmap;
        }
        if (_options.CompactSignedInts)
        {
            flags |= FlagCompactInts;
        }
        if (_options.AppendChecksum)
        {
            flags |= FlagHasChecksum;
        }

        int pos = 0;
        destination[pos++] = TupleMagic;
        destination[pos++] = (byte)((CurrentFormatVersion << 4) | flags);
        pos += VarIntLeb128Serializer.WriteUInt32(destination[pos..], (uint)values.Count);

        if (emitNullBitmap)
        {
            pos += NullBitmapPacker.PackFromValues(values, destination[pos..]);
        }

        for (int i = 0; i < values.Count; i++)
        {
            DbValue val = values[i];
            if (val.IsNull)
            {
                continue;
            }
            pos += WriteColumnValue(schema.Columns[i], val, destination[pos..], _options.CompactSignedInts);
        }

        if (_options.AppendChecksum)
        {
            uint checksum = ComputeFnv1a32(destination[..pos]);
            BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(pos, 4), checksum);
            pos += 4;
        }

        if (pos != expectedSize)
        {
            throw new StrataStorageException("ST6069", "Erro interno de serialização: bytes escritos diferem do tamanho esperado.");
        }
        return pos;
    }

    private static void ValidateSchemaColumns(TableSchema schema)
    {
        if (schema.Columns.Count == 0 || schema.Columns.Count > MaxColumnsPerTuple)
        {
            throw new StrataStorageException(
                "ST6060",
                $"Esquema '{schema.Name}' possui quantidade inválida de colunas ({schema.Columns.Count}).");
        }
    }

    private static void ValidateRow(TableSchema schema, IReadOnlyList<DbValue> values, out bool hasAnyNull)
    {
        ValidateSchemaColumns(schema);
        if (values.Count != schema.Columns.Count)
        {
            throw new StrataStorageException(
                "ST6061",
                $"Tabela '{schema.Name}' espera {schema.Columns.Count} coluna(s), recebido {values.Count}.");
        }

        hasAnyNull = false;
        for (int i = 0; i < schema.Columns.Count; i++)
        {
            ColumnDefinition col = schema.Columns[i];
            DbValue val = values[i];
            if (val.IsNull)
            {
                hasAnyNull = true;
                if (!col.IsNullable)
                {
                    throw new StrataStorageException("ST6061", $"Coluna '{col.Name}' não aceita NULL.");
                }
            }
            else if (val.Type != col.Type)
            {
                throw new StrataStorageException("ST6061", $"Coluna '{col.Name}' espera tipo {col.Type}, recebido {val.Type}.");
            }
        }
    }

    private static int MeasureColumnPayloadSize(ColumnDefinition col, DbValue val, bool compactInts)
    {
        switch (col.Type)
        {
            case ColumnType.Int:
                return compactInts ? VarIntLeb128Serializer.GetSignedEncodedLength(val.IntValue) : 8;
            case ColumnType.Real:
                return 8;
            case ColumnType.Bool:
                return 1;
            case ColumnType.Text:
                int utf8Len = StrictUtf8.GetByteCount(val.TextValue ?? string.Empty);
                return VarIntLeb128Serializer.GetEncodedLength((uint)utf8Len) + utf8Len;
            default:
                throw new StrataStorageException("ST6060", $"Tipo de coluna não suportado: {col.Type}.");
        }
    }

    private static int WriteColumnValue(ColumnDefinition col, DbValue val, Span<byte> destination, bool compactInts)
    {
        switch (col.Type)
        {
            case ColumnType.Int:
                if (compactInts)
                {
                    return VarIntLeb128Serializer.WriteInt64(destination, val.IntValue);
                }
                BinaryPrimitives.WriteInt64LittleEndian(destination[..8], val.IntValue);
                return 8;
            case ColumnType.Real:
                BinaryPrimitives.WriteInt64LittleEndian(destination[..8], BitConverter.DoubleToInt64Bits(val.RealValue));
                return 8;
            case ColumnType.Bool:
                destination[0] = val.BoolValue ? (byte)1 : (byte)0;
                return 1;
            case ColumnType.Text:
                string text = val.TextValue ?? string.Empty;
                int utf8Len = StrictUtf8.GetByteCount(text);
                int prefixLen = VarIntLeb128Serializer.WriteUInt32(destination, (uint)utf8Len);
                _ = StrictUtf8.GetBytes(text.AsSpan(), destination.Slice(prefixLen, utf8Len));
                return prefixLen + utf8Len;
            default:
                throw new StrataStorageException("ST6060", $"Tipo de coluna não suportado: {col.Type}.");
        }
    }

    private static DbValue ReadColumnValue(
        ColumnDefinition col,
        ReadOnlySpan<byte> slice,
        bool usesCompactInts,
        out int consumed)
    {
        switch (col.Type)
        {
            case ColumnType.Int:
                if (usesCompactInts)
                {
                    long v = VarIntLeb128Serializer.ReadInt64(slice, out consumed);
                    return DbValue.FromInt(v);
                }
                if (slice.Length < 8)
                {
                    throw new StrataStorageException("ST6064", $"Valor Int64 truncado na coluna '{col.Name}'.");
                }
                consumed = 8;
                return DbValue.FromInt(BinaryPrimitives.ReadInt64LittleEndian(slice[..8]));
            case ColumnType.Real:
                if (slice.Length < 8)
                {
                    throw new StrataStorageException("ST6064", $"Valor Double truncado na coluna '{col.Name}'.");
                }
                consumed = 8;
                return DbValue.FromReal(BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(slice[..8])));
            case ColumnType.Bool:
                if (slice.IsEmpty)
                {
                    throw new StrataStorageException("ST6064", $"Valor Bool truncado na coluna '{col.Name}'.");
                }
                byte b = slice[0];
                if (b > 1)
                {
                    throw new StrataStorageException("ST6064", $"Byte booleano inválido (0x{b:X2}) na coluna '{col.Name}'.");
                }
                consumed = 1;
                return DbValue.FromBool(b == 1);
            case ColumnType.Text:
                ReadOnlySpan<byte> utf8 = VarIntLeb128Serializer.ReadLengthPrefixedBytes(slice, out consumed);
                try
                {
                    return DbValue.FromText(StrictUtf8.GetString(utf8));
                }
                catch (DecoderFallbackException ex)
                {
                    throw new StrataStorageException("ST6066", $"UTF-8 inválido ao decodificar coluna '{col.Name}': {ex.Message}");
                }
            default:
                throw new StrataStorageException("ST6060", $"Tipo de coluna não suportado: {col.Type}.");
        }
    }

    private static int SkipColumnPayload(ColumnDefinition col, ReadOnlySpan<byte> slice, bool usesCompactInts)
    {
        switch (col.Type)
        {
            case ColumnType.Int:
                if (usesCompactInts)
                {
                    return VarIntLeb128Serializer.MeasureVarIntSpan(slice);
                }
                if (slice.Length < 8)
                {
                    throw new StrataStorageException("ST6064", $"Valor Int64 truncado ao avançar coluna '{col.Name}'.");
                }
                return 8;
            case ColumnType.Real:
                if (slice.Length < 8)
                {
                    throw new StrataStorageException("ST6064", $"Valor Double truncado ao avançar coluna '{col.Name}'.");
                }
                return 8;
            case ColumnType.Bool:
                if (slice.IsEmpty)
                {
                    throw new StrataStorageException("ST6064", $"Valor Bool truncado ao avançar coluna '{col.Name}'.");
                }
                return 1;
            case ColumnType.Text:
                _ = VarIntLeb128Serializer.ReadLengthPrefixedBytes(slice, out int totalBytes);
                return totalBytes;
            default:
                throw new StrataStorageException("ST6060", $"Tipo de coluna não suportado: {col.Type}.");
        }
    }
}
