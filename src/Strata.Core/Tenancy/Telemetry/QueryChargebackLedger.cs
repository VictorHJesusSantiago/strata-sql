using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Tenancy.Telemetry;

public sealed record ChargebackRates(
    decimal CpuSecondRate,
    decimal MemoryGbSecondRate,
    decimal IoOperationRate,
    decimal EgressMbRate)
{
    public void Validate()
    {
        if (CpuSecondRate < 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(CpuSecondRate), CpuSecondRate, "Rate cannot be negative.");
        }

        if (MemoryGbSecondRate < 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(MemoryGbSecondRate), MemoryGbSecondRate, "Rate cannot be negative.");
        }

        if (IoOperationRate < 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(IoOperationRate), IoOperationRate, "Rate cannot be negative.");
        }

        if (EgressMbRate < 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(EgressMbRate), EgressMbRate, "Rate cannot be negative.");
        }
    }
}

public sealed record QueryResourceUsage(
    string QueryId,
    string TenantId,
    DateTimeOffset TimestampUtc,
    double CpuSeconds,
    double MemoryGbSeconds,
    long IoOperations,
    double EgressMb,
    string? PoolName = null);

public sealed record ChargebackEntry(
    string QueryId,
    string TenantId,
    DateTimeOffset TimestampUtc,
    decimal CpuCost,
    decimal MemoryCost,
    decimal IoCost,
    decimal EgressCost,
    decimal TotalCost,
    string PoolName,
    bool IsReversal,
    string? ReferenceQueryId = null,
    string? Note = null);

public sealed record TenantChargebackStatement(
    string TenantId,
    DateTimeOffset FromUtc,
    DateTimeOffset ToUtc,
    int EntryCount,
    decimal CpuCost,
    decimal MemoryCost,
    decimal IoCost,
    decimal EgressCost,
    decimal TotalCost,
    string CurrencyCode);

public sealed class QueryChargebackLedger
{
    public const string DefaultPoolName = "default";

    private readonly object _sync = new();
    private readonly ChargebackRates _rates;
    private readonly string _currencyCode;
    private readonly List<ChargebackEntry> _entries = new();
    private readonly Dictionary<string, ChargebackEntry> _entriesByQueryId = new(StringComparer.Ordinal);
    private readonly HashSet<string> _reversedQueryIds = new(StringComparer.Ordinal);

    public QueryChargebackLedger(ChargebackRates rates, string currencyCode = "USD")
    {
        ArgumentNullException.ThrowIfNull(rates);
        rates.Validate();
        if (string.IsNullOrWhiteSpace(currencyCode))
        {
            throw new ArgumentException("Currency code must not be empty.", nameof(currencyCode));
        }

        _rates = rates;
        _currencyCode = currencyCode.Trim().ToUpperInvariant();
    }

    public ChargebackRates Rates => _rates;

    public string CurrencyCode => _currencyCode;

    public ChargebackEntry RecordQuery(QueryResourceUsage usage)
    {
        ArgumentNullException.ThrowIfNull(usage);
        ValidateUsage(usage);

        decimal cpuCost = RoundCurrency((decimal)usage.CpuSeconds * _rates.CpuSecondRate);
        decimal memoryCost = RoundCurrency((decimal)usage.MemoryGbSeconds * _rates.MemoryGbSecondRate);
        decimal ioCost = RoundCurrency(usage.IoOperations * _rates.IoOperationRate);
        decimal egressCost = RoundCurrency((decimal)usage.EgressMb * _rates.EgressMbRate);
        decimal totalCost = cpuCost + memoryCost + ioCost + egressCost;
        string poolName = string.IsNullOrWhiteSpace(usage.PoolName) ? DefaultPoolName : usage.PoolName.Trim();

        ChargebackEntry entry = new(
            usage.QueryId,
            usage.TenantId,
            usage.TimestampUtc.ToUniversalTime(),
            cpuCost,
            memoryCost,
            ioCost,
            egressCost,
            totalCost,
            poolName,
            IsReversal: false);

        lock (_sync)
        {
            if (_entriesByQueryId.ContainsKey(entry.QueryId))
            {
                throw new InvalidOperationException($"Query '{entry.QueryId}' has already been recorded in the ledger.");
            }

            _entries.Add(entry);
            _entriesByQueryId[entry.QueryId] = entry;
        }

        return entry;
    }

    public ChargebackEntry RecordReversal(string originalQueryId, string reason, DateTimeOffset timestampUtc)
    {
        if (string.IsNullOrWhiteSpace(originalQueryId))
        {
            throw new ArgumentException("Original query ID must not be empty.", nameof(originalQueryId));
        }

        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new ArgumentException("Reversal reason must not be empty.", nameof(reason));
        }

        lock (_sync)
        {
            if (!_entriesByQueryId.TryGetValue(originalQueryId, out ChargebackEntry? original))
            {
                throw new KeyNotFoundException($"Query '{originalQueryId}' was not found in the ledger.");
            }

            if (original.IsReversal)
            {
                throw new InvalidOperationException($"Query '{originalQueryId}' is already a reversal entry.");
            }

            if (!_reversedQueryIds.Add(originalQueryId))
            {
                throw new InvalidOperationException($"Query '{originalQueryId}' has already been reversed.");
            }

            string reversalId = $"{originalQueryId}:rev";
            ChargebackEntry reversal = new(
                reversalId,
                original.TenantId,
                timestampUtc.ToUniversalTime(),
                -original.CpuCost,
                -original.MemoryCost,
                -original.IoCost,
                -original.EgressCost,
                -original.TotalCost,
                original.PoolName,
                IsReversal: true,
                ReferenceQueryId: originalQueryId,
                Note: reason.Trim());

            _entries.Add(reversal);
            _entriesByQueryId[reversalId] = reversal;
            return reversal;
        }
    }

    public decimal EstimateCost(QueryResourceUsage usage)
    {
        ArgumentNullException.ThrowIfNull(usage);
        ValidateUsage(usage);

        decimal cpuCost = RoundCurrency((decimal)usage.CpuSeconds * _rates.CpuSecondRate);
        decimal memoryCost = RoundCurrency((decimal)usage.MemoryGbSeconds * _rates.MemoryGbSecondRate);
        decimal ioCost = RoundCurrency(usage.IoOperations * _rates.IoOperationRate);
        decimal egressCost = RoundCurrency((decimal)usage.EgressMb * _rates.EgressMbRate);
        return cpuCost + memoryCost + ioCost + egressCost;
    }

    public ChargebackEntry? GetEntry(string queryId)
    {
        if (string.IsNullOrWhiteSpace(queryId))
        {
            throw new ArgumentException("Query ID must not be empty.", nameof(queryId));
        }

        lock (_sync)
        {
            return _entriesByQueryId.TryGetValue(queryId, out ChargebackEntry? entry) ? entry : null;
        }
    }

    public IReadOnlyList<ChargebackEntry> GetEntriesForTenant(
        string tenantId,
        DateTimeOffset? fromUtc = null,
        DateTimeOffset? toUtc = null)
    {
        if (string.IsNullOrWhiteSpace(tenantId))
        {
            throw new ArgumentException("Tenant ID must not be empty.", nameof(tenantId));
        }

        if (fromUtc.HasValue && toUtc.HasValue && toUtc.Value < fromUtc.Value)
        {
            throw new ArgumentException("End time must not precede start time.");
        }

        lock (_sync)
        {
            IEnumerable<ChargebackEntry> query = _entries
                .Where(e => string.Equals(e.TenantId, tenantId, StringComparison.Ordinal));

            if (fromUtc.HasValue)
            {
                DateTimeOffset start = fromUtc.Value.ToUniversalTime();
                query = query.Where(e => e.TimestampUtc >= start);
            }

            if (toUtc.HasValue)
            {
                DateTimeOffset end = toUtc.Value.ToUniversalTime();
                query = query.Where(e => e.TimestampUtc <= end);
            }

            return query.OrderBy(e => e.TimestampUtc).ThenBy(e => e.QueryId, StringComparer.Ordinal).ToList();
        }
    }

    public TenantChargebackStatement GetStatement(
        string tenantId,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc)
    {
        IReadOnlyList<ChargebackEntry> entries = GetEntriesForTenant(tenantId, fromUtc, toUtc);
        decimal cpu = entries.Sum(e => e.CpuCost);
        decimal memory = entries.Sum(e => e.MemoryCost);
        decimal io = entries.Sum(e => e.IoCost);
        decimal egress = entries.Sum(e => e.EgressCost);
        decimal total = cpu + memory + io + egress;

        return new TenantChargebackStatement(
            tenantId,
            fromUtc.ToUniversalTime(),
            toUtc.ToUniversalTime(),
            entries.Count,
            cpu,
            memory,
            io,
            egress,
            total,
            _currencyCode);
    }

    public IReadOnlyDictionary<string, decimal> GetTotalByPool(string tenantId)
    {
        IReadOnlyList<ChargebackEntry> entries = GetEntriesForTenant(tenantId);
        return entries
            .GroupBy(e => e.PoolName, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Sum(e => e.TotalCost), StringComparer.Ordinal);
    }

    public decimal GetTotalOutstanding()
    {
        lock (_sync)
        {
            return _entries.Sum(e => e.TotalCost);
        }
    }

    private static decimal RoundCurrency(decimal value)
    {
        return Math.Round(value, 6, MidpointRounding.AwayFromZero);
    }

    private static void ValidateUsage(QueryResourceUsage usage)
    {
        if (string.IsNullOrWhiteSpace(usage.QueryId))
        {
            throw new ArgumentException("Query ID must not be empty.", nameof(usage));
        }

        if (string.IsNullOrWhiteSpace(usage.TenantId))
        {
            throw new ArgumentException("Tenant ID must not be empty.", nameof(usage));
        }

        if (double.IsNaN(usage.CpuSeconds) || double.IsInfinity(usage.CpuSeconds) || usage.CpuSeconds < 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(usage), usage.CpuSeconds, "CPU seconds must be finite and non-negative.");
        }

        if (double.IsNaN(usage.MemoryGbSeconds) || double.IsInfinity(usage.MemoryGbSeconds) || usage.MemoryGbSeconds < 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(usage), usage.MemoryGbSeconds, "Memory GB-seconds must be finite and non-negative.");
        }

        if (usage.IoOperations < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(usage), usage.IoOperations, "IO operations must be non-negative.");
        }

        if (double.IsNaN(usage.EgressMb) || double.IsInfinity(usage.EgressMb) || usage.EgressMb < 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(usage), usage.EgressMb, "Egress MB must be finite and non-negative.");
        }
    }
}
