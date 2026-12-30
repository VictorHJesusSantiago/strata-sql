using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Strata.Core.Analytics.Grouping
{
    public sealed record CuboidDescriptor(
        int Id,
        long Mask,
        IReadOnlyList<string> Columns,
        int Degree,
        string Label)
    {
        public bool IsApex => Degree == 0;
    }

    public sealed record CubeEdge(int ParentCuboidId, int ChildCuboidId, string DroppedColumn);

    public sealed record MaterializationStep(
        CuboidDescriptor Cuboid,
        int? SourceCuboidId,
        int EstimatedCardinality);

    public sealed record CubeCell(
        CuboidDescriptor Cuboid,
        IReadOnlyDictionary<string, object?> Coordinates,
        double SumValue,
        long RowCount);

    public sealed class CubeCombinationEngine
    {
        private readonly IReadOnlyList<string> _dimensions;
        private readonly int _maxDimensions;
        private readonly StringComparer _comparer;

        public IReadOnlyList<string> Dimensions => _dimensions;
        public int MaxDimensions => _maxDimensions;

        public CubeCombinationEngine(
            IReadOnlyList<string> dimensions,
            int maxDimensions = 12,
            StringComparer? comparer = null)
        {
            ArgumentNullException.ThrowIfNull(dimensions);
            if (maxDimensions is <= 0 or > 20)
            {
                throw new ArgumentOutOfRangeException(nameof(maxDimensions), "maxDimensions must be between 1 and 20.");
            }
            if (dimensions.Count > maxDimensions)
            {
                throw new InvalidOperationException(
                    $"Dimension count {dimensions.Count} exceeds configured maximum of {maxDimensions}.");
            }

            _comparer = comparer ?? StringComparer.OrdinalIgnoreCase;
            var cleaned = new List<string>(dimensions.Count);
            var seen = new HashSet<string>(_comparer);
            foreach (string dim in dimensions)
            {
                if (string.IsNullOrWhiteSpace(dim))
                {
                    throw new ArgumentException("Dimension name cannot be null or whitespace.", nameof(dimensions));
                }
                string trimmed = dim.Trim();
                if (!seen.Add(trimmed))
                {
                    throw new ArgumentException($"Duplicate dimension '{trimmed}' in cube definition.", nameof(dimensions));
                }
                cleaned.Add(trimmed);
            }

            _dimensions = cleaned.ToArray();
            _maxDimensions = maxDimensions;
        }

        public IReadOnlyList<CuboidDescriptor> GenerateCuboids(int minDegree = 0, int? maxDegree = null)
        {
            int effectiveMax = maxDegree ?? _dimensions.Count;
            if (minDegree < 0 || minDegree > _dimensions.Count)
            {
                throw new ArgumentOutOfRangeException(nameof(minDegree), "minDegree is outside valid range.");
            }
            if (effectiveMax < minDegree || effectiveMax > _dimensions.Count)
            {
                throw new ArgumentOutOfRangeException(nameof(maxDegree), "maxDegree is outside valid range.");
            }

            int total = 1 << _dimensions.Count;
            var cuboids = new List<CuboidDescriptor>();
            int nextId = 0;

            for (int mask = total - 1; mask >= 0; mask--)
            {
                int degree = System.Numerics.BitOperations.PopCount((uint)mask);
                if (degree < minDegree || degree > effectiveMax)
                {
                    continue;
                }

                var cols = new List<string>(degree);
                for (int i = 0; i < _dimensions.Count; i++)
                {
                    int bit = _dimensions.Count - 1 - i;
                    if ((mask & (1 << bit)) != 0)
                    {
                        cols.Add(_dimensions[i]);
                    }
                }

                string label = cols.Count == 0 ? "ALL" : "(" + string.Join(", ", cols) + ")";
                cuboids.Add(new CuboidDescriptor(nextId++, mask, cols.ToArray(), degree, label));
            }

            return cuboids;
        }

        public IReadOnlyList<CubeEdge> BuildLatticeEdges(IReadOnlyList<CuboidDescriptor> cuboids)
        {
            ArgumentNullException.ThrowIfNull(cuboids);
            var byMask = cuboids.ToDictionary(c => c.Mask);
            var edges = new List<CubeEdge>();

            foreach (CuboidDescriptor parent in cuboids)
            {
                for (int i = 0; i < _dimensions.Count; i++)
                {
                    int bit = 1 << (_dimensions.Count - 1 - i);
                    if ((parent.Mask & bit) == 0)
                    {
                        continue;
                    }
                    long childMask = parent.Mask & ~bit;
                    if (byMask.TryGetValue(childMask, out CuboidDescriptor? child))
                    {
                        edges.Add(new CubeEdge(parent.Id, child.Id, _dimensions[i]));
                    }
                }
            }

            return edges;
        }

        public IReadOnlyList<MaterializationStep> PlanMaterialization(
            IReadOnlyList<IReadOnlyDictionary<string, object?>> sampleRows,
            int minDegree = 0,
            int? maxDegree = null)
        {
            ArgumentNullException.ThrowIfNull(sampleRows);
            IReadOnlyList<CuboidDescriptor> cuboids = GenerateCuboids(minDegree, maxDegree);
            var estimates = new Dictionary<int, int>(cuboids.Count);
            foreach (CuboidDescriptor cuboid in cuboids)
            {
                estimates[cuboid.Id] = EstimateCardinality(sampleRows, cuboid.Columns);
            }

            var ordered = cuboids
                .OrderByDescending(c => c.Degree)
                .ThenBy(c => estimates[c.Id])
                .ToList();

            var materialized = new List<CuboidDescriptor>(ordered.Count);
            var plan = new List<MaterializationStep>(ordered.Count);

            foreach (CuboidDescriptor cuboid in ordered)
            {
                CuboidDescriptor? bestParent = materialized
                    .Where(p => p.Degree > cuboid.Degree && (p.Mask & cuboid.Mask) == cuboid.Mask)
                    .OrderBy(p => estimates[p.Id])
                    .ThenBy(p => p.Degree)
                    .FirstOrDefault();

                plan.Add(new MaterializationStep(cuboid, bestParent?.Id, estimates[cuboid.Id]));
                materialized.Add(cuboid);
            }

            return plan;
        }

        public IReadOnlyList<CubeCell> MaterializeSumCube(
            IReadOnlyList<IReadOnlyDictionary<string, object?>> rows,
            string measureColumn,
            int minDegree = 0,
            int? maxDegree = null)
        {
            ArgumentNullException.ThrowIfNull(rows);
            ArgumentException.ThrowIfNullOrWhiteSpace(measureColumn);

            IReadOnlyList<MaterializationStep> plan = PlanMaterialization(rows, minDegree, maxDegree);
            var byCuboidId = new Dictionary<int, List<CubeCell>>(plan.Count);
            var allCells = new List<CubeCell>();

            foreach (MaterializationStep step in plan)
            {
                List<CubeCell> cells;
                if (step.SourceCuboidId is int parentId && byCuboidId.TryGetValue(parentId, out List<CubeCell>? parentCells))
                {
                    cells = RollUpFromParentCells(parentCells, step.Cuboid);
                }
                else
                {
                    cells = AggregateFromBaseRows(rows, step.Cuboid, measureColumn.Trim());
                }

                byCuboidId[step.Cuboid.Id] = cells;
                allCells.AddRange(cells);
            }

            return allCells;
        }

        public IReadOnlyList<CubeCell> SliceCube(
            IReadOnlyList<CubeCell> cells,
            IReadOnlyDictionary<string, object?> fixedDimensions)
        {
            ArgumentNullException.ThrowIfNull(cells);
            ArgumentNullException.ThrowIfNull(fixedDimensions);

            var filtered = new List<CubeCell>();
            foreach (CubeCell cell in cells)
            {
                bool matches = true;
                foreach (KeyValuePair<string, object?> kvp in fixedDimensions)
                {
                    if (!cell.Coordinates.TryGetValue(kvp.Key, out object? actual) || !Equals(actual, kvp.Value))
                    {
                        matches = false;
                        break;
                    }
                }
                if (matches)
                {
                    filtered.Add(cell);
                }
            }
            return filtered;
        }

        private int EstimateCardinality(
            IReadOnlyList<IReadOnlyDictionary<string, object?>> rows,
            IReadOnlyList<string> columns)
        {
            if (columns.Count == 0)
            {
                return rows.Count == 0 ? 0 : 1;
            }
            var distinct = new HashSet<string>(StringComparer.Ordinal);
            foreach (IReadOnlyDictionary<string, object?> row in rows)
            {
                distinct.Add(BuildKey(row, columns));
            }
            return distinct.Count;
        }

        private List<CubeCell> AggregateFromBaseRows(
            IReadOnlyList<IReadOnlyDictionary<string, object?>> rows,
            CuboidDescriptor cuboid,
            string measureColumn)
        {
            var buckets = new Dictionary<string, (Dictionary<string, object?> Coords, double Sum, long Count)>(StringComparer.Ordinal);
            foreach (IReadOnlyDictionary<string, object?> row in rows)
            {
                string key = BuildKey(row, cuboid.Columns);
                double val = row.TryGetValue(measureColumn, out object? raw) && raw is not null
                    ? Convert.ToDouble(raw, CultureInfo.InvariantCulture)
                    : 0.0;

                if (!buckets.TryGetValue(key, out var entry))
                {
                    var coords = new Dictionary<string, object?>(_comparer);
                    foreach (string col in cuboid.Columns)
                    {
                        coords[col] = row.TryGetValue(col, out object? cv) ? cv : null;
                    }
                    entry = (coords, 0.0, 0L);
                }
                buckets[key] = (entry.Coords, entry.Sum + val, entry.Count + 1);
            }

            return buckets
                .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                .Select(kv => new CubeCell(cuboid, kv.Value.Coords, kv.Value.Sum, kv.Value.Count))
                .ToList();
        }

        private List<CubeCell> RollUpFromParentCells(List<CubeCell> parentCells, CuboidDescriptor targetCuboid)
        {
            var buckets = new Dictionary<string, (Dictionary<string, object?> Coords, double Sum, long Count)>(StringComparer.Ordinal);
            foreach (CubeCell parent in parentCells)
            {
                string key = BuildKey(parent.Coordinates, targetCuboid.Columns);
                if (!buckets.TryGetValue(key, out var entry))
                {
                    var coords = new Dictionary<string, object?>(_comparer);
                    foreach (string col in targetCuboid.Columns)
                    {
                        coords[col] = parent.Coordinates.TryGetValue(col, out object? cv) ? cv : null;
                    }
                    entry = (coords, 0.0, 0L);
                }
                buckets[key] = (entry.Coords, entry.Sum + parent.SumValue, entry.Count + parent.RowCount);
            }

            return buckets
                .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                .Select(kv => new CubeCell(targetCuboid, kv.Value.Coords, kv.Value.Sum, kv.Value.Count))
                .ToList();
        }

        private static string BuildKey(IReadOnlyDictionary<string, object?> map, IReadOnlyList<string> columns)
        {
            if (columns.Count == 0)
            {
                return "__ALL__";
            }
            var parts = new string[columns.Count];
            for (int i = 0; i < columns.Count; i++)
            {
                object? val = map.TryGetValue(columns[i], out object? v) ? v : null;
                parts[i] = val is null ? "\0NULL" : "V:" + (Convert.ToString(val, CultureInfo.InvariantCulture) ?? string.Empty);
            }
            return string.Join("\u001f", parts);
        }
    }
}
