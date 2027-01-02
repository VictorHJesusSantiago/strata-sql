using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Strata.Core.Security.Masking;

public enum MaskingStrategy
{
    None = 0,
    Full = 1,
    Partial = 2,
    Email = 3,
    Cpf = 4,
    NumericRange = 5,
    Hash = 6,
    DefaultValue = 7
}

public sealed class MaskingPolicy
{
    public string ColumnName { get; }
    public MaskingStrategy Strategy { get; }
    public int PrefixLength { get; }
    public int SuffixLength { get; }
    public char MaskChar { get; }
    public string? DefaultValue { get; }
    public double BucketSize { get; }
    public string? ExemptRole { get; }

    public MaskingPolicy(
        string columnName,
        MaskingStrategy strategy,
        int prefixLength = 0,
        int suffixLength = 0,
        char maskChar = '*',
        string? defaultValue = null,
        double bucketSize = 10.0,
        string? exemptRole = null)
    {
        if (string.IsNullOrWhiteSpace(columnName))
        {
            throw new ArgumentException("Column name cannot be null or whitespace.", nameof(columnName));
        }

        if (prefixLength < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(prefixLength), "Prefix length cannot be negative.");
        }

        if (suffixLength < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(suffixLength), "Suffix length cannot be negative.");
        }

        if (double.IsNaN(bucketSize) || double.IsInfinity(bucketSize) || bucketSize <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(bucketSize), "Bucket size must be a positive finite number.");
        }

        ColumnName = columnName.Trim();
        Strategy = strategy;
        PrefixLength = prefixLength;
        SuffixLength = suffixLength;
        MaskChar = maskChar;
        DefaultValue = defaultValue;
        BucketSize = bucketSize;
        ExemptRole = string.IsNullOrWhiteSpace(exemptRole) ? null : exemptRole.Trim();
    }
}

public sealed class DynamicDataMasker
{
    private readonly Dictionary<string, MaskingPolicy> _policies;
    private readonly HashSet<string> _privilegedRoles;
    private readonly DeterministicTokenHasher? _tokenHasher;

    public DynamicDataMasker(DeterministicTokenHasher? tokenHasher = null)
    {
        _policies = new Dictionary<string, MaskingPolicy>(StringComparer.OrdinalIgnoreCase);
        _privilegedRoles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        _tokenHasher = tokenHasher;
    }

    public int PolicyCount => _policies.Count;

    public DynamicDataMasker AddPolicy(MaskingPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        _policies[policy.ColumnName] = policy;
        return this;
    }

    public bool RemovePolicy(string columnName)
    {
        if (string.IsNullOrWhiteSpace(columnName))
        {
            return false;
        }

        return _policies.Remove(columnName.Trim());
    }

    public bool HasPolicy(string columnName)
    {
        if (string.IsNullOrWhiteSpace(columnName))
        {
            return false;
        }

        return _policies.ContainsKey(columnName.Trim());
    }

    public DynamicDataMasker AddPrivilegedRole(string role)
    {
        if (string.IsNullOrWhiteSpace(role))
        {
            throw new ArgumentException("Role cannot be null or whitespace.", nameof(role));
        }

        _privilegedRoles.Add(role.Trim());
        return this;
    }

    public IReadOnlyList<string> GetRegisteredColumns()
    {
        return _policies.Keys
            .OrderBy(static key => key, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public void Clear()
    {
        _policies.Clear();
    }

    public bool IsExempt(string columnName, IReadOnlyCollection<string>? activeRoles)
    {
        if (activeRoles is null || activeRoles.Count == 0)
        {
            return false;
        }

        foreach (string role in activeRoles)
        {
            if (_privilegedRoles.Contains(role))
            {
                return true;
            }
        }

        if (_policies.TryGetValue(columnName, out MaskingPolicy? policy) && policy.ExemptRole is not null)
        {
            foreach (string role in activeRoles)
            {
                if (string.Equals(role, policy.ExemptRole, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    public string? MaskValue(
        string columnName,
        string? value,
        IReadOnlyCollection<string>? activeRoles = null)
    {
        if (string.IsNullOrWhiteSpace(columnName))
        {
            throw new ArgumentException("Column name cannot be null or whitespace.", nameof(columnName));
        }

        if (value is null)
        {
            return null;
        }

        if (!_policies.TryGetValue(columnName.Trim(), out MaskingPolicy? policy))
        {
            return value;
        }

        if (policy.Strategy == MaskingStrategy.None || IsExempt(policy.ColumnName, activeRoles))
        {
            return value;
        }

        return policy.Strategy switch
        {
            MaskingStrategy.Full => new string(policy.MaskChar, value.Length),
            MaskingStrategy.Partial => ApplyPartialMask(value, policy.PrefixLength, policy.SuffixLength, policy.MaskChar),
            MaskingStrategy.Email => CpfEmailMaskRules.MaskEmail(value, policy.MaskChar),
            MaskingStrategy.Cpf => CpfEmailMaskRules.MaskCpf(value, policy.MaskChar),
            MaskingStrategy.NumericRange => ApplyNumericRangeMask(value, policy.BucketSize, policy.MaskChar),
            MaskingStrategy.Hash => ApplyHashMask(value, policy.ColumnName),
            MaskingStrategy.DefaultValue => policy.DefaultValue ?? new string(policy.MaskChar, 4),
            _ => value
        };
    }

    public string? MaskNullableObject(
        string columnName,
        object? value,
        IReadOnlyCollection<string>? activeRoles = null)
    {
        if (value is null)
        {
            return null;
        }

        string text = value is IFormattable formattable
            ? formattable.ToString(null, CultureInfo.InvariantCulture)
            : value.ToString() ?? string.Empty;

        return MaskValue(columnName, text, activeRoles);
    }

    public Dictionary<string, string?> MaskRow(
        IReadOnlyDictionary<string, string?> row,
        IReadOnlyCollection<string>? activeRoles = null)
    {
        ArgumentNullException.ThrowIfNull(row);

        Dictionary<string, string?> result = new(row.Count, StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, string?> entry in row)
        {
            result[entry.Key] = MaskValue(entry.Key, entry.Value, activeRoles);
        }

        return result;
    }

    public List<Dictionary<string, string?>> MaskRows(
        IEnumerable<IReadOnlyDictionary<string, string?>> rows,
        IReadOnlyCollection<string>? activeRoles = null)
    {
        ArgumentNullException.ThrowIfNull(rows);

        List<Dictionary<string, string?>> results = new();
        foreach (IReadOnlyDictionary<string, string?> row in rows)
        {
            results.Add(MaskRow(row, activeRoles));
        }

        return results;
    }

    private static string ApplyPartialMask(string value, int prefixLength, int suffixLength, char maskChar)
    {
        if (value.Length == 0)
        {
            return string.Empty;
        }

        if (prefixLength + suffixLength >= value.Length)
        {
            return new string(maskChar, value.Length);
        }

        int maskedCount = value.Length - prefixLength - suffixLength;
        string prefix = prefixLength > 0 ? value[..prefixLength] : string.Empty;
        string suffix = suffixLength > 0 ? value[^suffixLength..] : string.Empty;
        return string.Concat(prefix, new string(maskChar, maskedCount), suffix);
    }

    private static string ApplyNumericRangeMask(string value, double bucketSize, char maskChar)
    {
        if (!double.TryParse(value, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out double number)
            || double.IsNaN(number)
            || double.IsInfinity(number))
        {
            return new string(maskChar, value.Length);
        }

        double lower = Math.Floor(number / bucketSize) * bucketSize;
        double upper = lower + bucketSize;
        return string.Create(CultureInfo.InvariantCulture, $"[{lower:0.##}, {upper:0.##})");
    }

    private string ApplyHashMask(string value, string columnName)
    {
        if (_tokenHasher is null)
        {
            throw new InvalidOperationException("Hash masking strategy requires a DeterministicTokenHasher instance.");
        }

        return _tokenHasher.Tokenize(value, columnName);
    }
}
