using System;
using System.Collections.Generic;
using Strata.Core.Catalog;
using Strata.Core.Engine;
using Strata.Core.Index;
using Strata.Core.Storage;

namespace Strata.Core.Catalog.Partitioning;

public sealed record ListRoutingResult(
    PartitionDefinition Partition,
    bool MatchedViaDefault);

/// <summary>
/// Roteador de partições por lista de valores discretos (LIST), com resolução exata
/// via chave canônica, fallback seguro para DEFAULT e expansão de cláusulas IN.
/// </summary>
public sealed class ListPartitionRouter
{
    private readonly PartitionMetadataStore _store;

    public ListPartitionRouter(PartitionMetadataStore store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    public ListRoutingResult RouteKey(string tableName, DbValue key)
    {
        ArgumentNullException.ThrowIfNull(key);
        PartitionedTableMetadata meta = ValidateListTable(tableName);
        ValidateKeyType(meta, key);

        (Dictionary<string, PartitionDefinition> explicitOwners, PartitionDefinition? defaultPart) = BuildCanonicalMap(meta);
        string token = CanonicalToken(key);

        if (explicitOwners.TryGetValue(token, out PartitionDefinition? owner))
        {
            if (owner.Status == PartitionStatus.Detached)
            {
                throw new StrataStorageException("ST2402", $"A partição '{owner.PartitionName}' responsável pelo valor '{key.FormatDisplay()}' está desconectada.");
            }
            return new ListRoutingResult(owner, MatchedViaDefault: false);
        }

        if (defaultPart is not null && defaultPart.Status != PartitionStatus.Detached)
        {
            return new ListRoutingResult(defaultPart, MatchedViaDefault: true);
        }

        throw new StrataStorageException("ST2402", $"Nenhuma partição LIST aceita o valor '{key.FormatDisplay()}' na tabela '{meta.TableName}'.");
    }

    public ListRoutingResult RouteForInsert(string tableName, DbValue key)
    {
        ListRoutingResult result = RouteKey(tableName, key);
        if (result.Partition.Status != PartitionStatus.Active)
        {
            throw new StrataStorageException("ST2403", $"Partição '{result.Partition.PartitionName}' está em modo {result.Partition.Status} e não aceita inserções.");
        }
        return result;
    }

    public IReadOnlyList<PartitionDefinition> ResolveInList(string tableName, IReadOnlyList<DbValue> candidateKeys)
    {
        ArgumentNullException.ThrowIfNull(candidateKeys);
        PartitionedTableMetadata meta = ValidateListTable(tableName);
        (Dictionary<string, PartitionDefinition> explicitOwners, PartitionDefinition? defaultPart) = BuildCanonicalMap(meta);

        List<PartitionDefinition> selected = new();
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        foreach (DbValue key in candidateKeys)
        {
            ValidateKeyType(meta, key);
            string token = CanonicalToken(key);
            PartitionDefinition? resolved = null;

            if (explicitOwners.TryGetValue(token, out PartitionDefinition? owner))
            {
                if (owner.Status != PartitionStatus.Detached)
                {
                    resolved = owner;
                }
            }
            else if (defaultPart is not null && defaultPart.Status != PartitionStatus.Detached)
            {
                resolved = defaultPart;
            }

            if (resolved is not null && seen.Add(resolved.PartitionName))
            {
                selected.Add(resolved);
            }
        }

        return selected;
    }

    public IReadOnlyList<DbValue> FindUnmappedValues(string tableName, IReadOnlyList<DbValue> probeValues)
    {
        ArgumentNullException.ThrowIfNull(probeValues);
        PartitionedTableMetadata meta = ValidateListTable(tableName);
        (Dictionary<string, PartitionDefinition> explicitOwners, _) = BuildCanonicalMap(meta);

        List<DbValue> unmapped = new();
        foreach (DbValue val in probeValues)
        {
            ValidateKeyType(meta, val);
            if (!explicitOwners.TryGetValue(CanonicalToken(val), out PartitionDefinition? owner) ||
                owner.Status == PartitionStatus.Detached)
            {
                unmapped.Add(val);
            }
        }
        return unmapped;
    }

    public IReadOnlyList<DbValue> GetAllowedValuesForPartition(string tableName, string partitionName)
    {
        PartitionedTableMetadata meta = ValidateListTable(tableName);
        foreach (PartitionDefinition part in meta.Partitions)
        {
            if (string.Equals(part.PartitionName, partitionName, StringComparison.OrdinalIgnoreCase))
            {
                return part.ExplicitValues ?? Array.Empty<DbValue>();
            }
        }
        throw new StrataStorageException("ST2404", $"Partição '{partitionName}' não encontrada na tabela '{meta.TableName}'.");
    }

    public bool CanDropDefaultPartitionSafely(string tableName, IReadOnlyList<DbValue> existingKeysInDefault)
    {
        ArgumentNullException.ThrowIfNull(existingKeysInDefault);
        return FindUnmappedValues(tableName, existingKeysInDefault).Count == 0;
    }

    private PartitionedTableMetadata ValidateListTable(string tableName)
    {
        PartitionedTableMetadata meta = _store.GetTableOrThrow(tableName);
        if (meta.Strategy != PartitionStrategy.List)
        {
            throw new StrataStorageException("ST2400", $"Tabela '{meta.TableName}' utiliza estratégia {meta.Strategy}, não LIST.");
        }
        return meta;
    }

    private static void ValidateKeyType(PartitionedTableMetadata meta, DbValue key)
    {
        if (!key.IsNull && key.Type != meta.KeyType)
        {
            throw new StrataStorageException("ST2401", $"Chave LIST espera {meta.KeyType}, recebido {key.Type}.");
        }
    }

    private static (Dictionary<string, PartitionDefinition> ExplicitOwners, PartitionDefinition? DefaultPartition) BuildCanonicalMap(
        PartitionedTableMetadata meta)
    {
        Dictionary<string, PartitionDefinition> explicitOwners = new(StringComparer.Ordinal);
        PartitionDefinition? defaultPart = null;

        foreach (PartitionDefinition part in meta.Partitions)
        {
            if (part.IsDefaultPartition)
            {
                defaultPart = part;
                continue;
            }
            if (part.ExplicitValues is null) continue;
            foreach (DbValue val in part.ExplicitValues)
            {
                explicitOwners[CanonicalToken(val)] = part;
            }
        }
        return (explicitOwners, defaultPart);
    }

    private static string CanonicalToken(DbValue key)
    {
        DbValue normalized = key.Type == ColumnType.Real && !key.IsNull && key.RealValue == 0.0
            ? DbValue.FromReal(0.0)
            : key;
        return CompositeKeyEncoder.ToHexPreview(CompositeKeyEncoder.Encode(new[] { normalized }));
    }
}
