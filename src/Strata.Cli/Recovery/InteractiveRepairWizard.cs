using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Strata.Cli.Recovery;

public enum RepairActionType
{
    Inspect,
    RemoveStaleLock,
    TruncatePartialWal,
    QuarantineCorruptPage,
    RebuildIndex,
    Skip
}

public enum RepairRiskLevel
{
    Safe,
    Moderate,
    Destructive
}

public sealed record RepairStep(
    string StepId,
    string Title,
    string Description,
    RepairActionType ActionType,
    RepairRiskLevel RiskLevel,
    string Target,
    string CommandHint);

public sealed record RepairDecision(
    string StepId,
    bool Approved,
    string? Note,
    DateTimeOffset DecidedUtc);

public sealed record RepairExecutionResult(
    string StepId,
    bool Executed,
    bool Succeeded,
    string Message);

public sealed record WizardSummary(
    bool DryRun,
    bool Aborted,
    string? AbortReason,
    int TotalSteps,
    int ApprovedCount,
    int SkippedCount,
    int DestructiveApprovedCount,
    IReadOnlyList<RepairDecision> Decisions);

public sealed class InteractiveRepairWizard
{
    private readonly List<RepairStep> _steps = new();
    private readonly HashSet<string> _stepIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<RepairDecision> _decisions = new();
    private int _currentIndex;

    public InteractiveRepairWizard(bool dryRun = false)
    {
        DryRun = dryRun;
    }

    public bool DryRun { get; }
    public bool IsAborted { get; private set; }
    public string? AbortReason { get; private set; }
    public int TotalSteps => _steps.Count;
    public int DecidedCount => _decisions.Count;
    public int CurrentIndex => _currentIndex;
    public bool IsComplete => IsAborted || _currentIndex >= _steps.Count;

    public RepairStep? CurrentStep =>
        !IsComplete && _currentIndex >= 0 && _currentIndex < _steps.Count
            ? _steps[_currentIndex]
            : null;

    public double ProgressPercentage =>
        _steps.Count == 0 ? 100.0 : Math.Round((double)_decisions.Count / _steps.Count * 100.0, 1);

    public IReadOnlyList<RepairStep> Steps => _steps;
    public IReadOnlyList<RepairDecision> Decisions => _decisions;

    public InteractiveRepairWizard AddStep(RepairStep step)
    {
        ArgumentNullException.ThrowIfNull(step);
        if (string.IsNullOrWhiteSpace(step.StepId))
        {
            throw new ArgumentException("StepId cannot be empty.", nameof(step));
        }

        if (string.IsNullOrWhiteSpace(step.Title))
        {
            throw new ArgumentException("Step Title cannot be empty.", nameof(step));
        }

        if (!_stepIds.Add(step.StepId))
        {
            throw new InvalidOperationException($"A repair step with ID '{step.StepId}' already exists.");
        }

        if (_decisions.Count > 0)
        {
            throw new InvalidOperationException("Cannot add steps after decisions have been recorded.");
        }

        _steps.Add(step);
        return this;
    }

    public void AddSteps(IEnumerable<RepairStep> steps)
    {
        ArgumentNullException.ThrowIfNull(steps);
        foreach (RepairStep step in steps)
        {
            AddStep(step);
        }
    }

    public string RenderCurrentPrompt()
    {
        if (IsAborted)
        {
            return $"Wizard aborted: {AbortReason ?? "no reason provided"}";
        }

        RepairStep? step = CurrentStep;
        if (step is null)
        {
            return "All repair steps have been reviewed.";
        }

        StringBuilder sb = new();
        string modeTag = DryRun ? " [DRY-RUN]" : string.Empty;
        sb.AppendLine($"Step {_currentIndex + 1}/{_steps.Count}{modeTag} ({ProgressPercentage:F1}%)");
        sb.AppendLine($"  ID:     {step.StepId}");
        sb.AppendLine($"  Title:  {step.Title}");
        sb.AppendLine($"  Action: {step.ActionType} | Risk: {step.RiskLevel.ToString().ToUpperInvariant()}");
        sb.AppendLine($"  Target: {step.Target}");
        sb.AppendLine($"  Detail: {step.Description}");
        sb.AppendLine($"  Hint:   {step.CommandHint}");
        sb.Append("Apply this step? [y=yes, n=no, s=skip-rest, b=back, a=approve-all, q=quit, ?=help]");
        return sb.ToString();
    }

    public RepairDecision ApplyDecision(bool approve, string? note = null)
    {
        EnsureNotComplete();
        RepairStep step = _steps[_currentIndex];
        RepairDecision decision = new(step.StepId, approve, note, DateTimeOffset.UtcNow);
        _decisions.Add(decision);
        _currentIndex++;
        return decision;
    }

    public string ApplyInput(string? rawInput)
    {
        if (IsComplete)
        {
            return "Wizard has already finished.";
        }

        string token = (rawInput ?? string.Empty).Trim().ToLowerInvariant();
        switch (token)
        {
            case "y":
            case "yes":
                RepairDecision approved = ApplyDecision(true);
                return $"Approved step '{approved.StepId}'.";
            case "n":
            case "no":
                RepairDecision rejected = ApplyDecision(false, "Declined by operator.");
                return $"Skipped step '{rejected.StepId}'.";
            case "a":
            case "all":
                int approvedCount = ApproveRemaining("Approved via approve-all.");
                return $"Approved {approvedCount} remaining step(s).";
            case "s":
            case "skip":
                int skippedCount = SkipRemaining("Skipped remaining via operator command.");
                return $"Skipped {skippedCount} remaining step(s).";
            case "b":
            case "back":
                return GoBack()
                    ? $"Returned to step '{CurrentStep?.StepId}'."
                    : "Already at the first step.";
            case "q":
            case "quit":
                Abort("Cancelled by operator.");
                return "Repair wizard aborted.";
            case "?":
            case "help":
                return "Commands: y (approve), n (skip), a (approve all remaining), s (skip all remaining), b (go back), q (abort).";
            default:
                return $"Unrecognized input '{rawInput}'. Enter y, n, a, s, b, q, or ? for help.";
        }
    }

    public bool GoBack()
    {
        if (IsAborted || _currentIndex == 0 || _decisions.Count == 0)
        {
            return false;
        }

        _currentIndex--;
        _decisions.RemoveAt(_decisions.Count - 1);
        return true;
    }

    public int ApproveRemaining(string? note = null)
    {
        int count = 0;
        while (!IsComplete)
        {
            ApplyDecision(true, note);
            count++;
        }

        return count;
    }

    public int SkipRemaining(string? reason = null)
    {
        int count = 0;
        while (!IsComplete)
        {
            ApplyDecision(false, reason);
            count++;
        }

        return count;
    }

    public void Abort(string reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new ArgumentException("Abort reason cannot be empty.", nameof(reason));
        }

        IsAborted = true;
        AbortReason = reason.Trim();
    }

    public WizardSummary BuildSummary()
    {
        int approved = _decisions.Count(d => d.Approved);
        int skipped = _decisions.Count(d => !d.Approved);
        Dictionary<string, RepairStep> stepMap = _steps.ToDictionary(s => s.StepId, StringComparer.OrdinalIgnoreCase);

        int destructiveApproved = _decisions.Count(d =>
            d.Approved &&
            stepMap.TryGetValue(d.StepId, out RepairStep? step) &&
            step.RiskLevel == RepairRiskLevel.Destructive);

        return new WizardSummary(
            DryRun,
            IsAborted,
            AbortReason,
            _steps.Count,
            approved,
            skipped,
            destructiveApproved,
            _decisions.ToList());
    }

    public IReadOnlyList<RepairExecutionResult> ExecuteApproved(Func<RepairStep, bool> executor)
    {
        ArgumentNullException.ThrowIfNull(executor);
        if (IsAborted)
        {
            throw new InvalidOperationException("Cannot execute steps on an aborted wizard.");
        }

        Dictionary<string, RepairStep> stepMap = _steps.ToDictionary(s => s.StepId, StringComparer.OrdinalIgnoreCase);
        List<RepairExecutionResult> results = new(_decisions.Count);

        foreach (RepairDecision decision in _decisions)
        {
            RepairStep step = stepMap[decision.StepId];
            if (!decision.Approved)
            {
                results.Add(new RepairExecutionResult(step.StepId, Executed: false, Succeeded: true, "Skipped by operator."));
                continue;
            }

            if (DryRun)
            {
                results.Add(new RepairExecutionResult(step.StepId, Executed: false, Succeeded: true, $"[DRY-RUN] Would run {step.ActionType} on {step.Target}."));
                continue;
            }

            try
            {
                bool ok = executor(step);
                results.Add(new RepairExecutionResult(
                    step.StepId,
                    Executed: true,
                    Succeeded: ok,
                    ok ? "Step succeeded." : "Step returned failure."));
            }
            catch (Exception ex)
            {
                results.Add(new RepairExecutionResult(step.StepId, Executed: true, Succeeded: false, ex.Message));
            }
        }

        return results;
    }

    private void EnsureNotComplete()
    {
        if (IsAborted)
        {
            throw new InvalidOperationException("Wizard has been aborted.");
        }

        if (_currentIndex >= _steps.Count)
        {
            throw new InvalidOperationException("No remaining repair steps to decide.");
        }
    }
}
