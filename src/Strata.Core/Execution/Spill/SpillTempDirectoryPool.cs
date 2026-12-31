using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Strata.Core.Execution.Spill
{
    public sealed record SpillDirectoryStats(
        string RootDirectory,
        bool IsHealthy,
        string? UnhealthyReason,
        int ActiveFileCount,
        long TrackedBytes,
        long MaxBytesQuota,
        int TotalAllocations);

    public sealed class SpillFileHandle
    {
        public string FilePath { get; }
        public string RootDirectory { get; }
        public string OperatorTag { get; }
        public DateTimeOffset CreatedUtc { get; }
        public long TrackedBytes { get; internal set; }
        public bool IsReleased { get; internal set; }

        internal SpillFileHandle(string filePath, string rootDirectory, string operatorTag, DateTimeOffset createdUtc)
        {
            FilePath = filePath;
            RootDirectory = rootDirectory;
            OperatorTag = operatorTag;
            CreatedUtc = createdUtc;
        }
    }

    public sealed class SpillTempDirectoryPool : IDisposable
    {
        private sealed class DirectoryEntry
        {
            public string RootDirectory { get; }
            public long MaxBytesQuota { get; }
            public bool IsHealthy { get; set; } = true;
            public string? UnhealthyReason { get; set; }
            public int ActiveFileCount { get; set; }
            public long TrackedBytes { get; set; }
            public int TotalAllocations { get; set; }

            public DirectoryEntry(string rootDirectory, long maxBytesQuota)
            {
                RootDirectory = rootDirectory;
                MaxBytesQuota = maxBytesQuota;
            }
        }

        private readonly object _sync = new object();
        private readonly List<DirectoryEntry> _directories;
        private readonly Dictionary<string, SpillFileHandle> _activeFiles;
        private readonly int _maxFilesPerDirectory;
        private int _nextAllocationIndex;
        private bool _disposed;

        public SpillTempDirectoryPool(
            IEnumerable<string> rootDirectories,
            long maxBytesPerDirectory = long.MaxValue,
            int maxFilesPerDirectory = int.MaxValue)
        {
            ArgumentNullException.ThrowIfNull(rootDirectories);
            if (maxBytesPerDirectory <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxBytesPerDirectory), "Quota must be positive.");
            }
            if (maxFilesPerDirectory <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxFilesPerDirectory), "Max files must be positive.");
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            _directories = new List<DirectoryEntry>();
            foreach (var rawDir in rootDirectories)
            {
                if (string.IsNullOrWhiteSpace(rawDir))
                {
                    throw new ArgumentException("Root directory path cannot be empty or whitespace.", nameof(rootDirectories));
                }

                string normalized = Path.GetFullPath(rawDir);
                if (!seen.Add(normalized))
                {
                    continue;
                }

                Directory.CreateDirectory(normalized);
                _directories.Add(new DirectoryEntry(normalized, maxBytesPerDirectory));
            }

            if (_directories.Count == 0)
            {
                throw new ArgumentException("At least one root directory must be provided.", nameof(rootDirectories));
            }

            _maxFilesPerDirectory = maxFilesPerDirectory;
            _activeFiles = new Dictionary<string, SpillFileHandle>(StringComparer.OrdinalIgnoreCase);
        }

        public SpillFileHandle AllocateSpillFile(string operatorTag, string extension = ".spill", long estimatedBytes = 0)
        {
            if (string.IsNullOrWhiteSpace(operatorTag))
            {
                throw new ArgumentException("Operator tag cannot be empty.", nameof(operatorTag));
            }
            if (estimatedBytes < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(estimatedBytes), "Estimated bytes cannot be negative.");
            }

            string normalizedExt = string.IsNullOrWhiteSpace(extension) ? ".spill" : (extension.StartsWith('.') ? extension : "." + extension);
            string safeTag = SanitizeTag(operatorTag);

            lock (_sync)
            {
                ThrowIfDisposed();
                DirectoryEntry chosen = SelectDirectory(estimatedBytes);
                string fileName = $"{safeTag}_{Guid.NewGuid():N}{normalizedExt}";
                string fullPath = Path.Combine(chosen.RootDirectory, fileName);

                var handle = new SpillFileHandle(fullPath, chosen.RootDirectory, safeTag, DateTimeOffset.UtcNow)
                {
                    TrackedBytes = estimatedBytes
                };

                chosen.ActiveFileCount++;
                chosen.TrackedBytes += estimatedBytes;
                chosen.TotalAllocations++;
                _activeFiles[fullPath] = handle;
                return handle;
            }
        }

        public void RecordBytesWritten(SpillFileHandle handle, long deltaBytes)
        {
            ArgumentNullException.ThrowIfNull(handle);
            lock (_sync)
            {
                ThrowIfDisposed();
                if (handle.IsReleased || !_activeFiles.ContainsKey(handle.FilePath))
                {
                    throw new InvalidOperationException("Spill file handle is no longer active.");
                }

                DirectoryEntry entry = FindDirectoryEntry(handle.RootDirectory);
                long newTracked = Math.Max(0, handle.TrackedBytes + deltaBytes);
                long actualDelta = newTracked - handle.TrackedBytes;
                handle.TrackedBytes = newTracked;
                entry.TrackedBytes = Math.Max(0, entry.TrackedBytes + actualDelta);
            }
        }

        public bool ReleaseFile(SpillFileHandle handle, bool deleteFile = true)
        {
            ArgumentNullException.ThrowIfNull(handle);
            string pathToDelete;
            lock (_sync)
            {
                if (handle.IsReleased || !_activeFiles.Remove(handle.FilePath))
                {
                    return false;
                }

                handle.IsReleased = true;
                DirectoryEntry entry = FindDirectoryEntry(handle.RootDirectory);
                entry.ActiveFileCount = Math.Max(0, entry.ActiveFileCount - 1);
                entry.TrackedBytes = Math.Max(0, entry.TrackedBytes - handle.TrackedBytes);
                handle.TrackedBytes = 0;
                pathToDelete = handle.FilePath;
            }

            if (deleteFile)
            {
                TryDeleteFile(pathToDelete);
            }

            return true;
        }

        public void MarkDirectoryUnhealthy(string rootDirectory, string reason)
        {
            if (string.IsNullOrWhiteSpace(rootDirectory))
            {
                throw new ArgumentException("Root directory cannot be empty.", nameof(rootDirectory));
            }

            string normalized = Path.GetFullPath(rootDirectory);
            lock (_sync)
            {
                DirectoryEntry entry = FindDirectoryEntry(normalized);
                entry.IsHealthy = false;
                entry.UnhealthyReason = string.IsNullOrWhiteSpace(reason) ? "Marked unhealthy" : reason;
            }
        }

        public void MarkDirectoryHealthy(string rootDirectory)
        {
            if (string.IsNullOrWhiteSpace(rootDirectory))
            {
                throw new ArgumentException("Root directory cannot be empty.", nameof(rootDirectory));
            }

            string normalized = Path.GetFullPath(rootDirectory);
            lock (_sync)
            {
                DirectoryEntry entry = FindDirectoryEntry(normalized);
                entry.IsHealthy = true;
                entry.UnhealthyReason = null;
            }
        }

        public IReadOnlyList<SpillDirectoryStats> GetDirectoryStats()
        {
            lock (_sync)
            {
                return _directories
                    .Select(d => new SpillDirectoryStats(
                        d.RootDirectory,
                        d.IsHealthy,
                        d.UnhealthyReason,
                        d.ActiveFileCount,
                        d.TrackedBytes,
                        d.MaxBytesQuota,
                        d.TotalAllocations))
                    .ToList();
            }
        }

        public int CleanupOrphanedFiles(string filePrefix)
        {
            if (string.IsNullOrWhiteSpace(filePrefix))
            {
                throw new ArgumentException("File prefix cannot be empty.", nameof(filePrefix));
            }

            List<string> roots;
            HashSet<string> activePaths;
            lock (_sync)
            {
                ThrowIfDisposed();
                roots = _directories.Select(d => d.RootDirectory).ToList();
                activePaths = new HashSet<string>(_activeFiles.Keys, StringComparer.OrdinalIgnoreCase);
            }

            int deleted = 0;
            foreach (string root in roots)
            {
                if (!Directory.Exists(root))
                {
                    continue;
                }

                foreach (string file in Directory.EnumerateFiles(root, $"{filePrefix}*"))
                {
                    string full = Path.GetFullPath(file);
                    if (activePaths.Contains(full))
                    {
                        continue;
                    }

                    if (TryDeleteFile(full))
                    {
                        deleted++;
                    }
                }
            }

            return deleted;
        }

        public void Dispose()
        {
            List<SpillFileHandle> toRelease;
            lock (_sync)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                toRelease = _activeFiles.Values.ToList();
                _activeFiles.Clear();
                foreach (var entry in _directories)
                {
                    entry.ActiveFileCount = 0;
                    entry.TrackedBytes = 0;
                }
            }

            foreach (var handle in toRelease)
            {
                handle.IsReleased = true;
                TryDeleteFile(handle.FilePath);
            }
        }

        private DirectoryEntry SelectDirectory(long estimatedBytes)
        {
            DirectoryEntry? best = null;
            int count = _directories.Count;
            for (int offset = 0; offset < count; offset++)
            {
                int index = (_nextAllocationIndex + offset) % count;
                DirectoryEntry candidate = _directories[index];
                if (!candidate.IsHealthy)
                {
                    continue;
                }

                if (candidate.ActiveFileCount >= _maxFilesPerDirectory)
                {
                    continue;
                }

                if (estimatedBytes > 0 && candidate.TrackedBytes > candidate.MaxBytesQuota - estimatedBytes)
                {
                    continue;
                }

                if (best == null || candidate.TrackedBytes < best.TrackedBytes)
                {
                    best = candidate;
                }
            }

            if (best == null)
            {
                throw new InvalidOperationException("No healthy spill directory has available capacity.");
            }

            _nextAllocationIndex = (_directories.IndexOf(best) + 1) % count;
            return best;
        }

        private DirectoryEntry FindDirectoryEntry(string normalizedRoot)
        {
            foreach (var entry in _directories)
            {
                if (string.Equals(entry.RootDirectory, normalizedRoot, StringComparison.OrdinalIgnoreCase))
                {
                    return entry;
                }
            }

            throw new InvalidOperationException($"Directory '{normalizedRoot}' is not managed by this pool.");
        }

        private void ThrowIfDisposed()
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(SpillTempDirectoryPool));
            }
        }

        private static string SanitizeTag(string tag)
        {
            char[] invalid = Path.GetInvalidFileNameChars();
            char[] chars = tag.Trim().ToCharArray();
            for (int i = 0; i < chars.Length; i++)
            {
                if (Array.IndexOf(invalid, chars[i]) >= 0 || chars[i] == ' ')
                {
                    chars[i] = '_';
                }
            }

            return new string(chars);
        }

        private static bool TryDeleteFile(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                    return true;
                }
            }
            catch (IOException)
            {
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }

            return false;
        }
    }
}
