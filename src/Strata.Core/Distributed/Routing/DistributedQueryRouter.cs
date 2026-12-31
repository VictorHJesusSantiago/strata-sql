using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Distributed.Routing;

public enum QueryRoutingKind
{
    PointLookup,
    RangeScan,
    ScatterGather,
    WriteTarget
}

public sealed record ShardRouteDescriptor(
    string ShardId,
    string Endpoint,
    string RangeStartKey,
    string? RangeEndKey,
    bool IsPrimary,
    bool IsWritable,
    long Epoch)
{
    public bool ContainsKey(string key)
    {
        if (string.Compare(key, RangeStartKey, StringComparison.Ordinal) < 0)
        {
            return false;
        }
        return RangeEndKey is null || string.Compare(key, RangeEndKey, StringComparison.Ordinal) < 0;
    }

    public bool Overlaps(string? startKey, string? endKey)
    {
        if (endKey is not null && string.Compare(RangeStartKey, endKey, StringComparison.Ordinal) >= 0)
        {
            return false;
        }
        if (startKey is not null && RangeEndKey is not null &&
            string.Compare(RangeEndKey, startKey, StringComparison.Ordinal) <= 0)
        {
            return false;
        }
        return true;
    }
}

public sealed record RoutedQueryRequest(
    string TableName,
    string? PartitionKey = null,
    string? RangeStartKey = null,
    string? RangeEndKey = null,
    bool IsWrite = false,
    long RequiredEpoch = 0,
    bool PreferReplica = false);

public sealed record QueryRoutingPlan(
    string TableName,
    QueryRoutingKind RoutingKind,
    IReadOnlyList<ShardRouteDescriptor> TargetShards,
    int PrunedShardCount,
    long CatalogVersion)
{
    public bool IsSingleShard => TargetShards.Count == 1;
}

public sealed class TableRoutingStats
{
    public long PointLookups { get; internal set; }
    public long RangeScans { get; internal set; }
    public long ScatterGathers { get; internal set; }
    public long WriteRoutes { get; internal set; }
    public long TotalPrunedShards { get; internal set; }
    public long ReplicaSelections { get; internal set; }
}

public sealed class DistributedQueryRouter
{
    private sealed class TableRouteTable
    {
        public required List<ShardRouteDescriptor> Primaries { get; init; }
        public required Dictionary<string, List<ShardRouteDescriptor>> ReplicasByRange { get; init; }
        public required long Version { get; set; }
        public int ReplicaCursor { get; set; }
        public TableRoutingStats Stats { get; } = new();
    }

    private readonly Dictionary<string, TableRouteTable> _tables = new(StringComparer.Ordinal);
    private readonly Func<string, bool>? _isShardHealthy;

    public DistributedQueryRouter(Func<string, bool>? isShardHealthy = null)
    {
        _isShardHealthy = isShardHealthy;
    }

    public int TableCount => _tables.Count;

    public void RegisterTableRoutes(
        string tableName,
        IReadOnlyList<ShardRouteDescriptor> routes,
        long catalogVersion)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        ArgumentNullException.ThrowIfNull(routes);
        if (routes.Count == 0)
        {
            throw new ArgumentException("At least one shard route is required.", nameof(routes));
        }
        if (catalogVersion < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(catalogVersion), "Catalog version cannot be negative.");
        }

        List<ShardRouteDescriptor> primaries = new();
        Dictionary<string, List<ShardRouteDescriptor>> replicas = new(StringComparer.Ordinal);
        HashSet<string> seenIds = new(StringComparer.Ordinal);

        foreach (ShardRouteDescriptor route in routes)
        {
            if (string.IsNullOrWhiteSpace(route.ShardId) || string.IsNullOrWhiteSpace(route.Endpoint))
            {
                throw new ArgumentException("ShardId and Endpoint must be non-empty.", nameof(routes));
            }
            if (!seenIds.Add(route.ShardId))
            {
                throw new ArgumentException($"Duplicate shard id '{route.ShardId}' in table '{tableName}'.", nameof(routes));
            }
            if (route.RangeEndKey is not null &&
                string.Compare(route.RangeStartKey, route.RangeEndKey, StringComparison.Ordinal) >= 0)
            {
                throw new ArgumentException(
                    $"Invalid key range [{route.RangeStartKey}, {route.RangeEndKey}) for shard '{route.ShardId}'.",
                    nameof(routes));
            }

            if (route.IsPrimary)
            {
                primaries.Add(route);
            }
            else
            {
                string rangeKey = BuildRangeKey(route.RangeStartKey, route.RangeEndKey);
                if (!replicas.TryGetValue(rangeKey, out List<ShardRouteDescriptor>? list))
                {
                    list = new List<ShardRouteDescriptor>();
                    replicas[rangeKey] = list;
                }
                list.Add(route);
            }
        }

        if (primaries.Count == 0)
        {
            throw new ArgumentException($"Table '{tableName}' must define at least one primary shard.", nameof(routes));
        }

        primaries.Sort((a, b) => string.Compare(a.RangeStartKey, b.RangeStartKey, StringComparison.Ordinal));
        for (int i = 1; i < primaries.Count; i++)
        {
            ShardRouteDescriptor prev = primaries[i - 1];
            ShardRouteDescriptor curr = primaries[i];
            if (prev.RangeEndKey is null || string.Compare(prev.RangeEndKey, curr.RangeStartKey, StringComparison.Ordinal) > 0)
            {
                throw new ArgumentException(
                    $"Overlapping primary key ranges between '{prev.ShardId}' and '{curr.ShardId}' in table '{tableName}'.",
                    nameof(routes));
            }
        }

        if (_tables.TryGetValue(tableName, out TableRouteTable? existing) && catalogVersion < existing.Version)
        {
            throw new InvalidOperationException(
                $"Stale catalog version {catalogVersion} for table '{tableName}' (current {existing.Version}).");
        }

        _tables[tableName] = new TableRouteTable
        {
            Primaries = primaries,
            ReplicasByRange = replicas,
            Version = catalogVersion
        };
    }

    public bool RemoveTable(string tableName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        return _tables.Remove(tableName);
    }

    public QueryRoutingPlan Route(RoutedQueryRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.TableName))
        {
            throw new ArgumentException("Table name must be non-empty.", nameof(request));
        }
        if (!_tables.TryGetValue(request.TableName, out TableRouteTable? table))
        {
            throw new KeyNotFoundException($"No routing metadata registered for table '{request.TableName}'.");
        }
        if (request.RequiredEpoch > table.Version)
        {
            throw new InvalidOperationException(
                $"Table '{request.TableName}' catalog version {table.Version} is behind required epoch {request.RequiredEpoch}.");
        }

        if (request.PartitionKey is not null)
        {
            return RoutePoint(request, table);
        }

        if (request.RangeStartKey is not null || request.RangeEndKey is not null)
        {
            if (request.RangeStartKey is not null && request.RangeEndKey is not null &&
                string.Compare(request.RangeStartKey, request.RangeEndKey, StringComparison.Ordinal) >= 0)
            {
                throw new ArgumentException("RangeStartKey must be strictly less than RangeEndKey.", nameof(request));
            }
            return RouteRange(request, table);
        }

        return RouteScatterGather(request, table);
    }

    public TableRoutingStats GetStats(string tableName)
    {
        if (!_tables.TryGetValue(tableName, out TableRouteTable? table))
        {
            throw new KeyNotFoundException($"No routing metadata registered for table '{tableName}'.");
        }
        return table.Stats;
    }

    public long GetTableVersion(string tableName)
    {
        if (!_tables.TryGetValue(tableName, out TableRouteTable? table))
        {
            throw new KeyNotFoundException($"No routing metadata registered for table '{tableName}'.");
        }
        return table.Version;
    }

    private QueryRoutingPlan RoutePoint(RoutedQueryRequest request, TableRouteTable table)
    {
        string key = request.PartitionKey!;
        ShardRouteDescriptor? primary = BinarySearchShard(table.Primaries, key);
        if (primary is null)
        {
            throw new InvalidOperationException($"No shard covers partition key '{key}' in table '{request.TableName}'.");
        }

        ShardRouteDescriptor chosen = SelectTarget(table, primary, request.IsWrite, request.PreferReplica);
        int pruned = table.Primaries.Count - 1;
        table.Stats.TotalPrunedShards += pruned;
        if (request.IsWrite)
        {
            table.Stats.WriteRoutes++;
            return new QueryRoutingPlan(request.TableName, QueryRoutingKind.WriteTarget, [chosen], pruned, table.Version);
        }

        table.Stats.PointLookups++;
        return new QueryRoutingPlan(request.TableName, QueryRoutingKind.PointLookup, [chosen], pruned, table.Version);
    }

    private QueryRoutingPlan RouteRange(RoutedQueryRequest request, TableRouteTable table)
    {
        List<ShardRouteDescriptor> targets = new();
        foreach (ShardRouteDescriptor primary in table.Primaries)
        {
            if (primary.Overlaps(request.RangeStartKey, request.RangeEndKey))
            {
                targets.Add(SelectTarget(table, primary, request.IsWrite, request.PreferReplica));
            }
        }

        if (targets.Count == 0)
        {
            throw new InvalidOperationException(
                $"No shards overlap range [{request.RangeStartKey}, {request.RangeEndKey}) in table '{request.TableName}'.");
        }

        int pruned = table.Primaries.Count - targets.Count;
        table.Stats.TotalPrunedShards += pruned;
        QueryRoutingKind kind = request.IsWrite ? QueryRoutingKind.WriteTarget : QueryRoutingKind.RangeScan;
        if (request.IsWrite)
        {
            table.Stats.WriteRoutes++;
        }
        else
        {
            table.Stats.RangeScans++;
        }

        return new QueryRoutingPlan(request.TableName, kind, targets, pruned, table.Version);
    }

    private QueryRoutingPlan RouteScatterGather(RoutedQueryRequest request, TableRouteTable table)
    {
        List<ShardRouteDescriptor> targets = new(table.Primaries.Count);
        foreach (ShardRouteDescriptor primary in table.Primaries)
        {
            targets.Add(SelectTarget(table, primary, request.IsWrite, request.PreferReplica));
        }

        QueryRoutingKind kind = request.IsWrite ? QueryRoutingKind.WriteTarget : QueryRoutingKind.ScatterGather;
        if (request.IsWrite)
        {
            table.Stats.WriteRoutes++;
        }
        else
        {
            table.Stats.ScatterGathers++;
        }

        return new QueryRoutingPlan(request.TableName, kind, targets, 0, table.Version);
    }

    private ShardRouteDescriptor SelectTarget(
        TableRouteTable table,
        ShardRouteDescriptor primary,
        bool isWrite,
        bool preferReplica)
    {
        if (isWrite)
        {
            if (!primary.IsWritable)
            {
                throw new InvalidOperationException($"Primary shard '{primary.ShardId}' is read-only and cannot accept writes.");
            }
            if (_isShardHealthy is not null && !_isShardHealthy(primary.ShardId))
            {
                throw new InvalidOperationException($"Primary shard '{primary.ShardId}' is unhealthy and unavailable for writes.");
            }
            return primary;
        }

        if (preferReplica)
        {
            string rangeKey = BuildRangeKey(primary.RangeStartKey, primary.RangeEndKey);
            if (table.ReplicasByRange.TryGetValue(rangeKey, out List<ShardRouteDescriptor>? replicas) && replicas.Count > 0)
            {
                for (int i = 0; i < replicas.Count; i++)
                {
                    int idx = (table.ReplicaCursor + i) % replicas.Count;
                    ShardRouteDescriptor candidate = replicas[idx];
                    if (_isShardHealthy is null || _isShardHealthy(candidate.ShardId))
                    {
                        table.ReplicaCursor = (idx + 1) % replicas.Count;
                        table.Stats.ReplicaSelections++;
                        return candidate;
                    }
                }
            }
        }

        if (_isShardHealthy is not null && !_isShardHealthy(primary.ShardId))
        {
            throw new InvalidOperationException($"No healthy shard available for range starting at '{primary.RangeStartKey}'.");
        }
        return primary;
    }

    private static ShardRouteDescriptor? BinarySearchShard(List<ShardRouteDescriptor> primaries, string key)
    {
        int low = 0;
        int high = primaries.Count - 1;
        while (low <= high)
        {
            int mid = low + ((high - low) / 2);
            ShardRouteDescriptor candidate = primaries[mid];
            if (string.Compare(key, candidate.RangeStartKey, StringComparison.Ordinal) < 0)
            {
                high = mid - 1;
            }
            else if (candidate.RangeEndKey is not null &&
                     string.Compare(key, candidate.RangeEndKey, StringComparison.Ordinal) >= 0)
            {
                low = mid + 1;
            }
            else
            {
                return candidate;
            }
        }
        return null;
    }

    private static string BuildRangeKey(string startKey, string? endKey) => $"{startKey}\u0000{endKey ?? "*"}";
}
