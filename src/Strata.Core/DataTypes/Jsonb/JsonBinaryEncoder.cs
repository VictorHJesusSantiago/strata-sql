using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Strata.Core.Storage;

namespace Strata.Core.DataTypes.Jsonb;

public enum JsonbTokenType : byte
{
    Null = 0x01,
    False = 0x02,
    True = 0x03,
    Int64 = 0x04,
    Double = 0x05,
    Decimal = 0x06,
    String = 0x07,
    Array = 0x08,
    Object = 0x09
}

public sealed record JsonbStats(
    int TotalBytes,
    int NodeCount,
    int MaxDepth,
    int UniqueKeys,
    int DuplicateKeysDropped);

/// <summary>
/// Codificador e decodificador binário compacto para valores JSONB em disco/páginas,
/// com deduplicação de chaves, diretório ordenado para busca binária e acesso O(1) em arrays.
/// </summary>
public sealed class JsonBinaryEncoder
{
    public const int DefaultMaxDepth = 64;
    private static readonly byte[] MagicHeader = [0x53, 0x4A, 0x42, 0x31]; // "SJB1"

    private readonly int _maxDepth;

    public JsonBinaryEncoder(int maxDepth = DefaultMaxDepth)
    {
        if (maxDepth < 1 || maxDepth > 512)
        {
            throw new ArgumentOutOfRangeException(nameof(maxDepth), "Profundidade máxima deve estar entre 1 e 512.");
        }
        _maxDepth = maxDepth;
    }

    public int MaxDepth => _maxDepth;

    public byte[] Encode(string json)
    {
        return Encode(json, out _);
    }

    public byte[] Encode(string json, out JsonbStats stats)
    {
        if (json is null)
        {
            throw new ArgumentNullException(nameof(json));
        }
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new StrataStorageException("ST4201", "Documento JSON não pode ser vazio.");
        }

        JsonDocumentOptions docOptions = new()
        {
            MaxDepth = _maxDepth,
            AllowTrailingCommas = false,
            CommentHandling = JsonCommentHandling.Disallow
        };

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json, docOptions);
            return EncodeElement(doc.RootElement, out stats);
        }
        catch (JsonException ex)
        {
            if (ex.Message.Contains("depth", StringComparison.OrdinalIgnoreCase))
            {
                throw new StrataStorageException("ST4202", $"Profundidade máxima JSONB ({_maxDepth}) excedida: {ex.Message}");
            }
            throw new StrataStorageException("ST4201", $"JSON inválido para codificação JSONB: {ex.Message}");
        }
    }

    public byte[] EncodeNode(JsonNode? node)
    {
        return EncodeNode(node, out _);
    }

    public byte[] EncodeNode(JsonNode? node, out JsonbStats stats)
    {
        List<byte> buffer = new(128);
        buffer.AddRange(MagicHeader);
        EncodeCounters counters = new();
        HashSet<string> uniqueKeys = new(StringComparer.Ordinal);
        WriteJsonNode(buffer, node, depth: 1, counters, uniqueKeys);
        byte[] result = buffer.ToArray();
        stats = new JsonbStats(
            result.Length,
            counters.NodeCount,
            counters.MaxDepth,
            uniqueKeys.Count,
            counters.DuplicateKeysDropped);
        return result;
    }

    public JsonbTokenType PeekTokenType(ReadOnlySpan<byte> binary)
    {
        ReadOnlySpan<byte> root = StripAndValidateHeader(binary);
        _ = ValidateAndMeasureNodeLength(root);
        return (JsonbTokenType)root[0];
    }

    public JsonNode? DecodeToNode(ReadOnlySpan<byte> binary)
    {
        ReadOnlySpan<byte> root = StripAndValidateHeader(binary);
        return DecodeNodeSlice(root, depth: 1);
    }

    public string DecodeToJson(ReadOnlySpan<byte> binary, bool indented = false)
    {
        ReadOnlySpan<byte> root = StripAndValidateHeader(binary);
        using MemoryStream ms = new();
        using (Utf8JsonWriter writer = new(ms, new JsonWriterOptions { Indented = indented }))
        {
            WriteBinaryNodeToJsonWriter(root, writer, depth: 1);
        }
        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    public bool TryGetObjectMember(ReadOnlySpan<byte> binary, string propertyName, out byte[] memberBinary)
    {
        ArgumentNullException.ThrowIfNull(propertyName);
        ReadOnlySpan<byte> root = StripAndValidateHeader(binary);
        if (!TrySliceObjectMember(root, propertyName, out ReadOnlySpan<byte> slice))
        {
            memberBinary = Array.Empty<byte>();
            return false;
        }
        memberBinary = WrapNodeSlice(slice);
        return true;
    }

    public bool TryGetArrayElement(ReadOnlySpan<byte> binary, int index, out byte[] elementBinary)
    {
        ReadOnlySpan<byte> root = StripAndValidateHeader(binary);
        if (!TrySliceArrayElement(root, index, out ReadOnlySpan<byte> slice))
        {
            elementBinary = Array.Empty<byte>();
            return false;
        }
        elementBinary = WrapNodeSlice(slice);
        return true;
    }

    public bool CanonicalEquals(ReadOnlySpan<byte> leftBinary, ReadOnlySpan<byte> rightBinary)
    {
        ReadOnlySpan<byte> leftRoot = StripAndValidateHeader(leftBinary);
        ReadOnlySpan<byte> rightRoot = StripAndValidateHeader(rightBinary);
        return SlicesEqual(leftRoot, rightRoot, depth: 1);
    }

    public bool Contains(ReadOnlySpan<byte> containerBinary, ReadOnlySpan<byte> needleBinary)
    {
        ReadOnlySpan<byte> containerRoot = StripAndValidateHeader(containerBinary);
        ReadOnlySpan<byte> needleRoot = StripAndValidateHeader(needleBinary);
        return SliceContains(containerRoot, needleRoot, depth: 1);
    }

    public static bool DeepEquals(JsonNode? left, JsonNode? right)
    {
        if (left is null || right is null)
        {
            return left is null && right is null;
        }

        JsonValueKind leftKind = left.GetValueKind();
        JsonValueKind rightKind = right.GetValueKind();
        if (leftKind == JsonValueKind.Null && rightKind == JsonValueKind.Null)
        {
            return true;
        }

        if (left is JsonObject leftObj && right is JsonObject rightObj)
        {
            if (leftObj.Count != rightObj.Count)
            {
                return false;
            }
            foreach (KeyValuePair<string, JsonNode?> kvp in leftObj)
            {
                if (!rightObj.TryGetPropertyValue(kvp.Key, out JsonNode? rightChild))
                {
                    return false;
                }
                if (!DeepEquals(kvp.Value, rightChild))
                {
                    return false;
                }
            }
            return true;
        }

        if (left is JsonArray leftArr && right is JsonArray rightArr)
        {
            if (leftArr.Count != rightArr.Count)
            {
                return false;
            }
            for (int i = 0; i < leftArr.Count; i++)
            {
                if (!DeepEquals(leftArr[i], rightArr[i]))
                {
                    return false;
                }
            }
            return true;
        }

        if (leftKind == JsonValueKind.Number && rightKind == JsonValueKind.Number)
        {
            return AreNumbersEqual(left, right);
        }

        if (leftKind != rightKind)
        {
            return false;
        }

        return leftKind switch
        {
            JsonValueKind.True or JsonValueKind.False => true,
            JsonValueKind.String => string.Equals(ExtractString(left), ExtractString(right), StringComparison.Ordinal),
            _ => false
        };
    }

    public static JsonNode? CloneNode(JsonNode? node)
    {
        return node?.DeepClone();
    }

    public static bool TryExtractNumeric(
        JsonNode? node,
        out decimal decimalValue,
        out double doubleValue,
        out bool isIntegral)
    {
        decimalValue = 0m;
        doubleValue = 0d;
        isIntegral = false;

        if (node is not JsonValue val || val.GetValueKind() != JsonValueKind.Number)
        {
            return false;
        }

        if (val.TryGetValue(out JsonElement elem))
        {
            return TryExtractFromJsonElement(elem, out decimalValue, out doubleValue, out isIntegral);
        }
        if (val.TryGetValue(out long l))
        {
            decimalValue = l;
            doubleValue = l;
            isIntegral = true;
            return true;
        }
        if (val.TryGetValue(out int i))
        {
            decimalValue = i;
            doubleValue = i;
            isIntegral = true;
            return true;
        }
        if (val.TryGetValue(out decimal d))
        {
            decimalValue = NormalizeDecimal(d);
            doubleValue = (double)decimalValue;
            isIntegral = decimalValue == decimal.Truncate(decimalValue);
            return true;
        }
        if (val.TryGetValue(out double dbl))
        {
            if (!double.IsFinite(dbl))
            {
                return false;
            }
            doubleValue = dbl == 0.0 ? 0.0 : dbl;
            isIntegral = double.IsInteger(doubleValue);
            if (doubleValue >= (double)decimal.MinValue && doubleValue <= (double)decimal.MaxValue)
            {
                try
                {
                    decimalValue = NormalizeDecimal((decimal)doubleValue);
                }
                catch (OverflowException)
                {
                    decimalValue = 0m;
                }
            }
            return true;
        }
        if (val.TryGetValue(out float flt))
        {
            if (!float.IsFinite(flt))
            {
                return false;
            }
            doubleValue = flt == 0.0f ? 0.0 : flt;
            isIntegral = double.IsInteger(doubleValue);
            return true;
        }

        using JsonDocument doc = SerializeValueToDocument(val);
        return TryExtractFromJsonElement(doc.RootElement, out decimalValue, out doubleValue, out isIntegral);
    }

    public static bool AreNumbersEqual(JsonNode? left, JsonNode? right)
    {
        if (!TryExtractNumeric(left, out decimal ld, out double lDbl, out _))
        {
            return false;
        }
        if (!TryExtractNumeric(right, out decimal rd, out double rDbl, out _))
        {
            return false;
        }
        if (CanUseExactDecimal(left) && CanUseExactDecimal(right))
        {
            return ld == rd;
        }
        return lDbl == rDbl;
    }

    public static int CompareScalars(JsonNode? left, JsonNode? right, out bool comparable)
    {
        comparable = false;
        if (left is null || right is null)
        {
            return 0;
        }
        JsonValueKind lk = left.GetValueKind();
        JsonValueKind rk = right.GetValueKind();
        if (lk == JsonValueKind.Number && rk == JsonValueKind.Number)
        {
            if (!TryExtractNumeric(left, out decimal ld, out double lDbl, out _) ||
                !TryExtractNumeric(right, out decimal rd, out double rDbl, out _))
            {
                return 0;
            }
            comparable = true;
            if (CanUseExactDecimal(left) && CanUseExactDecimal(right))
            {
                return ld.CompareTo(rd);
            }
            return lDbl.CompareTo(rDbl);
        }
        if (lk == JsonValueKind.String && rk == JsonValueKind.String)
        {
            comparable = true;
            return string.CompareOrdinal(ExtractString(left), ExtractString(right));
        }
        if ((lk == JsonValueKind.True || lk == JsonValueKind.False) &&
            (rk == JsonValueKind.True || rk == JsonValueKind.False))
        {
            comparable = true;
            return (lk == JsonValueKind.True).CompareTo(rk == JsonValueKind.True);
        }
        return 0;
    }

    internal static string ExtractString(JsonNode node)
    {
        if (node is JsonValue val)
        {
            if (val.TryGetValue(out JsonElement elem) && elem.ValueKind == JsonValueKind.String)
            {
                return elem.GetString() ?? string.Empty;
            }
            if (val.TryGetValue(out string? s))
            {
                return s ?? string.Empty;
            }
        }
        return node.ToString();
    }

    private sealed class EncodeCounters
    {
        public int NodeCount;
        public int MaxDepth;
        public int DuplicateKeysDropped;
    }

    private byte[] EncodeElement(JsonElement root, out JsonbStats stats)
    {
        List<byte> buffer = new(128);
        buffer.AddRange(MagicHeader);
        EncodeCounters counters = new();
        HashSet<string> uniqueKeys = new(StringComparer.Ordinal);
        WriteJsonElement(buffer, root, depth: 1, counters, uniqueKeys);
        byte[] result = buffer.ToArray();
        stats = new JsonbStats(
            result.Length,
            counters.NodeCount,
            counters.MaxDepth,
            uniqueKeys.Count,
            counters.DuplicateKeysDropped);
        return result;
    }

    private void WriteJsonElement(
        List<byte> buffer,
        JsonElement elem,
        int depth,
        EncodeCounters counters,
        HashSet<string> uniqueKeys)
    {
        EnsureDepth(depth);
        counters.NodeCount++;
        if (depth > counters.MaxDepth)
        {
            counters.MaxDepth = depth;
        }

        switch (elem.ValueKind)
        {
            case JsonValueKind.Null:
                buffer.Add((byte)JsonbTokenType.Null);
                break;
            case JsonValueKind.False:
                buffer.Add((byte)JsonbTokenType.False);
                break;
            case JsonValueKind.True:
                buffer.Add((byte)JsonbTokenType.True);
                break;
            case JsonValueKind.Number:
                WriteJsonNumberElement(buffer, elem);
                break;
            case JsonValueKind.String:
                WriteStringPayload(buffer, elem.GetString() ?? string.Empty);
                break;
            case JsonValueKind.Array:
                WriteArrayElement(buffer, elem, depth, counters, uniqueKeys);
                break;
            case JsonValueKind.Object:
                WriteObjectElement(buffer, elem, depth, counters, uniqueKeys);
                break;
            default:
                throw new StrataStorageException("ST4201", $"Tipo de token JSON não suportado: {elem.ValueKind}.");
        }
    }

    private void WriteJsonNode(
        List<byte> buffer,
        JsonNode? node,
        int depth,
        EncodeCounters counters,
        HashSet<string> uniqueKeys)
    {
        EnsureDepth(depth);
        if (node is null)
        {
            counters.NodeCount++;
            if (depth > counters.MaxDepth)
            {
                counters.MaxDepth = depth;
            }
            buffer.Add((byte)JsonbTokenType.Null);
            return;
        }

        if (node is JsonObject obj)
        {
            counters.NodeCount++;
            if (depth > counters.MaxDepth)
            {
                counters.MaxDepth = depth;
            }
            List<(byte[] KeyUtf8, JsonNode? Value)> entries = new(obj.Count);
            foreach (KeyValuePair<string, JsonNode?> kvp in obj)
            {
                uniqueKeys.Add(kvp.Key);
                entries.Add((Encoding.UTF8.GetBytes(kvp.Key), kvp.Value));
            }
            entries.Sort((a, b) => a.KeyUtf8.AsSpan().SequenceCompareTo(b.KeyUtf8.AsSpan()));

            WriteObjectHeaderAndEntries(buffer, entries.Count, out int payloadLenPos, out int dirPos, out int dataStart);
            for (int i = 0; i < entries.Count; i++)
            {
                int keyOffset = buffer.Count - dataStart;
                buffer.AddRange(entries[i].KeyUtf8);
                int valOffset = buffer.Count - dataStart;
                WriteJsonNode(buffer, entries[i].Value, depth + 1, counters, uniqueKeys);
                PatchObjectDirectoryEntry(buffer, dirPos, i, keyOffset, entries[i].KeyUtf8.Length, valOffset);
            }
            WriteInt32At(buffer, payloadLenPos, buffer.Count - (payloadLenPos + 4));
            return;
        }

        if (node is JsonArray arr)
        {
            counters.NodeCount++;
            if (depth > counters.MaxDepth)
            {
                counters.MaxDepth = depth;
            }
            WriteArrayHeader(buffer, arr.Count, out int payloadLenPos, out int dirPos, out int dataStart);
            for (int i = 0; i < arr.Count; i++)
            {
                int elemOffset = buffer.Count - dataStart;
                WriteJsonNode(buffer, arr[i], depth + 1, counters, uniqueKeys);
                WriteInt32At(buffer, dirPos + (i * 4), elemOffset);
            }
            WriteInt32At(buffer, payloadLenPos, buffer.Count - (payloadLenPos + 4));
            return;
        }

        if (node is JsonValue val && val.TryGetValue(out JsonElement elem))
        {
            WriteJsonElement(buffer, elem, depth, counters, uniqueKeys);
            return;
        }

        counters.NodeCount++;
        if (depth > counters.MaxDepth)
        {
            counters.MaxDepth = depth;
        }
        JsonValueKind kind = node.GetValueKind();
        switch (kind)
        {
            case JsonValueKind.Null:
                buffer.Add((byte)JsonbTokenType.Null);
                break;
            case JsonValueKind.False:
                buffer.Add((byte)JsonbTokenType.False);
                break;
            case JsonValueKind.True:
                buffer.Add((byte)JsonbTokenType.True);
                break;
            case JsonValueKind.String:
                WriteStringPayload(buffer, ExtractString(node));
                break;
            case JsonValueKind.Number:
                if (TryExtractNumeric(node, out decimal decVal, out double dblVal, out bool isInt))
                {
                    if (isInt && decVal >= long.MinValue && decVal <= long.MaxValue && CanUseExactDecimal(node))
                    {
                        WriteInt64Payload(buffer, (long)decVal);
                    }
                    else if (CanUseExactDecimal(node))
                    {
                        WriteCanonicalDecimalOrInt64(buffer, decVal);
                    }
                    else
                    {
                        WriteDoublePayload(buffer, dblVal);
                    }
                }
                else
                {
                    throw new StrataStorageException("ST4201", "Valor numérico JSON inválido (NaN/Infinity não suportado em JSONB).");
                }
                break;
            default:
                using (JsonDocument doc = SerializeValueToDocument(node))
                {
                    counters.NodeCount--;
                    WriteJsonElement(buffer, doc.RootElement, depth, counters, uniqueKeys);
                }
                break;
        }
    }

    private void WriteArrayElement(
        List<byte> buffer,
        JsonElement arr,
        int depth,
        EncodeCounters counters,
        HashSet<string> uniqueKeys)
    {
        int count = arr.GetArrayLength();
        WriteArrayHeader(buffer, count, out int payloadLenPos, out int dirPos, out int dataStart);
        int idx = 0;
        foreach (JsonElement item in arr.EnumerateArray())
        {
            int elemOffset = buffer.Count - dataStart;
            WriteJsonElement(buffer, item, depth + 1, counters, uniqueKeys);
            WriteInt32At(buffer, dirPos + (idx * 4), elemOffset);
            idx++;
        }
        WriteInt32At(buffer, payloadLenPos, buffer.Count - (payloadLenPos + 4));
    }

    private void WriteObjectElement(
        List<byte> buffer,
        JsonElement obj,
        int depth,
        EncodeCounters counters,
        HashSet<string> uniqueKeys)
    {
        Dictionary<string, JsonElement> deduped = new(StringComparer.Ordinal);
        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            if (deduped.ContainsKey(prop.Name))
            {
                counters.DuplicateKeysDropped++;
            }
            deduped[prop.Name] = prop.Value;
            uniqueKeys.Add(prop.Name);
        }

        List<(byte[] KeyUtf8, JsonElement Value)> entries = new(deduped.Count);
        foreach (KeyValuePair<string, JsonElement> kvp in deduped)
        {
            entries.Add((Encoding.UTF8.GetBytes(kvp.Key), kvp.Value));
        }
        entries.Sort((a, b) => a.KeyUtf8.AsSpan().SequenceCompareTo(b.KeyUtf8.AsSpan()));

        WriteObjectHeaderAndEntries(buffer, entries.Count, out int payloadLenPos, out int dirPos, out int dataStart);
        for (int i = 0; i < entries.Count; i++)
        {
            int keyOffset = buffer.Count - dataStart;
            buffer.AddRange(entries[i].KeyUtf8);
            int valOffset = buffer.Count - dataStart;
            WriteJsonElement(buffer, entries[i].Value, depth + 1, counters, uniqueKeys);
            PatchObjectDirectoryEntry(buffer, dirPos, i, keyOffset, entries[i].KeyUtf8.Length, valOffset);
        }
        WriteInt32At(buffer, payloadLenPos, buffer.Count - (payloadLenPos + 4));
    }

    private static void WriteArrayHeader(
        List<byte> buffer,
        int count,
        out int payloadLenPos,
        out int dirPos,
        out int dataStart)
    {
        buffer.Add((byte)JsonbTokenType.Array);
        payloadLenPos = buffer.Count;
        AppendInt32(buffer, 0);
        AppendInt32(buffer, count);
        dirPos = buffer.Count;
        for (int i = 0; i < count * 4; i++)
        {
            buffer.Add(0);
        }
        dataStart = buffer.Count;
    }

    private static void WriteObjectHeaderAndEntries(
        List<byte> buffer,
        int count,
        out int payloadLenPos,
        out int dirPos,
        out int dataStart)
    {
        buffer.Add((byte)JsonbTokenType.Object);
        payloadLenPos = buffer.Count;
        AppendInt32(buffer, 0);
        AppendInt32(buffer, count);
        dirPos = buffer.Count;
        for (int i = 0; i < count * 12; i++)
        {
            buffer.Add(0);
        }
        dataStart = buffer.Count;
    }

    private static void PatchObjectDirectoryEntry(
        List<byte> buffer,
        int dirPos,
        int index,
        int keyOffset,
        int keyLen,
        int valOffset)
    {
        int entryPos = dirPos + (index * 12);
        WriteInt32At(buffer, entryPos, keyOffset);
        WriteInt32At(buffer, entryPos + 4, keyLen);
        WriteInt32At(buffer, entryPos + 8, valOffset);
    }

    private static void WriteJsonNumberElement(List<byte> buffer, JsonElement elem)
    {
        if (elem.TryGetInt64(out long longVal))
        {
            WriteInt64Payload(buffer, longVal);
            return;
        }
        if (elem.TryGetDecimal(out decimal decVal))
        {
            WriteCanonicalDecimalOrInt64(buffer, decVal);
            return;
        }
        if (elem.TryGetDouble(out double dblVal) && double.IsFinite(dblVal))
        {
            WriteDoublePayload(buffer, dblVal == 0.0 ? 0.0 : dblVal);
            return;
        }
        throw new StrataStorageException("ST4201", $"Número JSON inválido ou fora de escala finita: {elem.GetRawText()}");
    }

    private static void WriteCanonicalDecimalOrInt64(List<byte> buffer, decimal decVal)
    {
        decimal norm = NormalizeDecimal(decVal);
        if (norm == decimal.Truncate(norm) && norm >= long.MinValue && norm <= long.MaxValue)
        {
            WriteInt64Payload(buffer, (long)norm);
            return;
        }
        buffer.Add((byte)JsonbTokenType.Decimal);
        Span<int> bits = stackalloc int[4];
        decimal.GetBits(norm, bits);
        Span<byte> raw = stackalloc byte[16];
        for (int i = 0; i < 4; i++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(raw.Slice(i * 4, 4), bits[i]);
        }
        for (int i = 0; i < 16; i++)
        {
            buffer.Add(raw[i]);
        }
    }

    private static void WriteInt64Payload(List<byte> buffer, long value)
    {
        buffer.Add((byte)JsonbTokenType.Int64);
        Span<byte> tmp = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(tmp, value);
        for (int i = 0; i < 8; i++)
        {
            buffer.Add(tmp[i]);
        }
    }

    private static void WriteDoublePayload(List<byte> buffer, double value)
    {
        buffer.Add((byte)JsonbTokenType.Double);
        long bits = BitConverter.DoubleToInt64Bits(value == 0.0 ? 0.0 : value);
        Span<byte> tmp = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(tmp, bits);
        for (int i = 0; i < 8; i++)
        {
            buffer.Add(tmp[i]);
        }
    }

    private static void WriteStringPayload(List<byte> buffer, string text)
    {
        buffer.Add((byte)JsonbTokenType.String);
        byte[] utf8 = Encoding.UTF8.GetBytes(text);
        AppendInt32(buffer, utf8.Length);
        buffer.AddRange(utf8);
    }

    private static void AppendInt32(List<byte> buffer, int value)
    {
        Span<byte> tmp = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(tmp, value);
        for (int i = 0; i < 4; i++)
        {
            buffer.Add(tmp[i]);
        }
    }

    private static void WriteInt32At(List<byte> buffer, int offset, int value)
    {
        Span<byte> tmp = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(tmp, value);
        for (int i = 0; i < 4; i++)
        {
            buffer[offset + i] = tmp[i];
        }
    }

    private ReadOnlySpan<byte> StripAndValidateHeader(ReadOnlySpan<byte> binary)
    {
        if (binary.Length < MagicHeader.Length + 1 || !binary.Slice(0, MagicHeader.Length).SequenceEqual(MagicHeader))
        {
            throw new StrataStorageException("ST4203", "Cabeçalho JSONB inválido ou ausente (esperado SJB1).");
        }
        ReadOnlySpan<byte> root = binary.Slice(MagicHeader.Length);
        int len = ValidateAndMeasureNodeLength(root);
        if (len != root.Length)
        {
            throw new StrataStorageException("ST4203", "Carga JSONB contém bytes excedentes ou truncados.");
        }
        return root;
    }

    private static byte[] WrapNodeSlice(ReadOnlySpan<byte> slice)
    {
        byte[] result = new byte[MagicHeader.Length + slice.Length];
        MagicHeader.AsSpan().CopyTo(result);
        slice.CopyTo(result.AsSpan(MagicHeader.Length));
        return result;
    }

    private static int ValidateAndMeasureNodeLength(ReadOnlySpan<byte> slice)
    {
        if (slice.IsEmpty)
        {
            throw new StrataStorageException("ST4203", "Nó JSONB vazio ou truncado.");
        }

        JsonbTokenType tag = (JsonbTokenType)slice[0];
        switch (tag)
        {
            case JsonbTokenType.Null:
            case JsonbTokenType.False:
            case JsonbTokenType.True:
                return 1;
            case JsonbTokenType.Int64:
            case JsonbTokenType.Double:
                if (slice.Length < 9)
                {
                    throw new StrataStorageException("ST4203", "Nó numérico JSONB truncado.");
                }
                return 9;
            case JsonbTokenType.Decimal:
                if (slice.Length < 17)
                {
                    throw new StrataStorageException("ST4203", "Nó decimal JSONB truncado.");
                }
                return 17;
            case JsonbTokenType.String:
                if (slice.Length < 5)
                {
                    throw new StrataStorageException("ST4203", "Cabeçalho de string JSONB truncado.");
                }
                int strLen = BinaryPrimitives.ReadInt32LittleEndian(slice.Slice(1, 4));
                if (strLen < 0 || strLen > slice.Length - 5)
                {
                    throw new StrataStorageException("ST4203", "Comprimento de string JSONB corrompido.");
                }
                return 5 + strLen;
            case JsonbTokenType.Array:
            case JsonbTokenType.Object:
                if (slice.Length < 5)
                {
                    throw new StrataStorageException("ST4203", "Cabeçalho de contêiner JSONB truncado.");
                }
                int payloadLen = BinaryPrimitives.ReadInt32LittleEndian(slice.Slice(1, 4));
                if (payloadLen < 4 || payloadLen > slice.Length - 5)
                {
                    throw new StrataStorageException("ST4203", "Tamanho de contêiner JSONB corrompido.");
                }
                return 5 + payloadLen;
            default:
                throw new StrataStorageException("ST4203", $"Tag JSONB desconhecida: 0x{slice[0]:X2}.");
        }
    }

    private JsonNode? DecodeNodeSlice(ReadOnlySpan<byte> slice, int depth)
    {
        EnsureDepth(depth);
        int nodeLen = ValidateAndMeasureNodeLength(slice);
        ReadOnlySpan<byte> node = slice.Slice(0, nodeLen);
        JsonbTokenType tag = (JsonbTokenType)node[0];

        switch (tag)
        {
            case JsonbTokenType.Null:
                return null;
            case JsonbTokenType.False:
                return JsonValue.Create(false);
            case JsonbTokenType.True:
                return JsonValue.Create(true);
            case JsonbTokenType.Int64:
                return JsonValue.Create(BinaryPrimitives.ReadInt64LittleEndian(node.Slice(1, 8)));
            case JsonbTokenType.Double:
                double dbl = BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(node.Slice(1, 8)));
                return JsonValue.Create(dbl);
            case JsonbTokenType.Decimal:
                return JsonValue.Create(ReadDecimalPayload(node.Slice(1, 16)));
            case JsonbTokenType.String:
                int strLen = BinaryPrimitives.ReadInt32LittleEndian(node.Slice(1, 4));
                return JsonValue.Create(Encoding.UTF8.GetString(node.Slice(5, strLen)));
            case JsonbTokenType.Array:
                ReadArrayDirectory(node, out int arrCount, out ReadOnlySpan<byte> arrDir, out ReadOnlySpan<byte> arrData);
                JsonArray arr = new();
                for (int i = 0; i < arrCount; i++)
                {
                    ReadOnlySpan<byte> elemSlice = SliceFromOffset(arrData, BinaryPrimitives.ReadInt32LittleEndian(arrDir.Slice(i * 4, 4)));
                    arr.Add(DecodeNodeSlice(elemSlice, depth + 1));
                }
                return arr;
            case JsonbTokenType.Object:
                ReadObjectDirectory(node, out int objCount, out ReadOnlySpan<byte> objDir, out ReadOnlySpan<byte> objData);
                JsonObject obj = new();
                for (int i = 0; i < objCount; i++)
                {
                    ReadObjectDirectoryEntry(objDir, objData, i, out ReadOnlySpan<byte> keyBytes, out ReadOnlySpan<byte> valSlice);
                    string key = Encoding.UTF8.GetString(keyBytes);
                    obj[key] = DecodeNodeSlice(valSlice, depth + 1);
                }
                return obj;
            default:
                throw new StrataStorageException("ST4203", $"Tag JSONB inválida: 0x{node[0]:X2}.");
        }
    }

    private void WriteBinaryNodeToJsonWriter(ReadOnlySpan<byte> slice, Utf8JsonWriter writer, int depth)
    {
        EnsureDepth(depth);
        int nodeLen = ValidateAndMeasureNodeLength(slice);
        ReadOnlySpan<byte> node = slice.Slice(0, nodeLen);
        JsonbTokenType tag = (JsonbTokenType)node[0];

        switch (tag)
        {
            case JsonbTokenType.Null:
                writer.WriteNullValue();
                break;
            case JsonbTokenType.False:
                writer.WriteBooleanValue(false);
                break;
            case JsonbTokenType.True:
                writer.WriteBooleanValue(true);
                break;
            case JsonbTokenType.Int64:
                writer.WriteNumberValue(BinaryPrimitives.ReadInt64LittleEndian(node.Slice(1, 8)));
                break;
            case JsonbTokenType.Double:
                writer.WriteNumberValue(BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(node.Slice(1, 8))));
                break;
            case JsonbTokenType.Decimal:
                writer.WriteNumberValue(ReadDecimalPayload(node.Slice(1, 16)));
                break;
            case JsonbTokenType.String:
                int strLen = BinaryPrimitives.ReadInt32LittleEndian(node.Slice(1, 4));
                writer.WriteStringValue(node.Slice(5, strLen));
                break;
            case JsonbTokenType.Array:
                ReadArrayDirectory(node, out int arrCount, out ReadOnlySpan<byte> arrDir, out ReadOnlySpan<byte> arrData);
                writer.WriteStartArray();
                for (int i = 0; i < arrCount; i++)
                {
                    ReadOnlySpan<byte> elemSlice = SliceFromOffset(arrData, BinaryPrimitives.ReadInt32LittleEndian(arrDir.Slice(i * 4, 4)));
                    WriteBinaryNodeToJsonWriter(elemSlice, writer, depth + 1);
                }
                writer.WriteEndArray();
                break;
            case JsonbTokenType.Object:
                ReadObjectDirectory(node, out int objCount, out ReadOnlySpan<byte> objDir, out ReadOnlySpan<byte> objData);
                writer.WriteStartObject();
                for (int i = 0; i < objCount; i++)
                {
                    ReadObjectDirectoryEntry(objDir, objData, i, out ReadOnlySpan<byte> keyBytes, out ReadOnlySpan<byte> valSlice);
                    writer.WritePropertyName(keyBytes);
                    WriteBinaryNodeToJsonWriter(valSlice, writer, depth + 1);
                }
                writer.WriteEndObject();
                break;
        }
    }

    private static bool TrySliceObjectMember(ReadOnlySpan<byte> node, string propertyName, out ReadOnlySpan<byte> valueSlice)
    {
        valueSlice = default;
        int len = ValidateAndMeasureNodeLength(node);
        if ((JsonbTokenType)node[0] != JsonbTokenType.Object)
        {
            return false;
        }

        ReadObjectDirectory(node.Slice(0, len), out int count, out ReadOnlySpan<byte> dir, out ReadOnlySpan<byte> data);
        if (count == 0)
        {
            return false;
        }

        byte[] targetUtf8 = Encoding.UTF8.GetBytes(propertyName);
        int lo = 0;
        int hi = count - 1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            ReadObjectDirectoryEntry(dir, data, mid, out ReadOnlySpan<byte> midKey, out ReadOnlySpan<byte> midVal);
            int cmp = targetUtf8.AsSpan().SequenceCompareTo(midKey);
            if (cmp == 0)
            {
                valueSlice = midVal;
                return true;
            }
            if (cmp < 0)
            {
                hi = mid - 1;
            }
            else
            {
                lo = mid + 1;
            }
        }
        return false;
    }

    private static bool TrySliceArrayElement(ReadOnlySpan<byte> node, int index, out ReadOnlySpan<byte> elementSlice)
    {
        elementSlice = default;
        int len = ValidateAndMeasureNodeLength(node);
        if ((JsonbTokenType)node[0] != JsonbTokenType.Array)
        {
            return false;
        }

        ReadArrayDirectory(node.Slice(0, len), out int count, out ReadOnlySpan<byte> dir, out ReadOnlySpan<byte> data);
        if (index < 0 || index >= count)
        {
            return false;
        }

        int offset = BinaryPrimitives.ReadInt32LittleEndian(dir.Slice(index * 4, 4));
        elementSlice = SliceFromOffset(data, offset);
        return true;
    }

    private bool SlicesEqual(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right, int depth)
    {
        EnsureDepth(depth);
        int leftLen = ValidateAndMeasureNodeLength(left);
        int rightLen = ValidateAndMeasureNodeLength(right);
        ReadOnlySpan<byte> lNode = left.Slice(0, leftLen);
        ReadOnlySpan<byte> rNode = right.Slice(0, rightLen);

        JsonbTokenType lTag = (JsonbTokenType)lNode[0];
        JsonbTokenType rTag = (JsonbTokenType)rNode[0];

        if (IsNumericTag(lTag) && IsNumericTag(rTag))
        {
            return BinaryNumbersEqual(lNode, rNode);
        }
        if (lTag != rTag)
        {
            return false;
        }

        switch (lTag)
        {
            case JsonbTokenType.Null:
            case JsonbTokenType.False:
            case JsonbTokenType.True:
                return true;
            case JsonbTokenType.String:
                return lNode.SequenceEqual(rNode);
            case JsonbTokenType.Array:
                ReadArrayDirectory(lNode, out int lArrCount, out ReadOnlySpan<byte> lArrDir, out ReadOnlySpan<byte> lArrData);
                ReadArrayDirectory(rNode, out int rArrCount, out ReadOnlySpan<byte> rArrDir, out ReadOnlySpan<byte> rArrData);
                if (lArrCount != rArrCount)
                {
                    return false;
                }
                for (int i = 0; i < lArrCount; i++)
                {
                    ReadOnlySpan<byte> lElem = SliceFromOffset(lArrData, BinaryPrimitives.ReadInt32LittleEndian(lArrDir.Slice(i * 4, 4)));
                    ReadOnlySpan<byte> rElem = SliceFromOffset(rArrData, BinaryPrimitives.ReadInt32LittleEndian(rArrDir.Slice(i * 4, 4)));
                    if (!SlicesEqual(lElem, rElem, depth + 1))
                    {
                        return false;
                    }
                }
                return true;
            case JsonbTokenType.Object:
                ReadObjectDirectory(lNode, out int lObjCount, out ReadOnlySpan<byte> lObjDir, out ReadOnlySpan<byte> lObjData);
                ReadObjectDirectory(rNode, out int rObjCount, out ReadOnlySpan<byte> rObjDir, out ReadOnlySpan<byte> rObjData);
                if (lObjCount != rObjCount)
                {
                    return false;
                }
                for (int i = 0; i < lObjCount; i++)
                {
                    ReadObjectDirectoryEntry(lObjDir, lObjData, i, out ReadOnlySpan<byte> lk, out ReadOnlySpan<byte> lv);
                    ReadObjectDirectoryEntry(rObjDir, rObjData, i, out ReadOnlySpan<byte> rk, out ReadOnlySpan<byte> rv);
                    if (!lk.SequenceEqual(rk) || !SlicesEqual(lv, rv, depth + 1))
                    {
                        return false;
                    }
                }
                return true;
            default:
                return false;
        }
    }

    private bool SliceContains(ReadOnlySpan<byte> container, ReadOnlySpan<byte> needle, int depth)
    {
        EnsureDepth(depth);
        int cLen = ValidateAndMeasureNodeLength(container);
        int nLen = ValidateAndMeasureNodeLength(needle);
        ReadOnlySpan<byte> cNode = container.Slice(0, cLen);
        ReadOnlySpan<byte> nNode = needle.Slice(0, nLen);

        JsonbTokenType cTag = (JsonbTokenType)cNode[0];
        JsonbTokenType nTag = (JsonbTokenType)nNode[0];

        if (cTag == JsonbTokenType.Array)
        {
            ReadArrayDirectory(cNode, out int cCount, out ReadOnlySpan<byte> cDir, out ReadOnlySpan<byte> cData);
            if (nTag == JsonbTokenType.Array)
            {
                ReadArrayDirectory(nNode, out int nCount, out ReadOnlySpan<byte> nDir, out ReadOnlySpan<byte> nData);
                for (int i = 0; i < nCount; i++)
                {
                    ReadOnlySpan<byte> nElem = SliceFromOffset(nData, BinaryPrimitives.ReadInt32LittleEndian(nDir.Slice(i * 4, 4)));
                    bool matched = false;
                    for (int j = 0; j < cCount; j++)
                    {
                        ReadOnlySpan<byte> cElem = SliceFromOffset(cData, BinaryPrimitives.ReadInt32LittleEndian(cDir.Slice(j * 4, 4)));
                        if (SliceContainsArrayItem(cElem, nElem, depth + 1))
                        {
                            matched = true;
                            break;
                        }
                    }
                    if (!matched)
                    {
                        return false;
                    }
                }
                return true;
            }

            for (int j = 0; j < cCount; j++)
            {
                ReadOnlySpan<byte> cElem = SliceFromOffset(cData, BinaryPrimitives.ReadInt32LittleEndian(cDir.Slice(j * 4, 4)));
                if (SliceContainsArrayItem(cElem, nNode, depth + 1))
                {
                    return true;
                }
            }
            return false;
        }

        if (cTag == JsonbTokenType.Object && nTag == JsonbTokenType.Object)
        {
            ReadObjectDirectory(cNode, out int cCount, out ReadOnlySpan<byte> cDir, out ReadOnlySpan<byte> cData);
            ReadObjectDirectory(nNode, out int nCount, out ReadOnlySpan<byte> nDir, out ReadOnlySpan<byte> nData);
            for (int i = 0; i < nCount; i++)
            {
                ReadObjectDirectoryEntry(nDir, nData, i, out ReadOnlySpan<byte> needleKey, out ReadOnlySpan<byte> needleVal);
                if (!TryLookupUtf8Key(cCount, cDir, cData, needleKey, out ReadOnlySpan<byte> containerVal))
                {
                    return false;
                }
                if (!SliceContains(containerVal, needleVal, depth + 1))
                {
                    return false;
                }
            }
            return true;
        }

        return SlicesEqual(cNode, nNode, depth);
    }

    private bool SliceContainsArrayItem(ReadOnlySpan<byte> containerItem, ReadOnlySpan<byte> needleItem, int depth)
    {
        JsonbTokenType cTag = (JsonbTokenType)containerItem[0];
        JsonbTokenType nTag = (JsonbTokenType)needleItem[0];
        if (cTag == JsonbTokenType.Array && nTag == JsonbTokenType.Array)
        {
            return SliceContains(containerItem, needleItem, depth);
        }
        if (cTag == JsonbTokenType.Object && nTag == JsonbTokenType.Object)
        {
            return SliceContains(containerItem, needleItem, depth);
        }
        if (cTag == JsonbTokenType.Array || cTag == JsonbTokenType.Object ||
            nTag == JsonbTokenType.Array || nTag == JsonbTokenType.Object)
        {
            return false;
        }
        return SlicesEqual(containerItem, needleItem, depth);
    }

    private static bool TryLookupUtf8Key(
        int count,
        ReadOnlySpan<byte> dir,
        ReadOnlySpan<byte> data,
        ReadOnlySpan<byte> targetUtf8,
        out ReadOnlySpan<byte> valueSlice)
    {
        valueSlice = default;
        int lo = 0;
        int hi = count - 1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            ReadObjectDirectoryEntry(dir, data, mid, out ReadOnlySpan<byte> midKey, out ReadOnlySpan<byte> midVal);
            int cmp = targetUtf8.SequenceCompareTo(midKey);
            if (cmp == 0)
            {
                valueSlice = midVal;
                return true;
            }
            if (cmp < 0)
            {
                hi = mid - 1;
            }
            else
            {
                lo = mid + 1;
            }
        }
        return false;
    }

    private static void ReadArrayDirectory(
        ReadOnlySpan<byte> arrNode,
        out int count,
        out ReadOnlySpan<byte> dir,
        out ReadOnlySpan<byte> data)
    {
        ReadOnlySpan<byte> payload = arrNode.Slice(5);
        count = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(0, 4));
        long dirBytes = (long)count * 4L;
        if (count < 0 || dirBytes > payload.Length - 4)
        {
            throw new StrataStorageException("ST4203", "Diretório de array JSONB corrompido.");
        }
        dir = payload.Slice(4, (int)dirBytes);
        data = payload.Slice(4 + (int)dirBytes);
    }

    private static void ReadObjectDirectory(
        ReadOnlySpan<byte> objNode,
        out int count,
        out ReadOnlySpan<byte> dir,
        out ReadOnlySpan<byte> data)
    {
        ReadOnlySpan<byte> payload = objNode.Slice(5);
        count = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(0, 4));
        long dirBytes = (long)count * 12L;
        if (count < 0 || dirBytes > payload.Length - 4)
        {
            throw new StrataStorageException("ST4203", "Diretório de objeto JSONB corrompido.");
        }
        dir = payload.Slice(4, (int)dirBytes);
        data = payload.Slice(4 + (int)dirBytes);
    }

    private static void ReadObjectDirectoryEntry(
        ReadOnlySpan<byte> dir,
        ReadOnlySpan<byte> data,
        int index,
        out ReadOnlySpan<byte> keyBytes,
        out ReadOnlySpan<byte> valueSlice)
    {
        int entryPos = index * 12;
        int keyOffset = BinaryPrimitives.ReadInt32LittleEndian(dir.Slice(entryPos, 4));
        int keyLen = BinaryPrimitives.ReadInt32LittleEndian(dir.Slice(entryPos + 4, 4));
        int valOffset = BinaryPrimitives.ReadInt32LittleEndian(dir.Slice(entryPos + 8, 4));

        if (keyOffset < 0 || keyLen < 0 || (long)keyOffset + keyLen > data.Length)
        {
            throw new StrataStorageException("ST4203", "Offset de chave em objeto JSONB inválido.");
        }
        keyBytes = data.Slice(keyOffset, keyLen);
        valueSlice = SliceFromOffset(data, valOffset);
    }

    private static ReadOnlySpan<byte> SliceFromOffset(ReadOnlySpan<byte> data, int offset)
    {
        if (offset < 0 || offset >= data.Length)
        {
            throw new StrataStorageException("ST4203", "Offset de valor JSONB fora dos limites.");
        }
        ReadOnlySpan<byte> tail = data.Slice(offset);
        int len = ValidateAndMeasureNodeLength(tail);
        return tail.Slice(0, len);
    }

    private static decimal ReadDecimalPayload(ReadOnlySpan<byte> bytes)
    {
        Span<int> bits = stackalloc int[4];
        for (int i = 0; i < 4; i++)
        {
            bits[i] = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(i * 4, 4));
        }
        int scale = (bits[3] >> 16) & 0xFF;
        if ((bits[3] & 0x7F00FFFF) != 0 || scale > 28)
        {
            throw new StrataStorageException("ST4203", "Representação decimal JSONB corrompida.");
        }
        return new decimal(bits);
    }

    private static bool BinaryNumbersEqual(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
    {
        JsonbTokenType lt = (JsonbTokenType)left[0];
        JsonbTokenType rt = (JsonbTokenType)right[0];
        if (lt == JsonbTokenType.Int64 && rt == JsonbTokenType.Int64)
        {
            return BinaryPrimitives.ReadInt64LittleEndian(left.Slice(1, 8)) ==
                   BinaryPrimitives.ReadInt64LittleEndian(right.Slice(1, 8));
        }
        if (lt != JsonbTokenType.Double && rt != JsonbTokenType.Double)
        {
            decimal ld = lt == JsonbTokenType.Int64
                ? BinaryPrimitives.ReadInt64LittleEndian(left.Slice(1, 8))
                : ReadDecimalPayload(left.Slice(1, 16));
            decimal rd = rt == JsonbTokenType.Int64
                ? BinaryPrimitives.ReadInt64LittleEndian(right.Slice(1, 8))
                : ReadDecimalPayload(right.Slice(1, 16));
            return ld == rd;
        }
        double lDbl = ReadAsDouble(left);
        double rDbl = ReadAsDouble(right);
        return lDbl == rDbl;
    }

    private static double ReadAsDouble(ReadOnlySpan<byte> numNode)
    {
        return (JsonbTokenType)numNode[0] switch
        {
            JsonbTokenType.Int64 => BinaryPrimitives.ReadInt64LittleEndian(numNode.Slice(1, 8)),
            JsonbTokenType.Decimal => (double)ReadDecimalPayload(numNode.Slice(1, 16)),
            JsonbTokenType.Double => BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(numNode.Slice(1, 8))),
            _ => throw new StrataStorageException("ST4203", "Nó numérico JSONB esperado.")
        };
    }

    private static bool IsNumericTag(JsonbTokenType tag)
    {
        return tag is JsonbTokenType.Int64 or JsonbTokenType.Decimal or JsonbTokenType.Double;
    }

    private static decimal NormalizeDecimal(decimal value)
    {
        Span<int> bits = stackalloc int[4];
        decimal.GetBits(value, bits);
        int flags = bits[3];
        int scale = (flags >> 16) & 0x7F;
        bool isNegative = (flags & unchecked((int)0x80000000)) != 0;
        UInt128 mantissa = ((UInt128)(uint)bits[2] << 64) | ((UInt128)(uint)bits[1] << 32) | (uint)bits[0];
        if (mantissa == 0)
        {
            return 0m;
        }
        while (scale > 0 && mantissa % 10 == 0)
        {
            mantissa /= 10;
            scale--;
        }
        int lo = unchecked((int)(uint)(mantissa & 0xFFFF_FFFF));
        int mid = unchecked((int)(uint)((mantissa >> 32) & 0xFFFF_FFFF));
        int hi = unchecked((int)(uint)((mantissa >> 64) & 0xFFFF_FFFF));
        return new decimal(lo, mid, hi, isNegative, (byte)scale);
    }

    private static bool TryExtractFromJsonElement(
        JsonElement elem,
        out decimal decimalValue,
        out double doubleValue,
        out bool isIntegral)
    {
        decimalValue = 0m;
        doubleValue = 0d;
        isIntegral = false;

        if (elem.TryGetInt64(out long longVal))
        {
            decimalValue = longVal;
            doubleValue = longVal;
            isIntegral = true;
            return true;
        }
        if (elem.TryGetDecimal(out decimal decVal))
        {
            decimalValue = NormalizeDecimal(decVal);
            doubleValue = (double)decimalValue;
            isIntegral = decimalValue == decimal.Truncate(decimalValue);
            return true;
        }
        if (elem.TryGetDouble(out double dblVal) && double.IsFinite(dblVal))
        {
            doubleValue = dblVal == 0.0 ? 0.0 : dblVal;
            isIntegral = double.IsInteger(doubleValue);
            return true;
        }
        return false;
    }

    private static bool CanUseExactDecimal(JsonNode? node)
    {
        if (node is not JsonValue val)
        {
            return false;
        }
        if (val.TryGetValue(out JsonElement elem))
        {
            return elem.TryGetInt64(out _) || elem.TryGetDecimal(out _);
        }
        return val.TryGetValue(out long _) ||
               val.TryGetValue(out int _) ||
               val.TryGetValue(out decimal _);
    }

    private static JsonDocument SerializeValueToDocument(JsonNode node)
    {
        using MemoryStream ms = new();
        using (Utf8JsonWriter writer = new(ms))
        {
            node.WriteTo(writer);
        }
        return JsonDocument.Parse(ms.GetBuffer().AsMemory(0, (int)ms.Length));
    }

    private void EnsureDepth(int depth)
    {
        if (depth > _maxDepth)
        {
            throw new StrataStorageException("ST4202", $"Profundidade máxima JSONB ({_maxDepth}) excedida.");
        }
    }
}
