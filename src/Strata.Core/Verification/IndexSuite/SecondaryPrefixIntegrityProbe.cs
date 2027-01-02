using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Index;
using Strata.Core.Index.FullText;

namespace Strata.Core.Verification.IndexSuite;

public sealed record PrefixProbeReport(
    int DistinctKeys,
    int TotalEntries,
    int PrefixQueriesVerified,
    int DeleteOperationsVerified,
    int RadixQueriesVerified,
    IReadOnlyList<string> Failures)
{
    public bool Succeeded => Failures.Count == 0;
}

public sealed class SecondaryPrefixIntegrityProbe
{
    public PrefixProbeReport VerifySecondaryIndex(
        IReadOnlyList<(string Key, RecordPointer Pointer)> entries,
        IReadOnlyList<string> prefixes,
        IReadOnlyList<(string Key, RecordPointer Pointer)> removals)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(prefixes);
        ArgumentNullException.ThrowIfNull(removals);

        SecondaryStringIndex index = new("idx_probe_text", "probe_table", "col_text");
        SortedDictionary<string, List<RecordPointer>> oracle = new(StringComparer.Ordinal);
        List<string> failures = new();

        foreach ((string key, RecordPointer ptr) in entries)
        {
            index.Add(key, ptr);
            if (!oracle.TryGetValue(key, out List<RecordPointer>? list))
            {
                list = new List<RecordPointer>();
                oracle[key] = list;
            }

            if (!list.Contains(ptr))
            {
                list.Add(ptr);
            }
        }

        int prefixChecks = VerifySecondaryState(index, oracle, prefixes, failures, "post_insert");
        int deleteVerified = 0;

        foreach ((string key, RecordPointer ptr) in removals)
        {
            bool expectedRemoved = oracle.TryGetValue(key, out List<RecordPointer>? list) && list.Remove(ptr);
            if (expectedRemoved && list is { Count: 0 })
            {
                oracle.Remove(key);
            }

            bool actualRemoved = index.Remove(key, ptr);
            if (actualRemoved != expectedRemoved)
            {
                failures.Add($"Remove parity mismatch for ({key}, {ptr}): expected {expectedRemoved}, got {actualRemoved}.");
            }

            deleteVerified++;
        }

        prefixChecks += VerifySecondaryState(index, oracle, prefixes, failures, "post_delete");
        IReadOnlyList<(string Key, RecordPointer Pointer)> inverted = index.FindRange("z", "a");
        if (inverted.Count != 0)
        {
            failures.Add($"Inverted secondary range returned {inverted.Count} rows instead of 0.");
        }

        return new PrefixProbeReport(
            index.DistinctKeyCount,
            index.TotalEntryCount,
            prefixChecks,
            deleteVerified,
            0,
            failures);
    }

    public PrefixProbeReport VerifyRadixPrefixTree(
        IReadOnlyList<(string Key, long RowId)> entries,
        IReadOnlyList<string> prefixes,
        IReadOnlyList<string> longestMatchInputs,
        IReadOnlyList<(string Key, long RowId)> removals,
        bool ignoreCase = false)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(prefixes);
        ArgumentNullException.ThrowIfNull(longestMatchInputs);
        ArgumentNullException.ThrowIfNull(removals);

        RadixPrefixTreeIndex radix = new(ignoreCase);
        StringComparer comparer = ignoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        Dictionary<string, HashSet<long>> oracle = new(comparer);
        List<string> failures = new();

        foreach ((string key, long rowId) in entries)
        {
            radix.Insert(key, rowId);
            if (!oracle.TryGetValue(key, out HashSet<long>? ids))
            {
                ids = new HashSet<long>();
                oracle[key] = ids;
            }

            ids.Add(rowId);
        }

        int radixChecks = VerifyRadixState(radix, oracle, prefixes, longestMatchInputs, ignoreCase, failures, "post_insert");
        int deleteVerified = 0;

        foreach ((string key, long rowId) in removals)
        {
            bool expectedRemoved = oracle.TryGetValue(key, out HashSet<long>? ids) && ids.Remove(rowId);
            if (expectedRemoved && ids is { Count: 0 })
            {
                oracle.Remove(key);
            }

            bool actualRemoved = radix.Delete(key, rowId);
            if (actualRemoved != expectedRemoved)
            {
                failures.Add($"Radix delete mismatch for ({key}, {rowId}): expected {expectedRemoved}, got {actualRemoved}.");
            }

            deleteVerified++;
        }

        radixChecks += VerifyRadixState(radix, oracle, prefixes, longestMatchInputs, ignoreCase, failures, "post_delete");
        if (radix.GetNodeCount() < 1)
        {
            failures.Add("Radix tree node count dropped below 1.");
        }

        return new PrefixProbeReport(
            radix.KeyCount,
            radix.EntryCount,
            0,
            deleteVerified,
            radixChecks,
            failures);
    }

    public PrefixProbeReport RunStandardCorpus()
    {
        (string Key, RecordPointer Ptr)[] secondaryEntries =
        {
            ("alpha", new RecordPointer(1, 0)),
            ("alpha", new RecordPointer(1, 1)),
            ("alpha", new RecordPointer(1, 0)),
            ("alphabet", new RecordPointer(1, 2)),
            ("alpine", new RecordPointer(1, 3)),
            ("beta", new RecordPointer(2, 0)),
            ("better", new RecordPointer(2, 1)),
            ("strata", new RecordPointer(3, 0)),
            ("strata_sql", new RecordPointer(3, 1)),
            ("stream", new RecordPointer(3, 2))
        };

        string[] prefixes = { "a", "al", "alp", "alpha", "b", "str", "strata", "zzz", "" };
        (string Key, RecordPointer Ptr)[] secRemovals =
        {
            ("alpha", new RecordPointer(1, 1)),
            ("beta", new RecordPointer(2, 0)),
            ("missing", new RecordPointer(9, 9))
        };

        PrefixProbeReport secondaryReport = VerifySecondaryIndex(secondaryEntries, prefixes, secRemovals);

        (string Key, long RowId)[] radixEntries =
        {
            ("select", 1),
            ("select_all", 2),
            ("selection", 3),
            ("set", 4),
            ("strata", 5),
            ("strata_core", 6),
            ("strata_index", 7),
            ("index", 8)
        };

        string[] radixPrefixes = { "s", "sel", "select", "str", "strata_", "xyz" };
        string[] lpmInputs = { "select_all_rows", "strata_core_v2", "unknown" };
        (string Key, long RowId)[] radixRemovals =
        {
            ("select_all", 2),
            ("set", 4),
            ("nonexistent", 99)
        };

        PrefixProbeReport radixReport = VerifyRadixPrefixTree(radixEntries, radixPrefixes, lpmInputs, radixRemovals, ignoreCase: true);
        List<string> combinedFailures = new();
        combinedFailures.AddRange(secondaryReport.Failures);
        combinedFailures.AddRange(radixReport.Failures);

        return new PrefixProbeReport(
            secondaryReport.DistinctKeys + radixReport.DistinctKeys,
            secondaryReport.TotalEntries + radixReport.TotalEntries,
            secondaryReport.PrefixQueriesVerified,
            secondaryReport.DeleteOperationsVerified + radixReport.DeleteOperationsVerified,
            radixReport.RadixQueriesVerified,
            combinedFailures);
    }

    private static int VerifySecondaryState(
        SecondaryStringIndex index,
        SortedDictionary<string, List<RecordPointer>> oracle,
        IReadOnlyList<string> prefixes,
        List<string> failures,
        string phase)
    {
        int expectedTotal = oracle.Values.Sum(v => v.Count);
        if (index.DistinctKeyCount != oracle.Count || index.TotalEntryCount != expectedTotal)
        {
            failures.Add($"[{phase}] Secondary counts mismatch: expected ({oracle.Count},{expectedTotal}), got ({index.DistinctKeyCount},{index.TotalEntryCount}).");
        }

        int checks = 0;
        foreach (string prefix in prefixes)
        {
            List<(string Key, RecordPointer Ptr)> expectedMatches = oracle
                .Where(kv => kv.Key.StartsWith(prefix, StringComparison.Ordinal))
                .SelectMany(kv => kv.Value.Select(ptr => (kv.Key, ptr)))
                .ToList();

            IReadOnlyList<(string Key, RecordPointer Pointer)> actual = index.FindByPrefix(prefix);
            if (actual.Count != expectedMatches.Count)
            {
                failures.Add($"[{phase}] Prefix '{prefix}' mismatch: expected {expectedMatches.Count}, got {actual.Count}.");
            }
            else
            {
                for (int i = 0; i < actual.Count; i++)
                {
                    if (actual[i].Key != expectedMatches[i].Key || actual[i].Pointer != expectedMatches[i].Ptr)
                    {
                        failures.Add($"[{phase}] Prefix '{prefix}' item {i} mismatch.");
                        break;
                    }
                }
            }

            checks++;
        }

        return checks;
    }

    private static int VerifyRadixState(
        RadixPrefixTreeIndex radix,
        Dictionary<string, HashSet<long>> oracle,
        IReadOnlyList<string> prefixes,
        IReadOnlyList<string> longestMatchInputs,
        bool ignoreCase,
        List<string> failures,
        string phase)
    {
        int expectedEntries = oracle.Values.Sum(v => v.Count);
        if (radix.KeyCount != oracle.Count || radix.EntryCount != expectedEntries)
        {
            failures.Add($"[{phase}] Radix counts mismatch: expected ({oracle.Count},{expectedEntries}), got ({radix.KeyCount},{radix.EntryCount}).");
        }

        StringComparison comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        int checks = 0;
        foreach (string prefix in prefixes)
        {
            IReadOnlyList<RadixPrefixMatch> matches = radix.SearchPrefix(prefix);
            int expectedCount = oracle.Keys.Count(k => k.StartsWith(prefix, comparison));
            if (matches.Count != expectedCount)
            {
                failures.Add($"[{phase}] Radix prefix '{prefix}' expected {expectedCount}, got {matches.Count}.");
            }

            checks++;
        }

        foreach (string input in longestMatchInputs)
        {
            RadixPrefixMatch? best = radix.LongestPrefixMatch(input);
            string? expectedKey = oracle.Keys
                .Where(k => input.StartsWith(k, comparison))
                .OrderByDescending(k => k.Length)
                .FirstOrDefault();

            if (expectedKey is null && best is not null)
            {
                failures.Add($"[{phase}] Unexpected LPM '{best.Key}' for input '{input}'.");
            }
            else if (expectedKey is not null && (best is null || !string.Equals(best.Key, expectedKey, comparison)))
            {
                failures.Add($"[{phase}] LPM mismatch for '{input}': expected '{expectedKey}', got '{best?.Key}'.");
            }

            checks++;
        }

        return checks;
    }
}
