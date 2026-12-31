using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;

namespace Strata.Core.Index.Hash
{
    public sealed class BucketEntry
    {
        public ulong HashCode { get; }
        public byte[] Key { get; }
        public byte[] Value { get; }

        public BucketEntry(ulong hashCode, byte[] key, byte[] value)
        {
            if (key is null)
            {
                throw new ArgumentNullException(nameof(key));
            }
            if (value is null)
            {
                throw new ArgumentNullException(nameof(value));
            }
            if (key.Length > ushort.MaxValue)
            {
                throw new ArgumentOutOfRangeException(nameof(key), "Key length exceeds maximum encodable size of 65535 bytes.");
            }
            if (value.Length > ushort.MaxValue)
            {
                throw new ArgumentOutOfRangeException(nameof(value), "Value length exceeds maximum encodable size of 65535 bytes.");
            }

            HashCode = hashCode;
            Key = (byte[])key.Clone();
            Value = (byte[])value.Clone();
        }
    }

    public sealed class BucketPageData
    {
        public int BucketId { get; }
        public int LocalDepth { get; }
        public long OverflowPageId { get; }
        public byte Flags { get; }
        public IReadOnlyList<BucketEntry> Entries { get; }

        public BucketPageData(int bucketId, int localDepth, long overflowPageId, byte flags, IReadOnlyList<BucketEntry> entries)
        {
            if (bucketId < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(bucketId), "Bucket ID must be non-negative.");
            }
            if (localDepth < 0 || localDepth > 64)
            {
                throw new ArgumentOutOfRangeException(nameof(localDepth), "Local depth must be between 0 and 64.");
            }
            if (overflowPageId < -1)
            {
                throw new ArgumentOutOfRangeException(nameof(overflowPageId), "Overflow page ID must be -1 or non-negative.");
            }
            if (entries is null)
            {
                throw new ArgumentNullException(nameof(entries));
            }

            BucketId = bucketId;
            LocalDepth = localDepth;
            OverflowPageId = overflowPageId;
            Flags = flags;

            var copy = new List<BucketEntry>(entries.Count);
            for (int i = 0; i < entries.Count; i++)
            {
                var entry = entries[i] ?? throw new ArgumentException($"Entry at index {i} cannot be null.", nameof(entries));
                copy.Add(entry);
            }
            Entries = copy;
        }
    }

    public static class HashBucketPageCodec
    {
        public const uint MagicNumber = 0x53484250u;
        public const byte FormatVersion = 1;
        public const int HeaderSize = 32;
        public const int EntryFixedHeaderSize = 12;

        public const byte FlagOverflowPage = 0x01;
        public const byte FlagSplitPending = 0x02;
        public const byte FlagTombstonesPresent = 0x04;

        public static int EstimateEncodedSize(BucketPageData page)
        {
            if (page is null)
            {
                throw new ArgumentNullException(nameof(page));
            }

            int total = HeaderSize;
            for (int i = 0; i < page.Entries.Count; i++)
            {
                var entry = page.Entries[i];
                checked
                {
                    total += sizeof(int);
                    total += EntryFixedHeaderSize + entry.Key.Length + entry.Value.Length;
                }
            }
            return total;
        }

        public static byte[] Encode(BucketPageData page)
        {
            int size = EstimateEncodedSize(page);
            var buffer = new byte[size];
            int written = EncodeInto(page, buffer.AsSpan());
            if (written != size)
            {
                throw new InvalidOperationException($"Encoded byte count mismatch: expected {size}, wrote {written}.");
            }
            return buffer;
        }

        public static int EncodeInto(BucketPageData page, Span<byte> destination)
        {
            if (page is null)
            {
                throw new ArgumentNullException(nameof(page));
            }

            int required = EstimateEncodedSize(page);
            if (destination.Length < required)
            {
                throw new ArgumentException($"Destination buffer is too small. Required {required} bytes, got {destination.Length}.", nameof(destination));
            }

            int entryCount = page.Entries.Count;
            int slotTableOffset = HeaderSize;
            int payloadOffset = slotTableOffset + (entryCount * sizeof(int));

            BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(0, 4), MagicNumber);
            destination[4] = FormatVersion;
            destination[5] = page.Flags;
            BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(6, 2), (ushort)page.LocalDepth);
            BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(8, 4), page.BucketId);
            BinaryPrimitives.WriteInt64LittleEndian(destination.Slice(12, 8), page.OverflowPageId);
            BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(20, 4), entryCount);
            BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(24, 4), required);
            BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(28, 4), 0u);

            int cursor = payloadOffset;
            for (int i = 0; i < entryCount; i++)
            {
                var entry = page.Entries[i];
                BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(slotTableOffset + (i * sizeof(int)), 4), cursor);

                BinaryPrimitives.WriteUInt64LittleEndian(destination.Slice(cursor, 8), entry.HashCode);
                cursor += 8;
                BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(cursor, 2), (ushort)entry.Key.Length);
                cursor += 2;
                BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(cursor, 2), (ushort)entry.Value.Length);
                cursor += 2;

                entry.Key.AsSpan().CopyTo(destination.Slice(cursor, entry.Key.Length));
                cursor += entry.Key.Length;
                entry.Value.AsSpan().CopyTo(destination.Slice(cursor, entry.Value.Length));
                cursor += entry.Value.Length;
            }

            uint checksum = ComputeChecksum(destination.Slice(0, required));
            BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(28, 4), checksum);
            return required;
        }

        public static BucketPageData Decode(ReadOnlySpan<byte> buffer)
        {
            if (!TryDecode(buffer, out var page, out var error) || page is null)
            {
                throw new InvalidDataException(error ?? "Failed to decode hash bucket page.");
            }
            return page;
        }

        public static bool TryDecode(ReadOnlySpan<byte> buffer, out BucketPageData? page, out string? error)
        {
            page = null;
            error = null;

            if (buffer.Length < HeaderSize)
            {
                error = $"Buffer too short for bucket page header: {buffer.Length} < {HeaderSize}.";
                return false;
            }

            uint magic = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(0, 4));
            if (magic != MagicNumber)
            {
                error = $"Invalid magic number: 0x{magic:X8} (expected 0x{MagicNumber:X8}).";
                return false;
            }

            byte version = buffer[4];
            if (version != FormatVersion)
            {
                error = $"Unsupported format version: {version} (expected {FormatVersion}).";
                return false;
            }

            byte flags = buffer[5];
            int localDepth = BinaryPrimitives.ReadUInt16LittleEndian(buffer.Slice(6, 2));
            int bucketId = BinaryPrimitives.ReadInt32LittleEndian(buffer.Slice(8, 4));
            long overflowPageId = BinaryPrimitives.ReadInt64LittleEndian(buffer.Slice(12, 8));
            int entryCount = BinaryPrimitives.ReadInt32LittleEndian(buffer.Slice(20, 4));
            int usedBytes = BinaryPrimitives.ReadInt32LittleEndian(buffer.Slice(24, 4));

            if (usedBytes < HeaderSize || usedBytes > buffer.Length)
            {
                error = $"Invalid used byte length: {usedBytes} (buffer length {buffer.Length}).";
                return false;
            }
            if (bucketId < 0 || localDepth > 64 || overflowPageId < -1 || entryCount < 0)
            {
                error = "Bucket page header contains out-of-range metadata values.";
                return false;
            }

            if (!ValidateChecksum(buffer.Slice(0, usedBytes)))
            {
                error = "Bucket page checksum verification failed.";
                return false;
            }

            long slotTableEnd = HeaderSize + ((long)entryCount * sizeof(int));
            if (slotTableEnd > usedBytes)
            {
                error = $"Slot table exceeds page bounds: {slotTableEnd} > {usedBytes}.";
                return false;
            }

            var entries = new List<BucketEntry>(entryCount);
            for (int i = 0; i < entryCount; i++)
            {
                int offset = BinaryPrimitives.ReadInt32LittleEndian(buffer.Slice(HeaderSize + (i * sizeof(int)), 4));
                if (offset < slotTableEnd || offset + EntryFixedHeaderSize > usedBytes)
                {
                    error = $"Slot {i} offset {offset} is out of bounds.";
                    return false;
                }

                ulong hash = BinaryPrimitives.ReadUInt64LittleEndian(buffer.Slice(offset, 8));
                int keyLen = BinaryPrimitives.ReadUInt16LittleEndian(buffer.Slice(offset + 8, 2));
                int valLen = BinaryPrimitives.ReadUInt16LittleEndian(buffer.Slice(offset + 10, 2));

                int entryEnd = offset + EntryFixedHeaderSize + keyLen + valLen;
                if (entryEnd > usedBytes)
                {
                    error = $"Entry {i} payload exceeds page bounds: {entryEnd} > {usedBytes}.";
                    return false;
                }

                byte[] key = buffer.Slice(offset + EntryFixedHeaderSize, keyLen).ToArray();
                byte[] value = buffer.Slice(offset + EntryFixedHeaderSize + keyLen, valLen).ToArray();
                entries.Add(new BucketEntry(hash, key, value));
            }

            page = new BucketPageData(bucketId, localDepth, overflowPageId, flags, entries);
            return true;
        }

        public static bool ValidateChecksum(ReadOnlySpan<byte> pageSlice)
        {
            if (pageSlice.Length < HeaderSize)
            {
                return false;
            }

            uint stored = BinaryPrimitives.ReadUInt32LittleEndian(pageSlice.Slice(28, 4));
            uint computed = ComputeChecksum(pageSlice);
            return stored == computed;
        }

        public static uint ComputeChecksum(ReadOnlySpan<byte> data)
        {
            const uint fnvOffset = 2166136261u;
            const uint fnvPrime = 16777619u;
            uint hash = fnvOffset;

            for (int i = 0; i < data.Length; i++)
            {
                byte value = (i >= 28 && i < 32) ? (byte)0 : data[i];
                hash ^= value;
                hash *= fnvPrime;
            }
            return hash;
        }
    }
}
