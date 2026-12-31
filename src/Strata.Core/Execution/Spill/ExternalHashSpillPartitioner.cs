using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Strata.Core.Execution.Spill
{
    public sealed record SpillPartitionInfo(
        int PartitionIndex,
        long RecordCount,
        long TotalBytes,
        long InMemoryBytes,
        long OnDiskBytes,
        bool IsSpilled,
        string? FilePath);

    public sealed class ExternalHashSpillPartitioner : IDisposable
    {
        private const int FrameHeaderBytes = 8;
        private const ulong FnvOffsetBasis = 14695981039346656037UL;
        private const ulong FnvPrime = 1099511628211UL;

        private sealed class PartitionBucket
        {
            public int Index { get; }
            public MemoryStream Buffer { get; } = new MemoryStream();
            public SpillFileHandle? FileHandle { get; set; }
            public long RecordCount { get; set; }
            public long OnDiskBytes { get; set; }

            public PartitionBucket(int index)
            {
                Index = index;
            }

            public long InMemoryBytes => Buffer.Length;
            public long TotalBytes => InMemoryBytes + OnDiskBytes;
            public bool IsSpilled => FileHandle != null;
        }

        private readonly SpillTempDirectoryPool _directoryPool;
        private readonly PartitionBucket[] _partitions;
        private readonly long _bufferLimitPerPartitionBytes;
        private readonly ulong _seed;
        private readonly string _operatorTag;
        private bool _disposed;

        public ExternalHashSpillPartitioner(
            SpillTempDirectoryPool directoryPool,
            int partitionCount,
            long bufferLimitPerPartitionBytes = 64 * 1024,
            ulong seed = 0,
            string operatorTag = "hash_spill")
        {
            ArgumentNullException.ThrowIfNull(directoryPool);
            if (partitionCount < 2)
            {
                throw new ArgumentOutOfRangeException(nameof(partitionCount), "Partition count must be at least 2.");
            }
            if (bufferLimitPerPartitionBytes <= FrameHeaderBytes)
            {
                throw new ArgumentOutOfRangeException(nameof(bufferLimitPerPartitionBytes), "Buffer limit must exceed frame header size.");
            }

            _directoryPool = directoryPool;
            _bufferLimitPerPartitionBytes = bufferLimitPerPartitionBytes;
            _seed = seed;
            _operatorTag = string.IsNullOrWhiteSpace(operatorTag) ? "hash_spill" : operatorTag;
            _partitions = new PartitionBucket[partitionCount];
            for (int i = 0; i < partitionCount; i++)
            {
                _partitions[i] = new PartitionBucket(i);
            }
        }

        public int PartitionCount => _partitions.Length;

        public int AddRecord(ReadOnlySpan<byte> key, ReadOnlySpan<byte> payload)
        {
            ThrowIfDisposed();
            int partitionIndex = ComputePartitionIndex(key);
            PartitionBucket bucket = _partitions[partitionIndex];

            long frameLength = (long)FrameHeaderBytes + key.Length + payload.Length;
            if (frameLength > _bufferLimitPerPartitionBytes)
            {
                FlushBucket(bucket);
                WriteFrameToDisk(bucket, key, payload);
                bucket.RecordCount++;
                return partitionIndex;
            }

            if (bucket.InMemoryBytes + frameLength > _bufferLimitPerPartitionBytes)
            {
                FlushBucket(bucket);
            }

            WriteFrameToStream(bucket.Buffer, key, payload);
            bucket.RecordCount++;
            return partitionIndex;
        }

        public int ComputePartitionIndex(ReadOnlySpan<byte> key)
        {
            ulong hash = FnvOffsetBasis ^ _seed;
            for (int i = 0; i < key.Length; i++)
            {
                hash ^= key[i];
                hash *= FnvPrime;
            }

            // Final avalanche mix for better spread across partitions.
            hash ^= hash >> 33;
            hash *= 0xff51afd7ed558ccdUL;
            hash ^= hash >> 33;
            hash *= 0xc4ceb9fe1a85ec53UL;
            hash ^= hash >> 33;

            return (int)(hash % (ulong)_partitions.Length);
        }

        public long SpillLargestPartition()
        {
            ThrowIfDisposed();
            PartitionBucket? largest = null;
            foreach (PartitionBucket bucket in _partitions)
            {
                if (bucket.InMemoryBytes == 0)
                {
                    continue;
                }

                if (largest == null || bucket.InMemoryBytes > largest.InMemoryBytes)
                {
                    largest = bucket;
                }
            }

            if (largest == null)
            {
                return 0;
            }

            long freed = largest.InMemoryBytes;
            FlushBucket(largest);
            return freed;
        }

        public void FlushAll()
        {
            ThrowIfDisposed();
            foreach (PartitionBucket bucket in _partitions)
            {
                FlushBucket(bucket);
            }
        }

        public IReadOnlyList<(byte[] Key, byte[] Payload)> ReadPartitionRecords(int partitionIndex)
        {
            ThrowIfDisposed();
            if (partitionIndex < 0 || partitionIndex >= _partitions.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(partitionIndex));
            }

            PartitionBucket bucket = _partitions[partitionIndex];
            var results = new List<(byte[] Key, byte[] Payload)>((int)Math.Min(bucket.RecordCount, int.MaxValue));

            if (bucket.FileHandle != null && File.Exists(bucket.FileHandle.FilePath))
            {
                using var fs = new FileStream(bucket.FileHandle.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                ReadAllFrames(fs, results);
            }

            if (bucket.Buffer.Length > 0)
            {
                bucket.Buffer.Position = 0;
                ReadAllFrames(bucket.Buffer, results);
                bucket.Buffer.Position = bucket.Buffer.Length;
            }

            return results;
        }

        public IReadOnlyList<SpillPartitionInfo> GetPartitionInfos()
        {
            ThrowIfDisposed();
            return _partitions
                .Select(b => new SpillPartitionInfo(
                    b.Index,
                    b.RecordCount,
                    b.TotalBytes,
                    b.InMemoryBytes,
                    b.OnDiskBytes,
                    b.IsSpilled,
                    b.FileHandle?.FilePath))
                .ToList();
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            foreach (PartitionBucket bucket in _partitions)
            {
                bucket.Buffer.Dispose();
                if (bucket.FileHandle != null)
                {
                    _directoryPool.ReleaseFile(bucket.FileHandle, deleteFile: true);
                    bucket.FileHandle = null;
                }
            }
        }

        private void FlushBucket(PartitionBucket bucket)
        {
            if (bucket.Buffer.Length == 0)
            {
                return;
            }

            EnsureFileHandle(bucket);
            long bytesToWrite = bucket.Buffer.Length;
            using (var fs = new FileStream(bucket.FileHandle!.FilePath, FileMode.Append, FileAccess.Write, FileShare.None))
            {
                bucket.Buffer.Position = 0;
                bucket.Buffer.CopyTo(fs);
                fs.Flush();
            }

            bucket.Buffer.SetLength(0);
            bucket.OnDiskBytes += bytesToWrite;
            _directoryPool.RecordBytesWritten(bucket.FileHandle, bytesToWrite);
        }

        private void WriteFrameToDisk(PartitionBucket bucket, ReadOnlySpan<byte> key, ReadOnlySpan<byte> payload)
        {
            EnsureFileHandle(bucket);
            long bytesToWrite = (long)FrameHeaderBytes + key.Length + payload.Length;
            using (var fs = new FileStream(bucket.FileHandle!.FilePath, FileMode.Append, FileAccess.Write, FileShare.None))
            {
                WriteFrameToStream(fs, key, payload);
                fs.Flush();
            }

            bucket.OnDiskBytes += bytesToWrite;
            _directoryPool.RecordBytesWritten(bucket.FileHandle, bytesToWrite);
        }

        private void EnsureFileHandle(PartitionBucket bucket)
        {
            if (bucket.FileHandle == null)
            {
                bucket.FileHandle = _directoryPool.AllocateSpillFile($"{_operatorTag}_p{bucket.Index}", ".hpart");
            }
        }

        private static void WriteFrameToStream(Stream stream, ReadOnlySpan<byte> key, ReadOnlySpan<byte> payload)
        {
            Span<byte> header = stackalloc byte[FrameHeaderBytes];
            BinaryPrimitives.WriteInt32LittleEndian(header.Slice(0, 4), key.Length);
            BinaryPrimitives.WriteInt32LittleEndian(header.Slice(4, 4), payload.Length);
            stream.Write(header);
            if (key.Length > 0)
            {
                stream.Write(key);
            }
            if (payload.Length > 0)
            {
                stream.Write(payload);
            }
        }

        private static void ReadAllFrames(Stream stream, List<(byte[] Key, byte[] Payload)> target)
        {
            byte[] header = new byte[FrameHeaderBytes];
            while (true)
            {
                int firstRead = stream.Read(header, 0, FrameHeaderBytes);
                if (firstRead == 0)
                {
                    break;
                }

                if (firstRead < FrameHeaderBytes)
                {
                    ReadExact(stream, header, firstRead, FrameHeaderBytes - firstRead);
                }

                int keyLen = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(0, 4));
                int payloadLen = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4, 4));
                if (keyLen < 0 || payloadLen < 0)
                {
                    throw new InvalidDataException("Corrupted spill partition frame header.");
                }

                byte[] key = keyLen == 0 ? Array.Empty<byte>() : new byte[keyLen];
                byte[] payload = payloadLen == 0 ? Array.Empty<byte>() : new byte[payloadLen];
                if (keyLen > 0)
                {
                    ReadExact(stream, key, 0, keyLen);
                }
                if (payloadLen > 0)
                {
                    ReadExact(stream, payload, 0, payloadLen);
                }

                target.Add((key, payload));
            }
        }

        private static void ReadExact(Stream stream, byte[] buffer, int offset, int count)
        {
            int totalRead = 0;
            while (totalRead < count)
            {
                int read = stream.Read(buffer, offset + totalRead, count - totalRead);
                if (read == 0)
                {
                    throw new InvalidDataException("Unexpected end of spill partition file.");
                }

                totalRead += read;
            }
        }

        private void ThrowIfDisposed()
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(ExternalHashSpillPartitioner));
            }
        }
    }
}
