using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Storage;

namespace Strata.Core.Buffer.Concurrency;

public enum BufferMemoryClass : byte
{
    CatalogAndMetadata = 0,
    IndexPages = 1,
    HeapData = 2,
    TempAndSortSpill = 3,
    WalAndRecovery = 4
}

public readonly record struct MemoryClassPolicy(
    BufferMemoryClass MemoryClass,
    int MinReservedFrames,
    int SoftTargetFrames,
    int HardMaxFrames);

public enum BudgetAllocationOutcome : byte
{
    Granted = 0,
    DeniedClassHardCap = 1,
    DeniedGlobalReserve = 2,
    DeniedPoolFull = 3
}

public readonly record struct BudgetAllocationResult(
    bool Granted,
    BudgetAllocationOutcome Outcome,
    BufferMemoryClass MemoryClass,
    int ClassUsedFrames,
    int GlobalUsedFrames,
    int GlobalFreeFrames);

public readonly record struct ClassEvictionTarget(
    BufferMemoryClass MemoryClass,
    int CurrentUsedFrames,
    int SoftTargetFrames,
    int ReclaimableFrames,
    int RecommendedEvictCount);

public sealed record MemoryClassSnapshot(
    BufferMemoryClass MemoryClass,
    int MinReservedFrames,
    int SoftTargetFrames,
    int HardMaxFrames,
    int UsedFrames,
    long UsedBytes,
    long Denials,
    bool AboveSoftTarget);

public sealed record MemoryPressureReport(
    int TotalFrames,
    int UsedFrames,
    int FreeFrames,
    long TotalBudgetBytes,
    long UsedBytes,
    double UtilizationRatio,
    bool IsUnderSoftPressure,
    bool IsCriticalPressure,
    IReadOnlyList<ClassEvictionTarget> EvictionTargets);

/// <summary>
/// Controlador hierárquico de orçamento de memória do Buffer Pool por classe de páginas,
/// garantindo reservas mínimas por subsistema, empréstimo elástico de folga e metas de despejo sob pressão.
/// </summary>
public sealed class BufferMemoryBudgeter
{
    private sealed class ClassState
    {
        public ClassState(MemoryClassPolicy policy)
        {
            Policy = policy;
        }

        public MemoryClassPolicy Policy { get; set; }
        public int UsedFrames { get; set; }
        public long Denials { get; set; }
    }

    private readonly object _sync = new();
    private readonly int _pageSizeBytes;
    private readonly int _frameDescriptorOverheadBytes;
    private readonly long _bytesPerFrame;
    private readonly double _softPressureThreshold;
    private readonly double _criticalPressureThreshold;
    private readonly Dictionary<BufferMemoryClass, ClassState> _classes = new();
    private long _totalMemoryBytes;
    private int _totalFrames;
    private int _globalUsedFrames;

    public BufferMemoryBudgeter(
        long totalMemoryBytes,
        int pageSizeBytes = PageManager.PageSize,
        int frameDescriptorOverheadBytes = 64,
        double softPressureThreshold = 0.80,
        double criticalPressureThreshold = 0.92,
        IEnumerable<MemoryClassPolicy>? customPolicies = null)
    {
        if (pageSizeBytes < 512)
        {
            throw new ArgumentOutOfRangeException(nameof(pageSizeBytes), "Page size must be >= 512 bytes.");
        }
        if (frameDescriptorOverheadBytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(frameDescriptorOverheadBytes), "Overhead cannot be negative.");
        }
        if (softPressureThreshold <= 0.0 || softPressureThreshold >= 1.0 || double.IsNaN(softPressureThreshold))
        {
            throw new ArgumentOutOfRangeException(nameof(softPressureThreshold), "Soft threshold must be in (0.0, 1.0).");
        }
        if (criticalPressureThreshold < softPressureThreshold || criticalPressureThreshold > 1.0 || double.IsNaN(criticalPressureThreshold))
        {
            throw new ArgumentOutOfRangeException(nameof(criticalPressureThreshold), "Critical threshold must be in [soft, 1.0].");
        }

        _pageSizeBytes = pageSizeBytes;
        _frameDescriptorOverheadBytes = frameDescriptorOverheadBytes;
        _bytesPerFrame = (long)pageSizeBytes + frameDescriptorOverheadBytes;
        if (totalMemoryBytes < _bytesPerFrame)
        {
            throw new ArgumentOutOfRangeException(
                nameof(totalMemoryBytes),
                $"Total memory budget ({totalMemoryBytes}) must fit at least one frame ({_bytesPerFrame} bytes).");
        }

        _totalMemoryBytes = totalMemoryBytes;
        _totalFrames = (int)Math.Min(int.MaxValue, totalMemoryBytes / _bytesPerFrame);
        _softPressureThreshold = softPressureThreshold;
        _criticalPressureThreshold = criticalPressureThreshold;

        InitializePolicies(customPolicies);
    }

    public int PageSizeBytes => _pageSizeBytes;

    public int FrameDescriptorOverheadBytes => _frameDescriptorOverheadBytes;

    public long BytesPerFrame => _bytesPerFrame;

    public long TotalMemoryBytes
    {
        get { lock (_sync) { return _totalMemoryBytes; } }
    }

    public int TotalFrames
    {
        get { lock (_sync) { return _totalFrames; } }
    }

    public int GlobalUsedFrames
    {
        get { lock (_sync) { return _globalUsedFrames; } }
    }

    public BudgetAllocationResult TryAllocateFrame(BufferMemoryClass memoryClass)
    {
        ValidateMemoryClass(memoryClass);
        lock (_sync)
        {
            ClassState state = _classes[memoryClass];
            int globalFree = _totalFrames - _globalUsedFrames;

            if (globalFree <= 0)
            {
                state.Denials += 1;
                return new BudgetAllocationResult(
                    false,
                    BudgetAllocationOutcome.DeniedPoolFull,
                    memoryClass,
                    state.UsedFrames,
                    _globalUsedFrames,
                    0);
            }

            if (state.UsedFrames >= state.Policy.HardMaxFrames)
            {
                state.Denials += 1;
                return new BudgetAllocationResult(
                    false,
                    BudgetAllocationOutcome.DeniedClassHardCap,
                    memoryClass,
                    state.UsedFrames,
                    _globalUsedFrames,
                    globalFree);
            }

            int protectedForOthers = ComputeProtectedReserveExcluding(memoryClass);
            if (globalFree - 1 < protectedForOthers)
            {
                state.Denials += 1;
                return new BudgetAllocationResult(
                    false,
                    BudgetAllocationOutcome.DeniedGlobalReserve,
                    memoryClass,
                    state.UsedFrames,
                    _globalUsedFrames,
                    globalFree);
            }

            state.UsedFrames += 1;
            _globalUsedFrames += 1;
            return new BudgetAllocationResult(
                true,
                BudgetAllocationOutcome.Granted,
                memoryClass,
                state.UsedFrames,
                _globalUsedFrames,
                globalFree - 1);
        }
    }

    public void AllocateFrameOrThrow(BufferMemoryClass memoryClass)
    {
        BudgetAllocationResult result = TryAllocateFrame(memoryClass);
        if (!result.Granted)
        {
            int totalFrames = result.GlobalUsedFrames + result.GlobalFreeFrames;
            throw new StrataStorageException(
                "ST3143",
                $"Buffer memory budget denied allocation for {memoryClass} ({result.Outcome}): classUsed={result.ClassUsedFrames}, globalUsed={result.GlobalUsedFrames}/{totalFrames}.");
        }
    }

    public void ReleaseFrame(BufferMemoryClass memoryClass, int count = 1)
    {
        ValidateMemoryClass(memoryClass);
        if (count < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(count), "Release count must be >= 1.");
        }

        lock (_sync)
        {
            ClassState state = _classes[memoryClass];
            if (state.UsedFrames < count)
            {
                throw new StrataStorageException(
                    "ST3142",
                    $"Cannot release {count} frame(s) from {memoryClass}; only {state.UsedFrames} frame(s) allocated.");
            }
            state.UsedFrames -= count;
            _globalUsedFrames -= count;
        }
    }

    public MemoryClassSnapshot GetClassSnapshot(BufferMemoryClass memoryClass)
    {
        ValidateMemoryClass(memoryClass);
        lock (_sync)
        {
            ClassState state = _classes[memoryClass];
            return new MemoryClassSnapshot(
                memoryClass,
                state.Policy.MinReservedFrames,
                state.Policy.SoftTargetFrames,
                state.Policy.HardMaxFrames,
                state.UsedFrames,
                state.UsedFrames * _bytesPerFrame,
                state.Denials,
                state.UsedFrames > state.Policy.SoftTargetFrames);
        }
    }

    public IReadOnlyList<MemoryClassSnapshot> GetAllClassSnapshots()
    {
        lock (_sync)
        {
            return _classes.Values
                .OrderBy(static c => (byte)c.Policy.MemoryClass)
                .Select(c => new MemoryClassSnapshot(
                    c.Policy.MemoryClass,
                    c.Policy.MinReservedFrames,
                    c.Policy.SoftTargetFrames,
                    c.Policy.HardMaxFrames,
                    c.UsedFrames,
                    c.UsedFrames * _bytesPerFrame,
                    c.Denials,
                    c.UsedFrames > c.Policy.SoftTargetFrames))
                .ToList();
        }
    }

    public MemoryPressureReport EvaluatePressure(int additionalFramesNeeded = 0)
    {
        if (additionalFramesNeeded < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(additionalFramesNeeded), "Additional frames cannot be negative.");
        }

        lock (_sync)
        {
            int free = _totalFrames - _globalUsedFrames;
            double utilization = _totalFrames == 0 ? 1.0 : (double)_globalUsedFrames / _totalFrames;
            bool softPressure = utilization >= _softPressureThreshold;
            bool criticalPressure = utilization >= _criticalPressureThreshold;

            int softWatermarkFrames = (int)Math.Floor(_totalFrames * _softPressureThreshold);
            int excessAboveSoft = Math.Max(0, _globalUsedFrames - softWatermarkFrames);
            int shortfallForRequest = Math.Max(0, additionalFramesNeeded - free);
            int totalToReclaim = Math.Max(excessAboveSoft, shortfallForRequest);

            List<ClassEvictionTarget> targets = BuildEvictionTargets(totalToReclaim);
            return new MemoryPressureReport(
                _totalFrames,
                _globalUsedFrames,
                free,
                _totalMemoryBytes,
                _globalUsedFrames * _bytesPerFrame,
                utilization,
                softPressure,
                criticalPressure,
                targets);
        }
    }

    public bool TryResizeBudget(long newTotalMemoryBytes)
    {
        if (newTotalMemoryBytes < _bytesPerFrame)
        {
            throw new ArgumentOutOfRangeException(
                nameof(newTotalMemoryBytes),
                $"New total memory ({newTotalMemoryBytes}) must fit at least one frame ({_bytesPerFrame} bytes).");
        }

        int newTotalFrames = (int)Math.Min(int.MaxValue, newTotalMemoryBytes / _bytesPerFrame);
        lock (_sync)
        {
            int minSum = _classes.Values.Sum(static c => c.Policy.MinReservedFrames);
            if (newTotalFrames < _globalUsedFrames || newTotalFrames < minSum)
            {
                return false;
            }

            _totalMemoryBytes = newTotalMemoryBytes;
            _totalFrames = newTotalFrames;
            foreach (ClassState state in _classes.Values)
            {
                MemoryClassPolicy p = state.Policy;
                int hard = Math.Clamp(p.HardMaxFrames, p.MinReservedFrames, newTotalFrames);
                int soft = Math.Clamp(p.SoftTargetFrames, p.MinReservedFrames, hard);
                state.Policy = new MemoryClassPolicy(p.MemoryClass, p.MinReservedFrames, soft, hard);
            }
            return true;
        }
    }

    private void InitializePolicies(IEnumerable<MemoryClassPolicy>? customPolicies)
    {
        if (customPolicies is null)
        {
            RegisterDefaultPolicy(BufferMemoryClass.CatalogAndMetadata, 0.10, 0.20, 0.40);
            RegisterDefaultPolicy(BufferMemoryClass.IndexPages, 0.15, 0.30, 0.60);
            RegisterDefaultPolicy(BufferMemoryClass.HeapData, 0.20, 0.50, 0.85);
            RegisterDefaultPolicy(BufferMemoryClass.TempAndSortSpill, 0.05, 0.20, 0.50);
            RegisterDefaultPolicy(BufferMemoryClass.WalAndRecovery, 0.05, 0.15, 0.35);
            return;
        }

        HashSet<BufferMemoryClass> seen = new();
        int totalReserved = 0;
        foreach (MemoryClassPolicy policy in customPolicies)
        {
            ValidateMemoryClass(policy.MemoryClass);
            if (!seen.Add(policy.MemoryClass))
            {
                throw new StrataStorageException("ST3141", $"Duplicate memory policy for class {policy.MemoryClass}.");
            }
            if (policy.MinReservedFrames < 0
                || policy.SoftTargetFrames < policy.MinReservedFrames
                || policy.HardMaxFrames < policy.SoftTargetFrames
                || policy.HardMaxFrames > _totalFrames)
            {
                throw new StrataStorageException(
                    "ST3141",
                    $"Invalid policy bounds for {policy.MemoryClass}: min={policy.MinReservedFrames}, soft={policy.SoftTargetFrames}, hard={policy.HardMaxFrames}, total={_totalFrames}.");
            }

            totalReserved += policy.MinReservedFrames;
            _classes[policy.MemoryClass] = new ClassState(policy);
        }

        if (totalReserved > _totalFrames)
        {
            throw new StrataStorageException(
                "ST3141",
                $"Sum of minimum reserved frames ({totalReserved}) exceeds total frames ({_totalFrames}).");
        }

        foreach (BufferMemoryClass cls in Enum.GetValues<BufferMemoryClass>())
        {
            if (!_classes.ContainsKey(cls))
            {
                _classes[cls] = new ClassState(new MemoryClassPolicy(cls, 0, _totalFrames, _totalFrames));
            }
        }
    }

    private void RegisterDefaultPolicy(BufferMemoryClass cls, double minRatio, double softRatio, double hardRatio)
    {
        int minFrames = (int)Math.Floor(_totalFrames * minRatio);
        int softFrames = Math.Max(minFrames, (int)Math.Floor(_totalFrames * softRatio));
        int hardFrames = Math.Max(softFrames, Math.Min(_totalFrames, (int)Math.Ceiling(_totalFrames * hardRatio)));
        _classes[cls] = new ClassState(new MemoryClassPolicy(cls, minFrames, softFrames, hardFrames));
    }

    private int ComputeProtectedReserveExcluding(BufferMemoryClass targetClass)
    {
        int protectedFrames = 0;
        foreach (ClassState other in _classes.Values)
        {
            if (other.Policy.MemoryClass != targetClass && other.UsedFrames < other.Policy.MinReservedFrames)
            {
                protectedFrames += other.Policy.MinReservedFrames - other.UsedFrames;
            }
        }
        return protectedFrames;
    }

    private List<ClassEvictionTarget> BuildEvictionTargets(int totalToReclaim)
    {
        List<ClassState> ordered = _classes.Values
            .OrderByDescending(static c => Math.Max(0, c.UsedFrames - c.Policy.SoftTargetFrames))
            .ThenByDescending(static c => Math.Max(0, c.UsedFrames - c.Policy.MinReservedFrames))
            .ThenBy(static c => (byte)c.Policy.MemoryClass)
            .ToList();

        int remaining = totalToReclaim;
        Dictionary<BufferMemoryClass, int> planned = new(_classes.Count);
        foreach (ClassState c in ordered)
        {
            planned[c.Policy.MemoryClass] = 0;
        }

        foreach (ClassState c in ordered)
        {
            if (remaining <= 0)
            {
                break;
            }
            int aboveSoft = Math.Max(0, c.UsedFrames - c.Policy.SoftTargetFrames);
            int take = Math.Min(remaining, aboveSoft);
            if (take > 0)
            {
                planned[c.Policy.MemoryClass] += take;
                remaining -= take;
            }
        }

        foreach (ClassState c in ordered)
        {
            if (remaining <= 0)
            {
                break;
            }
            int alreadyPlanned = planned[c.Policy.MemoryClass];
            int aboveMinLeft = Math.Max(0, c.UsedFrames - c.Policy.MinReservedFrames - alreadyPlanned);
            int take = Math.Min(remaining, aboveMinLeft);
            if (take > 0)
            {
                planned[c.Policy.MemoryClass] += take;
                remaining -= take;
            }
        }

        List<ClassEvictionTarget> result = new(ordered.Count);
        foreach (ClassState c in _classes.Values.OrderBy(static s => (byte)s.Policy.MemoryClass))
        {
            int reclaimable = Math.Max(0, c.UsedFrames - c.Policy.MinReservedFrames);
            result.Add(new ClassEvictionTarget(
                c.Policy.MemoryClass,
                c.UsedFrames,
                c.Policy.SoftTargetFrames,
                reclaimable,
                planned[c.Policy.MemoryClass]));
        }
        return result;
    }

    private static void ValidateMemoryClass(BufferMemoryClass memoryClass)
    {
        if (!Enum.IsDefined(memoryClass))
        {
            throw new ArgumentOutOfRangeException(nameof(memoryClass), $"Unknown memory class: {memoryClass}.");
        }
    }
}
