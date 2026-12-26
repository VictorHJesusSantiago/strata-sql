using System;
using System.Collections.Generic;
using Strata.Core.Storage;

namespace Strata.Core.Index;

public sealed record IndexVerificationReport(
    bool IsValid,
    int KeysVerified,
    long? MinKey,
    long? MaxKey,
    IReadOnlyList<string> Violations);

/// <summary>
/// Verifica invariantes estruturais e consistência de ordenação de um índice BPlusTreeIndex.
/// </summary>
public static class BPlusTreeIntegrityVerifier
{
    public static IndexVerificationReport Verify(BPlusTreeIndex index)
    {
        ArgumentNullException.ThrowIfNull(index);
        List<string> violations = new();

        if (index.Count == 0)
        {
            return new IndexVerificationReport(true, 0, null, null, violations);
        }

        IReadOnlyList<(long Key, RecordPointer Pointer)> all = index.RangeSearch(long.MinValue, long.MaxValue);
        if (all.Count != index.Count)
        {
            violations.Add($"Contagem divergente: árvore declara {index.Count}, varredura encontrou {all.Count}.");
        }

        long? prevKey = null;
        int checkedCount = 0;
        foreach ((long key, RecordPointer ptr) in all)
        {
            if (prevKey.HasValue && key <= prevKey.Value)
            {
                violations.Add($"Ordem estritamente crescente violada entre {prevKey.Value} e {key}.");
            }
            if (!index.TryFind(key, out RecordPointer lookedUp, out _))
            {
                violations.Add($"Chave {key} visível na varredura de folhas não encontrada via busca na raiz.");
            }
            else if (lookedUp != ptr)
            {
                violations.Add($"Ponteiro divergente para chave {key}: esperado {ptr}, obtido {lookedUp}.");
            }
            prevKey = key;
            checkedCount += 1;
        }

        long? minKey = all.Count > 0 ? all[0].Key : null;
        long? maxKey = all.Count > 0 ? all[^1].Key : null;
        return new IndexVerificationReport(violations.Count == 0, checkedCount, minKey, maxKey, violations);
    }

    public static void AssertValid(BPlusTreeIndex index)
    {
        IndexVerificationReport report = Verify(index);
        if (!report.IsValid)
        {
            throw new StrataStorageException("ST1501", $"Índice B+ inconsistente: {string.Join("; ", report.Violations)}");
        }
    }

    public static string FormatReport(IndexVerificationReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        System.Text.StringBuilder sb = new();
        sb.AppendLine("=== Auditoria Estrutural do Índice B+ ===");
        sb.AppendLine($"Status          : {(report.IsValid ? "ÍNTEGRO" : "CORROMPIDO")}");
        sb.AppendLine($"Chaves Verif.   : {report.KeysVerified}");
        sb.AppendLine($"Intervalo       : [{report.MinKey?.ToString() ?? "-"} .. {report.MaxKey?.ToString() ?? "-"}]");
        if (report.Violations.Count > 0)
        {
            sb.AppendLine("Violações:");
            foreach (string v in report.Violations)
            {
                sb.AppendLine($"  - {v}");
            }
        }
        return sb.ToString().TrimEnd();
    }

    public static bool VerifyPersistenceParity(BPlusTreeIndex original, string indexFilePath)
    {
        ArgumentNullException.ThrowIfNull(original);
        original.SaveToFile(indexFilePath);
        BPlusTreeIndex reloaded = BPlusTreeIndex.LoadFromFile(indexFilePath);
        IndexVerificationReport rep = Verify(reloaded);
        if (!rep.IsValid || reloaded.Count != original.Count)
        {
            return false;
        }
        foreach ((long key, RecordPointer ptr) in original.RangeSearch(long.MinValue, long.MaxValue))
        {
            if (!reloaded.TryFind(key, out RecordPointer loadedPtr, out _) || loadedPtr != ptr)
            {
                return false;
            }
        }
        return true;
    }

    public static bool ContainsDuplicateKeys(BPlusTreeIndex index)
    {
        ArgumentNullException.ThrowIfNull(index);
        HashSet<long> seen = new();
        foreach ((long key, _) in index.RangeSearch(long.MinValue, long.MaxValue))
        {
            if (!seen.Add(key))
            {
                return true;
            }
        }
        return false;
    }
}
