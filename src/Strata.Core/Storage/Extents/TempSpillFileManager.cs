using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Strata.Core.Storage;

namespace Strata.Core.Storage.Extents;

public enum SpillPurpose : byte
{
    ExternalSort = 0,
    HashJoinPartition = 1,
    Aggregation = 2,
    Materialize = 3
}

public sealed record SpillRunInfo(
    long RunId,
    string Tag,
    SpillPurpose Purpose,
    string FilePath,
    long BytesWritten,
    int BlockCount,
    DateTimeOffset CreatedAtUtc);

public sealed record SpillUsageSnapshot(
    int ActiveRunCount,
    long ActiveBytes,
    long MaxTotalBytes,
    long CumulativeBytesSpilled,
    long CumulativeBytesReclaimed);

public sealed class TempSpillFileManager : IDisposable
{
    private const uint BlockMagic = 0x53504C42u;
    private const int BlockHeaderSize = 12;
    private const string FilePrefix = "strata_spill_";
    private const string FileExtension = ".tmp";

    private sealed class SpillRunState
    {
        public required long RunId { get; init; }
        public required string Tag { get; init; }
        public required SpillPurpose Purpose { get; init; }
        public required string FilePath { get; init; }
        public required FileStream Stream { get; init; }
        public required DateTimeOffset CreatedAtUtc { get; init; }
        public List<long> BlockOffsets { get; } = new();
        public long BytesWritten { get; set; }
    }

    private readonly string _spillDirectory;
    private readonly long _maxTotalSpillBytes;
    private readonly int _ioBufferBytes;
    private readonly Dictionary<long, SpillRunState> _runs = new();
    private long _nextRunId = 1;
    private long _activeBytes;
    private long _cumulativeBytesSpilled;
    private long _cumulativeBytesReclaimed;
    private bool _disposed;

    public TempSpillFileManager(
        string spillDirectory,
        long maxTotalSpillBytes = 256L * 1024 * 1024,
        int ioBufferBytes = 64 * 1024)
    {
        if (string.IsNullOrWhiteSpace(spillDirectory))
        {
            throw new ArgumentException("Spill directory cannot be empty.", nameof(spillDirectory));
        }
        if (maxTotalSpillBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxTotalSpillBytes), "Max spill quota must be positive.");
        }
        if (ioBufferBytes < 4096)
        {
            throw new ArgumentOutOfRangeException(nameof(ioBufferBytes), "I/O buffer size must be at least 4096 bytes.");
        }

        _spillDirectory = Path.GetFullPath(spillDirectory);
        _maxTotalSpillBytes = maxTotalSpillBytes;
        _ioBufferBytes = ioBufferBytes;
        Directory.CreateDirectory(_spillDirectory);
    }

    public string SpillDirectory => _spillDirectory;
    public long MaxTotalSpillBytes => _maxTotalSpillBytes;

    public long CreateRun(string tag, SpillPurpose purpose)
    {
        EnsureOpen();
        if (string.IsNullOrWhiteSpace(tag))
        {
            throw new ArgumentException("Spill run tag cannot be empty.", nameof(tag));
        }
        if (!Enum.IsDefined(purpose))
        {
            throw new ArgumentOutOfRangeException(nameof(purpose), "Unknown spill purpose.");
        }

        long runId = _nextRunId++;
        string sanitized = SanitizeTag(tag);
        string fileName = $"{FilePrefix}{runId:D6}_{sanitized}_{Guid.NewGuid():N}{FileExtension}";
        string fullPath = Path.Combine(_spillDirectory, fileName);

        FileStream stream = new(
            fullPath,
            FileMode.CreateNew,
            FileAccess.ReadWrite,
            FileShare.None,
            _ioBufferBytes,
            FileOptions.SequentialScan);

        _runs[runId] = new SpillRunState
        {
            RunId = runId,
            Tag = tag,
            Purpose = purpose,
            FilePath = fullPath,
            Stream = stream,
            CreatedAtUtc = DateTimeOffset.UtcNow
        };
        return runId;
    }

    public long AppendBlock(long runId, ReadOnlySpan<byte> payload)
    {
        EnsureOpen();
        SpillRunState state = GetRunState(runId);

        long frameBytes = BlockHeaderSize + (long)payload.Length;
        if (frameBytes > _maxTotalSpillBytes - _activeBytes)
        {
            throw new StrataStorageException(
                "ST1220",
                $"Spill quota exceeded: active={_activeBytes}, requested={frameBytes}, max={_maxTotalSpillBytes}.");
        }

        long blockOffset = state.BytesWritten;
        state.Stream.Seek(blockOffset, SeekOrigin.Begin);

        Span<byte> header = stackalloc byte[BlockHeaderSize];
        BinaryPrimitives.WriteUInt32LittleEndian(header[0..4], BlockMagic);
        BinaryPrimitives.WriteInt32LittleEndian(header[4..8], payload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(header[8..12], ComputeFnv1a(payload));

        state.Stream.Write(header);
        if (!payload.IsEmpty)
        {
            state.Stream.Write(payload);
        }

        state.BlockOffsets.Add(blockOffset);
        state.BytesWritten += frameBytes;
        _activeBytes += frameBytes;
        _cumulativeBytesSpilled += frameBytes;
        return blockOffset;
    }

    public void FlushRun(long runId)
    {
        EnsureOpen();
        SpillRunState state = GetRunState(runId);
        state.Stream.Flush(flushToDisk: false);
    }

    public byte[] ReadBlock(long runId, int blockIndex)
    {
        EnsureOpen();
        SpillRunState state = GetRunState(runId);
        if (blockIndex < 0 || blockIndex >= state.BlockOffsets.Count)
        {
            throw new ArgumentOutOfRangeException(
                nameof(blockIndex),
                $"Block index {blockIndex} out of bounds (count: {state.BlockOffsets.Count}).");
        }

        state.Stream.Seek(state.BlockOffsets[blockIndex], SeekOrigin.Begin);
        return ReadFramedBlock(state.Stream);
    }

    public IReadOnlyList<byte[]> ReadAllBlocks(long runId)
    {
        EnsureOpen();
        SpillRunState state = GetRunState(runId);
        state.Stream.Seek(0, SeekOrigin.Begin);

        List<byte[]> blocks = new(state.BlockOffsets.Count);
        while (state.Stream.Position < state.BytesWritten)
        {
            blocks.Add(ReadFramedBlock(state.Stream));
        }
        return blocks;
    }

    public void ExportRunSnapshot(long runId, string destinationPath)
    {
        EnsureOpen();
        if (string.IsNullOrWhiteSpace(destinationPath))
        {
            throw new ArgumentException("Destination path cannot be empty.", nameof(destinationPath));
        }
        SpillRunState state = GetRunState(runId);
        state.Stream.Flush(flushToDisk: false);
        long originalPos = state.Stream.Position;
        try
        {
            state.Stream.Seek(0, SeekOrigin.Begin);
            using FileStream output = new(
                Path.GetFullPath(destinationPath),
                FileMode.Create,
                FileAccess.Write,
                FileShare.None);
            state.Stream.CopyTo(output);
        }
        finally
        {
            state.Stream.Seek(originalPos, SeekOrigin.Begin);
        }
    }

    public static IReadOnlyList<byte[]> ReadSpillFileBlocks(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("Spill file path cannot be empty.", nameof(filePath));
        }
        string fullPath = Path.GetFullPath(filePath);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException("Spill file not found.", fullPath);
        }

        using FileStream stream = new(
            fullPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read);
        List<byte[]> blocks = new();
        while (stream.Position < stream.Length)
        {
            blocks.Add(ReadFramedBlock(stream));
        }
        return blocks;
    }

    public SpillRunInfo GetRunInfo(long runId)
    {
        EnsureOpen();
        SpillRunState state = GetRunState(runId);
        return ToInfo(state);
    }

    public IReadOnlyList<SpillRunInfo> ListActiveRuns()
    {
        EnsureOpen();
        return _runs.Values
            .OrderBy(static r => r.RunId)
            .Select(ToInfo)
            .ToList();
    }

    public SpillUsageSnapshot GetUsage()
    {
        EnsureOpen();
        return new SpillUsageSnapshot(
            _runs.Count,
            _activeBytes,
            _maxTotalSpillBytes,
            _cumulativeBytesSpilled,
            _cumulativeBytesReclaimed);
    }

    public void ReleaseRun(long runId)
    {
        EnsureOpen();
        SpillRunState state = GetRunState(runId);
        ReleaseRunState(state);
        _runs.Remove(runId);
    }

    public int CleanupOrphanedFiles(TimeSpan minAge)
    {
        EnsureOpen();
        if (minAge < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(minAge), "Minimum age cannot be negative.");
        }

        HashSet<string> activePaths = _runs.Values
            .Select(static r => r.FilePath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        DateTimeOffset now = DateTimeOffset.UtcNow;
        int deleted = 0;
        foreach (string path in Directory.EnumerateFiles(_spillDirectory, $"{FilePrefix}*{FileExtension}"))
        {
            if (activePaths.Contains(path))
            {
                continue;
            }
            DateTime lastWriteUtc = File.GetLastWriteTimeUtc(path);
            if (now - new DateTimeOffset(lastWriteUtc, TimeSpan.Zero) >= minAge)
            {
                File.Delete(path);
                deleted += 1;
            }
        }
        return deleted;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        foreach (SpillRunState state in _runs.Values.ToList())
        {
            ReleaseRunState(state);
        }
        _runs.Clear();
        _disposed = true;
    }

    private void ReleaseRunState(SpillRunState state)
    {
        state.Stream.Dispose();
        if (File.Exists(state.FilePath))
        {
            File.Delete(state.FilePath);
        }
        _activeBytes -= state.BytesWritten;
        _cumulativeBytesReclaimed += state.BytesWritten;
    }

    private SpillRunState GetRunState(long runId)
    {
        if (!_runs.TryGetValue(runId, out SpillRunState? state))
        {
            throw new StrataStorageException("ST1221", $"Spill run {runId} does not exist or was released.");
        }
        return state;
    }

    private static byte[] ReadFramedBlock(FileStream stream)
    {
        Span<byte> header = stackalloc byte[BlockHeaderSize];
        stream.ReadExactly(header);

        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(header[0..4]);
        int length = BinaryPrimitives.ReadInt32LittleEndian(header[4..8]);
        uint expectedChecksum = BinaryPrimitives.ReadUInt32LittleEndian(header[8..12]);

        if (magic != BlockMagic || length < 0)
        {
            throw new StrataStorageException("ST1222", "Corrupted spill block frame header.");
        }

        byte[] payload = new byte[length];
        if (length > 0)
        {
            stream.ReadExactly(payload);
        }

        uint actualChecksum = ComputeFnv1a(payload);
        if (actualChecksum != expectedChecksum)
        {
            throw new StrataStorageException(
                "ST1223",
                $"Spill block checksum mismatch (expected 0x{expectedChecksum:X8}, actual 0x{actualChecksum:X8}).");
        }
        return payload;
    }

    private static SpillRunInfo ToInfo(SpillRunState state)
    {
        return new SpillRunInfo(
            state.RunId,
            state.Tag,
            state.Purpose,
            state.FilePath,
            state.BytesWritten,
            state.BlockOffsets.Count,
            state.CreatedAtUtc);
    }

    private static string SanitizeTag(string tag)
    {
        StringBuilder sb = new(Math.Min(tag.Length, 24));
        foreach (char ch in tag)
        {
            if (char.IsLetterOrDigit(ch) || ch == '-' || ch == '_')
            {
                sb.Append(ch);
            }
            else
            {
                sb.Append('_');
            }
            if (sb.Length >= 24)
            {
                break;
            }
        }
        return sb.Length == 0 ? "run" : sb.ToString();
    }

    private static uint ComputeFnv1a(ReadOnlySpan<byte> bytes)
    {
        uint hash = 2166136261u;
        for (int i = 0; i < bytes.Length; i++)
        {
            hash ^= bytes[i];
            hash *= 16777619u;
        }
        return hash;
    }

    private void EnsureOpen()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }
}
