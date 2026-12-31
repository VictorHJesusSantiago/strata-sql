using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Strata.Cli.Input;

public sealed record AliasDefinition(string Name, string Expansion, string? Description = null);

public sealed record AliasResolutionResult(
    string Original,
    string Expanded,
    IReadOnlyList<string> AppliedAliases,
    bool WasExpanded);

public sealed class CommandAliasResolver
{
    private readonly Dictionary<string, AliasDefinition> _aliases = new(StringComparer.OrdinalIgnoreCase);

    public CommandAliasResolver(int maxExpansionDepth = 8)
    {
        if (maxExpansionDepth <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxExpansionDepth), "Maximum expansion depth must be positive.");
        }

        MaxExpansionDepth = maxExpansionDepth;
    }

    public int MaxExpansionDepth { get; }

    public int Count => _aliases.Count;

    public void Register(string name, string expansion, string? description = null)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Alias name cannot be empty.", nameof(name));
        }

        string normalizedName = name.Trim();
        if (normalizedName.Any(char.IsWhiteSpace))
        {
            throw new ArgumentException($"Alias name '{normalizedName}' cannot contain whitespace.", nameof(name));
        }

        if (string.IsNullOrWhiteSpace(expansion))
        {
            throw new ArgumentException("Alias expansion cannot be empty.", nameof(expansion));
        }

        _aliases[normalizedName] = new AliasDefinition(normalizedName, expansion.Trim(), description);
    }

    public bool Remove(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        return _aliases.Remove(name.Trim());
    }

    public bool TryGet(string name, out AliasDefinition? definition)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            definition = null;
            return false;
        }

        return _aliases.TryGetValue(name.Trim(), out definition);
    }

    public IReadOnlyList<AliasDefinition> ListAll() =>
        _aliases.Values
            .OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    public AliasResolutionResult Resolve(string input)
    {
        ArgumentNullException.ThrowIfNull(input);

        string current = input.Trim();
        if (current.Length == 0)
        {
            return new AliasResolutionResult(input, current, Array.Empty<string>(), WasExpanded: false);
        }

        var applied = new List<string>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int depth = 0; depth < MaxExpansionDepth; depth++)
        {
            IReadOnlyList<string> tokens = Tokenize(current);
            if (tokens.Count == 0)
            {
                break;
            }

            string head = tokens[0];
            if (!_aliases.TryGetValue(head, out AliasDefinition? definition))
            {
                break;
            }

            if (!visited.Add(definition.Name))
            {
                string chain = string.Join(" -> ", applied.Append(definition.Name));
                throw new InvalidOperationException($"Alias cycle detected: {chain}.");
            }

            applied.Add(definition.Name);
            string[] args = tokens.Skip(1).ToArray();
            current = ExpandTemplate(definition.Expansion, args);
        }

        if (applied.Count >= MaxExpansionDepth)
        {
            IReadOnlyList<string> trailingTokens = Tokenize(current);
            if (trailingTokens.Count > 0 && _aliases.ContainsKey(trailingTokens[0]))
            {
                throw new InvalidOperationException(
                    $"Alias expansion exceeded maximum depth of {MaxExpansionDepth} for input '{input}'.");
            }
        }

        return new AliasResolutionResult(input, current, applied, applied.Count > 0);
    }

    public bool TryResolve(string input, out AliasResolutionResult? result, out string? error)
    {
        try
        {
            result = Resolve(input);
            error = null;
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentNullException)
        {
            result = null;
            error = ex.Message;
            return false;
        }
    }

    public static CommandAliasResolver CreateDefault()
    {
        var resolver = new CommandAliasResolver();
        resolver.Register("\\q", "\\quit", "Exit Strata SQL console");
        resolver.Register("\\h", "\\help", "Display contextual help");
        resolver.Register("\\?", "\\help", "Display contextual help");
        resolver.Register("\\l", "\\list-dbs", "List databases");
        resolver.Register("\\desc", "\\d $1", "Describe table schema");
        resolver.Register("\\exp", "\\export $1 $2", "Export last result");
        resolver.Register("\\t", "\\timing", "Toggle execution timer");
        return resolver;
    }

    public static IReadOnlyList<string> Tokenize(string input)
    {
        ArgumentNullException.ThrowIfNull(input);

        var tokens = new List<string>();
        var current = new StringBuilder();
        char? quote = null;
        bool inToken = false;

        for (int i = 0; i < input.Length; i++)
        {
            char c = input[i];

            if (quote is not null)
            {
                if (c == quote.Value)
                {
                    quote = null;
                }
                else if (c == '\\' && i + 1 < input.Length && input[i + 1] == quote.Value)
                {
                    current.Append(input[i + 1]);
                    i++;
                }
                else
                {
                    current.Append(c);
                }

                continue;
            }

            if (c == '"' || c == '\'')
            {
                quote = c;
                inToken = true;
                continue;
            }

            if (char.IsWhiteSpace(c))
            {
                if (inToken)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                    inToken = false;
                }

                continue;
            }

            current.Append(c);
            inToken = true;
        }

        if (inToken)
        {
            tokens.Add(current.ToString());
        }

        return tokens;
    }

    private static string ExpandTemplate(string template, string[] args)
    {
        bool usedPlaceholders = false;
        var sb = new StringBuilder();

        for (int i = 0; i < template.Length; i++)
        {
            char c = template[i];
            if (c == '$' && i + 1 < template.Length)
            {
                char next = template[i + 1];
                if (next == '*')
                {
                    usedPlaceholders = true;
                    sb.Append(string.Join(' ', args));
                    i++;
                    continue;
                }

                if (char.IsDigit(next))
                {
                    int end = i + 1;
                    while (end < template.Length && char.IsDigit(template[end]))
                    {
                        end++;
                    }

                    int position = int.Parse(template.AsSpan(i + 1, end - (i + 1)));
                    if (position >= 1)
                    {
                        usedPlaceholders = true;
                        if (position <= args.Length)
                        {
                            sb.Append(args[position - 1]);
                        }

                        i = end - 1;
                        continue;
                    }
                }
            }

            sb.Append(c);
        }

        string expanded = sb.ToString().Trim();
        if (!usedPlaceholders && args.Length > 0)
        {
            return $"{expanded} {string.Join(' ', args)}";
        }

        return expanded;
    }
}
