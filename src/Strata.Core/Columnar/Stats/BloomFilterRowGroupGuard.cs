using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Numerics;
using System.Text;

namespace Strata.Core.Columnar.Stats
{
    public sealed class BloomFilterRowGroupGuard
    {
        private const uint MagicHeader = 0x53424C4D; // "SBLM"
        private const ushort FormatVersion = 1;
        private readonly Dictionary<(int RowGroupId, string Column), BloomEntry> _filters = new();

        public int FilterCount => _filters.Count;

        public void CreateFilter(int rowGroupId, string columnName, int expectedItems, double falsePositiveRate = 0.01)
        {
            if (rowGroupId < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(rowGroupId), "Row group ID must be non-negative.");
            }
            string normalized = NormalizeAndValidate(columnName);
            if (expectedItems <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(expectedItems), "Expected items must be greater than zero.");
            }
            if (double.IsNaN(falsePositiveRate) || falsePositiveRate <= 0.0 || falsePositiveRate >= 1.0)
            {
                throw new ArgumentOutOfRangeException(nameof(falsePositiveRate), "False positive rate must be strictly between 0 and 1.");
            }

            double ln2 = Math.Log(2.0);
            double optimalBits = -expectedItems * Math.Log(falsePositiveRate) / (ln2 * ln2);
            int bitCount = Math.Max(64, (int)Math.Ceiling(optimalBits / 64.0) * 64);
            int hashCount = Math.Clamp((int)Math.Round(((double)bitCount / expectedItems) * ln2), 1, 16);

            _filters[(rowGroupId, normalized)] = new BloomEntry(new ulong[bitCount / 64], bitCount, hashCount, 0);
        }

        public bool HasFilter(int rowGroupId, string columnName)
        {
            return _filters.ContainsKey((rowGroupId, NormalizeAndValidate(columnName)));
        }

        public void Add(int rowGroupId, string columnName, string value)
        {
            ArgumentNullException.ThrowIfNull(value);
            byte[] bytes = Encoding.UTF8.GetBytes(value);
            AddBytes(rowGroupId, columnName, bytes);
        }

        public void AddBytes(int rowGroupId, string columnName, ReadOnlySpan<byte> key)
        {
            BloomEntry entry = GetRequiredEntry(rowGroupId, columnName);
            (ulong h1, ulong h2) = ComputeHashes(key);

            for (int i = 0; i < entry.HashCount; i++)
            {
                int bitIndex = ComputeBitIndex(h1, h2, i, entry.BitCount);
                entry.Words[bitIndex >> 6] |= 1UL << (bitIndex & 63);
            }
            entry.InsertedItems++;
        }

        public bool MightContain(int rowGroupId, string columnName, string value)
        {
            ArgumentNullException.ThrowIfNull(value);
            if (!TryGetEntry(rowGroupId, columnName, out BloomEntry? entry) || entry is null)
            {
                return true;
            }
            return MightContainBytesInternal(entry, Encoding.UTF8.GetBytes(value));
        }

        public bool MightContainBytes(int rowGroupId, string columnName, ReadOnlySpan<byte> key)
        {
            if (!TryGetEntry(rowGroupId, columnName, out BloomEntry? entry) || entry is null)
            {
                return true;
            }
            return MightContainBytesInternal(entry, key);
        }

        public bool CanPruneEquals(int rowGroupId, string columnName, string value)
        {
            return !MightContain(rowGroupId, columnName, value);
        }

        public bool CanPruneIn(int rowGroupId, string columnName, IEnumerable<string> values)
        {
            ArgumentNullException.ThrowIfNull(values);
            if (!TryGetEntry(rowGroupId, columnName, out BloomEntry? entry) || entry is null)
            {
                return false;
            }

            bool sawAny = false;
            foreach (string value in values)
            {
                ArgumentNullException.ThrowIfNull(value);
                sawAny = true;
                if (MightContainBytesInternal(entry, Encoding.UTF8.GetBytes(value)))
                {
                    return false;
                }
            }
            return sawAny;
        }

        public double GetFillRatio(int rowGroupId, string columnName)
        {
            BloomEntry entry = GetRequiredEntry(rowGroupId, columnName);
            int setBits = 0;
            foreach (ulong word in entry.Words)
            {
                setBits += BitOperations.PopCount(word);
            }
            return (double)setBits / entry.BitCount;
        }

        public double EstimateFalsePositiveRate(int rowGroupId, string columnName)
        {
            BloomEntry entry = GetRequiredEntry(rowGroupId, columnName);
            double fillRatio = GetFillRatio(rowGroupId, columnName);
            return Math.Pow(fillRatio, entry.HashCount);
        }

        public void UnionFilters(int targetRowGroupId, string columnName, int leftRowGroupId, int rightRowGroupId)
        {
            if (targetRowGroupId < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(targetRowGroupId), "Target row group ID must be non-negative.");
            }
            string normalized = NormalizeAndValidate(columnName);
            BloomEntry left = GetRequiredEntry(leftRowGroupId, normalized);
            BloomEntry right = GetRequiredEntry(rightRowGroupId, normalized);

            if (left.BitCount != right.BitCount || left.HashCount != right.HashCount)
            {
                throw new InvalidOperationException("Cannot union Bloom filters with mismatched dimensions or hash counts.");
            }

            ulong[] merged = new ulong[left.Words.Length];
            for (int i = 0; i < merged.Length; i++)
            {
                merged[i] = left.Words[i] | right.Words[i];
            }

            _filters[(targetRowGroupId, normalized)] = new BloomEntry(
                merged,
                left.BitCount,
                left.HashCount,
                left.InsertedItems + right.InsertedItems);
        }

        public byte[] SerializeFilter(int rowGroupId, string columnName)
        {
            BloomEntry entry = GetRequiredEntry(rowGroupId, columnName);
            int headerSize = 22;
            byte[] buffer = new byte[headerSize + entry.Words.Length * 8];
            Span<byte> span = buffer;

            BinaryPrimitives.WriteUInt32LittleEndian(span[..4], MagicHeader);
            BinaryPrimitives.WriteUInt16LittleEndian(span[4..6], FormatVersion);
            BinaryPrimitives.WriteInt32LittleEndian(span[6..10], entry.BitCount);
            BinaryPrimitives.WriteInt32LittleEndian(span[10..14], entry.HashCount);
            BinaryPrimitives.WriteInt64LittleEndian(span[14..22], entry.InsertedItems);

            int offset = headerSize;
            foreach (ulong word in entry.Words)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(offset, 8), word);
                offset += 8;
            }
            return buffer;
        }

        public void DeserializeFilter(int rowGroupId, string columnName, ReadOnlySpan<byte> payload)
        {
            if (rowGroupId < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(rowGroupId), "Row group ID must be non-negative.");
            }
            string normalized = NormalizeAndValidate(columnName);
            if (payload.Length < 22)
            {
                throw new ArgumentException("Serialized Bloom filter payload is truncated.", nameof(payload));
            }
            if (BinaryPrimitives.ReadUInt32LittleEndian(payload[..4]) != MagicHeader)
            {
                throw new FormatException("Invalid Bloom filter magic header.");
            }
            if (BinaryPrimitives.ReadUInt16LittleEndian(payload[4..6]) != FormatVersion)
            {
                throw new FormatException("Unsupported Bloom filter format version.");
            }

            int bitCount = BinaryPrimitives.ReadInt32LittleEndian(payload[6..10]);
            int hashCount = BinaryPrimitives.ReadInt32LittleEndian(payload[10..14]);
            long inserted = BinaryPrimitives.ReadInt64LittleEndian(payload[14..22]);
            if (bitCount <= 0 || bitCount % 64 != 0 || hashCount < 1 || hashCount > 16 || inserted < 0)
            {
                throw new FormatException("Invalid Bloom filter metadata.");
            }

            int wordCount = bitCount / 64;
            if (payload.Length != 22 + wordCount * 8)
            {
                throw new FormatException("Bloom filter payload length does not match declared bit count.");
            }

            ulong[] words = new ulong[wordCount];
            int offset = 22;
            for (int i = 0; i < wordCount; i++)
            {
                words[i] = BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(offset, 8));
                offset += 8;
            }

            _filters[(rowGroupId, normalized)] = new BloomEntry(words, bitCount, hashCount, inserted);
        }

        private static bool MightContainBytesInternal(BloomEntry entry, ReadOnlySpan<byte> key)
        {
            (ulong h1, ulong h2) = ComputeHashes(key);
            for (int i = 0; i < entry.HashCount; i++)
            {
                int bitIndex = ComputeBitIndex(h1, h2, i, entry.BitCount);
                if ((entry.Words[bitIndex >> 6] & (1UL << (bitIndex & 63))) == 0)
                {
                    return false;
                }
            }
            return true;
        }

        private static int ComputeBitIndex(ulong h1, ulong h2, int index, int bitCount)
        {
            ulong combined = unchecked(h1 + (ulong)index * h2 + (ulong)(index * index));
            return (int)(combined % (ulong)bitCount);
        }

        private static (ulong H1, ulong H2) ComputeHashes(ReadOnlySpan<byte> key)
        {
            const ulong fnvOffset = 14695981039346656037UL;
            const ulong fnvPrime = 1099511628211UL;

            ulong h1 = fnvOffset;
            ulong h2 = fnvOffset ^ 0x9E3779B97F4A7C15UL;
            for (int i = 0; i < key.Length; i++)
            {
                h1 ^= key[i];
                h1 *= fnvPrime;
                h2 ^= key[key.Length - 1 - i];
                h2 *= 0xBF58476D1CE4E5B9UL;
            }

            h1 = Avalanche(h1);
            h2 = Avalanche(h2) | 1UL;
            return (h1, h2);
        }

        private static ulong Avalanche(ulong x)
        {
            x ^= x >> 30;
            x *= 0xBF58476D1CE4E5B9UL;
            x ^= x >> 27;
            x *= 0x94D049BB133111EBUL;
            x ^= x >> 31;
            return x;
        }

        private bool TryGetEntry(int rowGroupId, string columnName, out BloomEntry? entry)
        {
            return _filters.TryGetValue((rowGroupId, NormalizeAndValidate(columnName)), out entry);
        }

        private BloomEntry GetRequiredEntry(int rowGroupId, string columnName)
        {
            if (!TryGetEntry(rowGroupId, columnName, out BloomEntry? entry) || entry is null)
            {
                throw new KeyNotFoundException($"No Bloom filter exists for column '{columnName}' in row group {rowGroupId}.");
            }
            return entry;
        }

        private static string NormalizeAndValidate(string columnName)
        {
            if (string.IsNullOrWhiteSpace(columnName))
            {
                throw new ArgumentException("Column name cannot be null or whitespace.", nameof(columnName));
            }
            return columnName.Trim().ToLowerInvariant();
        }

        private sealed class BloomEntry
        {
            public BloomEntry(ulong[] words, int bitCount, int hashCount, long insertedItems)
            {
                Words = words;
                BitCount = bitCount;
                HashCount = hashCount;
                InsertedItems = insertedItems;
            }

            public ulong[] Words { get; }
            public int BitCount { get; }
            public int HashCount { get; }
            public long InsertedItems { get; set; }
        }
    }
}
