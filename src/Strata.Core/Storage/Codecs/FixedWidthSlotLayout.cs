using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;
using Strata.Core.Catalog;
using Strata.Core.Engine;
using Strata.Core.Storage;

namespace Strata.Core.Storage.Codecs;

public enum SlotAlignmentMode
{
    Packed = 1,
    Natural = 2
}

public enum VariableTextHandling
{
    OutOfLineVariable = 0,
    InlinePointerSlot = 1,
    RejectVariableColumns = 2
}

public sealed record FixedSlotColumn(
    string Name,
    int LogicalOrdinal,
    int PhysicalOrdinal,
    ColumnType Type,
    int ByteWidth,
    int Alignment,
    int ByteOffset,
    bool IsFixedWidth,
    bool IsInlineTextSlot,
    bool IsNullable);

public sealed record FixedWidthLayoutPlan(
    string TableName,
    SlotAlignmentMode AlignmentMode,
    bool ReorderedForPacking,
    int NullBitmapOffset,
    int NullBitmapBytes,
    int FixedRegionOffset,
    int FixedRegionBytes,
    int TotalFixedSlotSize,
    int AlignmentPaddingBytes,
    int FixedColumnCount,
    int VariableColumnCount,
    IReadOnlyList<FixedSlotColumn> ColumnsByLogicalOrder,
    IReadOnlyList<FixedSlotColumn> ColumnsByPhysicalOrder)
{
    public bool IsFullyFixedWidth => VariableColumnCount == 0;

    public FixedSlotColumn GetLogicalColumn(int logicalOrdinal)
    {
        if (logicalOrdinal < 0 || logicalOrdinal >= ColumnsByLogicalOrder.Count)
        {
            throw new StrataStorageException(
                "ST6045",
                $"Índice de coluna {logicalOrdinal} fora dos limites do layout '{TableName}'.");
        }
        return ColumnsByLogicalOrder[logicalOrdinal];
    }

    public FixedSlotColumn GetLogicalColumn(string columnName)
    {
        if (string.IsNullOrWhiteSpace(columnName))
        {
            throw new StrataStorageException("ST6045", "Nome de coluna inválido na consulta de layout.");
        }
        foreach (FixedSlotColumn col in ColumnsByLogicalOrder)
        {
            if (string.Equals(col.Name, columnName, StringComparison.OrdinalIgnoreCase))
            {
                return col;
            }
        }
        throw new StrataStorageException("ST6045", $"Coluna '{columnName}' não encontrada no layout '{TableName}'.");
    }
}

/// <summary>
/// Planejador e manipulador de layout de tuplas de largura fixa (ou região fixa alinhada),
/// suportando alinhamento natural vs compacto, reordenação física de colunas para eliminação de padding,
/// slots inline para TEXT/CHAR(N), cálculo de densidade por página e leitura O(1) por deslocamento.
/// </summary>
public static class FixedWidthSlotLayout
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    public const int InlinePointerSlotBytes = 8;
    public const int InlinePointerSlotAlignment = 4;

    public static FixedWidthLayoutPlan BuildLayout(
        TableSchema schema,
        SlotAlignmentMode alignmentMode = SlotAlignmentMode.Natural,
        bool reorderForOptimalPacking = false,
        VariableTextHandling variableTextHandling = VariableTextHandling.OutOfLineVariable,
        IReadOnlyDictionary<string, int>? fixedTextByteWidths = null)
    {
        ArgumentNullException.ThrowIfNull(schema);
        if (schema.Columns.Count == 0)
        {
            throw new StrataStorageException("ST6040", $"Tabela '{schema.Name}' não possui colunas para montar layout.");
        }

        if (!Enum.IsDefined(alignmentMode))
        {
            throw new StrataStorageException("ST6040", $"Modo de alinhamento inválido: {alignmentMode}.");
        }
        if (!Enum.IsDefined(variableTextHandling))
        {
            throw new StrataStorageException("ST6040", $"Política de texto variável inválida: {variableTextHandling}.");
        }

        ValidateColumnDefinitions(schema, fixedTextByteWidths);

        List<CandidateColumn> candidates = new(schema.Columns.Count);
        for (int i = 0; i < schema.Columns.Count; i++)
        {
            ColumnDefinition def = schema.Columns[i];
            candidates.Add(ClassifyColumn(def, i, alignmentMode, variableTextHandling, fixedTextByteWidths));
        }

        if (reorderForOptimalPacking)
        {
            candidates.Sort(static (a, b) =>
            {
                int fixedCmp = b.IsFixedRegionMember.CompareTo(a.IsFixedRegionMember);
                if (fixedCmp != 0)
                {
                    return fixedCmp;
                }
                int alignCmp = b.Alignment.CompareTo(a.Alignment);
                if (alignCmp != 0)
                {
                    return alignCmp;
                }
                int widthCmp = b.ByteWidth.CompareTo(a.ByteWidth);
                if (widthCmp != 0)
                {
                    return widthCmp;
                }
                return a.LogicalOrdinal.CompareTo(b.LogicalOrdinal);
            });
        }

        int nullBitmapBytes = NullBitmapPacker.GetRequiredByteCount(schema.Columns.Count);
        int cursor = nullBitmapBytes;
        int fixedRegionOffset = cursor;
        int maxRecordAlignment = 1;
        int paddingBytes = 0;
        int fixedCount = 0;
        int variableCount = 0;
        bool fixedRegionStarted = false;

        FixedSlotColumn[] byPhysical = new FixedSlotColumn[candidates.Count];
        FixedSlotColumn[] byLogical = new FixedSlotColumn[candidates.Count];

        for (int physIdx = 0; physIdx < candidates.Count; physIdx++)
        {
            CandidateColumn item = candidates[physIdx];
            if (!item.IsFixedRegionMember)
            {
                variableCount += 1;
                FixedSlotColumn varCol = new(
                    item.Definition.Name,
                    item.LogicalOrdinal,
                    physIdx,
                    item.Definition.Type,
                    0,
                    1,
                    -1,
                    false,
                    false,
                    item.Definition.IsNullable);
                byPhysical[physIdx] = varCol;
                byLogical[item.LogicalOrdinal] = varCol;
                continue;
            }

            if (item.IsInlinePointer)
            {
                variableCount += 1;
            }
            else
            {
                fixedCount += 1;
            }

            int alignedCursor = alignmentMode == SlotAlignmentMode.Natural
                ? AlignUp(cursor, item.Alignment)
                : cursor;
            int stepPadding = alignedCursor - cursor;
            paddingBytes += stepPadding;

            if (!fixedRegionStarted)
            {
                fixedRegionOffset = alignedCursor;
                fixedRegionStarted = true;
            }

            if (alignmentMode == SlotAlignmentMode.Natural && item.Alignment > maxRecordAlignment)
            {
                maxRecordAlignment = item.Alignment;
            }

            FixedSlotColumn fixedCol = new(
                item.Definition.Name,
                item.LogicalOrdinal,
                physIdx,
                item.Definition.Type,
                item.ByteWidth,
                item.Alignment,
                alignedCursor,
                !item.IsInlinePointer,
                item.IsInlineTextSlot,
                item.Definition.IsNullable);

            byPhysical[physIdx] = fixedCol;
            byLogical[item.LogicalOrdinal] = fixedCol;
            cursor = alignedCursor + item.ByteWidth;
        }

        int fixedRegionBytes = fixedRegionStarted ? cursor - fixedRegionOffset : 0;
        int recordAlignment = alignmentMode == SlotAlignmentMode.Natural ? maxRecordAlignment : 1;
        int totalSlotSize = AlignUp(cursor, recordAlignment);
        paddingBytes += totalSlotSize - cursor;

        return new FixedWidthLayoutPlan(
            schema.Name,
            alignmentMode,
            reorderForOptimalPacking,
            0,
            nullBitmapBytes,
            fixedRegionOffset,
            fixedRegionBytes,
            totalSlotSize,
            paddingBytes,
            fixedCount,
            variableCount,
            byLogical,
            byPhysical);
    }

    public static int ComputeRowsPerPage(
        FixedWidthLayoutPlan layout,
        int pageSize = PageManager.PageSize,
        int pageHeaderBytes = SlottedPage.HeaderSize,
        int slotEntryBytes = SlottedPage.SlotEntrySize)
    {
        ArgumentNullException.ThrowIfNull(layout);
        if (pageSize <= pageHeaderBytes || slotEntryBytes < 0)
        {
            throw new StrataStorageException("ST6046", "Parâmetros de capacidade de página inválidos.");
        }
        if (layout.TotalFixedSlotSize <= 0)
        {
            return 0;
        }
        int usable = pageSize - pageHeaderBytes;
        return usable / (layout.TotalFixedSlotSize + slotEntryBytes);
    }

    public static void WriteFixedTuple(
        FixedWidthLayoutPlan layout,
        IReadOnlyList<DbValue> values,
        Span<byte> destination)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(values);
        EnsureFullyFixedLayout(layout);

        if (values.Count != layout.ColumnsByLogicalOrder.Count)
        {
            throw new StrataStorageException(
                "ST6043",
                $"Tabela '{layout.TableName}' espera {layout.ColumnsByLogicalOrder.Count} valor(es), recebido {values.Count}.");
        }
        if (destination.Length < layout.TotalFixedSlotSize)
        {
            throw new StrataStorageException(
                "ST6044",
                $"Buffer de destino menor que o slot fixo ({destination.Length} < {layout.TotalFixedSlotSize}).");
        }

        destination[..layout.TotalFixedSlotSize].Clear();
        Span<byte> bitmapSpan = destination.Slice(layout.NullBitmapOffset, layout.NullBitmapBytes);
        _ = NullBitmapPacker.PackFromValues(values, bitmapSpan);

        for (int i = 0; i < layout.ColumnsByLogicalOrder.Count; i++)
        {
            FixedSlotColumn col = layout.ColumnsByLogicalOrder[i];
            DbValue val = values[i];
            ValidateColumnValue(col, val);
            if (!val.IsNull)
            {
                WriteColumnValueBytes(col, val, destination.Slice(col.ByteOffset, col.ByteWidth));
            }
        }
    }

    public static DbValue[] ReadFixedTuple(FixedWidthLayoutPlan layout, ReadOnlySpan<byte> source)
    {
        ArgumentNullException.ThrowIfNull(layout);
        EnsureFullyFixedLayout(layout);
        EnsureSourceSize(layout, source);

        int count = layout.ColumnsByLogicalOrder.Count;
        ReadOnlySpan<byte> bitmapSpan = source.Slice(layout.NullBitmapOffset, layout.NullBitmapBytes);
        NullBitmapPacker.Validate(bitmapSpan, count);

        DbValue[] values = new DbValue[count];
        for (int i = 0; i < count; i++)
        {
            FixedSlotColumn col = layout.ColumnsByLogicalOrder[i];
            bool isNull = NullBitmapPacker.IsNull(bitmapSpan, i, count, validateTail: false);
            values[i] = isNull
                ? DbValue.Null(col.Type)
                : ReadColumnValueBytes(col, source.Slice(col.ByteOffset, col.ByteWidth));
        }
        return values;
    }

    public static DbValue ReadFixedColumn(FixedWidthLayoutPlan layout, ReadOnlySpan<byte> source, int logicalOrdinal)
    {
        ArgumentNullException.ThrowIfNull(layout);
        EnsureSourceSize(layout, source);

        FixedSlotColumn col = layout.GetLogicalColumn(logicalOrdinal);
        if (!col.IsFixedWidth)
        {
            throw new StrataStorageException(
                "ST6042",
                $"Coluna '{col.Name}' não possui armazenamento fixo inline no layout.");
        }

        ReadOnlySpan<byte> bitmapSpan = source.Slice(layout.NullBitmapOffset, layout.NullBitmapBytes);
        if (NullBitmapPacker.IsNull(bitmapSpan, logicalOrdinal, layout.ColumnsByLogicalOrder.Count))
        {
            return DbValue.Null(col.Type);
        }
        return ReadColumnValueBytes(col, source.Slice(col.ByteOffset, col.ByteWidth));
    }

    public static void UpdateFixedColumnInPlace(
        FixedWidthLayoutPlan layout,
        Span<byte> slotBuffer,
        int logicalOrdinal,
        DbValue value)
    {
        ArgumentNullException.ThrowIfNull(layout);
        EnsureSourceSize(layout, slotBuffer);

        FixedSlotColumn col = layout.GetLogicalColumn(logicalOrdinal);
        if (!col.IsFixedWidth)
        {
            throw new StrataStorageException(
                "ST6042",
                $"Coluna '{col.Name}' não suporta atualização fixa in-place.");
        }
        ValidateColumnValue(col, value);

        Span<byte> bitmapSpan = slotBuffer.Slice(layout.NullBitmapOffset, layout.NullBitmapBytes);
        NullBitmapPacker.SetNull(bitmapSpan, logicalOrdinal, layout.ColumnsByLogicalOrder.Count, value.IsNull);

        Span<byte> slotSlice = slotBuffer.Slice(col.ByteOffset, col.ByteWidth);
        slotSlice.Clear();
        if (!value.IsNull)
        {
            WriteColumnValueBytes(col, value, slotSlice);
        }
    }

    public static int AlignUp(int value, int alignment)
    {
        if (alignment <= 1)
        {
            return value;
        }
        int remainder = value % alignment;
        return remainder == 0 ? value : value + (alignment - remainder);
    }

    private static void ValidateColumnDefinitions(TableSchema schema, IReadOnlyDictionary<string, int>? fixedTextByteWidths)
    {
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        foreach (ColumnDefinition col in schema.Columns)
        {
            if (string.IsNullOrWhiteSpace(col.Name))
            {
                throw new StrataStorageException("ST6040", "Nome de coluna inválido no esquema.");
            }
            if (!seen.Add(col.Name))
            {
                throw new StrataStorageException("ST6040", $"Coluna duplicada '{col.Name}' no esquema '{schema.Name}'.");
            }
        }

        if (fixedTextByteWidths is not null)
        {
            foreach ((string colName, int width) in fixedTextByteWidths)
            {
                if (width <= 0 || width > 65535)
                {
                    throw new StrataStorageException(
                        "ST6040",
                        $"Largura fixa inválida ({width}) especificada para coluna '{colName}'.");
                }
            }
        }
    }

    private static CandidateColumn ClassifyColumn(
        ColumnDefinition def,
        int logicalOrdinal,
        SlotAlignmentMode alignmentMode,
        VariableTextHandling variableTextHandling,
        IReadOnlyDictionary<string, int>? fixedTextByteWidths)
    {
        switch (def.Type)
        {
            case ColumnType.Int:
            case ColumnType.Real:
                return new CandidateColumn(def, logicalOrdinal, 8, alignmentMode == SlotAlignmentMode.Natural ? 8 : 1, true, false, false);
            case ColumnType.Bool:
                return new CandidateColumn(def, logicalOrdinal, 1, 1, true, false, false);
            case ColumnType.Text:
                if (fixedTextByteWidths is not null && fixedTextByteWidths.TryGetValue(def.Name, out int charWidth))
                {
                    return new CandidateColumn(def, logicalOrdinal, charWidth, 1, true, true, false);
                }
                if (variableTextHandling == VariableTextHandling.RejectVariableColumns)
                {
                    throw new StrataStorageException(
                        "ST6041",
                        $"Coluna '{def.Name}' é de tamanho variável (TEXT) e não possui largura fixa configurada.");
                }
                if (variableTextHandling == VariableTextHandling.InlinePointerSlot)
                {
                    int ptrAlign = alignmentMode == SlotAlignmentMode.Natural ? InlinePointerSlotAlignment : 1;
                    return new CandidateColumn(def, logicalOrdinal, InlinePointerSlotBytes, ptrAlign, true, false, true);
                }
                return new CandidateColumn(def, logicalOrdinal, 0, 1, false, false, false);
            default:
                throw new StrataStorageException("ST6040", $"Tipo de coluna não suportado: {def.Type}.");
        }
    }

    private static void EnsureFullyFixedLayout(FixedWidthLayoutPlan layout)
    {
        if (!layout.IsFullyFixedWidth)
        {
            throw new StrataStorageException(
                "ST6042",
                $"Layout da tabela '{layout.TableName}' contém {layout.VariableColumnCount} coluna(s) variável(is) e não é totalmente fixo.");
        }
    }

    private static void EnsureSourceSize(FixedWidthLayoutPlan layout, ReadOnlySpan<byte> buffer)
    {
        if (buffer.Length < layout.TotalFixedSlotSize)
        {
            throw new StrataStorageException(
                "ST6044",
                $"Buffer menor que o tamanho do slot fixo ({buffer.Length} < {layout.TotalFixedSlotSize}).");
        }
    }

    private static void ValidateColumnValue(FixedSlotColumn col, DbValue value)
    {
        if (!col.IsNullable && value.IsNull)
        {
            throw new StrataStorageException("ST6043", $"Coluna '{col.Name}' não aceita NULL.");
        }
        if (!value.IsNull && value.Type != col.Type)
        {
            throw new StrataStorageException("ST6043", $"Coluna '{col.Name}' espera tipo {col.Type}, recebido {value.Type}.");
        }
    }

    private static void WriteColumnValueBytes(FixedSlotColumn col, DbValue value, Span<byte> slotSlice)
    {
        switch (col.Type)
        {
            case ColumnType.Int:
                BinaryPrimitives.WriteInt64LittleEndian(slotSlice, value.IntValue);
                break;
            case ColumnType.Real:
                BinaryPrimitives.WriteInt64LittleEndian(slotSlice, BitConverter.DoubleToInt64Bits(value.RealValue));
                break;
            case ColumnType.Bool:
                slotSlice[0] = value.BoolValue ? (byte)1 : (byte)0;
                break;
            case ColumnType.Text:
                string text = value.TextValue ?? string.Empty;
                if (text.IndexOf('\0') >= 0)
                {
                    throw new StrataStorageException("ST6047", $"Texto fixo na coluna '{col.Name}' não pode conter caractere NUL.");
                }
                int utf8Len = StrictUtf8.GetByteCount(text);
                if (utf8Len > col.ByteWidth)
                {
                    throw new StrataStorageException(
                        "ST6047",
                        $"Texto UTF-8 na coluna '{col.Name}' ({utf8Len} bytes) excede o slot fixo de {col.ByteWidth} bytes.");
                }
                _ = StrictUtf8.GetBytes(text.AsSpan(), slotSlice[..utf8Len]);
                break;
            default:
                throw new StrataStorageException("ST6040", $"Tipo de coluna não suportado: {col.Type}.");
        }
    }

    private static DbValue ReadColumnValueBytes(FixedSlotColumn col, ReadOnlySpan<byte> slotSlice)
    {
        switch (col.Type)
        {
            case ColumnType.Int:
                return DbValue.FromInt(BinaryPrimitives.ReadInt64LittleEndian(slotSlice));
            case ColumnType.Real:
                return DbValue.FromReal(BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(slotSlice)));
            case ColumnType.Bool:
                byte b = slotSlice[0];
                if (b > 1)
                {
                    throw new StrataStorageException("ST6048", $"Valor booleano binário inválido (0x{b:X2}) na coluna '{col.Name}'.");
                }
                return DbValue.FromBool(b == 1);
            case ColumnType.Text:
                int len = slotSlice.Length;
                while (len > 0 && slotSlice[len - 1] == 0)
                {
                    len--;
                }
                try
                {
                    return DbValue.FromText(StrictUtf8.GetString(slotSlice[..len]));
                }
                catch (DecoderFallbackException ex)
                {
                    throw new StrataStorageException("ST6048", $"UTF-8 inválido no slot fixo da coluna '{col.Name}': {ex.Message}");
                }
            default:
                throw new StrataStorageException("ST6040", $"Tipo de coluna não suportado: {col.Type}.");
        }
    }

    private readonly record struct CandidateColumn(
        ColumnDefinition Definition,
        int LogicalOrdinal,
        int ByteWidth,
        int Alignment,
        bool IsFixedRegionMember,
        bool IsInlineTextSlot,
        bool IsInlinePointer);
}
