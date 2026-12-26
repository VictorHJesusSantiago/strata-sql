using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Text;
using Strata.Core.Storage;

namespace Strata.Core.Catalog.MaterializedViews;

public enum DropBehavior
{
    Restrict = 1,
    Cascade = 2
}

public sealed record DropStep(
    int Order,
    CatalogObjectId Target,
    string Reason,
    bool IsDirectTarget);

public sealed record DropImpactSummary(
    CatalogObjectId RootTarget,
    int TotalObjectsAffected,
    IReadOnlyDictionary<CatalogObjectKind, int> CountsByKind);

public sealed record DropPlan(
    CatalogObjectId RootTarget,
    DropBehavior Behavior,
    bool CanExecute,
    IReadOnlyList<DropStep> Steps,
    IReadOnlyList<string> BlockingObjects);

/// <summary>
/// Planejador e executor de remoção (DROP RESTRICT / DROP CASCADE) sobre o grafo de catálogo,
/// garantindo ordenação reversa de dependências e respeito a objetos protegidos.
/// </summary>
public sealed class CascadeDropPlanner
{
    private readonly DependencyGraphResolver _graphResolver;
    private readonly MaterializedViewRegistry? _viewRegistry;
    private readonly Dictionary<string, string> _protectedObjects = new(StringComparer.OrdinalIgnoreCase);

    public CascadeDropPlanner(DependencyGraphResolver graphResolver, MaterializedViewRegistry? viewRegistry = null)
    {
        _graphResolver = graphResolver ?? throw new ArgumentNullException(nameof(graphResolver));
        _viewRegistry = viewRegistry;
    }

    public void ProtectObject(string schemaName, string objectName, string reason)
    {
        string key = DependencyGraphResolver.NormalizeKey(schemaName, objectName);
        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new StrataStorageException("ST2406", "Motivo da proteção de objeto não pode ser vazio.");
        }
        _protectedObjects[key] = reason.Trim();
    }

    public bool UnprotectObject(string schemaName, string objectName)
    {
        string key = DependencyGraphResolver.NormalizeKey(schemaName, objectName);
        return _protectedObjects.Remove(key);
    }

    public bool IsProtected(string schemaName, string objectName, [NotNullWhen(true)] out string? reason)
    {
        string key = DependencyGraphResolver.NormalizeKey(schemaName, objectName);
        return _protectedObjects.TryGetValue(key, out reason);
    }

    public DropPlan BuildPlan(string schemaName, string objectName, DropBehavior behavior = DropBehavior.Restrict)
    {
        if (!_graphResolver.TryGetObject(schemaName, objectName, out CatalogObjectId? root))
        {
            string key = DependencyGraphResolver.NormalizeKey(schemaName, objectName);
            throw new StrataStorageException("ST2401", $"Objeto '{key}' não encontrado para planejamento de DROP.");
        }

        IReadOnlyList<CatalogObjectId> downstreamOrdered = _graphResolver.GetSubgraphRefreshOrder(root.SchemaName, root.ObjectName);
        List<string> blockers = new();

        if (_protectedObjects.TryGetValue(root.QualifiedName, out string? rootReason))
        {
            blockers.Add($"Protegido '{root.QualifiedName}': {rootReason}");
        }

        if (behavior == DropBehavior.Restrict)
        {
            IReadOnlyList<CatalogObjectId> directDeps = _graphResolver.GetDirectDependents(root.SchemaName, root.ObjectName);
            foreach (CatalogObjectId dep in directDeps)
            {
                blockers.Add($"Objeto dependente '{dep.QualifiedName}' ({dep.Kind}) impede DROP RESTRICT.");
            }
        }
        else
        {
            foreach (CatalogObjectId dep in downstreamOrdered)
            {
                if (_protectedObjects.TryGetValue(dep.QualifiedName, out string? depReason))
                {
                    blockers.Add($"Dependente protegido '{dep.QualifiedName}': {depReason}");
                }
            }
        }

        if (blockers.Count > 0)
        {
            return new DropPlan(root, behavior, CanExecute: false, Array.Empty<DropStep>(), blockers);
        }

        List<DropStep> steps = new(downstreamOrdered.Count + 1);
        int order = 1;
        for (int i = downstreamOrdered.Count - 1; i >= 0; i--)
        {
            CatalogObjectId dep = downstreamOrdered[i];
            steps.Add(new DropStep(order++, dep, $"Dependente de '{root.QualifiedName}' removido em cascata.", IsDirectTarget: false));
        }
        steps.Add(new DropStep(order, root, "Alvo explícito do comando DROP.", IsDirectTarget: true));

        return new DropPlan(root, behavior, CanExecute: true, steps, Array.Empty<string>());
    }

    public DropPlan BuildExecutablePlanOrThrow(string schemaName, string objectName, DropBehavior behavior = DropBehavior.Restrict)
    {
        DropPlan plan = BuildPlan(schemaName, objectName, behavior);
        if (!plan.CanExecute)
        {
            bool hasProtectionBlocker = plan.BlockingObjects.Any(b => b.StartsWith("Protegido", StringComparison.Ordinal) || b.StartsWith("Dependente protegido", StringComparison.Ordinal));
            string code = hasProtectionBlocker ? "ST2403" : "ST2402";
            throw new StrataStorageException(code, string.Join(" | ", plan.BlockingObjects));
        }
        return plan;
    }

    public IReadOnlyList<CatalogObjectId> ExecutePlan(DropPlan plan, Action<CatalogObjectId>? onDropCallback = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (!plan.CanExecute || plan.Steps.Count == 0)
        {
            throw new StrataStorageException("ST2404", $"Plano de DROP para '{plan.RootTarget.QualifiedName}' não pode ser executado.");
        }

        HashSet<string> plannedKeys = plan.Steps
            .Select(s => s.Target.QualifiedName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (DropStep step in plan.Steps)
        {
            if (!_graphResolver.ContainsObject(step.Target.SchemaName, step.Target.ObjectName))
            {
                throw new StrataStorageException("ST2401", $"Plano obsoleto: objeto '{step.Target.QualifiedName}' não existe mais no catálogo.");
            }
            foreach (CatalogObjectId currentDep in _graphResolver.GetDirectDependents(step.Target.SchemaName, step.Target.ObjectName))
            {
                if (!plannedKeys.Contains(currentDep.QualifiedName))
                {
                    throw new StrataStorageException("ST2405", $"Plano obsoleto: novo dependente '{currentDep.QualifiedName}' não previsto no plano.");
                }
            }
        }

        List<CatalogObjectId> dropped = new(plan.Steps.Count);
        foreach (DropStep step in plan.Steps.OrderBy(s => s.Order))
        {
            onDropCallback?.Invoke(step.Target);
            if (_viewRegistry is not null && _viewRegistry.TryGet(step.Target.SchemaName, step.Target.ObjectName, out _))
            {
                _viewRegistry.Unregister(step.Target.SchemaName, step.Target.ObjectName, cascade: false);
            }
            else
            {
                _graphResolver.RemoveObject(step.Target.SchemaName, step.Target.ObjectName);
            }
            _protectedObjects.Remove(step.Target.QualifiedName);
            dropped.Add(step.Target);
        }
        return dropped;
    }

    public DropImpactSummary GetImpactSummary(string schemaName, string objectName)
    {
        if (!_graphResolver.TryGetObject(schemaName, objectName, out CatalogObjectId? root))
        {
            string key = DependencyGraphResolver.NormalizeKey(schemaName, objectName);
            throw new StrataStorageException("ST2401", $"Objeto '{key}' não encontrado no grafo.");
        }

        IReadOnlyList<CatalogObjectId> downstream = _graphResolver.GetTransitiveDependents(root.SchemaName, root.ObjectName);
        Dictionary<CatalogObjectKind, int> byKind = new();
        byKind[root.Kind] = 1;
        foreach (CatalogObjectId dep in downstream)
        {
            byKind[dep.Kind] = byKind.TryGetValue(dep.Kind, out int count) ? count + 1 : 1;
        }
        return new DropImpactSummary(root, 1 + downstream.Count, byKind);
    }

    public static string FormatPlan(DropPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        StringBuilder sb = new();
        sb.AppendLine($"=== Plano DROP {plan.Behavior.ToString().ToUpperInvariant()}: {plan.RootTarget.QualifiedName} ===");
        sb.AppendLine($"Executável: {(plan.CanExecute ? "SIM" : "NÃO")}");
        if (!plan.CanExecute)
        {
            foreach (string blocker in plan.BlockingObjects)
            {
                sb.AppendLine($"  [BLOQUEIO] {blocker}");
            }
            return sb.ToString().TrimEnd();
        }
        foreach (DropStep step in plan.Steps)
        {
            sb.AppendLine($"  {step.Order}. DROP {step.Target.Kind} {step.Target.QualifiedName} — {step.Reason}");
        }
        return sb.ToString().TrimEnd();
    }
}
