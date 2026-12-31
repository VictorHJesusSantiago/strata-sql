using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Maintenance.Vacuum;

public enum WraparoundRiskLevel
{
    Normal = 0,
    Warning = 1,
    Critical = 2,
    Emergency = 3
}

public sealed record XidGuardStatus(
    string Relation,
    uint OldestXid,
    uint CurrentXid,
    uint Age,
    uint RemainingBeforeWraparound,
    WraparoundRiskLevel RiskLevel,
    bool RequiresImmediateFreeze,
    bool BlocksNewWrites);

public sealed class FreezeXidWraparoundGuard
{
    public const uint InvalidXid = 0u;
    public const uint BootstrapXid = 1u;
    public const uint FrozenXid = 2u;
    public const uint FirstNormalXid = 3u;
    public const uint MaxSafeXidAge = 0x7FFF_FFFFu;

    private readonly object _sync = new();
    private readonly uint _warningThreshold;
    private readonly uint _criticalThreshold;
    private readonly uint _emergencyThreshold;
    private readonly Dictionary<string, uint> _relationOldestXid = new(StringComparer.Ordinal);

    public FreezeXidWraparoundGuard(
        uint warningThreshold = 500_000_000u,
        uint criticalThreshold = 1_500_000_000u,
        uint emergencyThreshold = 2_000_000_000u)
    {
        if (warningThreshold == 0 || warningThreshold >= criticalThreshold)
        {
            throw new ArgumentException("Warning threshold must be positive and less than critical threshold.");
        }

        if (criticalThreshold >= emergencyThreshold)
        {
            throw new ArgumentException("Critical threshold must be less than emergency threshold.");
        }

        if (emergencyThreshold >= MaxSafeXidAge)
        {
            throw new ArgumentOutOfRangeException(
                nameof(emergencyThreshold),
                $"Emergency threshold must be less than {MaxSafeXidAge}.");
        }

        _warningThreshold = warningThreshold;
        _criticalThreshold = criticalThreshold;
        _emergencyThreshold = emergencyThreshold;
    }

    public uint WarningThreshold => _warningThreshold;
    public uint CriticalThreshold => _criticalThreshold;
    public uint EmergencyThreshold => _emergencyThreshold;

    public static bool IsNormalXid(uint xid) => xid >= FirstNormalXid;

    public static uint AdvanceXid(uint xid, uint delta = 1u)
    {
        uint next = unchecked(xid + delta);
        if (next < xid || next < FirstNormalXid)
        {
            next = unchecked(next + FirstNormalXid);
        }

        return next;
    }

    public static uint ComputeAge(uint olderXid, uint newerXid)
    {
        if (!IsNormalXid(olderXid) || !IsNormalXid(newerXid))
        {
            return 0u;
        }

        int diff = unchecked((int)(newerXid - olderXid));
        if (diff <= 0)
        {
            return 0u;
        }

        uint age = (uint)diff;
        if (newerXid < olderXid)
        {
            age = age > FirstNormalXid ? age - FirstNormalXid : 0u;
        }

        return age;
    }

    public static bool IsXidOlder(uint a, uint b)
    {
        if (a == FrozenXid)
        {
            return IsNormalXid(b);
        }

        if (b == FrozenXid)
        {
            return false;
        }

        if (a == InvalidXid || b == InvalidXid)
        {
            return false;
        }

        return unchecked((int)(a - b)) < 0;
    }

    public void RecordRelationXid(string relation, uint oldestUnfrozenXid)
    {
        ValidateRelation(relation);
        if (oldestUnfrozenXid == InvalidXid || oldestUnfrozenXid == BootstrapXid)
        {
            throw new ArgumentOutOfRangeException(
                nameof(oldestUnfrozenXid),
                "Oldest unfrozen XID must be FrozenXid or a normal transaction ID.");
        }

        lock (_sync)
        {
            _relationOldestXid[relation] = oldestUnfrozenXid;
        }
    }

    public void MarkFrozen(string relation, uint newOldestUnfrozenXid)
    {
        ValidateRelation(relation);
        if (newOldestUnfrozenXid != FrozenXid && !IsNormalXid(newOldestUnfrozenXid))
        {
            throw new ArgumentOutOfRangeException(
                nameof(newOldestUnfrozenXid),
                "New oldest unfrozen XID must be FrozenXid or a normal transaction ID.");
        }

        lock (_sync)
        {
            if (!_relationOldestXid.ContainsKey(relation))
            {
                throw new KeyNotFoundException($"Relation '{relation}' is not tracked by the wraparound guard.");
            }

            _relationOldestXid[relation] = newOldestUnfrozenXid;
        }
    }

    public XidGuardStatus EvaluateRelation(string relation, uint currentXid)
    {
        ValidateRelation(relation);
        if (!IsNormalXid(currentXid))
        {
            throw new ArgumentOutOfRangeException(nameof(currentXid), "Current XID must be a normal transaction ID.");
        }

        lock (_sync)
        {
            if (!_relationOldestXid.TryGetValue(relation, out uint oldest))
            {
                throw new KeyNotFoundException($"Relation '{relation}' is not tracked by the wraparound guard.");
            }

            return BuildStatus(relation, oldest, currentXid);
        }
    }

    public IReadOnlyList<XidGuardStatus> EvaluateAll(uint currentXid)
    {
        if (!IsNormalXid(currentXid))
        {
            throw new ArgumentOutOfRangeException(nameof(currentXid), "Current XID must be a normal transaction ID.");
        }

        lock (_sync)
        {
            return _relationOldestXid
                .Select(kv => BuildStatus(kv.Key, kv.Value, currentXid))
                .OrderByDescending(static s => s.Age)
                .ThenBy(static s => s.Relation, StringComparer.Ordinal)
                .ToList();
        }
    }

    public IReadOnlyList<XidGuardStatus> GetRelationsRequiringFreeze(uint currentXid)
    {
        return EvaluateAll(currentXid)
            .Where(static s => s.RequiresImmediateFreeze)
            .ToList();
    }

    public bool ShouldBlockNewWrites(uint currentXid)
    {
        return EvaluateAll(currentXid).Any(static s => s.BlocksNewWrites);
    }

    public void AssertWriteAllowed(string relation, uint currentXid)
    {
        var status = EvaluateRelation(relation, currentXid);
        if (status.BlocksNewWrites)
        {
            throw new InvalidOperationException(
                $"Writes to relation '{relation}' are blocked due to XID wraparound risk (age={status.Age}). Run aggressive VACUUM FREEZE immediately.");
        }
    }

    public uint GetGlobalOldestXid(uint currentXid)
    {
        if (!IsNormalXid(currentXid))
        {
            throw new ArgumentOutOfRangeException(nameof(currentXid), "Current XID must be a normal transaction ID.");
        }

        lock (_sync)
        {
            uint oldest = currentXid;
            uint maxAge = 0;
            foreach (uint xid in _relationOldestXid.Values)
            {
                uint age = ComputeAge(xid, currentXid);
                if (age > maxAge)
                {
                    maxAge = age;
                    oldest = xid;
                }
            }

            return oldest;
        }
    }

    private XidGuardStatus BuildStatus(string relation, uint oldestXid, uint currentXid)
    {
        uint age = ComputeAge(oldestXid, currentXid);
        uint remaining = age >= MaxSafeXidAge ? 0u : MaxSafeXidAge - age;

        WraparoundRiskLevel risk;
        if (age >= _emergencyThreshold)
        {
            risk = WraparoundRiskLevel.Emergency;
        }
        else if (age >= _criticalThreshold)
        {
            risk = WraparoundRiskLevel.Critical;
        }
        else if (age >= _warningThreshold)
        {
            risk = WraparoundRiskLevel.Warning;
        }
        else
        {
            risk = WraparoundRiskLevel.Normal;
        }

        return new XidGuardStatus(
            relation,
            oldestXid,
            currentXid,
            age,
            remaining,
            risk,
            risk >= WraparoundRiskLevel.Critical,
            risk == WraparoundRiskLevel.Emergency);
    }

    private static void ValidateRelation(string relation)
    {
        if (string.IsNullOrWhiteSpace(relation))
        {
            throw new ArgumentException("Relation name cannot be null or whitespace.", nameof(relation));
        }
    }
}
