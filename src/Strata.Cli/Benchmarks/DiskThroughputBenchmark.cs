using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace Strata.Cli.Benchmarks
{
    public enum DiskIoPattern
    {
        SequentialWrite,
        SequentialRead,
        RandomWrite,
        RandomRead,
        FlushSync
    }

    public sealed record DiskBenchmarkConfig(
        string TargetDirectory,
        long FileSizeBytes = 1_048_576,
        int BlockSizeBytes = 4096,
        int RandomOperationCount = 128,
        bool UseFlush = true,
        bool KeepFile = false,
        int Seed = 77);

    public sealed record DiskPatternResult(
        DiskIoPattern Pattern,
        long BytesTransferred,
        int OperationCount,
        double ElapsedMilliseconds,
        double MegabytesPerSecond,
        double Iops,
        LatencyPercentileSnapshot Latency);

    public sealed record DiskBenchmarkSummary(
        string TargetDirectory,
        int BlockSizeBytes,
        long FileSizeBytes,
        IReadOnlyList<DiskPatternResult> Results,
        double TotalElapsedMilliseconds);

    public sealed class DiskThroughputBenchmark
    {
        public static void ValidateConfig(DiskBenchmarkConfig config)
        {
            ArgumentNullException.ThrowIfNull(config);
            if (string.IsNullOrWhiteSpace(config.TargetDirectory))
            {
                throw new ArgumentException("TargetDirectory cannot be empty or whitespace.", nameof(config));
            }

            if (config.BlockSizeBytes < 512)
            {
                throw new ArgumentOutOfRangeException(nameof(config), "BlockSizeBytes must be at least 512 bytes.");
            }

            if (config.FileSizeBytes < config.BlockSizeBytes)
            {
                throw new ArgumentOutOfRangeException(nameof(config), "FileSizeBytes must be at least BlockSizeBytes.");
            }

            if (config.FileSizeBytes % config.BlockSizeBytes != 0)
            {
                throw new ArgumentException("FileSizeBytes must be an exact multiple of BlockSizeBytes.", nameof(config));
            }

            if (config.RandomOperationCount <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(config), "RandomOperationCount must be positive.");
            }
        }

        public DiskBenchmarkSummary Run(DiskBenchmarkConfig config)
        {
            ValidateConfig(config);
            Directory.CreateDirectory(config.TargetDirectory);

            string filePath = Path.Combine(config.TargetDirectory, $"strata_bench_{Guid.NewGuid():N}.bin");
            byte[] buffer = CreateIncompressibleBlock(config.BlockSizeBytes, config.Seed);
            long blockCount = config.FileSizeBytes / config.BlockSizeBytes;
            Random rng = new Random(config.Seed);
            List<DiskPatternResult> results = new List<DiskPatternResult>();
            Stopwatch overall = Stopwatch.StartNew();

            try
            {
                results.Add(ExecuteSequentialWrite(filePath, buffer, blockCount, config.UseFlush));
                results.Add(ExecuteSequentialRead(filePath, config.BlockSizeBytes, blockCount));
                results.Add(ExecuteRandomWrite(filePath, buffer, blockCount, config.RandomOperationCount, rng, config.UseFlush));
                results.Add(ExecuteRandomRead(filePath, config.BlockSizeBytes, blockCount, config.RandomOperationCount, rng));
                if (config.UseFlush)
                {
                    results.Add(ExecuteFlushProbe(filePath, buffer, Math.Min(16, config.RandomOperationCount)));
                }
            }
            finally
            {
                if (!config.KeepFile && File.Exists(filePath))
                {
                    File.Delete(filePath);
                }
            }

            overall.Stop();
            return new DiskBenchmarkSummary(
                TargetDirectory: config.TargetDirectory,
                BlockSizeBytes: config.BlockSizeBytes,
                FileSizeBytes: config.FileSizeBytes,
                Results: results,
                TotalElapsedMilliseconds: Math.Max(0.001, overall.Elapsed.TotalMilliseconds));
        }

        public string FormatSummary(DiskBenchmarkSummary summary)
        {
            ArgumentNullException.ThrowIfNull(summary);
            StringBuilder sb = new StringBuilder();
            sb.AppendLine($"Disk Throughput Benchmark ({summary.TargetDirectory})");
            sb.AppendLine($"File: {summary.FileSizeBytes} bytes | Block: {summary.BlockSizeBytes} bytes | Total: {summary.TotalElapsedMilliseconds:F2} ms");
            foreach (DiskPatternResult r in summary.Results)
            {
                sb.AppendLine($"  {r.Pattern,-16} ops={r.OperationCount,5}  {r.MegabytesPerSecond,8:F2} MB/s  {r.Iops,10:F0} IOPS  p99={r.Latency.P99Micros} us");
            }

            return sb.ToString();
        }

        private static DiskPatternResult ExecuteSequentialWrite(string filePath, byte[] block, long blockCount, bool useFlush)
        {
            LatencyPercentileTracker tracker = new LatencyPercentileTracker();
            Stopwatch total = Stopwatch.StartNew();
            Stopwatch op = new Stopwatch();

            using (FileStream fs = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.None, block.Length))
            {
                for (long i = 0; i < blockCount; i++)
                {
                    op.Restart();
                    fs.Write(block, 0, block.Length);
                    op.Stop();
                    tracker.Record(Math.Max(1L, (long)(op.Elapsed.TotalMilliseconds * 1000.0)));
                }

                if (useFlush)
                {
                    fs.Flush(true);
                }
            }

            total.Stop();
            return BuildResult(DiskIoPattern.SequentialWrite, block.Length * blockCount, (int)blockCount, total.Elapsed.TotalMilliseconds, tracker);
        }

        private static DiskPatternResult ExecuteSequentialRead(string filePath, int blockSize, long blockCount)
        {
            byte[] readBuffer = new byte[blockSize];
            LatencyPercentileTracker tracker = new LatencyPercentileTracker();
            Stopwatch total = Stopwatch.StartNew();
            Stopwatch op = new Stopwatch();
            long bytesRead = 0;

            using (FileStream fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, blockSize))
            {
                for (long i = 0; i < blockCount; i++)
                {
                    op.Restart();
                    int read = fs.Read(readBuffer, 0, blockSize);
                    op.Stop();
                    bytesRead += read;
                    tracker.Record(Math.Max(1L, (long)(op.Elapsed.TotalMilliseconds * 1000.0)));
                }
            }

            total.Stop();
            return BuildResult(DiskIoPattern.SequentialRead, bytesRead, (int)blockCount, total.Elapsed.TotalMilliseconds, tracker);
        }

        private static DiskPatternResult ExecuteRandomWrite(string filePath, byte[] block, long blockCount, int operations, Random rng, bool useFlush)
        {
            LatencyPercentileTracker tracker = new LatencyPercentileTracker();
            Stopwatch total = Stopwatch.StartNew();
            Stopwatch op = new Stopwatch();

            using (FileStream fs = new FileStream(filePath, FileMode.Open, FileAccess.Write, FileShare.None, block.Length))
            {
                for (int i = 0; i < operations; i++)
                {
                    long offset = rng.NextInt64(blockCount) * block.Length;
                    op.Restart();
                    fs.Seek(offset, SeekOrigin.Begin);
                    fs.Write(block, 0, block.Length);
                    op.Stop();
                    tracker.Record(Math.Max(1L, (long)(op.Elapsed.TotalMilliseconds * 1000.0)));
                }

                if (useFlush)
                {
                    fs.Flush(true);
                }
            }

            total.Stop();
            return BuildResult(DiskIoPattern.RandomWrite, (long)block.Length * operations, operations, total.Elapsed.TotalMilliseconds, tracker);
        }

        private static DiskPatternResult ExecuteRandomRead(string filePath, int blockSize, long blockCount, int operations, Random rng)
        {
            byte[] readBuffer = new byte[blockSize];
            LatencyPercentileTracker tracker = new LatencyPercentileTracker();
            Stopwatch total = Stopwatch.StartNew();
            Stopwatch op = new Stopwatch();
            long bytesRead = 0;

            using (FileStream fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, blockSize))
            {
                for (int i = 0; i < operations; i++)
                {
                    long offset = rng.NextInt64(blockCount) * blockSize;
                    op.Restart();
                    fs.Seek(offset, SeekOrigin.Begin);
                    bytesRead += fs.Read(readBuffer, 0, blockSize);
                    op.Stop();
                    tracker.Record(Math.Max(1L, (long)(op.Elapsed.TotalMilliseconds * 1000.0)));
                }
            }

            total.Stop();
            return BuildResult(DiskIoPattern.RandomRead, bytesRead, operations, total.Elapsed.TotalMilliseconds, tracker);
        }

        private static DiskPatternResult ExecuteFlushProbe(string filePath, byte[] block, int flushCount)
        {
            LatencyPercentileTracker tracker = new LatencyPercentileTracker();
            Stopwatch total = Stopwatch.StartNew();
            Stopwatch op = new Stopwatch();

            using (FileStream fs = new FileStream(filePath, FileMode.Open, FileAccess.Write, FileShare.None, block.Length))
            {
                for (int i = 0; i < flushCount; i++)
                {
                    op.Restart();
                    fs.Seek(0, SeekOrigin.Begin);
                    fs.Write(block, 0, Math.Min(512, block.Length));
                    fs.Flush(true);
                    op.Stop();
                    tracker.Record(Math.Max(1L, (long)(op.Elapsed.TotalMilliseconds * 1000.0)));
                }
            }

            total.Stop();
            return BuildResult(DiskIoPattern.FlushSync, (long)Math.Min(512, block.Length) * flushCount, flushCount, total.Elapsed.TotalMilliseconds, tracker);
        }

        private static DiskPatternResult BuildResult(
            DiskIoPattern pattern,
            long bytesTransferred,
            int operations,
            double elapsedMs,
            LatencyPercentileTracker tracker)
        {
            double safeMs = Math.Max(0.001, elapsedMs);
            double seconds = safeMs / 1000.0;
            double mbPerSec = (bytesTransferred / (1024.0 * 1024.0)) / seconds;
            double iops = operations / seconds;
            return new DiskPatternResult(pattern, bytesTransferred, operations, safeMs, mbPerSec, iops, tracker.Snapshot());
        }

        private static byte[] CreateIncompressibleBlock(int size, int seed)
        {
            byte[] block = new byte[size];
            Random rng = new Random(seed);
            rng.NextBytes(block);
            return block;
        }
    }
}
