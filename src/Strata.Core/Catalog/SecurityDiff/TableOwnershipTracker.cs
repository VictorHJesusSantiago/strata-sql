using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Storage;

namespace Strata.Core.Catalog.SecurityDiff;

public enum CatalogObjectKind
{
    Table = 1,
    View = 2,
    MaterializedView = 3,
    Sequence = 4,
    Index = 5
}

public sealed record OwnershipRecord(
    string SchemaName,
    string ObjectName,
    CatalogObjectKind Kind,
    string Owner,
    DateTimeOffset AssignedAtUtc,
    string AssignedBy);

public sealed record OwnershipTransferEvent(
    string QualifiedName,
    string PreviousOwner,
    string NewOwner,
    string ExecutedBy,
    DateTimeOffset TransferredAtUtc,
    string Reason);

/// <summary>
/// Controla propriedade de objetos do catálogo, transferências autorizadas,
/// encadeamento de propriedade (ownership chaining) e trilha de auditoria.
/// </summary>
public sealed class TableOwnershipTracker
{
    private readonly Dictionary<string, OwnershipRecord> _records =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, HashSet<string>> _dependencies =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, HashSet<string>> _reverseDependencies =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly List<OwnershipTransferEvent> _auditTrail = new();

    public int TrackedObjectCount => _records.Count;

    public static string QualifyName(string schemaName, string objectName)
    {
        if (string.IsNullOrWhiteSpace(schemaName))
        {
            throw new StrataStorageException("ST2401", "Nome do schema não pode ser vazio.");
        }
        if (string.IsNullOrWhiteSpace(objectName))
        {
            throw new StrataStorageException("ST2401", "Nome do objeto não pode ser vazio.");
        }
        return $"{schemaName.Trim()}.{objectName.Trim()}";
    }

    public OwnershipRecord AssignInitialOwner(
        string schemaName,
        string objectName,
        CatalogObjectKind kind,
        string owner,
        string assignedBy = "SYSTEM")
    {
        string qualified = QualifyName(schemaName, objectName);
        if (string.IsNullOrWhiteSpace(owner))
        {
            throw new StrataStorageException("ST2401", "Nome do proprietário inicial não pode ser vazio.");
        }
        if (string.IsNullOrWhiteSpace(assignedBy))
        {
            throw new StrataStorageException("ST2401", "Identificador do autor da atribuição não pode ser vazio.");
        }
        if (_records.ContainsKey(qualified))
        {
            throw new StrataStorageException("ST2402", $"Objeto '{qualified}' já possui proprietário registrado.");
        }

        OwnershipRecord record = new(
            schemaName.Trim(),
            objectName.Trim(),
            kind,
            owner.Trim(),
            DateTimeOffset.UtcNow,
            assignedBy.Trim());
        _records[qualified] = record;
        return record;
    }

    public bool TryGetOwner(string schemaName, string objectName, out OwnershipRecord? record)
    {
        record = null;
        if (string.IsNullOrWhiteSpace(schemaName) || string.IsNullOrWhiteSpace(objectName))
        {
            return false;
        }
        string qualified = $"{schemaName.Trim()}.{objectName.Trim()}";
        return _records.TryGetValue(qualified, out record);
    }

    public OwnershipRecord GetRequiredOwner(string schemaName, string objectName)
    {
        string qualified = QualifyName(schemaName, objectName);
        if (!_records.TryGetValue(qualified, out OwnershipRecord? record) || record is null)
        {
            throw new StrataStorageException("ST2403", $"Objeto '{qualified}' não possui registro de propriedade.");
        }
        return record;
    }

    public OwnershipRecord TransferOwnership(
        string schemaName,
        string objectName,
        string newOwner,
        string executedBy,
        bool isSuperuser = false,
        string reason = "ALTER OWNER")
    {
        if (string.IsNullOrWhiteSpace(newOwner))
        {
            throw new StrataStorageException("ST2401", "Novo proprietário não pode ser vazio.");
        }
        if (string.IsNullOrWhiteSpace(executedBy))
        {
            throw new StrataStorageException("ST2401", "Executor da transferência não pode ser vazio.");
        }

        OwnershipRecord current = GetRequiredOwner(schemaName, objectName);
        string qualified = QualifyName(current.SchemaName, current.ObjectName);
        string cleanExecutor = executedBy.Trim();
        string cleanNewOwner = newOwner.Trim();

        if (!isSuperuser && !string.Equals(current.Owner, cleanExecutor, StringComparison.OrdinalIgnoreCase))
        {
            throw new StrataStorageException(
                "ST2404",
                $"Usuário '{cleanExecutor}' não tem permissão para transferir propriedade de '{qualified}' (dono atual: '{current.Owner}').");
        }

        if (string.Equals(current.Owner, cleanNewOwner, StringComparison.OrdinalIgnoreCase))
        {
            return current;
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        OwnershipRecord updated = current with
        {
            Owner = cleanNewOwner,
            AssignedAtUtc = now,
            AssignedBy = cleanExecutor
        };
        _records[qualified] = updated;

        _auditTrail.Add(new OwnershipTransferEvent(
            qualified,
            current.Owner,
            cleanNewOwner,
            cleanExecutor,
            now,
            string.IsNullOrWhiteSpace(reason) ? "ALTER OWNER" : reason.Trim()));

        return updated;
    }

    public void RegisterDependency(
        string dependentSchema,
        string dependentObject,
        string targetSchema,
        string targetObject)
    {
        string dependent = QualifyName(dependentSchema, dependentObject);
        string target = QualifyName(targetSchema, targetObject);
        _ = GetRequiredOwner(dependentSchema, dependentObject);
        _ = GetRequiredOwner(targetSchema, targetObject);

        if (string.Equals(dependent, target, StringComparison.OrdinalIgnoreCase))
        {
            throw new StrataStorageException("ST2405", $"Objeto '{dependent}' não pode depender de si próprio.");
        }
        if (PathExists(target, dependent))
        {
            throw new StrataStorageException(
                "ST2405",
                $"Dependência '{dependent}' -> '{target}' criaria ciclo entre objetos do catálogo.");
        }

        if (!_dependencies.TryGetValue(dependent, out HashSet<string>? deps))
        {
            deps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            _dependencies[dependent] = deps;
        }
        deps.Add(target);

        if (!_reverseDependencies.TryGetValue(target, out HashSet<string>? rev))
        {
            rev = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            _reverseDependencies[target] = rev;
        }
        rev.Add(dependent);
    }

    public bool HasUnbrokenOwnershipChain(
        string dependentSchema,
        string dependentObject,
        string targetSchema,
        string targetObject)
    {
        OwnershipRecord depRecord = GetRequiredOwner(dependentSchema, dependentObject);
        OwnershipRecord targetRecord = GetRequiredOwner(targetSchema, targetObject);
        string dependent = QualifyName(depRecord.SchemaName, depRecord.ObjectName);
        string target = QualifyName(targetRecord.SchemaName, targetRecord.ObjectName);

        if (!string.Equals(depRecord.Owner, targetRecord.Owner, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!PathExists(dependent, target))
        {
            return true;
        }

        HashSet<string> visited = new(StringComparer.OrdinalIgnoreCase);
        Queue<string> queue = new();
        queue.Enqueue(dependent);
        visited.Add(dependent);

        while (queue.Count > 0)
        {
            string current = queue.Dequeue();
            if (string.Equals(current, target, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (!_dependencies.TryGetValue(current, out HashSet<string>? nextSet))
            {
                continue;
            }
            foreach (string next in nextSet)
            {
                if (_records.TryGetValue(next, out OwnershipRecord? nextRec) &&
                    string.Equals(nextRec.Owner, depRecord.Owner, StringComparison.OrdinalIgnoreCase) &&
                    visited.Add(next))
                {
                    queue.Enqueue(next);
                }
            }
        }
        return false;
    }

    public IReadOnlyList<OwnershipTransferEvent> ReassignOwnedObjects(
        string fromOwner,
        string toOwner,
        string executedBy,
        bool isSuperuser = false)
    {
        if (string.IsNullOrWhiteSpace(fromOwner) || string.IsNullOrWhiteSpace(toOwner))
        {
            throw new StrataStorageException("ST2401", "Proprietários de origem e destino devem ser informados.");
        }
        if (string.IsNullOrWhiteSpace(executedBy))
        {
            throw new StrataStorageException("ST2401", "Executor da reatribuição deve ser informado.");
        }

        string source = fromOwner.Trim();
        string destination = toOwner.Trim();
        string executor = executedBy.Trim();
        if (!isSuperuser && !string.Equals(source, executor, StringComparison.OrdinalIgnoreCase))
        {
            throw new StrataStorageException(
                "ST2404",
                $"Usuário '{executor}' não autorizado a executar REASSIGN OWNED para '{source}'.");
        }

        List<OwnershipRecord> owned = _records.Values
            .Where(r => string.Equals(r.Owner, source, StringComparison.OrdinalIgnoreCase))
            .OrderBy(r => r.SchemaName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.ObjectName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        int startIdx = _auditTrail.Count;
        foreach (OwnershipRecord item in owned)
        {
            TransferOwnership(item.SchemaName, item.ObjectName, destination, executor, isSuperuser, "REASSIGN OWNED");
        }
        return _auditTrail.Skip(startIdx).ToArray();
    }

    public void RemoveObject(string schemaName, string objectName, bool forceCascadeDependencies = false)
    {
        OwnershipRecord record = GetRequiredOwner(schemaName, objectName);
        string qualified = QualifyName(record.SchemaName, record.ObjectName);

        if (_reverseDependencies.TryGetValue(qualified, out HashSet<string>? dependents) && dependents.Count > 0)
        {
            if (!forceCascadeDependencies)
            {
                string list = string.Join(", ", dependents.OrderBy(d => d, StringComparer.OrdinalIgnoreCase));
                throw new StrataStorageException(
                    "ST2406",
                    $"Não é possível remover '{qualified}': existem objetos dependentes ({list}).");
            }
            foreach (string dep in dependents.ToArray())
            {
                if (_records.TryGetValue(dep, out OwnershipRecord? depRec))
                {
                    RemoveObject(depRec.SchemaName, depRec.ObjectName, forceCascadeDependencies: true);
                }
            }
        }

        if (_dependencies.TryGetValue(qualified, out HashSet<string>? targets))
        {
            foreach (string t in targets)
            {
                if (_reverseDependencies.TryGetValue(t, out HashSet<string>? rev))
                {
                    rev.Remove(qualified);
                }
            }
            _dependencies.Remove(qualified);
        }
        _reverseDependencies.Remove(qualified);
        _records.Remove(qualified);
    }

    public IReadOnlyList<OwnershipRecord> GetOwnedObjects(string owner, CatalogObjectKind? kindFilter = null)
    {
        if (string.IsNullOrWhiteSpace(owner))
        {
            return Array.Empty<OwnershipRecord>();
        }
        string cleanOwner = owner.Trim();
        return _records.Values
            .Where(r => string.Equals(r.Owner, cleanOwner, StringComparison.OrdinalIgnoreCase) &&
                        (!kindFilter.HasValue || r.Kind == kindFilter.Value))
            .OrderBy(r => r.SchemaName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.ObjectName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public IReadOnlyList<OwnershipTransferEvent> GetAuditTrail(string? qualifiedNameFilter = null)
    {
        if (string.IsNullOrWhiteSpace(qualifiedNameFilter))
        {
            return _auditTrail.ToArray();
        }
        string filter = qualifiedNameFilter.Trim();
        return _auditTrail
            .Where(e => string.Equals(e.QualifiedName, filter, StringComparison.OrdinalIgnoreCase))
            .ToArray();
    }

    private bool PathExists(string start, string goal)
    {
        HashSet<string> visited = new(StringComparer.OrdinalIgnoreCase);
        Queue<string> queue = new();
        queue.Enqueue(start);
        visited.Add(start);
        while (queue.Count > 0)
        {
            string current = queue.Dequeue();
            if (string.Equals(current, goal, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (!_dependencies.TryGetValue(current, out HashSet<string>? nextSet))
            {
                continue;
            }
            foreach (string next in nextSet)
            {
                if (visited.Add(next))
                {
                    queue.Enqueue(next);
                }
            }
        }
        return false;
    }
}
