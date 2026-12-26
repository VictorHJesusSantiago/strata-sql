using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Text.Json;
using Strata.Core.Catalog;
using Strata.Core.Engine;
using Strata.Core.Storage;

namespace Strata.Core.Catalog.Partitioning;

public enum PartitionStrategy
{
    Range = 1,
    Hash = 2,
    List = 3
}

public enum PartitionStatus
{
    Active = 1,
    Detached = 2,
    ReadOnly = 3
}

public sealed record PartitionDefinition(
    string PartitionName,
    string TableName,
    int Ordinal,
    int FirstDataPageId,
    PartitionStatus Status,
    DbValue? LowerBoundInclusive = null,
    DbValue? UpperBoundExclusive = null,
    IReadOnlyList<DbValue>? ExplicitValues = null,
    bool IsDefaultPartition = false,
    long EstimatedRowCount = 0);

public sealed record PartitionedTableMetadata(
    string TableName,
    string PartitionKeyColumn,
    ColumnType KeyType,
    PartitionStrategy Strategy,
    int BucketCount,
    IReadOnlyList<PartitionDefinition> Partitions);

/// <summary>
/// Repositório de metadados de particionamento (Range, Hash e List) com validação
/// de invariantes estruturais, ciclo de vida de partições e persistência em páginas.
/// </summary>
public sealed class PartitionMetadataStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    private readonly Dictionary<string, PartitionedTableMetadata> _tables = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyCollection<PartitionedTableMetadata> Tables => _tables.Values;

    public void RegisterPartitionedTable(
        TableSchema schema,
        string partitionKeyColumn,
        PartitionStrategy strategy,
        int bucketCount = 0)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ColumnDefinition? col = schema.Columns.FirstOrDefault(
            c => string.Equals(c.Name, partitionKeyColumn, StringComparison.OrdinalIgnoreCase));
        if (col is null)
        {
            throw new StrataStorageException("ST2101", $"Coluna chave '{partitionKeyColumn}' não existe na tabela '{schema.Name}'.");
        }
        RegisterPartitionedTable(schema.Name, col.Name, col.Type, strategy, bucketCount);
    }

    public void RegisterPartitionedTable(
        string tableName,
        string partitionKeyColumn,
        ColumnType keyType,
        PartitionStrategy strategy,
        int bucketCount = 0)
    {
        if (string.IsNullOrWhiteSpace(tableName) || string.IsNullOrWhiteSpace(partitionKeyColumn))
        {
            throw new StrataStorageException("ST2102", "Nome da tabela e coluna chave de particionamento são obrigatórios.");
        }
        if (_tables.ContainsKey(tableName))
        {
            throw new StrataStorageException("ST2103", $"Tabela '{tableName}' já possui configuração de particionamento.");
        }
        if (strategy == PartitionStrategy.Hash && bucketCount < 1)
        {
            throw new StrataStorageException("ST2104", "Particionamento HASH exige pelo menos 1 bucket.");
        }
        if (strategy != PartitionStrategy.Hash && bucketCount < 0)
        {
            throw new StrataStorageException("ST2104", "BucketCount não pode ser negativo.");
        }

        _tables[tableName] = new PartitionedTableMetadata(
            tableName.Trim(),
            partitionKeyColumn.Trim(),
            keyType,
            strategy,
            strategy == PartitionStrategy.Hash ? bucketCount : 0,
            Array.Empty<PartitionDefinition>());
    }

    public void AddPartition(string tableName, PartitionDefinition partition)
    {
        ArgumentNullException.ThrowIfNull(partition);
        PartitionedTableMetadata meta = GetTableOrThrow(tableName);
        if (string.IsNullOrWhiteSpace(partition.PartitionName))
        {
            throw new StrataStorageException("ST2105", "Nome da partição não pode ser vazio.");
        }
        if (partition.Ordinal < 0 || partition.FirstDataPageId < 0)
        {
            throw new StrataStorageException("ST2105", $"Ordinal ({partition.Ordinal}) e página inicial ({partition.FirstDataPageId}) devem ser não negativos.");
        }
        if (meta.Partitions.Any(p => string.Equals(p.PartitionName, partition.PartitionName, StringComparison.OrdinalIgnoreCase)))
        {
            throw new StrataStorageException("ST2106", $"Partição '{partition.PartitionName}' já existe na tabela '{meta.TableName}'.");
        }

        ValidatePartitionForStrategy(meta, partition);
        PartitionDefinition normalized = partition with
        {
            PartitionName = partition.PartitionName.Trim(),
            TableName = meta.TableName,
            EstimatedRowCount = Math.Max(0, partition.EstimatedRowCount)
        };

        List<PartitionDefinition> updated = new(meta.Partitions) { normalized };
        PartitionDefinition[] ordered = updated
            .OrderBy(p => p.IsDefaultPartition ? 1 : 0)
            .ThenBy(p => p.Ordinal)
            .ThenBy(p => p.PartitionName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        _tables[meta.TableName] = meta with { Partitions = ordered };
    }

    public PartitionDefinition DetachPartition(string tableName, string partitionName) =>
        UpdatePartition(tableName, partitionName, p =>
            p.Status == PartitionStatus.Detached
                ? throw new StrataStorageException("ST2109", $"Partição '{partitionName}' já está desconectada.")
                : p with { Status = PartitionStatus.Detached });

    public PartitionDefinition AttachPartition(string tableName, string partitionName) =>
        UpdatePartition(tableName, partitionName, p => p with { Status = PartitionStatus.Active });

    public PartitionDefinition SetPartitionReadOnly(string tableName, string partitionName, bool readOnly) =>
        UpdatePartition(tableName, partitionName, p =>
            p.Status == PartitionStatus.Detached
                ? throw new StrataStorageException("ST2109", $"Partição desconectada '{partitionName}' não pode alterar modo de leitura.")
                : p with { Status = readOnly ? PartitionStatus.ReadOnly : PartitionStatus.Active });

    public PartitionDefinition UpdateEstimatedRowCount(string tableName, string partitionName, long rowCount)
    {
        if (rowCount < 0)
        {
            throw new StrataStorageException("ST2110", "Contagem estimada de linhas não pode ser negativa.");
        }
        return UpdatePartition(tableName, partitionName, p => p with { EstimatedRowCount = rowCount });
    }

    public bool DropPartition(string tableName, string partitionName, bool force = false)
    {
        PartitionedTableMetadata meta = GetTableOrThrow(tableName);
        int idx = FindPartitionIndex(meta, partitionName);
        if (idx < 0)
        {
            return false;
        }
        if (!force && meta.Partitions[idx].Status != PartitionStatus.Detached)
        {
            throw new StrataStorageException("ST2111", $"Desconecte a partição '{partitionName}' antes de removê-la.");
        }

        List<PartitionDefinition> updated = new(meta.Partitions);
        updated.RemoveAt(idx);
        _tables[meta.TableName] = meta with { Partitions = updated.ToArray() };
        return true;
    }

    public bool TryGetTable(string tableName, [NotNullWhen(true)] out PartitionedTableMetadata? metadata) =>
        _tables.TryGetValue(tableName, out metadata);

    public PartitionedTableMetadata GetTableOrThrow(string tableName)
    {
        if (!_tables.TryGetValue(tableName, out PartitionedTableMetadata? meta) || meta is null)
        {
            throw new StrataStorageException("ST2112", $"Tabela particionada '{tableName}' não encontrada.");
        }
        return meta;
    }

    public IReadOnlyList<PartitionDefinition> GetReadablePartitions(string tableName) =>
        GetTableOrThrow(tableName).Partitions.Where(p => p.Status != PartitionStatus.Detached).ToArray();

    public IReadOnlyList<PartitionDefinition> GetWritablePartitions(string tableName) =>
        GetTableOrThrow(tableName).Partitions.Where(p => p.Status == PartitionStatus.Active).ToArray();

    public byte[] SerializeToBytes() => JsonSerializer.SerializeToUtf8Bytes(_tables.Values.ToArray(), JsonOptions);

    public static PartitionMetadataStore DeserializeFromBytes(ReadOnlySpan<byte> payload)
    {
        PartitionedTableMetadata[]? loaded = JsonSerializer.Deserialize<PartitionedTableMetadata[]>(payload, JsonOptions);
        if (loaded is null)
        {
            throw new StrataStorageException("ST2113", "Metadados de particionamento corrompidos.");
        }
        PartitionMetadataStore store = new();
        foreach (PartitionedTableMetadata meta in loaded)
        {
            store._tables[meta.TableName] = meta;
        }
        return store;
    }

    public PageId SaveTo(PageManager pages, PageId targetPage)
    {
        ArgumentNullException.ThrowIfNull(pages);
        byte[] payload = SerializeToBytes();
        if (payload.Length + SlottedPage.HeaderSize + SlottedPage.SlotEntrySize > PageManager.PageSize)
        {
            throw new StrataStorageException("ST2114", "Metadados de particionamento excederam o tamanho da página.");
        }
        PageId pageId = targetPage.IsValid ? targetPage : pages.AllocatePage();
        SlottedPage page = SlottedPage.InitializeNew();
        if (!page.TryInsert(payload, out _))
        {
            throw new StrataStorageException("ST2114", "Falha ao gravar metadados de particionamento na página.");
        }
        pages.WritePage(pageId, page.RawBytes);
        return pageId;
    }

    public static PartitionMetadataStore LoadFrom(PageManager pages, PageId rootPage)
    {
        ArgumentNullException.ThrowIfNull(pages);
        if (!rootPage.IsValid)
        {
            return new PartitionMetadataStore();
        }
        byte[] buffer = new byte[PageManager.PageSize];
        pages.ReadPage(rootPage, buffer);
        SlottedPage page = new(buffer);
        return page.TryGetRecord(0, out ReadOnlySpan<byte> payload) ? DeserializeFromBytes(payload) : new PartitionMetadataStore();
    }

    public static int CompareKeyValues(DbValue left, DbValue right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        if (left.IsNull && right.IsNull) return 0;
        if (left.IsNull) return -1;
        if (right.IsNull) return 1;
        if (left.Type != right.Type)
        {
            throw new StrataStorageException("ST2115", $"Tipos incompatíveis na comparação de partição: {left.Type} vs {right.Type}.");
        }
        return left.Type switch
        {
            ColumnType.Int => left.IntValue.CompareTo(right.IntValue),
            ColumnType.Real => left.RealValue.CompareTo(right.RealValue),
            ColumnType.Text => string.Compare(left.TextValue ?? string.Empty, right.TextValue ?? string.Empty, StringComparison.Ordinal),
            ColumnType.Bool => left.BoolValue.CompareTo(right.BoolValue),
            _ => throw new StrataStorageException("ST2115", $"Tipo de chave não suportado: {left.Type}.")
        };
    }

    public static bool AreKeyValuesEqual(DbValue left, DbValue right) =>
        (left.IsNull && right.IsNull) || (!left.IsNull && !right.IsNull && left.Type == right.Type && CompareKeyValues(left, right) == 0);

    private PartitionDefinition UpdatePartition(string tableName, string partitionName, Func<PartitionDefinition, PartitionDefinition> transform)
    {
        PartitionedTableMetadata meta = GetTableOrThrow(tableName);
        int idx = FindPartitionIndex(meta, partitionName);
        if (idx < 0)
        {
            throw new StrataStorageException("ST2116", $"Partição '{partitionName}' não encontrada na tabela '{meta.TableName}'.");
        }
        PartitionDefinition updatedEntry = transform(meta.Partitions[idx]);
        PartitionDefinition[] copy = meta.Partitions.ToArray();
        copy[idx] = updatedEntry;
        _tables[meta.TableName] = meta with { Partitions = copy };
        return updatedEntry;
    }

    private static int FindPartitionIndex(PartitionedTableMetadata meta, string partitionName)
    {
        for (int i = 0; i < meta.Partitions.Count; i++)
        {
            if (string.Equals(meta.Partitions[i].PartitionName, partitionName, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }
        return -1;
    }

    private static void ValidatePartitionForStrategy(PartitionedTableMetadata meta, PartitionDefinition candidate)
    {
        if (candidate.IsDefaultPartition && meta.Strategy == PartitionStrategy.Hash)
        {
            throw new StrataStorageException("ST2107", "Particionamento HASH não suporta partição DEFAULT.");
        }
        if (candidate.IsDefaultPartition && meta.Partitions.Any(p => p.IsDefaultPartition))
        {
            throw new StrataStorageException("ST2107", $"Tabela '{meta.TableName}' já possui uma partição DEFAULT.");
        }

        switch (meta.Strategy)
        {
            case PartitionStrategy.Hash:
                if (candidate.Ordinal >= meta.BucketCount || meta.Partitions.Any(p => p.Ordinal == candidate.Ordinal))
                {
                    throw new StrataStorageException("ST2108", $"Bucket {candidate.Ordinal} inválido ou duplicado para {meta.BucketCount} buckets.");
                }
                break;
            case PartitionStrategy.Range when !candidate.IsDefaultPartition:
                ValidateTypedNonNull(candidate.LowerBoundInclusive, meta.KeyType, "limite inferior");
                ValidateTypedNonNull(candidate.UpperBoundExclusive, meta.KeyType, "limite superior");
                if (candidate.LowerBoundInclusive is not null && candidate.UpperBoundExclusive is not null &&
                    CompareKeyValues(candidate.LowerBoundInclusive, candidate.UpperBoundExclusive) >= 0)
                {
                    throw new StrataStorageException("ST2108", "Limite inferior da partição RANGE deve ser menor que o limite superior.");
                }
                if (meta.Partitions.Any(p => !p.IsDefaultPartition && RangesOverlap(p, candidate)))
                {
                    throw new StrataStorageException("ST2108", $"Faixa da partição '{candidate.PartitionName}' sobrepõe uma partição existente.");
                }
                break;
            case PartitionStrategy.List when !candidate.IsDefaultPartition:
                if (candidate.ExplicitValues is null || candidate.ExplicitValues.Count == 0)
                {
                    throw new StrataStorageException("ST2108", $"Partição LIST '{candidate.PartitionName}' exige ao menos um valor explícito.");
                }
                for (int i = 0; i < candidate.ExplicitValues.Count; i++)
                {
                    DbValue val = candidate.ExplicitValues[i];
                    if (!val.IsNull && val.Type != meta.KeyType)
                    {
                        throw new StrataStorageException("ST2108", $"Valor da lista espera tipo {meta.KeyType}, recebido {val.Type}.");
                    }
                    for (int j = i + 1; j < candidate.ExplicitValues.Count; j++)
                    {
                        if (AreKeyValuesEqual(val, candidate.ExplicitValues[j]))
                        {
                            throw new StrataStorageException("ST2108", $"Valor duplicado na definição da partição '{candidate.PartitionName}'.");
                        }
                    }
                    if (meta.Partitions.Any(p => !p.IsDefaultPartition && p.ExplicitValues is not null &&
                        p.ExplicitValues.Any(existing => AreKeyValuesEqual(existing, val))))
                    {
                        throw new StrataStorageException("ST2108", $"Valor '{val.FormatDisplay()}' já pertence a outra partição LIST.");
                    }
                }
                break;
        }
    }

    private static void ValidateTypedNonNull(DbValue? bound, ColumnType expectedType, string label)
    {
        if (bound is null) return;
        if (bound.IsNull || bound.Type != expectedType)
        {
            throw new StrataStorageException("ST2108", $"O {label} da partição deve ser {expectedType} não nulo.");
        }
    }

    private static bool RangesOverlap(PartitionDefinition a, PartitionDefinition b)
    {
        bool aBeforeB = a.UpperBoundExclusive is not null && b.LowerBoundInclusive is not null &&
                        CompareKeyValues(a.UpperBoundExclusive, b.LowerBoundInclusive) <= 0;
        bool bBeforeA = b.UpperBoundExclusive is not null && a.LowerBoundInclusive is not null &&
                        CompareKeyValues(b.UpperBoundExclusive, a.LowerBoundInclusive) <= 0;
        return !aBeforeB && !bBeforeA;
    }
}
