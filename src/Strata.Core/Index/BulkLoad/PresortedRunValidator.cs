using System;
using System.Collections.Generic;

namespace Strata.Core.Index.BulkLoad;

public enum DuplicatePolicy
{
    Allow,
    CountOnly,
    Reject
}

public readonly record struct RunViolation(long Index, string Reason);

public sealed class RunValidationResult<TKey>
{
    public RunValidationResult(
        bool isValid,
        long totalCount,
        long duplicateCount,
        long inversionCount,
        int runCount,
        bool hasBounds,
        TKey? minKey,
        TKey? maxKey,
        IReadOnlyList<RunViolation> violations)
    {
        IsValid = isValid;
        TotalCount = totalCount;
        DuplicateCount = duplicateCount;
        InversionCount = inversionCount;
        RunCount = runCount;
        HasBounds = hasBounds;
        MinKey = minKey;
        MaxKey = maxKey;
        Violations = violations;
    }

    public bool IsValid { get; }
    public long TotalCount { get; }
    public long DuplicateCount { get; }
    public long InversionCount { get; }
    public int RunCount { get; }
    public bool HasBounds { get; }
    public TKey? MinKey { get; }
    public TKey? MaxKey { get; }
    public IReadOnlyList<RunViolation> Violations { get; }
}

public sealed class PresortedRunValidator<TKey>
{
    private readonly IComparer<TKey> _comparer;
    private readonly DuplicatePolicy _duplicatePolicy;
    private readonly int _maxViolationsToRecord;

    public PresortedRunValidator(
        IComparer<TKey>? comparer = null,
        DuplicatePolicy duplicatePolicy = DuplicatePolicy.Allow,
        int maxViolationsToRecord = 64)
    {
        if (maxViolationsToRecord < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxViolationsToRecord),
                "Maximum recorded violations must be non-negative.");
        }

        _comparer = comparer ?? Comparer<TKey>.Default;
        _duplicatePolicy = duplicatePolicy;
        _maxViolationsToRecord = maxViolationsToRecord;
    }

    public RunValidationResult<TKey> Validate(IEnumerable<TKey> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);

        long totalCount = 0;
        long duplicateCount = 0;
        long inversionCount = 0;
        int runCount = 0;
        bool hasPrevious = false;
        TKey? previous = default;
        TKey? minKey = default;
        TKey? maxKey = default;
        List<RunViolation> violations = new();

        foreach (TKey current in keys)
        {
            if (!hasPrevious)
            {
                hasPrevious = true;
                previous = current;
                minKey = current;
                maxKey = current;
                runCount = 1;
                totalCount = 1;
                continue;
            }

            int cmp = _comparer.Compare(previous, current);
            if (cmp > 0)
            {
                inversionCount += 1;
                runCount += 1;
                RecordViolation(violations, totalCount, "Out-of-order key detected relative to previous entry.");
            }
            else if (cmp == 0)
            {
                duplicateCount += 1;
                if (_duplicatePolicy == DuplicatePolicy.Reject)
                {
                    RecordViolation(violations, totalCount, "Duplicate key rejected by policy.");
                }
            }

            if (_comparer.Compare(current, minKey) < 0)
            {
                minKey = current;
            }

            if (_comparer.Compare(current, maxKey) > 0)
            {
                maxKey = current;
            }

            previous = current;
            totalCount += 1;
        }

        bool isValid = inversionCount == 0 &&
            (_duplicatePolicy != DuplicatePolicy.Reject || duplicateCount == 0);

        return new RunValidationResult<TKey>(
            isValid,
            totalCount,
            duplicateCount,
            inversionCount,
            runCount,
            hasPrevious,
            minKey,
            maxKey,
            violations);
    }

    public bool ValidatePairwise(TKey previous, TKey current, long index, out RunViolation? violation)
    {
        if (index < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(index), "Entry index must be non-negative.");
        }

        int cmp = _comparer.Compare(previous, current);
        if (cmp > 0)
        {
            violation = new RunViolation(index, "Out-of-order key detected relative to previous entry.");
            return false;
        }

        if (cmp == 0 && _duplicatePolicy == DuplicatePolicy.Reject)
        {
            violation = new RunViolation(index, "Duplicate key rejected by policy.");
            return false;
        }

        violation = null;
        return true;
    }

    public bool IsStrictlySorted(IReadOnlyList<TKey> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);

        for (int i = 1; i < keys.Count; i++)
        {
            if (_comparer.Compare(keys[i - 1], keys[i]) >= 0)
            {
                return false;
            }
        }

        return true;
    }

    public IReadOnlyList<(int Start, int Length)> DetectRunBoundaries(IReadOnlyList<TKey> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);

        List<(int Start, int Length)> boundaries = new();
        if (keys.Count == 0)
        {
            return boundaries;
        }

        int runStart = 0;
        for (int i = 1; i < keys.Count; i++)
        {
            if (_comparer.Compare(keys[i - 1], keys[i]) > 0)
            {
                boundaries.Add((runStart, i - runStart));
                runStart = i;
            }
        }

        boundaries.Add((runStart, keys.Count - runStart));
        return boundaries;
    }

    public void ThrowIfInvalid(IEnumerable<TKey> keys)
    {
        RunValidationResult<TKey> result = Validate(keys);
        if (result.IsValid)
        {
            return;
        }

        string detail = result.Violations.Count > 0
            ? $"First violation at index {result.Violations[0].Index}: {result.Violations[0].Reason}"
            : "Validation failed.";

        throw new InvalidOperationException(
            $"Input sequence is not a valid presorted run (inversions={result.InversionCount}, duplicates={result.DuplicateCount}). {detail}");
    }

    private void RecordViolation(List<RunViolation> violations, long index, string reason)
    {
        if (violations.Count < _maxViolationsToRecord)
        {
            violations.Add(new RunViolation(index, reason));
        }
    }
}
