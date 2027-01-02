using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Cli.Input;
using Xunit;

namespace Strata.Core.Tests.Cli.Input;

public sealed class CliInputTests
{
    [Fact]
    public void MultiLineSqlBuffer_TracksQuotesCommentsAndSubmitsWhenComplete()
    {
        var buffer = new MultiLineSqlBuffer();
        Assert.Equal(SqlInputState.Empty, buffer.GetContinuationState());
        Assert.Equal("strata> ", buffer.GetPrompt());

        buffer.AppendLine("SELECT 'hello; ''world''");
        Assert.Equal(SqlInputState.InSingleQuote, buffer.GetContinuationState());
        Assert.Equal("    '> ", buffer.GetPrompt());
        Assert.False(buffer.TrySubmit(out _));

        buffer.AppendLine("line2' /* outer /* nested */");
        Assert.Equal(SqlInputState.InBlockComment, buffer.GetContinuationState());
        Assert.Equal("    /*> ", buffer.GetPrompt());

        buffer.AppendLine("*/ FROM items; -- trailing comment");
        Assert.Equal(SqlInputState.Complete, buffer.GetContinuationState());
        Assert.True(buffer.TrySubmit(out string statement));
        Assert.Contains("SELECT 'hello; ''world''", statement);
        Assert.True(buffer.IsEmpty);
    }

    [Fact]
    public void MultiLineSqlBuffer_HandlesDollarQuotesMetaCommandsAndSplitStatements()
    {
        var buffer = new MultiLineSqlBuffer();
        buffer.AppendLine("\\help SELECT");
        Assert.True(buffer.ExtractLeadingCommand(out string cmd));
        Assert.Equal("\\help SELECT", cmd);
        Assert.True(buffer.TrySubmit(out string submitted));
        Assert.Equal("\\help SELECT", submitted);

        buffer.AppendLine("SELECT $tag$semi;colon$tag$");
        Assert.Equal(SqlInputState.AwaitingSemicolon, buffer.GetContinuationState());
        Assert.Equal("1", buffer.LineCount.ToString());
        Assert.NotNull(buffer.PopLastLine());
        Assert.True(buffer.IsEmpty);

        IReadOnlyList<string> statements = MultiLineSqlBuffer.SplitStatements(
            "SELECT 'a;b'; -- comment\n/* block ; */ INSERT INTO t VALUES (1); ;");
        Assert.Equal(2, statements.Count);
        Assert.Equal("SELECT 'a;b'", statements[0]);
        Assert.Contains("INSERT INTO t VALUES (1)", statements[1]);
    }

    [Fact]
    public void MultiLineSqlBuffer_EnforcesLimitsAndNullValidation()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new MultiLineSqlBuffer(maxCharacters: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new MultiLineSqlBuffer(maxLines: 0));

        var buffer = new MultiLineSqlBuffer(maxCharacters: 12, maxLines: 2);
        Assert.Throws<ArgumentNullException>(() => buffer.AppendLine(null!));
        buffer.AppendLine("SELECT");
        Assert.Throws<InvalidOperationException>(() => buffer.AppendLine("123456789"));
        buffer.AppendLine("1;");
        Assert.Throws<InvalidOperationException>(() => buffer.AppendLine("extra"));
    }

    [Fact]
    public void KeyBindingDispatcher_ParsesDispatchesScopesAndDetectsConflicts()
    {
        var invoked = new List<string>();
        var dispatcher = new KeyBindingDispatcher();

        KeyChord chord = KeyChord.Parse("Ctrl+Shift+L");
        Assert.Equal("Ctrl+Shift+L", chord.ToDisplayString());

        dispatcher.Register(chord, "global.clear", "Global clear", () => invoked.Add("global"));
        dispatcher.Register(chord, "grid.layout", "Grid layout", () => invoked.Add("grid"), KeyBindingScope.Grid);

        Assert.True(dispatcher.TryDispatch(chord, KeyBindingScope.Grid));
        Assert.True(dispatcher.TryDispatch(chord, KeyBindingScope.Editor));
        Assert.Equal(["grid", "global"], invoked);
        Assert.Equal(2, dispatcher.DispatchCount);
        Assert.Equal("global.clear", dispatcher.LastActionId);

        IReadOnlyList<KeyBindingConflict> conflicts = dispatcher.FindConflicts();
        Assert.Single(conflicts);
        Assert.Equal("global.clear", conflicts[0].GlobalActionId);
        Assert.Equal("grid.layout", conflicts[0].ScopedActionId);

        string table = dispatcher.FormatHelpTable();
        Assert.Contains("Ctrl+Shift+L", table);
        Assert.Contains("Grid layout", table);
    }

    [Fact]
    public void KeyBindingDispatcher_HandlesDefaultsReplacementsAndErrors()
    {
        var actions = new List<string>();
        KeyBindingDispatcher dispatcher = KeyBindingDispatcher.CreateDefault(actions.Add);

        Assert.True(dispatcher.TryDispatch(KeyChord.Parse("F1"), KeyBindingScope.Editor));
        Assert.Equal("help.contextual", actions.Single());

        Assert.Throws<FormatException>(() => KeyChord.Parse("Ctrl+UnknownKey"));
        Assert.Throws<FormatException>(() => KeyChord.Parse("Super+A"));
        Assert.Throws<ArgumentException>(() => KeyChord.Parse("   "));
        Assert.Throws<KeyNotFoundException>(() => dispatcher.DispatchOrThrow(KeyChord.Parse("F12")));
        Assert.Throws<InvalidOperationException>(() =>
            dispatcher.Register(KeyChord.Parse("F1"), "dup", "Duplicate", () => { }));

        dispatcher.RegisterOrReplace(KeyChord.Parse("F1"), "help.alt", "Alt help", () => actions.Add("alt"));
        Assert.True(dispatcher.TryDispatch(KeyChord.Parse("F1")));
        Assert.Equal("alt", actions.Last());
        Assert.True(dispatcher.Unregister(KeyChord.Parse("F1")));
        Assert.False(dispatcher.TryDispatch(KeyChord.Parse("F1")));
    }

    [Fact]
    public void TabCompletionEngine_CompletesCommandsTablesAliasesAndColumns()
    {
        var engine = new TabCompletionEngine();
        engine.RegisterTable("users", ["id", "email", "created_at"]);
        engine.RegisterTable("orders", ["id", "user_id", "total"]);
        engine.RegisterCommand("\\export", "Export results");
        engine.RegisterAlias("\\exp", "\\export");

        CompletionResult cmdResult = engine.Complete("\\ex", 3);
        Assert.Equal(2, cmdResult.Items.Count);
        Assert.Equal("\\exp", cmdResult.CommonPrefix);

        CompletionResult tableResult = engine.Complete("SELECT * FROM u", 15);
        Assert.Single(tableResult.Items);
        Assert.Equal("users", tableResult.Items[0].Text);

        string sql = "SELECT u.em FROM users u";
        CompletionResult columnResult = engine.Complete(sql, 11);
        Assert.Single(columnResult.Items);
        Assert.Equal("email", columnResult.Items[0].Text);

        (string updated, int cursor) = engine.Apply(sql, 11, columnResult.Items[0]);
        Assert.Equal("SELECT u.email FROM users u", updated);
        Assert.Equal(14, cursor);
    }

    [Fact]
    public void TabCompletionEngine_SupportsSubstringFallbackAndRejectsBadCursor()
    {
        var engine = new TabCompletionEngine(seedDefaults: false);
        engine.RegisterTable("customer_orders", ["order_total", "order_date"]);

        CompletionResult fallback = engine.Complete("FROM ord", 8);
        Assert.Single(fallback.Items);
        Assert.Equal("customer_orders", fallback.Items[0].Text);

        Assert.Throws<ArgumentOutOfRangeException>(() => engine.Complete("SELECT 1", -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => engine.Complete("SELECT 1", 99));
        Assert.Throws<ArgumentException>(() => engine.RegisterTable(" ", ["id"]));
    }

    [Fact]
    public void ContextualHelpCatalogPtBr_SupportsAccentInsensitiveSearchAndFormatting()
    {
        var catalog = new ContextualHelpCatalogPtBr();
        Assert.True(catalog.Count >= 10);
        Assert.Contains("Transações", catalog.GetCategories());

        IReadOnlyList<HelpTopicPtBr> txResults = catalog.Search("transacao");
        Assert.NotEmpty(txResults);
        Assert.All(txResults, t => Assert.Equal("Transações", t.Category));

        HelpTopicPtBr? resolved = catalog.ResolveContext("CREATE INDEX idx_a ON t(a)");
        Assert.NotNull(resolved);
        Assert.Equal("CREATE INDEX", resolved!.Id);

        string formatted = catalog.FormatTopic("select");
        Assert.Contains("# Consulta SELECT", formatted);
        Assert.Contains("Sintaxe:", formatted);
        Assert.Contains("Veja também:", formatted);

        string fallback = catalog.FormatFallback("sel");
        Assert.Contains("Você quis dizer:", fallback);
    }

    [Fact]
    public void ContextualHelpCatalogPtBr_ValidatesRegistration()
    {
        var catalog = new ContextualHelpCatalogPtBr(seedDefaults: false);
        Assert.Throws<ArgumentException>(() =>
            catalog.RegisterTopic(new HelpTopicPtBr("", "Titulo", "Cat", "S", "Desc", [], [])));
        Assert.Throws<ArgumentOutOfRangeException>(() => catalog.Search("abc", maxResults: 0));

        catalog.RegisterTopic(new HelpTopicPtBr("VACUUM", "Compactação", "Manutenção", "VACUUM;", "Reorganiza páginas.", [], []));
        Assert.Single(catalog.ListByCategory("manutencao"));
    }

    [Fact]
    public void CommandAliasResolver_ExpandsChainsParametersAndDetectsCycles()
    {
        CommandAliasResolver resolver = CommandAliasResolver.CreateDefault();
        AliasResolutionResult desc = resolver.Resolve("\\desc \"minha tabela\"");
        Assert.True(desc.WasExpanded);
        Assert.Equal("\\d minha tabela", desc.Expanded);
        Assert.Equal(["\\desc"], desc.AppliedAliases);

        resolver.Register("\\a", "\\b $1");
        resolver.Register("\\b", "\\export csv $1");
        AliasResolutionResult chained = resolver.Resolve("\\a relatorio.csv");
        Assert.Equal("\\export csv relatorio.csv", chained.Expanded);
        Assert.Equal(["\\a", "\\b"], chained.AppliedAliases);

        resolver.Register("\\all", "\\run $*");
        Assert.Equal("\\run one two three", resolver.Resolve("\\all one two three").Expanded);

        resolver.Register("\\c1", "\\c2");
        resolver.Register("\\c2", "\\c1");
        Assert.False(resolver.TryResolve("\\c1", out _, out string? cycleError));
        Assert.Contains("cycle", cycleError, StringComparison.OrdinalIgnoreCase);

        Assert.Throws<ArgumentException>(() => resolver.Register("bad name", "\\help"));
        Assert.Throws<ArgumentException>(() => resolver.Register("\\empty", "   "));
    }
}
