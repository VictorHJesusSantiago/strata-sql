using System;
using System.Collections.Generic;
using Strata.Core.Catalog;
using Strata.Core.Engine;
using Strata.Core.Storage;

namespace Strata.Core.Catalog.Partitioning;

public sealed record RangeRoutingResult(
    PartitionDefinition Partition,
    bool IsDefaultFallback,
    int ComparisonsPerformed);

public sealed record RangeGap(
    DbValue? LowerBoundInclusive,
    DbValue? UpperBoundExclusive);

/// <summary>
/// Roteador de partições por faixa (RANGE) utilizando busca binária em intervalos
/// semi-abertos [LowerBoundInclusive, UpperBoundExclusive) e análise de lacunas.
/// </summary>
public sealed class RangePartitionRouter
{
    private readonly PartitionMetadataStore _store;

    public RangePartitionRouter(PartitionMetadataStore store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    public RangeRoutingResult RouteKey(string tableName, DbValue key)
    {
        ArgumentNullException.ThrowIfNull(key);
        List<PartitionDefinition> ranges = GetSortedRangePartitions(tableName, out PartitionedTableMetadata meta, out PartitionDefinition? defaultPart);
        if (!key.IsNull && key.Type != meta.KeyType)
        {
            throw new StrataStorageException("ST2201", $"Chave de roteamento espera {meta.KeyType}, recebido {key.Type}.");
        }

        if (key.IsNull)
        {
            return defaultPart is not null
                ? new RangeRoutingResult(defaultPart, IsDefaultFallback: true, ComparisonsPerformed: 0)
                : throw new StrataStorageException("ST2202", $"Chave NULL não possui partição RANGE ou DEFAULT na tabela '{meta.TableName}'.");
        }

        int lo = 0;
        int hi = ranges.Count - 1;
        int comparisons = 0;

        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) / 2);
            PartitionDefinition candidate = ranges[mid];
            comparisons++;

            if (candidate.LowerBoundInclusive is not null &&
                PartitionMetadataStore.CompareKeyValues(key, candidate.LowerBoundInclusive) < 0)
            {
                hi = mid - 1;
                continue;
            }

            if (candidate.UpperBoundExclusive is not null &&
                PartitionMetadataStore.CompareKeyValues(key, candidate.UpperBoundExclusive) >= 0)
            {
                lo = mid + 1;
                continue;
            }

            return new RangeRoutingResult(candidate, IsDefaultFallback: false, comparisons);
        }

        if (defaultPart is not null)
        {
            return new RangeRoutingResult(defaultPart, IsDefaultFallback: true, comparisons);
        }

        throw new StrataStorageException("ST2202", $"Nenhuma partição RANGE cobre o valor '{key.FormatDisplay()}' na tabela '{meta.TableName}'.");
    }

    public RangeRoutingResult RouteForInsert(string tableName, DbValue key)
    {
        RangeRoutingResult result = RouteKey(tableName, key);
        if (result.Partition.Status != PartitionStatus.Active)
        {
            throw new StrataStorageException("ST2203", $"Partição '{result.Partition.PartitionName}' está em modo {result.Partition.Status} e não aceita inserções.");
        }
        return result;
    }

    public IReadOnlyList<PartitionDefinition> FindPartitionsForRange(
        string tableName,
        DbValue? minKey,
        bool minInclusive,
        DbValue? maxKey,
        bool maxInclusive)
    {
        List<PartitionDefinition> ranges = GetSortedRangePartitions(tableName, out PartitionedTableMetadata meta, out PartitionDefinition? defaultPart);
        ValidateOptionalQueryBound(minKey, meta.KeyType);
        ValidateOptionalQueryBound(maxKey, meta.KeyType);

        if ((minKey is not null && minKey.IsNull) || (maxKey is not null && maxKey.IsNull))
        {
            return Array.Empty<PartitionDefinition>();
        }

        if (minKey is not null && maxKey is not null)
        {
            int cmp = PartitionMetadataStore.CompareKeyValues(minKey, maxKey);
            if (cmp > 0 || (cmp == 0 && (!minInclusive || !maxInclusive)))
            {
                return Array.Empty<PartitionDefinition>();
            }
        }

        List<PartitionDefinition> matched = new();
        foreach (PartitionDefinition part in ranges)
        {
            if (PartitionOverlapsQuery(part, minKey, maxKey, maxInclusive))
            {
                matched.Add(part);
            }
        }

        if (defaultPart is not null && !CoversQueryRangeContiguously(ranges, minKey, maxKey, maxInclusive))
        {
            matched.Add(defaultPart);
        }

        return matched;
    }

    public IReadOnlyList<RangeGap> FindCoverageGaps(string tableName, bool includeOpenEnds = false)
    {
        List<PartitionDefinition> ranges = GetSortedRangePartitions(tableName, out _, out _);
        List<RangeGap> gaps = new();
        if (ranges.Count == 0)
        {
            if (includeOpenEnds)
            {
                gaps.Add(new RangeGap(null, null));
            }
            return gaps;
        }

        if (includeOpenEnds && ranges[0].LowerBoundInclusive is not null)
        {
            gaps.Add(new RangeGap(null, ranges[0].LowerBoundInclusive));
        }

        for (int i = 1; i < ranges.Count; i++)
        {
            DbValue? prevUpper = ranges[i - 1].UpperBoundExclusive;
            DbValue? nextLower = ranges[i].LowerBoundInclusive;
            if (prevUpper is not null && nextLower is not null &&
                PartitionMetadataStore.CompareKeyValues(prevUpper, nextLower) < 0)
            {
                gaps.Add(new RangeGap(prevUpper, nextLower));
            }
        }

        if (includeOpenEnds && ranges[^1].UpperBoundExclusive is not null)
        {
            gaps.Add(new RangeGap(ranges[^1].UpperBoundExclusive, null));
        }
        return gaps;
    }

    public (PartitionDefinition LowerHalf, PartitionDefinition UpperHalf) ComputeSplitBounds(
        PartitionDefinition target,
        DbValue splitPoint,
        string lowerHalfName,
        string upperHalfName,
        int upperHalfPageId)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(splitPoint);
        if (target.IsDefaultPartition)
        {
            throw new StrataStorageException("ST2204", "Partição DEFAULT não pode ser dividida por faixa.");
        }
        if (splitPoint.IsNull || string.IsNullOrWhiteSpace(lowerHalfName) || string.IsNullOrWhiteSpace(upperHalfName) ||
            string.Equals(lowerHalfName.Trim(), upperHalfName.Trim(), StringComparison.OrdinalIgnoreCase) || upperHalfPageId < 0)
        {
            throw new StrataStorageException("ST2204", "Parâmetros inválidos para divisão de partição RANGE.");
        }
        if (target.LowerBoundInclusive is not null &&
            PartitionMetadataStore.CompareKeyValues(splitPoint, target.LowerBoundInclusive) <= 0)
        {
            throw new StrataStorageException("ST2204", "Ponto de divisão deve ser estritamente maior que o limite inferior.");
        }
        if (target.UpperBoundExclusive is not null &&
            PartitionMetadataStore.CompareKeyValues(splitPoint, target.UpperBoundExclusive) >= 0)
        {
            throw new StrataStorageException("ST2204", "Ponto de divisão deve ser estritamente menor que o limite superior.");
        }

        PartitionDefinition lowerHalf = target with
        {
            PartitionName = lowerHalfName.Trim(),
            UpperBoundExclusive = splitPoint,
            EstimatedRowCount = target.EstimatedRowCount / 2
        };
        PartitionDefinition upperHalf = target with
        {
            PartitionName = upperHalfName.Trim(),
            Ordinal = target.Ordinal + 1,
            FirstDataPageId = upperHalfPageId,
            LowerBoundInclusive = splitPoint,
            EstimatedRowCount = target.EstimatedRowCount - (target.EstimatedRowCount / 2)
        };
        return (lowerHalf, upperHalf);
    }

    private List<PartitionDefinition> GetSortedRangePartitions(
        string tableName,
        out PartitionedTableMetadata meta,
        out PartitionDefinition? defaultPart)
    {
        meta = _store.GetTableOrThrow(tableName);
        if (meta.Strategy != PartitionStrategy.Range)
        {
            throw new StrataStorageException("ST2200", $"Tabela '{meta.TableName}' utiliza estratégia {meta.Strategy}, não RANGE.");
        }

        List<PartitionDefinition> ranges = new();
        defaultPart = null;
        foreach (PartitionDefinition part in meta.Partitions)
        {
            if (part.Status == PartitionStatus.Detached) continue;
            if (part.IsDefaultPartition)
            {
                defaultPart = part;
            }
            else
            {
                ranges.Add(part);
            }
        }

        ranges.Sort((a, b) =>
        {
            if (a.LowerBoundInclusive is null && b.LowerBoundInclusive is null) return 0;
            if (a.LowerBoundInclusive is null) return -1;
            if (b.LowerBoundInclusive is null) return 1;
            return PartitionMetadataStore.CompareKeyValues(a.LowerBoundInclusive, b.LowerBoundInclusive);
        });
        return ranges;
    }

    private static void ValidateOptionalQueryBound(DbValue? bound, ColumnType expectedType)
    {
        if (bound is not null && !bound.IsNull && bound.Type != expectedType)
        {
            throw new StrataStorageException("ST2201", $"Limite de consulta espera {expectedType}, recebido {bound.Type}.");
        }
    }

    private static bool PartitionOverlapsQuery(PartitionDefinition part, DbValue? minKey, DbValue? maxKey, bool maxInclusive)
    {
        if (part.UpperBoundExclusive is not null && minKey is not null &&
            PartitionMetadataStore.CompareKeyValues(minKey, part.UpperBoundExclusive) >= 0)
        {
            return false;
        }
        if (part.LowerBoundInclusive is not null && maxKey is not null)
        {
            int cmp = PartitionMetadataStore.CompareKeyValues(maxKey, part.LowerBoundInclusive);
            if (cmp < 0 || (cmp == 0 && !maxInclusive))
            {
                return false;
            }
        }
        return true;
    }

    private static bool CoversQueryRangeContiguously(
        IReadOnlyList<PartitionDefinition> ranges,
        DbValue? minKey,
        DbValue? maxKey,
        bool maxInclusive)
    {
        if (ranges.Count == 0) return false;
        DbValue? cursor = minKey;
        if (cursor is null)
        {
            if (ranges[0].LowerBoundInclusive is not null) return false;
            DbValue? firstUpper = ranges[0].UpperBoundExclusive;
            if (firstUpper is null) return true;
            cursor = firstUpper;
        }

        foreach (PartitionDefinition part in ranges)
        {
            if (part.LowerBoundInclusive is not null &&
                PartitionMetadataStore.CompareKeyValues(part.LowerBoundInclusive, cursor) > 0)
            {
                return false;
            }
            if (part.UpperBoundExclusive is null)
            {
                return true;
            }
            if (PartitionMetadataStore.CompareKeyValues(part.UpperBoundExclusive, cursor) > 0)
            {
                cursor = part.UpperBoundExclusive;
            }
            if (maxKey is not null)
            {
                int cmp = PartitionMetadataStore.CompareKeyValues(cursor, maxKey);
                if (maxInclusive ? cmp > 0 : cmp >= 0)
                {
                    return true;
                }
            }
        }
        return false;
    }
}
