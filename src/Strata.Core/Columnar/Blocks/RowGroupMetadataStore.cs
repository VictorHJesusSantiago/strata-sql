using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Columnar.Blocks;

public sealed record ColumnChunkDescriptor(
    int ColumnId,
    string ColumnName,
    ColumnValueType ValueType,
    long FileOffset,
    int ByteLength,
    int RowCount,
    int NullCount,
    uint Checksum,
    ColumnSegmentStats Stats);

public sealed record RowGroupDescriptor(
    int RowGroupId,
    long StartRowOffset,
    int RowCount,
    long TotalByteSize,
    DateTimeOffset CreatedUtc,
    bool IsTombstoned,
    IReadOnlyList<ColumnChunkDescriptor> Chunks);

public sealed record ColumnStorageMetric(
    int ColumnId,
    string ColumnName,
    long TotalBytes,
    long TotalRows,
    long TotalNulls,
    double NullRatio);

public sealed record StorageCatalogSummary(
    int ActiveRowGroupCount,
    int TombstonedRowGroupCount,
    long ActiveRowCount,
    long ActiveByteSize,
    IReadOnlyList<ColumnStorageMetric> ColumnMetrics);

public sealed class RowGroupMetadataStore
{
    private readonly object _sync = new();
    private readonly Dictionary<int, RowGroupDescriptor> _groups = new();

    public void RegisterRowGroup(RowGroupDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        if (descriptor.RowGroupId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(descriptor), "Row group ID must be non-negative.");
        }

        if (descriptor.StartRowOffset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(descriptor), "Start row offset must be non-negative.");
        }

        if (descriptor.RowCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(descriptor), "Row count cannot be negative.");
        }

        if (descriptor.Chunks is null || descriptor.Chunks.Count == 0)
        {
            throw new ArgumentException("Row group must contain at least one column chunk.", nameof(descriptor));
        }

        var seenColumns = new HashSet<int>();
        foreach (ColumnChunkDescriptor chunk in descriptor.Chunks)
        {
            if (chunk is null)
            {
                throw new ArgumentException("Column chunk descriptor cannot be null.", nameof(descriptor));
            }

            if (!seenColumns.Add(chunk.ColumnId))
            {
                throw new ArgumentException($"Duplicate column ID {chunk.ColumnId} in row group {descriptor.RowGroupId}.", nameof(descriptor));
            }

            if (chunk.RowCount != descriptor.RowCount)
            {
                throw new ArgumentException(
                    $"Chunk for column {chunk.ColumnId} has row count {chunk.RowCount}, expected {descriptor.RowCount}.",
                    nameof(descriptor));
            }

            if (chunk.NullCount < 0 || chunk.NullCount > chunk.RowCount)
            {
                throw new ArgumentException($"Invalid null count {chunk.NullCount} for column {chunk.ColumnId}.", nameof(descriptor));
            }
        }

        lock (_sync)
        {
            if (_groups.ContainsKey(descriptor.RowGroupId))
            {
                throw new InvalidOperationException($"Row group {descriptor.RowGroupId} is already registered.");
            }

            long newEnd = descriptor.StartRowOffset + descriptor.RowCount;
            foreach (RowGroupDescriptor existing in _groups.Values)
            {
                if (existing.IsTombstoned)
                {
                    continue;
                }

                long existingEnd = existing.StartRowOffset + existing.RowCount;
                bool overlaps = descriptor.RowCount > 0
                    && existing.RowCount > 0
                    && descriptor.StartRowOffset < existingEnd
                    && existing.StartRowOffset < newEnd;
                if (overlaps)
                {
                    throw new InvalidOperationException(
                        $"Row group {descriptor.RowGroupId} overlaps row range of existing row group {existing.RowGroupId}.");
                }
            }

            _groups[descriptor.RowGroupId] = descriptor;
        }
    }

    public bool TryGetRowGroup(int rowGroupId, out RowGroupDescriptor? descriptor)
    {
        lock (_sync)
        {
            return _groups.TryGetValue(rowGroupId, out descriptor);
        }
    }

    public bool MarkRowGroupTombstoned(int rowGroupId)
    {
        lock (_sync)
        {
            if (!_groups.TryGetValue(rowGroupId, out RowGroupDescriptor? existing))
            {
                return false;
            }

            if (existing.IsTombstoned)
            {
                return false;
            }

            _groups[rowGroupId] = existing with { IsTombstoned = true };
            return true;
        }
    }

    public IReadOnlyList<RowGroupDescriptor> GetActiveRowGroups()
    {
        lock (_sync)
        {
            return _groups.Values
                .Where(g => !g.IsTombstoned)
                .OrderBy(g => g.StartRowOffset)
                .ThenBy(g => g.RowGroupId)
                .ToArray();
        }
    }

    public IReadOnlyList<RowGroupDescriptor> FindCandidatesForInt64Range(int columnId, long? minInclusive, long? maxInclusive)
    {
        if (minInclusive.HasValue && maxInclusive.HasValue && minInclusive.Value > maxInclusive.Value)
        {
            return Array.Empty<RowGroupDescriptor>();
        }

        return FilterActiveByChunk(columnId, chunk =>
        {
            if (!chunk.Stats.HasNonNullValues || !chunk.Stats.MinInt64.HasValue || !chunk.Stats.MaxInt64.HasValue)
            {
                return false;
            }

            if (minInclusive.HasValue && chunk.Stats.MaxInt64.Value < minInclusive.Value) return false;
            if (maxInclusive.HasValue && chunk.Stats.MinInt64.Value > maxInclusive.Value) return false;
            return true;
        });
    }

    public IReadOnlyList<RowGroupDescriptor> FindCandidatesForDoubleRange(int columnId, double? minInclusive, double? maxInclusive)
    {
        if (minInclusive.HasValue && maxInclusive.HasValue && minInclusive.Value > maxInclusive.Value)
        {
            return Array.Empty<RowGroupDescriptor>();
        }

        return FilterActiveByChunk(columnId, chunk =>
        {
            if (!chunk.Stats.HasNonNullValues || !chunk.Stats.MinDouble.HasValue || !chunk.Stats.MaxDouble.HasValue)
            {
                return false;
            }

            if (minInclusive.HasValue && chunk.Stats.MaxDouble.Value < minInclusive.Value) return false;
            if (maxInclusive.HasValue && chunk.Stats.MinDouble.Value > maxInclusive.Value) return false;
            return true;
        });
    }

    public IReadOnlyList<RowGroupDescriptor> FindCandidatesForStringRange(int columnId, string? minInclusive, string? maxInclusive)
    {
        if (minInclusive is not null && maxInclusive is not null && string.CompareOrdinal(minInclusive, maxInclusive) > 0)
        {
            return Array.Empty<RowGroupDescriptor>();
        }

        return FilterActiveByChunk(columnId, chunk =>
        {
            if (!chunk.Stats.HasNonNullValues || chunk.Stats.MinString is null || chunk.Stats.MaxString is null)
            {
                return false;
            }

            if (minInclusive is not null && string.CompareOrdinal(chunk.Stats.MaxString, minInclusive) < 0) return false;
            if (maxInclusive is not null && string.CompareOrdinal(chunk.Stats.MinString, maxInclusive) > 0) return false;
            return true;
        });
    }

    public IReadOnlyList<RowGroupDescriptor> FindCandidatesForNullFilter(int columnId, bool requireNullsPresent)
    {
        return FilterActiveByChunk(columnId, chunk =>
            requireNullsPresent ? chunk.NullCount > 0 : chunk.NullCount < chunk.RowCount);
    }

    public StorageCatalogSummary ComputeStorageSummary()
    {
        lock (_sync)
        {
            int activeGroups = 0;
            int tombstonedGroups = 0;
            long activeRows = 0;
            long activeBytes = 0;
            var perColumn = new Dictionary<int, (string Name, long Bytes, long Rows, long Nulls)>();

            foreach (RowGroupDescriptor group in _groups.Values)
            {
                if (group.IsTombstoned)
                {
                    tombstonedGroups++;
                    continue;
                }

                activeGroups++;
                activeRows += group.RowCount;
                activeBytes += group.TotalByteSize;

                foreach (ColumnChunkDescriptor chunk in group.Chunks)
                {
                    if (!perColumn.TryGetValue(chunk.ColumnId, out var acc))
                    {
                        acc = (chunk.ColumnName, 0, 0, 0);
                    }

                    perColumn[chunk.ColumnId] = (
                        acc.Name,
                        acc.Bytes + chunk.ByteLength,
                        acc.Rows + chunk.RowCount,
                        acc.Nulls + chunk.NullCount);
                }
            }

            ColumnStorageMetric[] metrics = perColumn
                .OrderBy(kvp => kvp.Key)
                .Select(kvp =>
                {
                    double nullRatio = kvp.Value.Rows == 0 ? 0.0 : (double)kvp.Value.Nulls / kvp.Value.Rows;
                    return new ColumnStorageMetric(kvp.Key, kvp.Value.Name, kvp.Value.Bytes, kvp.Value.Rows, kvp.Value.Nulls, nullRatio);
                })
                .ToArray();

            return new StorageCatalogSummary(activeGroups, tombstonedGroups, activeRows, activeBytes, metrics);
        }
    }

    private IReadOnlyList<RowGroupDescriptor> FilterActiveByChunk(int columnId, Func<ColumnChunkDescriptor, bool> predicate)
    {
        lock (_sync)
        {
            var matches = new List<RowGroupDescriptor>();
            foreach (RowGroupDescriptor group in _groups.Values.Where(g => !g.IsTombstoned).OrderBy(g => g.StartRowOffset))
            {
                ColumnChunkDescriptor? chunk = group.Chunks.FirstOrDefault(c => c.ColumnId == columnId);
                if (chunk is not null && predicate(chunk))
                {
                    matches.Add(group);
                }
            }

            return matches;
        }
    }
}
