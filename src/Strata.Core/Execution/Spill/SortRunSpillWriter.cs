using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Strata.Core.Execution.Spill
{
    public sealed record SortRunInfo(
        int RunIndex,
        long RecordCount,
        long ByteCount,
        string FilePath,
        uint Checksum);

    public sealed class SortRunSpillWriter : IDisposable
    {
        private const int FrameHeaderBytes = 8;
        private const int RunFooterBytes = 12;

        private sealed class LexicographicByteComparer : IComparer<byte[]>
        {
            public static readonly LexicographicByteComparer Instance = new LexicographicByteComparer();

            public int Compare(byte[]? x, byte[]? y)
            {
                if (ReferenceEquals(x, y))
                {
                    return 0;
                }
                if (x == null)
                {
                    return -1;
                }
                if (y == null)
                {
                    return 1;
                }

                return x.AsSpan().SequenceCompareTo(y.AsSpan());
            }
        }

        private sealed class SpilledRun
        {
            public int RunIndex { get; }
            public long RecordCount { get; }
            public long ByteCount { get; }
            public uint Checksum { get; }
            public SpillFileHandle Handle { get; }

            public SpilledRun(int runIndex, long recordCount, long byteCount, uint checksum, SpillFileHandle handle)
            {
                RunIndex = runIndex;
                RecordCount = recordCount;
                ByteCount = byteCount;
                Checksum = checksum;
                Handle = handle;
            }
        }

        private readonly struct MergePriorityKey : IComparable<MergePriorityKey>
        {
            private readonly IComparer<byte[]> _comparer;
            public byte[] Key { get; }
            public int RunOrder { get; }
            public long Sequence { get; }

            public MergePriorityKey(IComparer<byte[]> comparer, byte[] key, int runOrder, long sequence)
            {
                _comparer = comparer;
                Key = key;
                RunOrder = runOrder;
                Sequence = sequence;
            }

            public int CompareTo(MergePriorityKey other)
            {
                int cmp = _comparer.Compare(Key, other.Key);
                if (cmp != 0)
                {
                    return cmp;
                }

                cmp = RunOrder.CompareTo(other.RunOrder);
                return cmp != 0 ? cmp : Sequence.CompareTo(other.Sequence);
            }
        }

        private sealed class RunReader : IDisposable
        {
            private readonly FileStream _stream;
            private readonly long _expectedRecords;
            private readonly uint _expectedChecksum;
            private long _readRecords;
            private uint _runningChecksum = 2166136261U;
            private readonly byte[] _header = new byte[FrameHeaderBytes];

            public RunReader(SpilledRun run)
            {
                _expectedRecords = run.RecordCount;
                _expectedChecksum = run.Checksum;
                _stream = new FileStream(run.Handle.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            }

            public bool TryReadNext(out byte[] key, out byte[] payload)
            {
                if (_readRecords >= _expectedRecords)
                {
                    VerifyFooter();
                    key = Array.Empty<byte>();
                    payload = Array.Empty<byte>();
                    return false;
                }

                ReadExact(_stream, _header, FrameHeaderBytes);
                UpdateChecksum(_runningChecksum, _header, out _runningChecksum);

                int keyLen = BinaryPrimitives.ReadInt32LittleEndian(_header.AsSpan(0, 4));
                int payloadLen = BinaryPrimitives.ReadInt32LittleEndian(_header.AsSpan(4, 4));
                if (keyLen < 0 || payloadLen < 0)
                {
                    throw new InvalidDataException("Corrupted sort run frame header.");
                }

                key = keyLen == 0 ? Array.Empty<byte>() : new byte[keyLen];
                payload = payloadLen == 0 ? Array.Empty<byte>() : new byte[payloadLen];
                if (keyLen > 0)
                {
                    ReadExact(_stream, key, keyLen);
                    UpdateChecksum(_runningChecksum, key, out _runningChecksum);
                }
                if (payloadLen > 0)
                {
                    ReadExact(_stream, payload, payloadLen);
                    UpdateChecksum(_runningChecksum, payload, out _runningChecksum);
                }

                _readRecords++;
                return true;
            }

            private void VerifyFooter()
            {
                byte[] footer = new byte[RunFooterBytes];
                ReadExact(_stream, footer, RunFooterBytes);
                long footerRecords = BinaryPrimitives.ReadInt64LittleEndian(footer.AsSpan(0, 8));
                uint footerChecksum = BinaryPrimitives.ReadUInt32LittleEndian(footer.AsSpan(8, 4));
                if (footerRecords != _expectedRecords || footerChecksum != _expectedChecksum || _runningChecksum != footerChecksum)
                {
                    throw new InvalidDataException("Sort run checksum or record count validation failed.");
                }
            }

            public void Dispose()
            {
                _stream.Dispose();
            }
        }

        private readonly SpillTempDirectoryPool _directoryPool;
        private readonly long _memoryBudgetBytes;
        private readonly IComparer<byte[]> _keyComparer;
        private readonly string _operatorTag;
        private readonly List<(byte[] Key, byte[] Payload)> _buffer = new List<(byte[] Key, byte[] Payload)>();
        private readonly List<SpilledRun> _runs = new List<SpilledRun>();
        private long _currentBufferBytes;
        private bool _disposed;

        public SortRunSpillWriter(
            SpillTempDirectoryPool directoryPool,
            long memoryBudgetBytes,
            IComparer<byte[]>? keyComparer = null,
            string operatorTag = "sort_run")
        {
            ArgumentNullException.ThrowIfNull(directoryPool);
            if (memoryBudgetBytes <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(memoryBudgetBytes), "Memory budget must be positive.");
            }

            _directoryPool = directoryPool;
            _memoryBudgetBytes = memoryBudgetBytes;
            _keyComparer = keyComparer ?? LexicographicByteComparer.Instance;
            _operatorTag = string.IsNullOrWhiteSpace(operatorTag) ? "sort_run" : operatorTag;
        }

        public int SpilledRunCount => _runs.Count;
        public long BufferedRecordCount => _buffer.Count;

        public void Add(ReadOnlySpan<byte> key, ReadOnlySpan<byte> payload)
        {
            ThrowIfDisposed();
            long recordBytes = (long)FrameHeaderBytes + key.Length + payload.Length;
            if (_buffer.Count > 0 && _currentBufferBytes + recordBytes > _memoryBudgetBytes)
            {
                FlushRun();
            }

            _buffer.Add((key.ToArray(), payload.ToArray()));
            _currentBufferBytes += recordBytes;
        }

        public SortRunInfo? FlushRun()
        {
            ThrowIfDisposed();
            if (_buffer.Count == 0)
            {
                return null;
            }

            _buffer.Sort((a, b) => _keyComparer.Compare(a.Key, b.Key));
            int runIndex = _runs.Count;
            SpillFileHandle handle = _directoryPool.AllocateSpillFile($"{_operatorTag}_r{runIndex}", ".srun");

            uint checksum = 2166136261U;
            long totalBytes = 0;
            byte[] header = new byte[FrameHeaderBytes];
            using (var fs = new FileStream(handle.FilePath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                foreach (var entry in _buffer)
                {
                    BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(0, 4), entry.Key.Length);
                    BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4, 4), entry.Payload.Length);
                    fs.Write(header);
                    UpdateChecksum(checksum, header, out checksum);

                    if (entry.Key.Length > 0)
                    {
                        fs.Write(entry.Key);
                        UpdateChecksum(checksum, entry.Key, out checksum);
                    }
                    if (entry.Payload.Length > 0)
                    {
                        fs.Write(entry.Payload);
                        UpdateChecksum(checksum, entry.Payload, out checksum);
                    }

                    totalBytes += (long)FrameHeaderBytes + entry.Key.Length + entry.Payload.Length;
                }

                byte[] footer = new byte[RunFooterBytes];
                BinaryPrimitives.WriteInt64LittleEndian(footer.AsSpan(0, 8), _buffer.Count);
                BinaryPrimitives.WriteUInt32LittleEndian(footer.AsSpan(8, 4), checksum);
                fs.Write(footer);
                fs.Flush();
                totalBytes += RunFooterBytes;
            }

            _directoryPool.RecordBytesWritten(handle, totalBytes);
            var spilled = new SpilledRun(runIndex, _buffer.Count, totalBytes, checksum, handle);
            _runs.Add(spilled);
            _buffer.Clear();
            _currentBufferBytes = 0;

            return new SortRunInfo(spilled.RunIndex, spilled.RecordCount, spilled.ByteCount, handle.FilePath, checksum);
        }

        public IReadOnlyList<SortRunInfo> GetRunInfos()
        {
            ThrowIfDisposed();
            return _runs
                .Select(r => new SortRunInfo(r.RunIndex, r.RecordCount, r.ByteCount, r.Handle.FilePath, r.Checksum))
                .ToList();
        }

        public IEnumerable<(byte[] Key, byte[] Payload)> MergeAll()
        {
            ThrowIfDisposed();
            var readers = new List<RunReader>(_runs.Count);
            var heap = new PriorityQueue<(int SourceId, byte[] Key, byte[] Payload), MergePriorityKey>();
            long sequence = 0;

            try
            {
                for (int i = 0; i < _runs.Count; i++)
                {
                    var reader = new RunReader(_runs[i]);
                    readers.Add(reader);
                    if (reader.TryReadNext(out byte[] key, out byte[] payload))
                    {
                        heap.Enqueue((i, key, payload), new MergePriorityKey(_keyComparer, key, i, sequence++));
                    }
                }

                int memCursor = 0;
                List<(byte[] Key, byte[] Payload)>? sortedMem = null;
                if (_buffer.Count > 0)
                {
                    sortedMem = new List<(byte[] Key, byte[] Payload)>(_buffer);
                    sortedMem.Sort((a, b) => _keyComparer.Compare(a.Key, b.Key));
                    var first = sortedMem[memCursor++];
                    heap.Enqueue((-1, first.Key, first.Payload), new MergePriorityKey(_keyComparer, first.Key, _runs.Count, sequence++));
                }

                while (heap.Count > 0)
                {
                    var item = heap.Dequeue();
                    yield return (item.Key, item.Payload);

                    if (item.SourceId == -1)
                    {
                        if (sortedMem != null && memCursor < sortedMem.Count)
                        {
                            var next = sortedMem[memCursor++];
                            heap.Enqueue((-1, next.Key, next.Payload), new MergePriorityKey(_keyComparer, next.Key, _runs.Count, sequence++));
                        }
                    }
                    else
                    {
                        RunReader reader = readers[item.SourceId];
                        if (reader.TryReadNext(out byte[] nextKey, out byte[] nextPayload))
                        {
                            heap.Enqueue((item.SourceId, nextKey, nextPayload), new MergePriorityKey(_keyComparer, nextKey, item.SourceId, sequence++));
                        }
                    }
                }
            }
            finally
            {
                foreach (RunReader reader in readers)
                {
                    reader.Dispose();
                }
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _buffer.Clear();
            _currentBufferBytes = 0;
            foreach (SpilledRun run in _runs)
            {
                _directoryPool.ReleaseFile(run.Handle, deleteFile: true);
            }

            _runs.Clear();
        }

        private static void UpdateChecksum(uint current, ReadOnlySpan<byte> data, out uint updated)
        {
            uint hash = current;
            for (int i = 0; i < data.Length; i++)
            {
                hash ^= data[i];
                hash *= 16777619U;
            }

            updated = hash;
        }

        private static void ReadExact(Stream stream, byte[] buffer, int count)
        {
            int totalRead = 0;
            while (totalRead < count)
            {
                int read = stream.Read(buffer, totalRead, count - totalRead);
                if (read == 0)
                {
                    throw new InvalidDataException("Unexpected end of sort run file.");
                }

                totalRead += read;
            }
        }

        private void ThrowIfDisposed()
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(SortRunSpillWriter));
            }
        }
    }
}
