using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Distributed.Hashing;

public enum FailureDomainLevel
{
    None,
    Rack,
    Zone,
    ZoneAndRack
}

public sealed record ReplicaPlacementOptions(
    int ReplicationFactor,
    FailureDomainLevel DomainLevel = FailureDomainLevel.Zone,
    bool StrictDomainIsolation = false,
    bool PreferLocalZone = false,
    string? LocalZone = null,
    IReadOnlyCollection<string>? ExcludedNodes = null);

public sealed record PlacementResult(
    string Key,
    string PrimaryNodeId,
    IReadOnlyList<string> ReplicaNodeIds,
    int RequestedReplicas,
    int DistinctZones,
    int DistinctRacks,
    bool IsFullySatisfied,
    IReadOnlyList<string> Warnings);

public sealed class ReplicaPlacementPolicy
{
    public PlacementResult SelectReplicas(
        ConsistentHashRing ring,
        string key,
        ReplicaPlacementOptions options)
    {
        ArgumentNullException.ThrowIfNull(ring);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(options);
        ValidateOptions(options);

        if (ring.NodeCount == 0)
        {
            throw new InvalidOperationException("Cannot place replicas on an empty hash ring.");
        }

        IReadOnlyList<RingNodeInfo> orderedCandidates = GetOrderedUniqueCandidates(ring, key, options);
        if (orderedCandidates.Count == 0)
        {
            throw new InvalidOperationException("No eligible nodes remain after applying exclusion filters.");
        }

        List<RingNodeInfo> selected = new(options.ReplicationFactor);
        HashSet<string> usedNodes = new(StringComparer.Ordinal);
        HashSet<string> usedZones = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> usedRacks = new(StringComparer.OrdinalIgnoreCase);
        List<string> warnings = new();

        foreach (RingNodeInfo candidate in orderedCandidates)
        {
            if (selected.Count >= options.ReplicationFactor)
            {
                break;
            }

            if (SatisfiesDomainIsolation(candidate, options.DomainLevel, usedZones, usedRacks))
            {
                AddCandidate(candidate, selected, usedNodes, usedZones, usedRacks);
            }
        }

        if (selected.Count < options.ReplicationFactor)
        {
            if (options.StrictDomainIsolation)
            {
                warnings.Add(
                    $"Strict {options.DomainLevel} isolation prevented placing {options.ReplicationFactor} replicas; only {selected.Count} placed.");
            }
            else
            {
                foreach (RingNodeInfo candidate in orderedCandidates)
                {
                    if (selected.Count >= options.ReplicationFactor)
                    {
                        break;
                    }

                    if (!usedNodes.Contains(candidate.NodeId))
                    {
                        AddCandidate(candidate, selected, usedNodes, usedZones, usedRacks);
                        warnings.Add(
                            $"Relaxed {options.DomainLevel} isolation for node '{candidate.NodeId}' to satisfy replication factor.");
                    }
                }
            }
        }

        if (selected.Count < options.ReplicationFactor)
        {
            warnings.Add(
                $"Under-replicated key '{key}': requested {options.ReplicationFactor}, placed {selected.Count}.");
        }

        bool isSatisfied = selected.Count == options.ReplicationFactor &&
                           (!options.StrictDomainIsolation || warnings.Count == 0);

        return new PlacementResult(
            key,
            selected[0].NodeId,
            selected.Select(static n => n.NodeId).ToArray(),
            options.ReplicationFactor,
            CountDistinct(selected.Select(static n => n.Zone)),
            CountDistinct(selected.Select(static n => n.Rack)),
            isSatisfied,
            warnings);
    }

    public IReadOnlyList<PlacementResult> SelectBatchReplicas(
        ConsistentHashRing ring,
        IEnumerable<string> keys,
        ReplicaPlacementOptions options)
    {
        ArgumentNullException.ThrowIfNull(ring);
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(options);
        ValidateOptions(options);

        List<PlacementResult> results = new();
        foreach (string key in keys)
        {
            results.Add(SelectReplicas(ring, key, options));
        }

        return results;
    }

    public IReadOnlyList<string> ValidatePlacement(
        ConsistentHashRing ring,
        PlacementResult result,
        ReplicaPlacementOptions options)
    {
        ArgumentNullException.ThrowIfNull(ring);
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(options);
        ValidateOptions(options);

        List<string> violations = new();
        if (result.ReplicaNodeIds.Count < options.ReplicationFactor)
        {
            violations.Add($"Expected {options.ReplicationFactor} replicas, found {result.ReplicaNodeIds.Count}.");
        }

        HashSet<string> excluded = options.ExcludedNodes is null
            ? new HashSet<string>(StringComparer.Ordinal)
            : new HashSet<string>(options.ExcludedNodes, StringComparer.Ordinal);

        HashSet<string> seenNodes = new(StringComparer.Ordinal);
        HashSet<string> seenZones = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> seenRacks = new(StringComparer.OrdinalIgnoreCase);

        foreach (string nodeId in result.ReplicaNodeIds)
        {
            if (!seenNodes.Add(nodeId))
            {
                violations.Add($"Duplicate replica node '{nodeId}'.");
                continue;
            }

            if (excluded.Contains(nodeId))
            {
                violations.Add($"Excluded node '{nodeId}' appears in placement.");
            }

            if (!ring.TryGetNodeInfo(nodeId, out RingNodeInfo? info) || info is null)
            {
                violations.Add($"Replica node '{nodeId}' does not exist in the ring.");
                continue;
            }

            if (options.StrictDomainIsolation &&
                !SatisfiesDomainIsolation(info, options.DomainLevel, seenZones, seenRacks))
            {
                violations.Add($"Node '{nodeId}' violates strict {options.DomainLevel} isolation.");
            }

            if (info.Zone is not null)
            {
                seenZones.Add(info.Zone);
            }

            if (info.Rack is not null)
            {
                seenRacks.Add(info.Rack);
            }
        }

        return violations;
    }

    public double ComputeAvailabilityScore(ConsistentHashRing ring, ReplicaPlacementOptions options)
    {
        ArgumentNullException.ThrowIfNull(ring);
        ArgumentNullException.ThrowIfNull(options);
        ValidateOptions(options);

        HashSet<string> excluded = options.ExcludedNodes is null
            ? new HashSet<string>(StringComparer.Ordinal)
            : new HashSet<string>(options.ExcludedNodes, StringComparer.Ordinal);

        RingNodeInfo[] eligible = ring.GetNodes()
            .Where(n => !excluded.Contains(n.NodeId))
            .ToArray();

        if (eligible.Length == 0)
        {
            return 0.0;
        }

        double nodeCoverage = Math.Min(1.0, eligible.Length / (double)options.ReplicationFactor);
        int zones = CountDistinct(eligible.Select(static n => n.Zone));
        int racks = CountDistinct(eligible.Select(static n => n.Rack));

        double domainCoverage = options.DomainLevel switch
        {
            FailureDomainLevel.None => 1.0,
            FailureDomainLevel.Zone => Math.Min(1.0, Math.Max(zones, 0) / (double)options.ReplicationFactor),
            FailureDomainLevel.Rack => Math.Min(1.0, Math.Max(racks, 0) / (double)options.ReplicationFactor),
            FailureDomainLevel.ZoneAndRack =>
                (Math.Min(1.0, zones / (double)options.ReplicationFactor) +
                 Math.Min(1.0, racks / (double)options.ReplicationFactor)) * 0.5,
            _ => 1.0
        };

        return (nodeCoverage * 0.5) + (domainCoverage * 0.5);
    }

    private static IReadOnlyList<RingNodeInfo> GetOrderedUniqueCandidates(
        ConsistentHashRing ring,
        string key,
        ReplicaPlacementOptions options)
    {
        IReadOnlyList<string> clockwise = ring.GetReplicaNodes(key, ring.NodeCount);
        HashSet<string> excluded = options.ExcludedNodes is null
            ? new HashSet<string>(StringComparer.Ordinal)
            : new HashSet<string>(options.ExcludedNodes, StringComparer.Ordinal);

        List<RingNodeInfo> local = new();
        List<RingNodeInfo> remote = new();

        foreach (string nodeId in clockwise)
        {
            if (excluded.Contains(nodeId))
            {
                continue;
            }

            RingNodeInfo info = ring.GetNodeInfo(nodeId);
            if (options.PreferLocalZone &&
                !string.IsNullOrWhiteSpace(options.LocalZone) &&
                StringComparer.OrdinalIgnoreCase.Equals(info.Zone, options.LocalZone))
            {
                local.Add(info);
            }
            else
            {
                remote.Add(info);
            }
        }

        if (local.Count == 0)
        {
            return remote;
        }

        local.AddRange(remote);
        return local;
    }

    private static bool SatisfiesDomainIsolation(
        RingNodeInfo candidate,
        FailureDomainLevel level,
        HashSet<string> usedZones,
        HashSet<string> usedRacks)
    {
        return level switch
        {
            FailureDomainLevel.None => true,
            FailureDomainLevel.Zone => candidate.Zone is null || !usedZones.Contains(candidate.Zone),
            FailureDomainLevel.Rack => candidate.Rack is null || !usedRacks.Contains(candidate.Rack),
            FailureDomainLevel.ZoneAndRack =>
                (candidate.Zone is null || !usedZones.Contains(candidate.Zone)) &&
                (candidate.Rack is null || !usedRacks.Contains(candidate.Rack)),
            _ => true
        };
    }

    private static void AddCandidate(
        RingNodeInfo candidate,
        List<RingNodeInfo> selected,
        HashSet<string> usedNodes,
        HashSet<string> usedZones,
        HashSet<string> usedRacks)
    {
        selected.Add(candidate);
        usedNodes.Add(candidate.NodeId);
        if (candidate.Zone is not null)
        {
            usedZones.Add(candidate.Zone);
        }

        if (candidate.Rack is not null)
        {
            usedRacks.Add(candidate.Rack);
        }
    }

    private static int CountDistinct(IEnumerable<string?> values)
    {
        HashSet<string> set = new(StringComparer.OrdinalIgnoreCase);
        foreach (string? value in values)
        {
            if (value is not null)
            {
                set.Add(value);
            }
        }

        return set.Count;
    }

    private static void ValidateOptions(ReplicaPlacementOptions options)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.ReplicationFactor);
        if (options.PreferLocalZone && string.IsNullOrWhiteSpace(options.LocalZone))
        {
            throw new ArgumentException("LocalZone must be provided when PreferLocalZone is enabled.", nameof(options));
        }
    }
}
