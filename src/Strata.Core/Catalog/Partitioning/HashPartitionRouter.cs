using System;
using System.Collections.Generic;
using Strata.Core.Catalog;
using Strata.Core.Engine;
using Strata.Core.Index;
using Strata.Core.Storage;

namespace Strata.Core.Catalog.Partitioning;

public sealed record HashRoutingResult(
    int BucketIndex,
    ulong HashCode,
    PartitionDefinition Partition);

public sealed record HashDistributionReport(
    int BucketCount,
    int TotalKeys,
    IReadOnlyDictionary<int, int> BucketCounts,
    int MinBucketSize,
    int MaxBucketSize,
    double SkewRatio);

public sealed record BucketRebalanceMove(
    DbValue Key,
    int SourceBucket,
    int TargetBucket);

/// <summary>
/// Roteador determinístico de partições HASH utilizando FNV-1a 64-bit com mistura
/// SplitMix64, suporte a Jump Consistent Hash e planejamento de rebalanceamento.
/// </summary>
public sealed class HashPartitionRouter
{
    private readonly PartitionMetadataStore _store;
    private readonly uint _seed;

    public HashPartitionRouter(PartitionMetadataStore store, uint seed = 0x9E3779B9u)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _seed = seed;
    }

    public ulong ComputeStableHash64(DbValue key)
    {
        ArgumentNullException.ThrowIfNull(key);
        DbValue normalized = NormalizeForHash(key);
        byte[] encoded = CompositeKeyEncoder.Encode(new[] { normalized });
        return HashBytes64(encoded);
    }

    public ulong ComputeCompositeHash64(IReadOnlyList<DbValue> keyComponents)
    {
        ArgumentNullException.ThrowIfNull(keyComponents);
        DbValue[] normalized = new DbValue[keyComponents.Count];
        for (int i = 0; i < keyComponents.Count; i++)
        {
            normalized[i] = NormalizeForHash(keyComponents[i]);
        }
        return HashBytes64(CompositeKeyEncoder.Encode(normalized));
    }

    public int ComputeBucketIndex(DbValue key, int bucketCount)
    {
        if (bucketCount <= 0)
        {
            throw new StrataStorageException("ST2301", "Quantidade de buckets deve ser positiva.");
        }
        ulong hash = ComputeStableHash64(key);
        return (int)(hash % (ulong)bucketCount);
    }

    public int ComputeJumpConsistentBucket(ulong keyHash, int bucketCount)
    {
        if (bucketCount <= 0)
        {
            throw new StrataStorageException("ST2301", "Quantidade de buckets deve ser positiva.");
        }
        long b = -1;
        long j = 0;
        ulong h = keyHash;
        while (j < bucketCount)
        {
            b = j;
            h = unchecked(h * 2862933555777941757UL + 1UL);
            j = (long)((b + 1) * ((double)(1L << 31) / ((h >> 33) + 1)));
        }
        return (int)b;
    }

    public HashRoutingResult RouteKey(string tableName, DbValue key)
    {
        ArgumentNullException.ThrowIfNull(key);
        PartitionedTableMetadata meta = ValidateHashTable(tableName);
        if (!key.IsNull && key.Type != meta.KeyType)
        {
            throw new StrataStorageException("ST2302", $"Chave HASH espera {meta.KeyType}, recebido {key.Type}.");
        }

        ulong hash = ComputeStableHash64(key);
        int bucket = (int)(hash % (ulong)meta.BucketCount);
        PartitionDefinition? target = FindBucketPartition(meta, bucket);
        if (target is null || target.Status == PartitionStatus.Detached)
        {
            throw new StrataStorageException("ST2303", $"Bucket {bucket} da tabela '{meta.TableName}' não existe ou está desconectado.");
        }
        return new HashRoutingResult(bucket, hash, target);
    }

    public HashRoutingResult RouteForInsert(string tableName, DbValue key)
    {
        HashRoutingResult result = RouteKey(tableName, key);
        if (result.Partition.Status != PartitionStatus.Active)
        {
            throw new StrataStorageException("ST2304", $"Partição '{result.Partition.PartitionName}' está em modo {result.Partition.Status} e não aceita inserções.");
        }
        return result;
    }

    public HashDistributionReport AnalyzeBucketDistribution(string tableName, IReadOnlyList<DbValue> sampleKeys)
    {
        ArgumentNullException.ThrowIfNull(sampleKeys);
        PartitionedTableMetadata meta = ValidateHashTable(tableName);
        Dictionary<int, int> counts = new(meta.BucketCount);
        for (int b = 0; b < meta.BucketCount; b++)
        {
            counts[b] = 0;
        }

        foreach (DbValue key in sampleKeys)
        {
            if (!key.IsNull && key.Type != meta.KeyType)
            {
                throw new StrataStorageException("ST2302", $"Amostra HASH espera {meta.KeyType}, recebido {key.Type}.");
            }
            int bucket = ComputeBucketIndex(key, meta.BucketCount);
            counts[bucket] += 1;
        }

        int minCount = int.MaxValue;
        int maxCount = 0;
        foreach (int c in counts.Values)
        {
            if (c < minCount) minCount = c;
            if (c > maxCount) maxCount = c;
        }
        if (sampleKeys.Count == 0)
        {
            minCount = 0;
        }

        double mean = sampleKeys.Count == 0 ? 0.0 : (double)sampleKeys.Count / meta.BucketCount;
        double skew = mean <= 0.0 ? 1.0 : maxCount / mean;
        return new HashDistributionReport(meta.BucketCount, sampleKeys.Count, counts, minCount, maxCount, skew);
    }

    public IReadOnlyList<BucketRebalanceMove> PlanRebalanceMoves(
        IReadOnlyList<DbValue> existingKeys,
        int currentBuckets,
        int targetBuckets,
        bool useJumpConsistentHash = false)
    {
        ArgumentNullException.ThrowIfNull(existingKeys);
        if (currentBuckets <= 0 || targetBuckets <= 0)
        {
            throw new StrataStorageException("ST2301", "Quantidade de buckets atual e alvo devem ser positivas.");
        }
        if (currentBuckets == targetBuckets)
        {
            return Array.Empty<BucketRebalanceMove>();
        }

        List<BucketRebalanceMove> moves = new();
        foreach (DbValue key in existingKeys)
        {
            ulong hash = ComputeStableHash64(key);
            int src = useJumpConsistentHash
                ? ComputeJumpConsistentBucket(hash, currentBuckets)
                : (int)(hash % (ulong)currentBuckets);
            int dst = useJumpConsistentHash
                ? ComputeJumpConsistentBucket(hash, targetBuckets)
                : (int)(hash % (ulong)targetBuckets);
            if (src != dst)
            {
                moves.Add(new BucketRebalanceMove(key, src, dst));
            }
        }
        return moves;
    }

    private PartitionedTableMetadata ValidateHashTable(string tableName)
    {
        PartitionedTableMetadata meta = _store.GetTableOrThrow(tableName);
        if (meta.Strategy != PartitionStrategy.Hash)
        {
            throw new StrataStorageException("ST2300", $"Tabela '{meta.TableName}' utiliza estratégia {meta.Strategy}, não HASH.");
        }
        return meta;
    }

    private static PartitionDefinition? FindBucketPartition(PartitionedTableMetadata meta, int bucketIndex)
    {
        foreach (PartitionDefinition part in meta.Partitions)
        {
            if (part.Ordinal == bucketIndex)
            {
                return part;
            }
        }
        return null;
    }

    private static DbValue NormalizeForHash(DbValue key) =>
        key.Type == ColumnType.Real && !key.IsNull && key.RealValue == 0.0 ? DbValue.FromReal(0.0) : key;

    private ulong HashBytes64(ReadOnlySpan<byte> bytes)
    {
        const ulong offsetBasis = 14695981039346656037UL;
        const ulong fnvPrime = 1099511628211UL;
        ulong hash = offsetBasis ^ _seed;
        foreach (byte b in bytes)
        {
            hash ^= b;
            hash *= fnvPrime;
        }
        hash ^= hash >> 33;
        hash *= 0xff51afd7ed558ccdUL;
        hash ^= hash >> 33;
        hash *= 0xc4ceb9fe1a85ec53UL;
        hash ^= hash >> 33;
        return hash;
    }
}
