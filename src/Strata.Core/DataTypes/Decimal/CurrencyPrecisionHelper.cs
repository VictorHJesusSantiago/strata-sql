using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Numerics;
using Strata.Core.Storage;

namespace Strata.Core.DataTypes.Decimal;

public sealed record CurrencyProfile(
    string IsoCode,
    string Symbol,
    byte MinorUnitDigits,
    string DisplayName,
    bool SymbolBeforeAmount = true);

public readonly record struct MoneyAmount(Decimal128 Amount, string CurrencyCode);

/// <summary>
/// Gerenciador de precisão monetária ISO-4217: normaliza quantias para unidades menores,
/// realiza conversão cambial, distribui centavos sem perda em rateios/divisões e fornece
/// formatação e parsing seguros por moeda.
/// </summary>
public sealed class CurrencyPrecisionHelper
{
    private readonly Dictionary<string, CurrencyProfile> _profiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Decimal128Arithmetic _arithmetic;
    private readonly DecimalFormattingCodec _codec;

    public CurrencyPrecisionHelper(
        Decimal128Arithmetic? arithmetic = null,
        DecimalFormattingCodec? codec = null)
    {
        _arithmetic = arithmetic ?? new Decimal128Arithmetic(roundingPolicy: RoundingModePolicy.FinancialBankers);
        _codec = codec ?? new DecimalFormattingCodec(_arithmetic.Guard, _arithmetic.Rounding);
        RegisterBuiltInCurrencies();
    }

    public int CurrencyCount => _profiles.Count;

    public void RegisterCurrency(CurrencyProfile profile, bool overwrite = false)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (string.IsNullOrWhiteSpace(profile.IsoCode))
        {
            throw new StrataStorageException("ST2640", "Código ISO da moeda não pode ser vazio.");
        }
        if (string.IsNullOrWhiteSpace(profile.Symbol))
        {
            throw new StrataStorageException("ST2640", $"Símbolo da moeda '{profile.IsoCode}' não pode ser vazio.");
        }
        if (profile.MinorUnitDigits > 18)
        {
            throw new StrataStorageException(
                "ST2641",
                $"Casas decimais da moeda '{profile.IsoCode}' ({profile.MinorUnitDigits}) excedem o limite [0, 18].");
        }

        string code = profile.IsoCode.Trim().ToUpperInvariant();
        if (!overwrite && _profiles.ContainsKey(code))
        {
            throw new StrataStorageException("ST2642", $"Moeda '{code}' já está registrada.");
        }

        _profiles[code] = profile with
        {
            IsoCode = code,
            Symbol = profile.Symbol.Trim(),
            DisplayName = string.IsNullOrWhiteSpace(profile.DisplayName) ? code : profile.DisplayName.Trim()
        };
    }

    public bool TryGetProfile(string currencyCode, [NotNullWhen(true)] out CurrencyProfile? profile)
    {
        profile = null;
        if (string.IsNullOrWhiteSpace(currencyCode))
        {
            return false;
        }
        return _profiles.TryGetValue(currencyCode.Trim(), out profile);
    }

    public CurrencyProfile GetProfileOrThrow(string currencyCode)
    {
        if (!TryGetProfile(currencyCode, out CurrencyProfile? profile))
        {
            throw new StrataStorageException("ST2643", $"Moeda '{currencyCode}' não registrada no catálogo ISO-4217.");
        }
        return profile;
    }

    public IReadOnlyList<CurrencyProfile> ListProfiles()
    {
        return _profiles.Values.OrderBy(p => p.IsoCode, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public MoneyAmount CreateMoney(Decimal128 amount, string currencyCode, SqlRoundingMode? roundingMode = null)
    {
        CurrencyProfile profile = GetProfileOrThrow(currencyCode);
        Decimal128 normalized = _arithmetic.Rescale(amount, profile.MinorUnitDigits, roundingMode);
        return new MoneyAmount(normalized, profile.IsoCode);
    }

    public Decimal128 NormalizeAmount(Decimal128 amount, string currencyCode, SqlRoundingMode? roundingMode = null)
    {
        CurrencyProfile profile = GetProfileOrThrow(currencyCode);
        return _arithmetic.Rescale(amount, profile.MinorUnitDigits, roundingMode);
    }

    public Int128 ToMinorUnits(MoneyAmount money)
    {
        CurrencyProfile profile = GetProfileOrThrow(money.CurrencyCode);
        Decimal128 scaled = _arithmetic.Rescale(money.Amount, profile.MinorUnitDigits);
        return scaled.Mantissa;
    }

    public MoneyAmount FromMinorUnits(Int128 minorUnits, string currencyCode)
    {
        CurrencyProfile profile = GetProfileOrThrow(currencyCode);
        Decimal128 amount = new(minorUnits, profile.MinorUnitDigits);
        return new MoneyAmount(amount, profile.IsoCode);
    }

    public MoneyAmount Add(MoneyAmount left, MoneyAmount right)
    {
        EnsureSameCurrency(left, right);
        CurrencyProfile profile = GetProfileOrThrow(left.CurrencyCode);
        Decimal128 sum = _arithmetic.Add(left.Amount, right.Amount);
        return CreateMoney(sum, profile.IsoCode);
    }

    public MoneyAmount Subtract(MoneyAmount left, MoneyAmount right)
    {
        EnsureSameCurrency(left, right);
        CurrencyProfile profile = GetProfileOrThrow(left.CurrencyCode);
        Decimal128 diff = _arithmetic.Subtract(left.Amount, right.Amount);
        return CreateMoney(diff, profile.IsoCode);
    }

    public MoneyAmount MultiplyByFactor(MoneyAmount money, Decimal128 factor, SqlRoundingMode? roundingMode = null)
    {
        CurrencyProfile profile = GetProfileOrThrow(money.CurrencyCode);
        Decimal128 product = _arithmetic.Multiply(money.Amount, factor);
        Decimal128 rounded = _arithmetic.Rescale(product, profile.MinorUnitDigits, roundingMode);
        return new MoneyAmount(rounded, profile.IsoCode);
    }

    public MoneyAmount Convert(
        MoneyAmount source,
        string targetCurrencyCode,
        Decimal128 exchangeRate,
        SqlRoundingMode? roundingMode = null)
    {
        _ = GetProfileOrThrow(source.CurrencyCode);
        CurrencyProfile target = GetProfileOrThrow(targetCurrencyCode);
        if (exchangeRate <= Decimal128.Zero)
        {
            throw new StrataStorageException("ST2644", "Taxa de câmbio deve ser estritamente positiva.");
        }

        Decimal128 rawConverted = _arithmetic.Multiply(source.Amount, exchangeRate);
        Decimal128 normalized = _arithmetic.Rescale(rawConverted, target.MinorUnitDigits, roundingMode);
        return new MoneyAmount(normalized, target.IsoCode);
    }

    public IReadOnlyList<MoneyAmount> SplitEvenly(MoneyAmount total, int parts)
    {
        if (parts <= 0)
        {
            throw new StrataStorageException("ST2645", $"Quantidade de parcelas ({parts}) deve ser maior que zero.");
        }

        CurrencyProfile profile = GetProfileOrThrow(total.CurrencyCode);
        Int128 minorTotal = ToMinorUnits(total);
        (BigInteger baseShare, BigInteger remainder) = BigInteger.DivRem(minorTotal, parts);
        int extraCount = (int)BigInteger.Abs(remainder);
        int step = remainder.Sign >= 0 ? 1 : -1;

        MoneyAmount[] result = new MoneyAmount[parts];
        for (int i = 0; i < parts; i++)
        {
            BigInteger shareMinor = i < extraCount ? baseShare + step : baseShare;
            Int128 checkedShare = _arithmetic.Guard.EnsureFitsDecimal128Mantissa(shareMinor, nameof(SplitEvenly));
            result[i] = new MoneyAmount(new Decimal128(checkedShare, profile.MinorUnitDigits), profile.IsoCode);
        }
        return result;
    }

    public IReadOnlyList<MoneyAmount> AllocateByWeights(MoneyAmount total, IReadOnlyList<Decimal128> weights)
    {
        ArgumentNullException.ThrowIfNull(weights);
        if (weights.Count == 0)
        {
            throw new StrataStorageException("ST2646", "Lista de pesos para alocação monetária não pode ser vazia.");
        }

        CurrencyProfile profile = GetProfileOrThrow(total.CurrencyCode);
        byte maxWeightScale = 0;
        foreach (Decimal128 w in weights)
        {
            if (w < Decimal128.Zero)
            {
                throw new StrataStorageException("ST2647", "Pesos de alocação monetária não podem ser negativos.");
            }
            if (w.Scale > maxWeightScale)
            {
                maxWeightScale = w.Scale;
            }
        }

        BigInteger[] scaledWeights = new BigInteger[weights.Count];
        BigInteger totalWeight = BigInteger.Zero;
        for (int i = 0; i < weights.Count; i++)
        {
            BigInteger scaled = (BigInteger)weights[i].Mantissa * _arithmetic.Guard.GetPowerOf10Big(maxWeightScale - weights[i].Scale);
            scaledWeights[i] = scaled;
            totalWeight += scaled;
        }

        if (totalWeight.IsZero)
        {
            throw new StrataStorageException("ST2648", "Soma dos pesos de alocação deve ser maior que zero.");
        }

        BigInteger totalMinor = ToMinorUnits(total);
        BigInteger[] shares = new BigInteger[weights.Count];
        (BigInteger AbsRemainder, int Index)[] remainders = new (BigInteger, int)[weights.Count];
        BigInteger allocatedSum = BigInteger.Zero;

        for (int i = 0; i < weights.Count; i++)
        {
            BigInteger numerator = totalMinor * scaledWeights[i];
            (BigInteger q, BigInteger r) = BigInteger.DivRem(numerator, totalWeight);
            shares[i] = q;
            allocatedSum += q;
            remainders[i] = (BigInteger.Abs(r), i);
        }

        BigInteger diff = totalMinor - allocatedSum;
        int unitsLeft = (int)BigInteger.Abs(diff);
        int adjustment = diff.Sign >= 0 ? 1 : -1;

        IOrderedEnumerable<(BigInteger AbsRemainder, int Index)> ranked = remainders
            .OrderByDescending(item => item.AbsRemainder)
            .ThenBy(item => item.Index);

        foreach ((BigInteger _, int index) in ranked)
        {
            if (unitsLeft == 0)
            {
                break;
            }
            shares[index] += adjustment;
            unitsLeft--;
        }

        MoneyAmount[] result = new MoneyAmount[weights.Count];
        for (int i = 0; i < weights.Count; i++)
        {
            Int128 shareMantissa = _arithmetic.Guard.EnsureFitsDecimal128Mantissa(shares[i], nameof(AllocateByWeights));
            result[i] = new MoneyAmount(new Decimal128(shareMantissa, profile.MinorUnitDigits), profile.IsoCode);
        }
        return result;
    }

    public string Format(MoneyAmount money, bool includeIsoCode = false, bool useGrouping = true)
    {
        CurrencyProfile profile = GetProfileOrThrow(money.CurrencyCode);
        Decimal128 normalized = _arithmetic.Rescale(money.Amount, profile.MinorUnitDigits);
        bool negative = normalized.Mantissa < Int128.Zero;
        Decimal128 unsignedAmount = negative ? -normalized : normalized;

        string numberText = _codec.FormatDisplay(unsignedAmount, new DecimalFormatOptions(
            UseGrouping: useGrouping,
            FixedFractionDigits: profile.MinorUnitDigits));

        string core = profile.SymbolBeforeAmount
            ? $"{profile.Symbol}{numberText}"
            : $"{numberText} {profile.Symbol}";
        string signed = negative ? $"-{core}" : core;
        return includeIsoCode ? $"{signed} ({profile.IsoCode})" : signed;
    }

    public MoneyAmount Parse(string input, string? defaultCurrencyCode = null)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            throw new StrataStorageException("ST2649", "Texto monetário não pode ser vazio.");
        }

        string trimmed = input.Trim();
        bool leadingNegative = false;
        if (trimmed.StartsWith("-", StringComparison.Ordinal))
        {
            leadingNegative = true;
            trimmed = trimmed[1..].TrimStart();
        }
        else if (trimmed.StartsWith("+", StringComparison.Ordinal))
        {
            trimmed = trimmed[1..].TrimStart();
        }

        string? detectedCode = null;
        string numericPortion = trimmed;

        foreach (CurrencyProfile profile in _profiles.Values.OrderByDescending(p => p.IsoCode.Length))
        {
            if (numericPortion.StartsWith(profile.IsoCode, StringComparison.OrdinalIgnoreCase) &&
                (numericPortion.Length == profile.IsoCode.Length || char.IsWhiteSpace(numericPortion[profile.IsoCode.Length])))
            {
                detectedCode = profile.IsoCode;
                numericPortion = numericPortion[profile.IsoCode.Length..].Trim();
                break;
            }
            if (numericPortion.EndsWith(profile.IsoCode, StringComparison.OrdinalIgnoreCase) &&
                numericPortion.Length > profile.IsoCode.Length &&
                char.IsWhiteSpace(numericPortion[numericPortion.Length - profile.IsoCode.Length - 1]))
            {
                detectedCode = profile.IsoCode;
                numericPortion = numericPortion[..(numericPortion.Length - profile.IsoCode.Length)].Trim();
                break;
            }
        }

        if (detectedCode is null)
        {
            CurrencyProfile? preferred = defaultCurrencyCode is not null && TryGetProfile(defaultCurrencyCode, out CurrencyProfile? def)
                ? def
                : null;

            if (preferred is not null && TryStripSymbol(numericPortion, preferred.Symbol, out string strippedPref))
            {
                detectedCode = preferred.IsoCode;
                numericPortion = strippedPref;
            }
            else
            {
                foreach (CurrencyProfile profile in _profiles.Values
                    .OrderByDescending(p => p.Symbol.Length)
                    .ThenBy(p => p.IsoCode, StringComparer.Ordinal))
                {
                    if (TryStripSymbol(numericPortion, profile.Symbol, out string stripped))
                    {
                        detectedCode = profile.IsoCode;
                        numericPortion = stripped;
                        break;
                    }
                }
            }
        }

        detectedCode ??= defaultCurrencyCode;
        if (string.IsNullOrWhiteSpace(detectedCode))
        {
            throw new StrataStorageException("ST2650", $"Não foi possível identificar a moeda na entrada '{input}'.");
        }

        if (leadingNegative && numericPortion.StartsWith("-", StringComparison.Ordinal))
        {
            throw new StrataStorageException("ST2649", $"Sinal negativo duplicado na entrada monetária '{input}'.");
        }

        Decimal128 parsed = _codec.Parse(
            numericPortion,
            options: new DecimalParseOptions(AllowGroupingSeparators: true, AllowScientificNotation: false));
        if (leadingNegative)
        {
            parsed = -parsed;
        }
        return CreateMoney(parsed, detectedCode);
    }

    private void EnsureSameCurrency(MoneyAmount left, MoneyAmount right)
    {
        if (!string.Equals(left.CurrencyCode, right.CurrencyCode, StringComparison.OrdinalIgnoreCase))
        {
            throw new StrataStorageException(
                "ST2651",
                $"Incompatibilidade de moedas na operação: '{left.CurrencyCode}' e '{right.CurrencyCode}'.");
        }
    }

    private static bool TryStripSymbol(string text, string symbol, out string remaining)
    {
        if (text.StartsWith(symbol, StringComparison.OrdinalIgnoreCase))
        {
            remaining = text[symbol.Length..].Trim();
            return true;
        }
        if (text.EndsWith(symbol, StringComparison.OrdinalIgnoreCase))
        {
            remaining = text[..^symbol.Length].Trim();
            return true;
        }
        remaining = text;
        return false;
    }

    private void RegisterBuiltInCurrencies()
    {
        CurrencyProfile[] defaults =
        {
            new("USD", "$", 2, "US Dollar"),
            new("BRL", "R$", 2, "Brazilian Real"),
            new("EUR", "€", 2, "Euro"),
            new("GBP", "£", 2, "British Pound"),
            new("JPY", "¥", 0, "Japanese Yen"),
            new("KRW", "₩", 0, "South Korean Won"),
            new("CLP", "CLP$", 0, "Chilean Peso"),
            new("CHF", "CHF", 2, "Swiss Franc"),
            new("CAD", "CA$", 2, "Canadian Dollar"),
            new("AUD", "A$", 2, "Australian Dollar"),
            new("BHD", "BD", 3, "Bahraini Dinar"),
            new("KWD", "KD", 3, "Kuwaiti Dinar"),
            new("OMR", "OMR", 3, "Omani Rial"),
            new("CLF", "UF", 4, "Unidad de Fomento"),
            new("BTC", "₿", 8, "Bitcoin"),
            new("ETH", "Ξ", 18, "Ether")
        };

        foreach (CurrencyProfile profile in defaults)
        {
            RegisterCurrency(profile, overwrite: true);
        }
    }
}
