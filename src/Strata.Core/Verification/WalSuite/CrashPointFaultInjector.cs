using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Strata.Core.Verification.WalSuite;

public enum WalCrashPhase
{
    BeforeAppend,
    AfterAppend,
    BeforeFsync,
    AfterFsync,
    BeforeCheckpoint,
    AfterCheckpoint,
    BeforeTruncate,
    DuringCommit,
    DuringRollback
}

public sealed class WalCrashPointException : InvalidOperationException
{
    public WalCrashPhase Phase { get; }
    public int HitCount { get; }
    public string? SiteId { get; }

    public WalCrashPointException(WalCrashPhase phase, int hitCount, string? siteId, string message)
        : base(message)
    {
        Phase = phase;
        HitCount = hitCount;
        SiteId = siteId;
    }
}

public sealed record FaultInjectionRule(
    WalCrashPhase Phase,
    int TriggerOnHit = 1,
    bool OneShot = true,
    double? Probability = null,
    string? SiteId = null);

public sealed record FaultEvent(
    long Sequence,
    WalCrashPhase Phase,
    int PhaseHitCount,
    string? SiteId,
    bool Triggered,
    string Reason);

public sealed class CrashPointFaultInjector
{
    private readonly Lock _gate = new();
    private readonly Random _random;
    private readonly List<RuleState> _rules = [];
    private readonly Dictionary<WalCrashPhase, int> _hitCounts = new();
    private readonly List<FaultEvent> _events = [];
    private long _sequence;
    private bool _enabled = true;

    public CrashPointFaultInjector(int seed = 42)
    {
        _random = new Random(seed);
    }

    public bool IsEnabled
    {
        get
        {
            using (_gate.EnterScope())
            {
                return _enabled;
            }
        }
    }

    public void Enable()
    {
        using (_gate.EnterScope())
        {
            _enabled = true;
        }
    }

    public void Disable()
    {
        using (_gate.EnterScope())
        {
            _enabled = false;
        }
    }

    public int RegisterRule(FaultInjectionRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        if (rule.TriggerOnHit < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(rule), "TriggerOnHit must be at least 1.");
        }

        if (rule.Probability is { } prob && (double.IsNaN(prob) || prob < 0.0 || prob > 1.0))
        {
            throw new ArgumentOutOfRangeException(nameof(rule), "Probability must be between 0.0 and 1.0.");
        }

        using (_gate.EnterScope())
        {
            RuleState state = new(rule);
            _rules.Add(state);
            return state.Id;
        }
    }

    public bool RemoveRule(int ruleId)
    {
        using (_gate.EnterScope())
        {
            int index = _rules.FindIndex(r => r.Id == ruleId);
            if (index < 0)
            {
                return false;
            }

            _rules.RemoveAt(index);
            return true;
        }
    }

    public void ClearRules()
    {
        using (_gate.EnterScope())
        {
            _rules.Clear();
        }
    }

    public void ResetCounters()
    {
        using (_gate.EnterScope())
        {
            _hitCounts.Clear();
            _events.Clear();
            _sequence = 0;
            foreach (RuleState rule in _rules)
            {
                rule.Consumed = false;
                rule.MatchedHits = 0;
            }
        }
    }

    public int GetHitCount(WalCrashPhase phase)
    {
        using (_gate.EnterScope())
        {
            return _hitCounts.GetValueOrDefault(phase, 0);
        }
    }

    public bool WouldTrigger(WalCrashPhase phase, string? siteId = null)
    {
        using (_gate.EnterScope())
        {
            if (!_enabled)
            {
                return false;
            }

            int nextHit = _hitCounts.GetValueOrDefault(phase, 0) + 1;
            return _rules.Any(r => MatchesRule(r, phase, nextHit, siteId));
        }
    }

    public void Checkpoint(WalCrashPhase phase, string? siteId = null)
    {
        WalCrashPointException? exceptionToThrow = null;

        using (_gate.EnterScope())
        {
            int hitCount = _hitCounts.GetValueOrDefault(phase, 0) + 1;
            _hitCounts[phase] = hitCount;
            _sequence++;

            if (!_enabled)
            {
                _events.Add(new FaultEvent(_sequence, phase, hitCount, siteId, false, "injector_disabled"));
                return;
            }

            RuleState? matched = _rules.FirstOrDefault(r => MatchesRule(r, phase, hitCount, siteId));
            if (matched is null)
            {
                _events.Add(new FaultEvent(_sequence, phase, hitCount, siteId, false, "no_matching_rule"));
                return;
            }

            matched.MatchedHits++;
            if (matched.Rule.Probability is { } prob)
            {
                double roll = _random.NextDouble();
                if (roll > prob)
                {
                    _events.Add(new FaultEvent(_sequence, phase, hitCount, siteId, false, $"prob_skip:{roll:F3}>{prob:F3}"));
                    return;
                }
            }

            if (matched.Rule.OneShot)
            {
                matched.Consumed = true;
            }

            string reason = $"rule#{matched.Id}_triggered_at_hit_{hitCount}";
            _events.Add(new FaultEvent(_sequence, phase, hitCount, siteId, true, reason));
            string sitePart = siteId is null ? string.Empty : $" (site '{siteId}')";
            exceptionToThrow = new WalCrashPointException(
                phase,
                hitCount,
                siteId,
                $"Injected WAL crash at phase {phase}{sitePart} on hit #{hitCount}.");
        }

        if (exceptionToThrow is not null)
        {
            throw exceptionToThrow;
        }
    }

    public IReadOnlyList<FaultEvent> GetEvents()
    {
        using (_gate.EnterScope())
        {
            return _events.ToArray();
        }
    }

    public IReadOnlyList<FaultEvent> GetTriggeredEvents()
    {
        using (_gate.EnterScope())
        {
            return _events.Where(e => e.Triggered).ToArray();
        }
    }

    public IReadOnlyDictionary<WalCrashPhase, int> SnapshotStats()
    {
        using (_gate.EnterScope())
        {
            return new Dictionary<WalCrashPhase, int>(_hitCounts);
        }
    }

    private static bool MatchesRule(RuleState state, WalCrashPhase phase, int hitCount, string? siteId)
    {
        if (state.Consumed || state.Rule.Phase != phase)
        {
            return false;
        }

        if (state.Rule.SiteId is not null && !string.Equals(state.Rule.SiteId, siteId, StringComparison.Ordinal))
        {
            return false;
        }

        return state.Rule.OneShot
            ? hitCount == state.Rule.TriggerOnHit
            : hitCount >= state.Rule.TriggerOnHit;
    }

    private sealed class RuleState
    {
        private static int s_nextId;

        public RuleState(FaultInjectionRule rule)
        {
            Id = Interlocked.Increment(ref s_nextId);
            Rule = rule;
        }

        public int Id { get; }
        public FaultInjectionRule Rule { get; }
        public bool Consumed { get; set; }
        public int MatchedHits { get; set; }
    }
}
