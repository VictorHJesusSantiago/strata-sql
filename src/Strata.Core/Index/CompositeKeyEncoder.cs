using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;
using Strata.Core.Engine;

namespace Strata.Core.Index;

/// <summary>
/// Codificador binário que preserva ordem lexicográfica (order-preserving key encoding)
/// para chaves compostas multi-coluna em índices B+.
/// </summary>
public static class CompositeKeyEncoder
{
    private const byte NullTag = 0x00;
    private const byte ValueTag = 0x01;

    public static byte[] Encode(IReadOnlyList<DbValue> components)
    {
        ArgumentNullException.ThrowIfNull(components);
        List<byte> buffer = new(components.Count * 10);

        foreach (DbValue val in components)
        {
            if (val.IsNull)
            {
                buffer.Add(NullTag);
                continue;
            }

            buffer.Add(ValueTag);
            switch (val.Type)
            {
                case Catalog.ColumnType.Int:
                    AppendOrderPreservingInt64(buffer, val.IntValue);
                    break;
                case Catalog.ColumnType.Bool:
                    buffer.Add((byte)(val.BoolValue ? 1 : 0));
                    break;
                case Catalog.ColumnType.Text:
                    AppendEscapedUtf8(buffer, val.TextValue ?? string.Empty);
                    break;
                case Catalog.ColumnType.Real:
                    AppendOrderPreservingDouble(buffer, val.RealValue);
                    break;
            }
        }

        return buffer.ToArray();
    }

    public static int CompareEncoded(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
    {
        return left.SequenceCompareTo(right);
    }

    private static void AppendOrderPreservingInt64(List<byte> buffer, long value)
    {
        ulong flipped = unchecked((ulong)value ^ 0x8000_0000_0000_0000UL);
        Span<byte> tmp = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(tmp, flipped);
        for (int i = 0; i < 8; i++)
        {
            buffer.Add(tmp[i]);
        }
    }

    private static void AppendOrderPreservingDouble(List<byte> buffer, double value)
    {
        long bits = BitConverter.DoubleToInt64Bits(value);
        ulong encoded = bits >= 0
            ? unchecked((ulong)bits ^ 0x8000_0000_0000_0000UL)
            : unchecked((ulong)~bits);
        Span<byte> tmp = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(tmp, encoded);
        for (int i = 0; i < 8; i++)
        {
            buffer.Add(tmp[i]);
        }
    }

    private static void AppendEscapedUtf8(List<byte> buffer, string text)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(text);
        foreach (byte b in utf8)
        {
            if (b == 0x00)
            {
                buffer.Add(0x00);
                buffer.Add(0xFF);
            }
            else
            {
                buffer.Add(b);
            }
        }
        buffer.Add(0x00);
        buffer.Add(0x00);
    }

    public static (byte[] LowerBound, byte[] UpperBound) EncodePrefixBounds(IReadOnlyList<DbValue> prefixComponents)
    {
        byte[] lower = Encode(prefixComponents);
        byte[] upper = new byte[lower.Length + 1];
        lower.CopyTo(upper, 0);
        upper[^1] = 0xFF;
        return (lower, upper);
    }

    public static int CompareComponentsDirectly(IReadOnlyList<DbValue> left, IReadOnlyList<DbValue> right)
    {
        byte[] leftBytes = Encode(left);
        byte[] rightBytes = Encode(right);
        return CompareEncoded(leftBytes, rightBytes);
    }

    public static string ToHexPreview(ReadOnlySpan<byte> encodedKey)
    {
        return Convert.ToHexString(encodedKey);
    }
}
