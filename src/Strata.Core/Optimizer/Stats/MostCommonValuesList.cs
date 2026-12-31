using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Optimizer.Stats;

public sealed record MostCommonValueEntry(
    string Value,
    long Frequency,
    double Selectivity);

public sealed class MostCommonValuesList
{
    private readonly IReadOnlyDictionary<string, MostCommonValueEntry> _lookup;

    public string ColumnName { get; }
    public long TotalRows { get; }
    public long NullCount { get; }
    public long DistinctCount { get; }
    public IReadOnlyList<MostCommonValueEntry> Entries { get; }
    public long TotalMcvFrequency { get; }
    public long ResidualFrequency { get; }
    public long ResidualDistinctCount { get; }

    public double NullFraction => TotalRows == 0 ? 0.0 : (double)NullCount / TotalRows;
    public double McvCoverage => TotalRows == 0 ? 0.0 : (double)TotalMcvFrequency / TotalRows;

    private MostCommonValuesList(
        string columnName,
        long totalRows,
        long nullCount,
        long distinctCount,
        IReadOnlyList<MostCommonValueEntry> entries)
    {
        ColumnName = columnName;
        TotalRows = totalRows;
        NullCount = nullCount;
        DistinctCount = distinctCount;
        Entries = entries;

        Dictionary<string, MostCommonValueEntry> map = new(entries.Count, StringComparer.Ordinal);
        long mcvFreq = 0;
        for (int i = 0; i < entries.Count; i++)
        {
            MostCommonValueEntry entry = entries[i];
            map[entry.Value] = entry;
            mcvFreq += entry.Frequency;
        }

        _lookup = map;
        TotalMcvFrequency = mcvFreq;
        long nonNullRows = Math.Max(0L, totalRows - nullCount);
        ResidualFrequency = Math.Max(0L, nonNullRows - mcvFreq);
        ResidualDistinctCount = Math.Max(0L, distinctCount - entries.Count);
    }

    public static MostCommonValuesList Build(
        string columnName,
        IReadOnlyList<string?> values,
        int maxEntries,
        double minFrequencyThreshold = 0.0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(columnName);
        ArgumentNullException.ThrowIfNull(values);
        ValidateParameters(maxEntries, minFrequencyThreshold);

        Dictionary<string, long> frequencies = new(StringComparer.Ordinal);
        long nullCount = 0;
        for (int i = 0; i < values.Count; i++)
        {
            string? raw = values[i];
            if (raw is null)
            {
                nullCount++;
                continue;
            }

            frequencies.TryGetValue(raw, out long existing);
            frequencies[raw] = existing + 1;
        }

        return BuildFromFrequencies(columnName, frequencies, nullCount, maxEntries, minFrequencyThreshold);
    }

    public static MostCommonValuesList BuildFromFrequencies(
        string columnName,
        IReadOnlyDictionary<string, long> frequencies,
        long nullCount,
        int maxEntries,
        double minFrequencyThreshold = 0.0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(columnName);
        ArgumentNullException.ThrowIfNull(frequencies);
        ArgumentOutOfRangeException.ThrowIfNegative(nullCount);
        ValidateParameters(maxEntries, minFrequencyThreshold);

        long nonNullTotal = 0;
        foreach (KeyValuePair<string, long> kvp in frequencies)
        {
            if (kvp.Key is null)
            {
                throw new ArgumentException("Frequency dictionary cannot contain null keys.", nameof(frequencies));
            }

            if (kvp.Value <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(frequencies), "All frequency values must be positive.");
            }

            nonNullTotal += kvp.Value;
        }

        long totalRows = nonNullTotal + nullCount;
        if (totalRows == 0 || maxEntries == 0)
        {
            return new MostCommonValuesList(
                columnName,
                totalRows,
                nullCount,
                frequencies.Count,
                Array.Empty<MostCommonValueEntry>());
        }

        List<MostCommonValueEntry> selected = frequencies
            .Select(kvp => new MostCommonValueEntry(
                kvp.Key,
                kvp.Value,
                (double)kvp.Value / totalRows))
            .Where(e => e.Selectivity >= minFrequencyThreshold)
            .OrderByDescending(e => e.Frequency)
            .ThenBy(e => e.Value, StringComparer.Ordinal)
            .Take(maxEntries)
            .ToList();

        return new MostCommonValuesList(columnName, totalRows, nullCount, frequencies.Count, selected);
    }

    public bool TryGetFrequency(string value, out long frequency)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (_lookup.TryGetValue(value, out MostCommonValueEntry? entry))
        {
            frequency = entry.Frequency;
            return true;
        }

        frequency = 0;
        return false;
    }

    public bool TryGetSelectivity(string value, out double selectivity)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (_lookup.TryGetValue(value, out MostCommonValueEntry? entry))
        {
            selectivity = entry.Selectivity;
            return true;
        }

        selectivity = 0.0;
        return false;
    }

    public double EstimateEqualitySelectivity(string? value)
    {
        if (TotalRows == 0)
        {
            return 0.0;
        }

        if (value is null)
        {
            return NullFraction;
        }

        if (_lookup.TryGetValue(value, out MostCommonValueEntry? entry))
        {
            return entry.Selectivity;
        }

        if (ResidualFrequency <= 0 || ResidualDistinctCount <= 0)
        {
            return 0.0;
        }

        return (double)ResidualFrequency / (ResidualDistinctCount * (double)TotalRows);
    }

    public double EstimateInListSelectivity(IEnumerable<string?> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (TotalRows == 0)
        {
            return 0.0;
        }

        bool sawNull = false;
        HashSet<string> seen = new(StringComparer.Ordinal);
        double total = 0.0;

        foreach (string? item in values)
        {
            if (item is null)
            {
                if (!sawNull)
                {
                    sawNull = true;
                    total += NullFraction;
                }

                continue;
            }

            if (seen.Add(item))
            {
                total += EstimateEqualitySelectivity(item);
            }
        }

        return Math.Clamp(total, 0.0, 1.0);
    }

    public double EstimateNotEqualSelectivity(string? value)
    {
        if (TotalRows == 0)
        {
            return 0.0;
        }

        if (value is null)
        {
            return Math.Clamp(1.0 - NullFraction, 0.0, 1.0);
        }

        double equalSel = EstimateEqualitySelectivity(value);
        return Math.Clamp(1.0 - NullFraction - equalSel, 0.0, 1.0);
    }

    public double ComputeSkewRatio()
    {
        long nonNullRows = TotalRows - NullCount;
        if (Entries.Count == 0 || nonNullRows <= 0 || DistinctCount <= 0)
        {
            return 1.0;
        }

        double avgFreq = (double)nonNullRows / DistinctCount;
        return Entries[0].Frequency / avgFreq;
    }

    public MostCommonValuesList Merge(
        MostCommonValuesList other,
        int maxEntries,
        double minFrequencyThreshold = 0.0)
    {
        ArgumentNullException.ThrowIfNull(other);
        ValidateParameters(maxEntries, minFrequencyThreshold);

        if (!string.Equals(ColumnName, other.ColumnName, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                $"Cannot merge MCV lists for different columns ('{ColumnName}' vs '{other.ColumnName}').",
                nameof(other));
        }

        Dictionary<string, long> combined = new(StringComparer.Ordinal);
        for (int i = 0; i < Entries.Count; i++)
        {
            combined[Entries[i].Value] = Entries[i].Frequency;
        }

        for (int i = 0; i < other.Entries.Count; i++)
        {
            MostCommonValueEntry entry = other.Entries[i];
            combined.TryGetValue(entry.Value, out long existing);
            combined[entry.Value] = existing + entry.Frequency;
        }

        return BuildFromFrequencies(
            ColumnName,
            combined,
            NullCount + other.NullCount,
            maxEntries,
            minFrequencyThreshold);
    }

    private static void ValidateParameters(int maxEntries, double minFrequencyThreshold)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxEntries);
        if (double.IsNaN(minFrequencyThreshold) || minFrequencyThreshold < 0.0 || minFrequencyThreshold > 1.0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(minFrequencyThreshold),
                "Minimum frequency threshold must be between 0.0 and 1.0.");
        }
    }
}
