using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Maintenance.Vacuum;

public sealed record AutoVacuumPolicy(
    double ScaleFactor = 0.2,
    long BaseThreshold = 50,
    double AnalyzeScaleFactor = 0.1,
    long AnalyzeBaseThreshold = 50,
    int MaxConcurrentWorkers = 3,
    uint FreezeAgeTrigger = 150_000_000u,
    uint AntiWraparoundAge = 200_000_000u);

public sealed record RelationVacuumStats(
    string Relation,
    long LiveTuples,
    long DeadTuples,
    long ModifiedSinceAnalyze,
    int TotalPages,
    uint OldestUnfrozenXid,
    DateTimeOffset? LastVacuumUtc,
    DateTimeOffset? LastAnalyzeUtc);

public sealed record VacuumTask(
    string Relation,
    double Priority,
    string Reason,
    double DeadTupleRatio,
    uint XidAge,
    bool NeedsVacuum,
    bool NeedsAnalyze,
    bool NeedsAntiWraparound,
    DateTimeOffset EnqueuedUtc);

public sealed class AutoVacuumScheduler
{
    private readonly object _sync = new();
    private readonly AutoVacuumPolicy _policy;
    private readonly Dictionary<string, RelationVacuumStats> _stats = new(StringComparer.Ordinal);
    private readonly HashSet<string> _activeRelations = new(StringComparer.Ordinal);

    public AutoVacuumScheduler(AutoVacuumPolicy? policy = null)
    {
        _policy = policy ?? new AutoVacuumPolicy();
        ValidatePolicy(_policy);
    }

    public AutoVacuumPolicy Policy => _policy;

    public int ActiveWorkerCount
    {
        get
        {
            lock (_sync)
            {
                return _activeRelations.Count;
            }
        }
    }

    public void UpdateStats(RelationVacuumStats stats)
    {
        ArgumentNullException.ThrowIfNull(stats);
        if (string.IsNullOrWhiteSpace(stats.Relation))
        {
            throw new ArgumentException("Relation name cannot be null or whitespace.", nameof(stats));
        }

        ArgumentOutOfRangeException.ThrowIfNegative(stats.LiveTuples);
        ArgumentOutOfRangeException.ThrowIfNegative(stats.DeadTuples);
        ArgumentOutOfRangeException.ThrowIfNegative(stats.ModifiedSinceAnalyze);
        ArgumentOutOfRangeException.ThrowIfNegative(stats.TotalPages);

        lock (_sync)
        {
            _stats[stats.Relation] = stats;
        }
    }

    public bool RemoveRelation(string relation)
    {
        ValidateRelation(relation);
        lock (_sync)
        {
            _activeRelations.Remove(relation);
            return _stats.Remove(relation);
        }
    }

    public RelationVacuumStats? GetStats(string relation)
    {
        ValidateRelation(relation);
        lock (_sync)
        {
            return _stats.TryGetValue(relation, out var stats) ? stats : null;
        }
    }

    public long ComputeVacuumThreshold(long liveTuples)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(liveTuples);
        return _policy.BaseThreshold + (long)Math.Ceiling(_policy.ScaleFactor * liveTuples);
    }

    public long ComputeAnalyzeThreshold(long liveTuples)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(liveTuples);
        return _policy.AnalyzeBaseThreshold + (long)Math.Ceiling(_policy.AnalyzeScaleFactor * liveTuples);
    }

    public IReadOnlyList<VacuumTask> EvaluatePendingTasks(uint currentXid, DateTimeOffset now)
    {
        lock (_sync)
        {
            var tasks = new List<VacuumTask>();
            foreach (var stats in _stats.Values)
            {
                if (_activeRelations.Contains(stats.Relation))
                {
                    continue;
                }

                var task = EvaluateSingle(stats, currentXid, now);
                if (task is not null)
                {
                    tasks.Add(task);
                }
            }

            return tasks
                .OrderByDescending(static t => t.NeedsAntiWraparound)
                .ThenByDescending(static t => t.Priority)
                .ThenBy(static t => t.Relation, StringComparer.Ordinal)
                .ToList();
        }
    }

    public bool TryAcquireNextTask(uint currentXid, DateTimeOffset now, out VacuumTask? task)
    {
        lock (_sync)
        {
            if (_activeRelations.Count >= _policy.MaxConcurrentWorkers)
            {
                task = null;
                return false;
            }

            var candidates = _stats.Values
                .Where(s => !_activeRelations.Contains(s.Relation))
                .Select(s => EvaluateSingle(s, currentXid, now))
                .Where(static t => t is not null)
                .Cast<VacuumTask>()
                .OrderByDescending(static t => t.NeedsAntiWraparound)
                .ThenByDescending(static t => t.Priority)
                .ThenBy(static t => t.Relation, StringComparer.Ordinal)
                .ToList();

            if (candidates.Count == 0)
            {
                task = null;
                return false;
            }

            task = candidates[0];
            _activeRelations.Add(task.Relation);
            return true;
        }
    }

    public void CompleteTask(
        string relation,
        DateTimeOffset completedUtc,
        bool vacuumed,
        bool analyzed,
        uint? newOldestUnfrozenXid = null)
    {
        ValidateRelation(relation);

        lock (_sync)
        {
            if (!_activeRelations.Remove(relation))
            {
                throw new InvalidOperationException($"Relation '{relation}' does not have an active vacuum task.");
            }

            if (_stats.TryGetValue(relation, out var stats))
            {
                _stats[relation] = stats with
                {
                    DeadTuples = vacuumed ? 0 : stats.DeadTuples,
                    ModifiedSinceAnalyze = analyzed ? 0 : stats.ModifiedSinceAnalyze,
                    LastVacuumUtc = vacuumed ? completedUtc : stats.LastVacuumUtc,
                    LastAnalyzeUtc = analyzed ? completedUtc : stats.LastAnalyzeUtc,
                    OldestUnfrozenXid = newOldestUnfrozenXid ?? stats.OldestUnfrozenXid
                };
            }
        }
    }

    public IReadOnlyList<string> GetActiveRelations()
    {
        lock (_sync)
        {
            return _activeRelations.OrderBy(static r => r, StringComparer.Ordinal).ToList();
        }
    }

    private VacuumTask? EvaluateSingle(RelationVacuumStats stats, uint currentXid, DateTimeOffset now)
    {
        long vacThreshold = ComputeVacuumThreshold(stats.LiveTuples);
        long anaThreshold = ComputeAnalyzeThreshold(stats.LiveTuples);
        uint xidAge = FreezeXidWraparoundGuard.ComputeAge(stats.OldestUnfrozenXid, currentXid);

        bool needsAntiWraparound = xidAge >= _policy.AntiWraparoundAge;
        bool needsVacuum = stats.DeadTuples >= vacThreshold || xidAge >= _policy.FreezeAgeTrigger;
        bool needsAnalyze = stats.ModifiedSinceAnalyze >= anaThreshold;

        if (!needsAntiWraparound && !needsVacuum && !needsAnalyze)
        {
            return null;
        }

        double totalTuples = Math.Max(1.0, stats.LiveTuples + stats.DeadTuples);
        double deadRatio = stats.DeadTuples / totalTuples;
        double priority = 0.0;
        var reasons = new List<string>();

        if (needsAntiWraparound)
        {
            priority += 1000.0 + (xidAge / (double)_policy.AntiWraparoundAge) * 100.0;
            reasons.Add("anti-wraparound");
        }

        if (needsVacuum)
        {
            priority += deadRatio * 100.0 + Math.Min(50.0, stats.DeadTuples / Math.Max(1.0, vacThreshold) * 10.0);
            reasons.Add(stats.DeadTuples >= vacThreshold ? "dead-tuples" : "freeze-age");
        }

        if (needsAnalyze)
        {
            priority += Math.Min(25.0, stats.ModifiedSinceAnalyze / Math.Max(1.0, anaThreshold) * 5.0);
            reasons.Add("analyze");
        }

        return new VacuumTask(
            stats.Relation,
            Math.Round(priority, 4),
            string.Join(",", reasons),
            Math.Round(deadRatio, 6),
            xidAge,
            needsVacuum || needsAntiWraparound,
            needsAnalyze,
            needsAntiWraparound,
            now);
    }

    private static void ValidatePolicy(AutoVacuumPolicy policy)
    {
        if (policy.ScaleFactor < 0.0 || policy.ScaleFactor > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(policy), "ScaleFactor must be in [0, 1].");
        }

        if (policy.AnalyzeScaleFactor < 0.0 || policy.AnalyzeScaleFactor > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(policy), "AnalyzeScaleFactor must be in [0, 1].");
        }

        ArgumentOutOfRangeException.ThrowIfNegative(policy.BaseThreshold);
        ArgumentOutOfRangeException.ThrowIfNegative(policy.AnalyzeBaseThreshold);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(policy.MaxConcurrentWorkers);

        if (policy.AntiWraparoundAge < policy.FreezeAgeTrigger)
        {
            throw new ArgumentException("AntiWraparoundAge must be greater than or equal to FreezeAgeTrigger.", nameof(policy));
        }
    }

    private static void ValidateRelation(string relation)
    {
        if (string.IsNullOrWhiteSpace(relation))
        {
            throw new ArgumentException("Relation name cannot be null or whitespace.", nameof(relation));
        }
    }
}
