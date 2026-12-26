using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Strata.Core.Storage;

namespace Strata.Core.Catalog.SecurityDiff;

public enum CollationPadMode
{
    NoPad = 1,
    PadSpace = 2
}

public sealed record CollationDefinition(
    string Name,
    string LocaleTag,
    bool CaseSensitive,
    bool AccentSensitive,
    CollationPadMode PadMode = CollationPadMode.NoPad,
    bool IsDeterministic = true,
    string? Description = null);

/// <summary>
/// Registro de collations SQL para comparação determinística, geração de chaves de ordenação
/// e resolução de compatibilidade em expressões e índices.
/// </summary>
public sealed class CollationRegistry
{
    public const string DefaultCollationName = "BINARY";

    private readonly Dictionary<string, CollationDefinition> _collations =
        new(StringComparer.OrdinalIgnoreCase);

    public CollationRegistry()
    {
        RegisterBuiltIns();
    }

    public int Count => _collations.Count;

    private void RegisterBuiltIns()
    {
        Register(new CollationDefinition(
            "BINARY",
            "invariant",
            CaseSensitive: true,
            AccentSensitive: true,
            CollationPadMode.NoPad,
            IsDeterministic: true,
            "Comparação ordinal por ponto de código UTF-16."), overwrite: true);

        Register(new CollationDefinition(
            "NOCASE",
            "invariant",
            CaseSensitive: false,
            AccentSensitive: true,
            CollationPadMode.NoPad,
            IsDeterministic: false,
            "Comparação ordinal insensível a maiúsculas/minúsculas."), overwrite: true);

        Register(new CollationDefinition(
            "RTRIM",
            "invariant",
            CaseSensitive: true,
            AccentSensitive: true,
            CollationPadMode.PadSpace,
            IsDeterministic: true,
            "Comparação ordinal ignorando espaços à direita (PAD SPACE)."), overwrite: true);

        Register(new CollationDefinition(
            "UTF8_GENERAL_CI",
            "en-US",
            CaseSensitive: false,
            AccentSensitive: false,
            CollationPadMode.NoPad,
            IsDeterministic: false,
            "Collation cultural geral insensível a caixa e acentos."), overwrite: true);

        Register(new CollationDefinition(
            "PT_BR_CI_AI",
            "pt-BR",
            CaseSensitive: false,
            AccentSensitive: false,
            CollationPadMode.NoPad,
            IsDeterministic: false,
            "Português (Brasil) insensível a caixa e diacríticos."), overwrite: true);

        Register(new CollationDefinition(
            "PT_BR_CS_AS",
            "pt-BR",
            CaseSensitive: true,
            AccentSensitive: true,
            CollationPadMode.NoPad,
            IsDeterministic: true,
            "Português (Brasil) sensível a caixa e diacríticos."), overwrite: true);
    }

    public void Register(CollationDefinition definition, bool overwrite = false)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (string.IsNullOrWhiteSpace(definition.Name))
        {
            throw new StrataStorageException("ST2201", "Nome da collation não pode ser vazio.");
        }
        if (string.IsNullOrWhiteSpace(definition.LocaleTag))
        {
            throw new StrataStorageException("ST2202", $"Collation '{definition.Name}' deve informar um LocaleTag válido.");
        }

        string name = definition.Name.Trim().ToUpperInvariant();
        string localeTag = definition.LocaleTag.Trim();
        _ = ResolveCulture(localeTag, name);

        if (!overwrite && _collations.ContainsKey(name))
        {
            throw new StrataStorageException("ST2203", $"Collation '{name}' já está registrada no catálogo.");
        }

        _collations[name] = definition with { Name = name, LocaleTag = localeTag };
    }

    public bool TryGet(string name, out CollationDefinition? definition)
    {
        definition = null;
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }
        return _collations.TryGetValue(name.Trim(), out definition);
    }

    public CollationDefinition GetRequired(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || !_collations.TryGetValue(name.Trim(), out CollationDefinition? def) || def is null)
        {
            throw new StrataStorageException("ST2204", $"Collation '{name}' não encontrada no registro.");
        }
        return def;
    }

    public IReadOnlyList<CollationDefinition> ListAll()
    {
        return _collations.Values.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public int Compare(string? left, string? right, string collationName)
    {
        CollationDefinition def = GetRequired(collationName);
        if (left is null && right is null) return 0;
        if (left is null) return -1;
        if (right is null) return 1;

        string lhs = def.PadMode == CollationPadMode.PadSpace ? left.TrimEnd(' ') : left;
        string rhs = def.PadMode == CollationPadMode.PadSpace ? right.TrimEnd(' ') : right;

        if (IsInvariantOrdinal(def))
        {
            StringComparison mode = def.CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            return string.Compare(lhs, rhs, mode);
        }

        CultureInfo culture = ResolveCulture(def.LocaleTag, def.Name);
        CompareOptions options = BuildCompareOptions(def);
        return culture.CompareInfo.Compare(lhs, rhs, options);
    }

    public bool Equals(string? left, string? right, string collationName) => Compare(left, right, collationName) == 0;

    public byte[] ComputeSortKeyBytes(string value, string collationName)
    {
        ArgumentNullException.ThrowIfNull(value);
        CollationDefinition def = GetRequired(collationName);
        string prepared = def.PadMode == CollationPadMode.PadSpace ? value.TrimEnd(' ') : value;

        if (IsInvariantOrdinal(def))
        {
            string normalized = def.CaseSensitive ? prepared : prepared.ToUpperInvariant();
            return Encoding.UTF8.GetBytes(normalized);
        }

        CultureInfo culture = ResolveCulture(def.LocaleTag, def.Name);
        CompareOptions options = BuildCompareOptions(def);
        return culture.CompareInfo.GetSortKey(prepared, options).KeyData;
    }

    public string NormalizeForComparison(string value, string collationName)
    {
        ArgumentNullException.ThrowIfNull(value);
        CollationDefinition def = GetRequired(collationName);
        string prepared = def.PadMode == CollationPadMode.PadSpace ? value.TrimEnd(' ') : value;
        if (!def.AccentSensitive)
        {
            prepared = StripDiacritics(prepared);
        }
        if (!def.CaseSensitive)
        {
            CultureInfo culture = ResolveCulture(def.LocaleTag, def.Name);
            prepared = culture.TextInfo.ToLower(prepared);
        }
        return prepared;
    }

    public bool AreCompatible(string leftCollation, string rightCollation)
    {
        CollationDefinition left = GetRequired(leftCollation);
        CollationDefinition right = GetRequired(rightCollation);
        if (string.Equals(left.Name, right.Name, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return left.CaseSensitive == right.CaseSensitive
            && left.AccentSensitive == right.AccentSensitive
            && left.PadMode == right.PadMode
            && string.Equals(left.LocaleTag, right.LocaleTag, StringComparison.OrdinalIgnoreCase);
    }

    public string ResolveCoercedCollation(
        string? explicitCollation,
        string? leftColumnCollation,
        string? rightColumnCollation)
    {
        if (!string.IsNullOrWhiteSpace(explicitCollation))
        {
            return GetRequired(explicitCollation).Name;
        }
        bool hasLeft = !string.IsNullOrWhiteSpace(leftColumnCollation);
        bool hasRight = !string.IsNullOrWhiteSpace(rightColumnCollation);
        if (!hasLeft && !hasRight)
        {
            return DefaultCollationName;
        }
        if (hasLeft && !hasRight)
        {
            return GetRequired(leftColumnCollation!).Name;
        }
        if (!hasLeft && hasRight)
        {
            return GetRequired(rightColumnCollation!).Name;
        }

        string leftName = GetRequired(leftColumnCollation!).Name;
        string rightName = GetRequired(rightColumnCollation!).Name;
        if (AreCompatible(leftName, rightName))
        {
            return leftName;
        }

        throw new StrataStorageException(
            "ST2205",
            $"Conflito implícito de collations entre '{leftName}' e '{rightName}'; especifique COLLATE explicitamente.");
    }

    public IComparer<string?> CreateComparer(string collationName)
    {
        CollationDefinition def = GetRequired(collationName);
        return new CollationStringComparer(this, def.Name);
    }

    private static bool IsInvariantOrdinal(CollationDefinition def)
    {
        return string.Equals(def.LocaleTag, "invariant", StringComparison.OrdinalIgnoreCase)
            && def.AccentSensitive;
    }

    private static CompareOptions BuildCompareOptions(CollationDefinition def)
    {
        CompareOptions options = CompareOptions.None;
        if (!def.CaseSensitive)
        {
            options |= CompareOptions.IgnoreCase;
        }
        if (!def.AccentSensitive)
        {
            options |= CompareOptions.IgnoreNonSpace;
        }
        return options;
    }

    private static CultureInfo ResolveCulture(string localeTag, string collationName)
    {
        if (string.Equals(localeTag, "invariant", StringComparison.OrdinalIgnoreCase))
        {
            return CultureInfo.InvariantCulture;
        }
        try
        {
            return CultureInfo.GetCultureInfo(localeTag, predefinedOnly: true);
        }
        catch (CultureNotFoundException ex)
        {
            throw new StrataStorageException(
                "ST2202",
                $"LocaleTag '{localeTag}' inválido para collation '{collationName}': {ex.Message}");
        }
    }

    private static string StripDiacritics(string input)
    {
        string decomposed = input.Normalize(NormalizationForm.FormD);
        StringBuilder sb = new(decomposed.Length);
        foreach (char ch in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
            {
                sb.Append(ch);
            }
        }
        return sb.ToString().Normalize(NormalizationForm.FormC);
    }

    private sealed class CollationStringComparer : IComparer<string?>
    {
        private readonly CollationRegistry _registry;
        private readonly string _collationName;

        public CollationStringComparer(CollationRegistry registry, string collationName)
        {
            _registry = registry;
            _collationName = collationName;
        }

        public int Compare(string? x, string? y) => _registry.Compare(x, y, _collationName);
    }
}
