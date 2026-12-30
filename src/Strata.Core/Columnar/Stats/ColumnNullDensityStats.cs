using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Columnar.Stats
{
    public sealed record RowGroupNullStat(
        int RowGroupId,
        string ColumnName,
        long TotalRows,
        long NullCount,
        long MaxConsecutiveNulls)
    {
        public long NonNullCount => TotalRows - NullCount;
        public double NullDensity => TotalRows == 0 ? 0.0 : (double)NullCount / TotalRows;
        public bool IsAllNull => TotalRows > 0 && NullCount == TotalRows;
        public bool IsDense => NullCount == 0;
    }

    public sealed record ColumnNullProfile(
        string ColumnName,
        long TotalRows,
        long NullCount,
        long NonNullCount,
        double NullDensity,
        int RowGroupCount,
        int AllNullRowGroups,
        int NoNullRowGroups,
        int PartialNullRowGroups,
        long MaxConsecutiveNulls)
    {
        public bool IsAllNull => TotalRows > 0 && NullCount == TotalRows;
        public bool IsDense => NullCount == 0;
    }

    public sealed class ColumnNullDensityStats
    {
        private readonly Dictionary<string, Dictionary<int, RowGroupNullStat>> _statsByColumn = new(StringComparer.Ordinal);

        public int ColumnCount => _statsByColumn.Count;

        public void RecordRowGroup(
            int rowGroupId,
            string columnName,
            long totalRows,
            long nullCount,
            long maxConsecutiveNulls = 0)
        {
            if (rowGroupId < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(rowGroupId), "Row group ID must be non-negative.");
            }
            string normalized = NormalizeAndValidate(columnName);
            if (totalRows < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(totalRows), "Total rows must be non-negative.");
            }
            if (nullCount < 0 || nullCount > totalRows)
            {
                throw new ArgumentOutOfRangeException(nameof(nullCount), "Null count must be between 0 and totalRows.");
            }
            if (maxConsecutiveNulls < 0 || maxConsecutiveNulls > nullCount)
            {
                throw new ArgumentOutOfRangeException(nameof(maxConsecutiveNulls), "Max consecutive nulls must be between 0 and nullCount.");
            }

            if (!_statsByColumn.TryGetValue(normalized, out Dictionary<int, RowGroupNullStat>? perGroup))
            {
                perGroup = new Dictionary<int, RowGroupNullStat>();
                _statsByColumn[normalized] = perGroup;
            }

            perGroup[rowGroupId] = new RowGroupNullStat(rowGroupId, normalized, totalRows, nullCount, maxConsecutiveNulls);
        }

        public RowGroupNullStat RecordValues(int rowGroupId, string columnName, IEnumerable<object?> values)
        {
            ArgumentNullException.ThrowIfNull(values);
            string normalized = NormalizeAndValidate(columnName);

            long total = 0;
            long nulls = 0;
            long currentRun = 0;
            long maxRun = 0;

            foreach (object? value in values)
            {
                total++;
                if (value is null)
                {
                    nulls++;
                    currentRun++;
                    if (currentRun > maxRun)
                    {
                        maxRun = currentRun;
                    }
                }
                else
                {
                    currentRun = 0;
                }
            }

            RecordRowGroup(rowGroupId, normalized, total, nulls, maxRun);
            return _statsByColumn[normalized][rowGroupId];
        }

        public bool TryGetRowGroupStat(int rowGroupId, string columnName, out RowGroupNullStat? stat)
        {
            string normalized = NormalizeAndValidate(columnName);
            if (_statsByColumn.TryGetValue(normalized, out Dictionary<int, RowGroupNullStat>? perGroup))
            {
                return perGroup.TryGetValue(rowGroupId, out stat);
            }
            stat = null;
            return false;
        }

        public double GetRowGroupNullDensity(int rowGroupId, string columnName)
        {
            if (!TryGetRowGroupStat(rowGroupId, columnName, out RowGroupNullStat? stat) || stat is null)
            {
                throw new KeyNotFoundException($"No null statistics recorded for column '{columnName}' in row group {rowGroupId}.");
            }
            return stat.NullDensity;
        }

        public bool TryGetProfile(string columnName, out ColumnNullProfile? profile)
        {
            string normalized = NormalizeAndValidate(columnName);
            if (!_statsByColumn.TryGetValue(normalized, out Dictionary<int, RowGroupNullStat>? perGroup) || perGroup.Count == 0)
            {
                profile = null;
                return false;
            }

            long totalRows = 0;
            long nullCount = 0;
            int allNull = 0;
            int noNull = 0;
            int partial = 0;
            long maxConsecutive = 0;

            foreach (RowGroupNullStat stat in perGroup.Values)
            {
                totalRows += stat.TotalRows;
                nullCount += stat.NullCount;
                if (stat.MaxConsecutiveNulls > maxConsecutive)
                {
                    maxConsecutive = stat.MaxConsecutiveNulls;
                }

                if (stat.IsDense)
                {
                    noNull++;
                }
                else if (stat.IsAllNull)
                {
                    allNull++;
                }
                else
                {
                    partial++;
                }
            }

            double density = totalRows == 0 ? 0.0 : (double)nullCount / totalRows;
            profile = new ColumnNullProfile(
                normalized,
                totalRows,
                nullCount,
                totalRows - nullCount,
                density,
                perGroup.Count,
                allNull,
                noNull,
                partial,
                maxConsecutive);
            return true;
        }

        public ColumnNullProfile GetProfile(string columnName)
        {
            if (!TryGetProfile(columnName, out ColumnNullProfile? profile) || profile is null)
            {
                throw new KeyNotFoundException($"No null statistics recorded for column '{columnName}'.");
            }
            return profile;
        }

        public bool CanPruneIsNull(int rowGroupId, string columnName)
        {
            return TryGetRowGroupStat(rowGroupId, columnName, out RowGroupNullStat? stat)
                && stat is not null
                && stat.IsDense;
        }

        public bool CanPruneIsNotNull(int rowGroupId, string columnName)
        {
            return TryGetRowGroupStat(rowGroupId, columnName, out RowGroupNullStat? stat)
                && stat is not null
                && stat.IsAllNull;
        }

        public bool ShouldEncodeAsSparseNullBitmap(string columnName, double densityThreshold = 0.05)
        {
            if (double.IsNaN(densityThreshold) || densityThreshold < 0.0 || densityThreshold > 1.0)
            {
                throw new ArgumentOutOfRangeException(nameof(densityThreshold), "Threshold must be between 0.0 and 1.0.");
            }
            ColumnNullProfile profile = GetProfile(columnName);
            return !profile.IsDense && profile.NullDensity <= densityThreshold;
        }

        public double EstimateEffectiveSelectivity(int rowGroupId, string columnName, bool isNullPredicate)
        {
            if (!TryGetRowGroupStat(rowGroupId, columnName, out RowGroupNullStat? stat) || stat is null)
            {
                return 1.0;
            }
            if (stat.TotalRows == 0)
            {
                return 0.0;
            }
            return isNullPredicate ? stat.NullDensity : 1.0 - stat.NullDensity;
        }

        public long EstimateNullBitmapBytes(string columnName)
        {
            ColumnNullProfile profile = GetProfile(columnName);
            if (profile.IsDense || profile.IsAllNull)
            {
                return 0;
            }
            return (profile.TotalRows + 7) / 8;
        }

        public IReadOnlyList<ColumnNullProfile> RankColumnsByNullDensity(bool descending = true)
        {
            var profiles = new List<ColumnNullProfile>(_statsByColumn.Count);
            foreach (string column in _statsByColumn.Keys)
            {
                if (TryGetProfile(column, out ColumnNullProfile? profile) && profile is not null)
                {
                    profiles.Add(profile);
                }
            }

            return descending
                ? profiles.OrderByDescending(p => p.NullDensity).ThenBy(p => p.ColumnName, StringComparer.Ordinal).ToList()
                : profiles.OrderBy(p => p.NullDensity).ThenBy(p => p.ColumnName, StringComparer.Ordinal).ToList();
        }

        private static string NormalizeAndValidate(string columnName)
        {
            if (string.IsNullOrWhiteSpace(columnName))
            {
                throw new ArgumentException("Column name cannot be null or whitespace.", nameof(columnName));
            }
            return columnName.Trim().ToLowerInvariant();
        }
    }
}
