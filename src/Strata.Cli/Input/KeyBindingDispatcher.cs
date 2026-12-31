using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Strata.Cli.Input;

public enum KeyBindingScope
{
    Global,
    Editor,
    Grid,
    Pager
}

public readonly record struct KeyChord(ConsoleKey Key, ConsoleModifiers Modifiers)
{
    public static KeyChord FromKeyInfo(ConsoleKeyInfo keyInfo) => new(keyInfo.Key, keyInfo.Modifiers);

    public static KeyChord Parse(string notation)
    {
        if (string.IsNullOrWhiteSpace(notation))
        {
            throw new ArgumentException("Key chord notation cannot be empty.", nameof(notation));
        }

        string[] parts = notation.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
        {
            throw new ArgumentException($"Invalid key chord notation: '{notation}'.", nameof(notation));
        }

        ConsoleModifiers modifiers = 0;
        ConsoleKey? key = null;

        for (int i = 0; i < parts.Length; i++)
        {
            string part = parts[i];
            if (i < parts.Length - 1)
            {
                if (part.Equals("Ctrl", StringComparison.OrdinalIgnoreCase) ||
                    part.Equals("Control", StringComparison.OrdinalIgnoreCase))
                {
                    modifiers |= ConsoleModifiers.Control;
                }
                else if (part.Equals("Shift", StringComparison.OrdinalIgnoreCase))
                {
                    modifiers |= ConsoleModifiers.Shift;
                }
                else if (part.Equals("Alt", StringComparison.OrdinalIgnoreCase))
                {
                    modifiers |= ConsoleModifiers.Alt;
                }
                else
                {
                    throw new FormatException($"Unknown modifier '{part}' in key chord '{notation}'.");
                }
            }
            else
            {
                key = ParseKeyToken(part, notation);
            }
        }

        if (key is null)
        {
            throw new FormatException($"Missing key name in chord '{notation}'.");
        }

        return new KeyChord(key.Value, modifiers);
    }

    public string ToDisplayString()
    {
        var parts = new List<string>(4);
        if (Modifiers.HasFlag(ConsoleModifiers.Control))
        {
            parts.Add("Ctrl");
        }

        if (Modifiers.HasFlag(ConsoleModifiers.Shift))
        {
            parts.Add("Shift");
        }

        if (Modifiers.HasFlag(ConsoleModifiers.Alt))
        {
            parts.Add("Alt");
        }

        parts.Add(FormatKeyName(Key));
        return string.Join("+", parts);
    }

    public override string ToString() => ToDisplayString();

    private static ConsoleKey ParseKeyToken(string token, string original)
    {
        if (token.Equals("Return", StringComparison.OrdinalIgnoreCase))
        {
            return ConsoleKey.Enter;
        }

        if (token.Equals("Esc", StringComparison.OrdinalIgnoreCase))
        {
            return ConsoleKey.Escape;
        }

        if (token.Equals("Del", StringComparison.OrdinalIgnoreCase))
        {
            return ConsoleKey.Delete;
        }

        if (token.Equals("PgUp", StringComparison.OrdinalIgnoreCase))
        {
            return ConsoleKey.PageUp;
        }

        if (token.Equals("PgDn", StringComparison.OrdinalIgnoreCase))
        {
            return ConsoleKey.PageDown;
        }

        if (token.Length == 1 && char.IsDigit(token[0]))
        {
            return ConsoleKey.D0 + (token[0] - '0');
        }

        if (Enum.TryParse<ConsoleKey>(token, ignoreCase: true, out ConsoleKey parsed))
        {
            return parsed;
        }

        throw new FormatException($"Unknown key '{token}' in key chord '{original}'.");
    }

    private static string FormatKeyName(ConsoleKey key)
    {
        if (key >= ConsoleKey.D0 && key <= ConsoleKey.D9)
        {
            return ((int)(key - ConsoleKey.D0)).ToString();
        }

        return key.ToString();
    }
}

public sealed record KeyBindingEntry(
    KeyChord Chord,
    string ActionId,
    string Description,
    KeyBindingScope Scope);

public sealed record KeyBindingConflict(
    KeyChord Chord,
    KeyBindingScope Scope,
    string GlobalActionId,
    string ScopedActionId);

public sealed class KeyBindingDispatcher
{
    private sealed record BindingRegistration(KeyBindingEntry Entry, Action Handler);

    private readonly Dictionary<(KeyChord Chord, KeyBindingScope Scope), BindingRegistration> _bindings = new();

    public int Count => _bindings.Count;

    public long DispatchCount { get; private set; }

    public string? LastActionId { get; private set; }

    public void Register(
        KeyChord chord,
        string actionId,
        string description,
        Action handler,
        KeyBindingScope scope = KeyBindingScope.Global)
    {
        ValidateRegistration(actionId, description, handler);

        var key = (chord, scope);
        if (_bindings.ContainsKey(key))
        {
            throw new InvalidOperationException(
                $"A binding for '{chord.ToDisplayString()}' already exists in scope '{scope}'.");
        }

        _bindings[key] = new BindingRegistration(new KeyBindingEntry(chord, actionId, description, scope), handler);
    }

    public void RegisterOrReplace(
        KeyChord chord,
        string actionId,
        string description,
        Action handler,
        KeyBindingScope scope = KeyBindingScope.Global)
    {
        ValidateRegistration(actionId, description, handler);

        var key = (chord, scope);
        _bindings[key] = new BindingRegistration(new KeyBindingEntry(chord, actionId, description, scope), handler);
    }

    public bool Unregister(KeyChord chord, KeyBindingScope scope = KeyBindingScope.Global) =>
        _bindings.Remove((chord, scope));

    public KeyBindingEntry? Resolve(KeyChord chord, KeyBindingScope scope = KeyBindingScope.Global)
    {
        if (_bindings.TryGetValue((chord, scope), out BindingRegistration? exact))
        {
            return exact.Entry;
        }

        if (scope != KeyBindingScope.Global &&
            _bindings.TryGetValue((chord, KeyBindingScope.Global), out BindingRegistration? global))
        {
            return global.Entry;
        }

        return null;
    }

    public bool TryDispatch(ConsoleKeyInfo keyInfo, KeyBindingScope scope = KeyBindingScope.Global) =>
        TryDispatch(KeyChord.FromKeyInfo(keyInfo), scope);

    public bool TryDispatch(KeyChord chord, KeyBindingScope scope = KeyBindingScope.Global)
    {
        BindingRegistration? registration = FindRegistration(chord, scope);
        if (registration is null)
        {
            return false;
        }

        DispatchCount++;
        LastActionId = registration.Entry.ActionId;
        registration.Handler();
        return true;
    }

    public void DispatchOrThrow(KeyChord chord, KeyBindingScope scope = KeyBindingScope.Global)
    {
        if (!TryDispatch(chord, scope))
        {
            throw new KeyNotFoundException(
                $"No key binding registered for '{chord.ToDisplayString()}' in scope '{scope}'.");
        }
    }

    public IReadOnlyList<KeyBindingEntry> GetBindings(KeyBindingScope? scope = null)
    {
        IEnumerable<KeyBindingEntry> query = _bindings.Values.Select(r => r.Entry);
        if (scope is not null)
        {
            query = query.Where(e => e.Scope == scope.Value);
        }

        return query
            .OrderBy(e => e.Scope)
            .ThenBy(e => e.Chord.ToDisplayString(), StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public IReadOnlyList<KeyBindingConflict> FindConflicts()
    {
        var conflicts = new List<KeyBindingConflict>();
        foreach (BindingRegistration registration in _bindings.Values)
        {
            KeyBindingEntry entry = registration.Entry;
            if (entry.Scope == KeyBindingScope.Global)
            {
                continue;
            }

            if (_bindings.TryGetValue((entry.Chord, KeyBindingScope.Global), out BindingRegistration? global))
            {
                conflicts.Add(new KeyBindingConflict(
                    entry.Chord,
                    entry.Scope,
                    global.Entry.ActionId,
                    entry.ActionId));
            }
        }

        return conflicts
            .OrderBy(c => c.Scope)
            .ThenBy(c => c.Chord.ToDisplayString(), StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public string FormatHelpTable(KeyBindingScope? scope = null)
    {
        IReadOnlyList<KeyBindingEntry> entries = GetBindings(scope);
        if (entries.Count == 0)
        {
            return "No key bindings registered.";
        }

        int chordWidth = Math.Max(8, entries.Max(e => e.Chord.ToDisplayString().Length));
        int scopeWidth = Math.Max(5, entries.Max(e => e.Scope.ToString().Length));
        var sb = new StringBuilder();

        foreach (KeyBindingEntry entry in entries)
        {
            sb.Append(entry.Chord.ToDisplayString().PadRight(chordWidth))
              .Append("  ")
              .Append(entry.Scope.ToString().PadRight(scopeWidth))
              .Append("  ")
              .Append(entry.Description)
              .AppendLine();
        }

        return sb.ToString().TrimEnd();
    }

    public static KeyBindingDispatcher CreateDefault(Action<string> onAction)
    {
        ArgumentNullException.ThrowIfNull(onAction);

        var dispatcher = new KeyBindingDispatcher();
        dispatcher.Register(KeyChord.Parse("Ctrl+C"), "repl.cancel", "Cancel current input", () => onAction("repl.cancel"));
        dispatcher.Register(KeyChord.Parse("Ctrl+D"), "repl.exit", "Exit REPL when buffer is empty", () => onAction("repl.exit"));
        dispatcher.Register(KeyChord.Parse("Ctrl+L"), "repl.clear", "Clear terminal screen", () => onAction("repl.clear"));
        dispatcher.Register(KeyChord.Parse("Ctrl+R"), "history.search", "Reverse search command history", () => onAction("history.search"));
        dispatcher.Register(KeyChord.Parse("F1"), "help.contextual", "Show contextual help", () => onAction("help.contextual"));
        dispatcher.Register(KeyChord.Parse("Tab"), "editor.complete", "Trigger tab completion", () => onAction("editor.complete"), KeyBindingScope.Editor);
        dispatcher.Register(KeyChord.Parse("Ctrl+Enter"), "editor.execute", "Execute SQL buffer", () => onAction("editor.execute"), KeyBindingScope.Editor);
        dispatcher.Register(KeyChord.Parse("UpArrow"), "history.prev", "Previous history item", () => onAction("history.prev"), KeyBindingScope.Editor);
        dispatcher.Register(KeyChord.Parse("DownArrow"), "history.next", "Next history item", () => onAction("history.next"), KeyBindingScope.Editor);
        dispatcher.Register(KeyChord.Parse("PgDn"), "grid.page_down", "Next grid page", () => onAction("grid.page_down"), KeyBindingScope.Grid);
        dispatcher.Register(KeyChord.Parse("PgUp"), "grid.page_up", "Previous grid page", () => onAction("grid.page_up"), KeyBindingScope.Grid);
        dispatcher.Register(KeyChord.Parse("Esc"), "grid.close", "Close interactive grid", () => onAction("grid.close"), KeyBindingScope.Grid);
        return dispatcher;
    }

    private BindingRegistration? FindRegistration(KeyChord chord, KeyBindingScope scope)
    {
        if (_bindings.TryGetValue((chord, scope), out BindingRegistration? exact))
        {
            return exact;
        }

        if (scope != KeyBindingScope.Global &&
            _bindings.TryGetValue((chord, KeyBindingScope.Global), out BindingRegistration? global))
        {
            return global;
        }

        return null;
    }

    private static void ValidateRegistration(string actionId, string description, Action handler)
    {
        if (string.IsNullOrWhiteSpace(actionId))
        {
            throw new ArgumentException("Action ID cannot be empty.", nameof(actionId));
        }

        if (string.IsNullOrWhiteSpace(description))
        {
            throw new ArgumentException("Description cannot be empty.", nameof(description));
        }

        ArgumentNullException.ThrowIfNull(handler);
    }
}
