using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace Strata.Cli.Benchmarks
{
    public enum YcsbOperationKind
    {
        Read,
        Update,
        Insert,
        Scan,
        ReadModifyWrite
    }

    public enum YcsbDistribution
    {
        Uniform,
        Zipfian,
        Latest
    }

    public enum YcsbWorkloadProfile
    {
        WorkloadA,
        WorkloadB,
        WorkloadC,
        WorkloadD,
        WorkloadE,
        WorkloadF,
        Custom
    }

    public sealed record YcsbWorkloadConfig(
        int RecordCount = 200,
        int OperationCount = 500,
        double ReadProportion = 0.50,
        double UpdateProportion = 0.50,
        double InsertProportion = 0.0,
        double ScanProportion = 0.0,
        double ReadModifyWriteProportion = 0.0,
        int MaxScanLength = 10,
        int ValueSizeBytes = 64,
        YcsbDistribution Distribution = YcsbDistribution.Zipfian,
        double ZipfianTheta = 0.99,
        int Seed = 101,
        string KeyPrefix = "user");

    public sealed record YcsbWorkloadSummary(
        int TotalOperations,
        int SucceededOperations,
        int FailedOperations,
        double ElapsedMilliseconds,
        double ThroughputOpsPerSec,
        IReadOnlyDictionary<YcsbOperationKind, int> CountsByKind,
        LatencyPercentileSnapshot Latency);

    public interface IYcsbTarget
    {
        bool Read(string key);
        bool Update(string key, byte[] value);
        bool Insert(string key, byte[] value);
        bool Scan(string startKey, int recordCount);
        bool ReadModifyWrite(string key, byte[] value);
    }

    public sealed class InMemoryYcsbTarget : IYcsbTarget
    {
        private readonly SortedDictionary<string, byte[]> _store = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);

        public int Count => _store.Count;

        public void Seed(string prefix, int recordCount, int valueSizeBytes)
        {
            for (int i = 0; i < recordCount; i++)
            {
                string key = $"{prefix}{i:D8}";
                _store[key] = new byte[valueSizeBytes];
            }
        }

        public bool Read(string key) => _store.ContainsKey(key);

        public bool Update(string key, byte[] value)
        {
            if (!_store.ContainsKey(key))
            {
                return false;
            }

            _store[key] = value;
            return true;
        }

        public bool Insert(string key, byte[] value)
        {
            _store[key] = value;
            return true;
        }

        public bool Scan(string startKey, int recordCount)
        {
            int seen = 0;
            foreach (KeyValuePair<string, byte[]> entry in _store)
            {
                if (string.CompareOrdinal(entry.Key, startKey) >= 0)
                {
                    seen++;
                    if (seen >= recordCount)
                    {
                        break;
                    }
                }
            }

            return seen > 0 || _store.Count == 0;
        }

        public bool ReadModifyWrite(string key, byte[] value)
        {
            if (!_store.ContainsKey(key))
            {
                return false;
            }

            _store[key] = value;
            return true;
        }
    }

    public sealed class YcsbMixWorkloadDriver
    {
        public static YcsbWorkloadConfig CreateProfileConfig(
            YcsbWorkloadProfile profile,
            int recordCount = 200,
            int operationCount = 500,
            int seed = 101)
        {
            return profile switch
            {
                YcsbWorkloadProfile.WorkloadA => new YcsbWorkloadConfig(
                    RecordCount: recordCount, OperationCount: operationCount,
                    ReadProportion: 0.50, UpdateProportion: 0.50, Distribution: YcsbDistribution.Zipfian, Seed: seed),
                YcsbWorkloadProfile.WorkloadB => new YcsbWorkloadConfig(
                    RecordCount: recordCount, OperationCount: operationCount,
                    ReadProportion: 0.95, UpdateProportion: 0.05, Distribution: YcsbDistribution.Zipfian, Seed: seed),
                YcsbWorkloadProfile.WorkloadC => new YcsbWorkloadConfig(
                    RecordCount: recordCount, OperationCount: operationCount,
                    ReadProportion: 1.00, UpdateProportion: 0.00, Distribution: YcsbDistribution.Zipfian, Seed: seed),
                YcsbWorkloadProfile.WorkloadD => new YcsbWorkloadConfig(
                    RecordCount: recordCount, OperationCount: operationCount,
                    ReadProportion: 0.95, UpdateProportion: 0.00, InsertProportion: 0.05, Distribution: YcsbDistribution.Latest, Seed: seed),
                YcsbWorkloadProfile.WorkloadE => new YcsbWorkloadConfig(
                    RecordCount: recordCount, OperationCount: operationCount,
                    ReadProportion: 0.00, UpdateProportion: 0.00, InsertProportion: 0.05, ScanProportion: 0.95, Distribution: YcsbDistribution.Zipfian, Seed: seed),
                YcsbWorkloadProfile.WorkloadF => new YcsbWorkloadConfig(
                    RecordCount: recordCount, OperationCount: operationCount,
                    ReadProportion: 0.50, UpdateProportion: 0.00, ReadModifyWriteProportion: 0.50, Distribution: YcsbDistribution.Zipfian, Seed: seed),
                _ => throw new ArgumentOutOfRangeException(nameof(profile), profile, "Specify a built-in YCSB workload profile (A-F).")
            };
        }

        public static void ValidateConfig(YcsbWorkloadConfig config)
        {
            ArgumentNullException.ThrowIfNull(config);
            if (config.RecordCount <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(config), "RecordCount must be positive.");
            }

            if (config.OperationCount <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(config), "OperationCount must be positive.");
            }

            if (config.MaxScanLength <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(config), "MaxScanLength must be positive.");
            }

            if (config.ValueSizeBytes <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(config), "ValueSizeBytes must be positive.");
            }

            if (config.ZipfianTheta <= 0.0 || config.ZipfianTheta >= 1.5)
            {
                throw new ArgumentOutOfRangeException(nameof(config), "ZipfianTheta must be in (0, 1.5).");
            }

            if (string.IsNullOrWhiteSpace(config.KeyPrefix))
            {
                throw new ArgumentException("KeyPrefix cannot be empty or whitespace.", nameof(config));
            }

            double sum = config.ReadProportion + config.UpdateProportion + config.InsertProportion +
                         config.ScanProportion + config.ReadModifyWriteProportion;
            if (sum <= 0.0 || Math.Abs(sum - 1.0) > 0.01)
            {
                throw new ArgumentException("Operation proportions must sum to approximately 1.0.", nameof(config));
            }
        }

        public static double[] BuildZipfianCdf(int itemCount, double theta)
        {
            if (itemCount <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(itemCount), "Item count must be positive.");
            }

            double[] cdf = new double[itemCount];
            double total = 0.0;
            for (int i = 0; i < itemCount; i++)
            {
                total += 1.0 / Math.Pow(i + 1, theta);
                cdf[i] = total;
            }

            for (int i = 0; i < itemCount; i++)
            {
                cdf[i] /= total;
            }

            cdf[itemCount - 1] = 1.0;
            return cdf;
        }

        public static int SampleZipfian(double[] cdf, Random rng)
        {
            ArgumentNullException.ThrowIfNull(cdf);
            ArgumentNullException.ThrowIfNull(rng);
            double u = rng.NextDouble();
            int index = Array.BinarySearch(cdf, u);
            if (index >= 0)
            {
                return index;
            }

            int insertion = ~index;
            return insertion >= cdf.Length ? cdf.Length - 1 : insertion;
        }

        public YcsbWorkloadSummary Run(YcsbWorkloadConfig config, IYcsbTarget? target = null)
        {
            ValidateConfig(config);
            IYcsbTarget executor;
            if (target is null)
            {
                InMemoryYcsbTarget inMemory = new InMemoryYcsbTarget();
                inMemory.Seed(config.KeyPrefix, config.RecordCount, config.ValueSizeBytes);
                executor = inMemory;
            }
            else
            {
                executor = target;
            }

            Random rng = new Random(config.Seed);
            double[] zipfCdf = BuildZipfianCdf(config.RecordCount, config.ZipfianTheta);
            LatencyPercentileTracker tracker = new LatencyPercentileTracker();
            Dictionary<YcsbOperationKind, int> counts = new Dictionary<YcsbOperationKind, int>
            {
                [YcsbOperationKind.Read] = 0,
                [YcsbOperationKind.Update] = 0,
                [YcsbOperationKind.Insert] = 0,
                [YcsbOperationKind.Scan] = 0,
                [YcsbOperationKind.ReadModifyWrite] = 0
            };

            int nextInsertId = config.RecordCount;
            int succeeded = 0;
            int failed = 0;
            Stopwatch overall = Stopwatch.StartNew();
            Stopwatch opWatch = new Stopwatch();

            for (int op = 0; op < config.OperationCount; op++)
            {
                YcsbOperationKind kind = SelectOperationKind(config, rng);
                counts[kind]++;

                byte[] payload = new byte[config.ValueSizeBytes];
                rng.NextBytes(payload);
                string key = FormatKey(config.KeyPrefix, SelectKeyIndex(config, zipfCdf, nextInsertId, rng));

                opWatch.Restart();
                bool ok = kind switch
                {
                    YcsbOperationKind.Read => executor.Read(key),
                    YcsbOperationKind.Update => executor.Update(key, payload),
                    YcsbOperationKind.Insert => executor.Insert(FormatKey(config.KeyPrefix, nextInsertId++), payload),
                    YcsbOperationKind.Scan => executor.Scan(key, rng.Next(1, config.MaxScanLength + 1)),
                    YcsbOperationKind.ReadModifyWrite => executor.ReadModifyWrite(key, payload),
                    _ => false
                };
                opWatch.Stop();

                long micros = Math.Max(1L, (long)(opWatch.Elapsed.TotalMilliseconds * 1000.0));
                tracker.Record(micros);
                if (ok)
                {
                    succeeded++;
                }
                else
                {
                    failed++;
                }
            }

            overall.Stop();
            double elapsedMs = Math.Max(0.001, overall.Elapsed.TotalMilliseconds);
            double opsPerSec = config.OperationCount / (elapsedMs / 1000.0);

            return new YcsbWorkloadSummary(
                TotalOperations: config.OperationCount,
                SucceededOperations: succeeded,
                FailedOperations: failed,
                ElapsedMilliseconds: elapsedMs,
                ThroughputOpsPerSec: opsPerSec,
                CountsByKind: counts,
                Latency: tracker.Snapshot());
        }

        private static YcsbOperationKind SelectOperationKind(YcsbWorkloadConfig config, Random rng)
        {
            double roll = rng.NextDouble();
            if (roll < config.ReadProportion)
            {
                return YcsbOperationKind.Read;
            }

            roll -= config.ReadProportion;
            if (roll < config.UpdateProportion)
            {
                return YcsbOperationKind.Update;
            }

            roll -= config.UpdateProportion;
            if (roll < config.InsertProportion)
            {
                return YcsbOperationKind.Insert;
            }

            roll -= config.InsertProportion;
            if (roll < config.ScanProportion)
            {
                return YcsbOperationKind.Scan;
            }

            return YcsbOperationKind.ReadModifyWrite;
        }

        private static int SelectKeyIndex(YcsbWorkloadConfig config, double[] zipfCdf, int currentMaxKey, Random rng)
        {
            return config.Distribution switch
            {
                YcsbDistribution.Uniform => rng.Next(currentMaxKey),
                YcsbDistribution.Zipfian => SampleZipfian(zipfCdf, rng),
                YcsbDistribution.Latest => Math.Max(0, currentMaxKey - 1 - SampleZipfian(zipfCdf, rng)),
                _ => rng.Next(currentMaxKey)
            };
        }

        private static string FormatKey(string prefix, int index) => $"{prefix}{index:D8}";
    }
}
