using System;
using System.Collections.Generic;
using System.Globalization;
using Strata.Core.Functions.Strings;
using Strata.Core.Storage;
using Xunit;

namespace Strata.Core.Tests.Functions.Strings;

public sealed class StringFunctionsTests
{
    [Fact]
    public void StringScalarFunctions_ShouldHandleSqlSemanticsRunesPaddingAndErrors()
    {
        StringScalarFunctions fns = new(maxRepeatLength: 256);

        Assert.Equal("abc", fns.Concat("a", null, "b", "", "c"));
        Assert.Equal("a,,b", fns.ConcatWs(",", "a", null, "", "b"));
        Assert.Null(fns.ConcatWs(null, "a", "b"));

        string emojiText = "A😀B";
        Assert.Equal<int?>(3, fns.CharLength(emojiText));
        Assert.Equal<int?>(6, fns.OctetLength(emojiText));
        Assert.Equal<long?>(48L, fns.BitLength(emojiText));
        Assert.Null(fns.CharLength(null));

        Assert.Equal("STRATA_SQL", fns.Upper("strata_sql"));
        Assert.Equal("strata_sql", fns.Lower("STRATA_SQL"));
        Assert.Equal("Hello World'S 2nd", fns.InitCap("hELLO wORLD's 2nd"));

        Assert.Equal("😀", fns.Substring(emojiText, 2, 1));
        Assert.Equal("a", fns.Substring("abc", 0, 2));
        Assert.Equal("bc", fns.Substring("abc", 2));
        Assert.Equal("", fns.Substring("abc", 10, 3));
        Assert.Null(fns.Substring(null, 1, 2));

        Assert.Equal("A😀", fns.Left(emojiText, 2));
        Assert.Equal("A", fns.Left(emojiText, -2));
        Assert.Equal("😀B", fns.Right(emojiText, 2));
        Assert.Equal("B", fns.Right(emojiText, -2));

        Assert.Equal("sql", fns.Trim("  sql \t"));
        Assert.Equal("sqlxx", fns.LTrim("xxsqlxx", "x"));
        Assert.Equal("xxsql", fns.RTrim("xxsqlxx", "x"));

        Assert.Equal("00042", fns.LPad("42", 5, "0"));
        Assert.Equal("aba42", fns.LPad("42", 5, "ab"));
        Assert.Equal("42abc", fns.RPad("42", 5, "abcd"));
        Assert.Equal("abc", fns.LPad("abcdef", 3, "0"));
        Assert.Equal("42", fns.LPad("42", 5, string.Empty));
        Assert.Null(fns.LPad(null, 4, "0"));

        Assert.Equal<int?>(2, fns.Position("😀", emojiText));
        Assert.Equal<int?>(3, fns.Position("ab", "xxabab", 3));
        Assert.Equal<int?>(5, fns.Position("ab", "xxabab", 4));
        Assert.Equal<int?>(0, fns.Position("zz", "xxabab"));
        Assert.Equal<int?>(1, fns.Position(string.Empty, "abc"));
        Assert.Equal<int?>(2, fns.Strpos("abc", "b"));

        Assert.Equal("b-b-c", fns.Replace("a-a-c", "a", "b"));
        Assert.Equal("abc", fns.Replace("abc", string.Empty, "x"));
        Assert.Equal("112233", fns.Translate("a1b2c3d", "abcd", "123"));
        Assert.Equal("123", fns.Translate("abcd", "abcd", "123"));
        Assert.Equal("b", fns.SplitPart("a,b,c", ",", 2));
        Assert.Equal("c", fns.SplitPart("a,b,c", ",", -1));
        Assert.Equal(string.Empty, fns.SplitPart("a,b,c", ",", 9));
        Assert.Equal("abc", fns.SplitPart("abc", string.Empty, 1));

        Assert.Equal("ha!ha!", fns.Repeat("ha!", 2));
        Assert.Equal("B😀A", fns.Reverse(emojiText));
        Assert.Equal<int?>(0x1F600, fns.Ascii("😀x"));
        Assert.Equal<int?>(0, fns.Ascii(string.Empty));
        Assert.Equal("😀", fns.Chr(0x1F600));
        Assert.Equal("Thomas", fns.Overlay("Txxxxas", "hom", 2, 4));
        Assert.Equal<int?>(3, fns.LevenshteinDistance("kitten", "sitting"));

        StrataStorageException negSub = Assert.Throws<StrataStorageException>(() => { _ = fns.Substring("abc", 1, -1); });
        Assert.Equal("ST4301", negSub.Code);
        StrataStorageException badPad = Assert.Throws<StrataStorageException>(() => { _ = fns.LPad("a", -1); });
        Assert.Equal("ST4302", badPad.Code);
        StrataStorageException badPos = Assert.Throws<StrataStorageException>(() => { _ = fns.Position("a", "abc", 0); });
        Assert.Equal("ST4303", badPos.Code);
        StrataStorageException zeroSplit = Assert.Throws<StrataStorageException>(() => { _ = fns.SplitPart("a,b", ",", 0); });
        Assert.Equal("ST4304", zeroSplit.Code);
        StrataStorageException negRep = Assert.Throws<StrataStorageException>(() => { _ = fns.Repeat("a", -1); });
        Assert.Equal("ST4305", negRep.Code);
        StrataStorageException bigRep = Assert.Throws<StrataStorageException>(() => { _ = fns.Repeat("abcd", 100); });
        Assert.Equal("ST4306", bigRep.Code);
        StrataStorageException badChr = Assert.Throws<StrataStorageException>(() => { _ = fns.Chr(0xD800); });
        Assert.Equal("ST4307", badChr.Code);
        StrataStorageException badOverlay = Assert.Throws<StrataStorageException>(() => { _ = fns.Overlay("abc", "x", 0); });
        Assert.Equal("ST4308", badOverlay.Code);
    }

    [Fact]
    public void RegexMatchFunctions_ShouldEvaluatePatternsCapturesReplacesAndSqlLike()
    {
        RegexMatchFunctions rx = new();

        Assert.Equal<bool?>(true, rx.RegexpLike("StrataSQL", "^strata", "i"));
        Assert.Equal<bool?>(false, rx.RegexpLike("StrataSQL", "^strata"));
        Assert.Null(rx.RegexpLike(null, "a"));

        Assert.Equal<int?>(3, rx.RegexpCount("a1b22c333", @"\d+"));
        Assert.Equal<int?>(2, rx.RegexpCount("a1b22c333", @"\d+", startPosition: 4));
        Assert.Equal<int?>(0, rx.RegexpCount("abc", @"\d+", startPosition: 50));

        Assert.Equal<int?>(4, rx.RegexpInstr("ab-123-45", @"\d+", 1, 1, returnOption: 0));
        Assert.Equal<int?>(7, rx.RegexpInstr("ab-123-45", @"\d+", 1, 1, returnOption: 1));
        Assert.Equal<int?>(8, rx.RegexpInstr("ab-123-45", @"\d+", 1, 2, returnOption: 0));
        Assert.Equal<int?>(0, rx.RegexpInstr("ab-123-45", @"\d+", 1, 5));

        Assert.Equal("12", rx.RegexpSubstr("2026-12-21", @"(\d{4})-(\d{2})-(\d{2})", 1, 1, subexpression: 2));
        Assert.Null(rx.RegexpSubstr("abc", @"\d+"));

        IReadOnlyList<string?>? single = rx.RegexpMatch("2026-12-21", @"(\d{4})-(\d{2})-(\d{2})");
        Assert.NotNull(single);
        Assert.Equal(new string?[] { "2026", "12", "21" }, single);

        IReadOnlyList<IReadOnlyList<string?>>? all = rx.RegexpMatches("k1=v1;k2=v2", @"(\w+)=(\w+)", "g");
        Assert.NotNull(all);
        Assert.Equal(2, all.Count);
        Assert.Equal(new string?[] { "k2", "v2" }, all[1]);

        Assert.Equal("21/12/2026", rx.RegexpReplace("2026-12-21", @"(\d{4})-(\d{2})-(\d{2})", @"\3/\2/\1"));
        Assert.Equal("a-X-c", rx.RegexpReplace("a-b-c", "[a-z]", "X", startPosition: 2, occurrence: 1));
        Assert.Equal("[a-]b-c", rx.RegexpReplace("a-b-c", "([a-z])-", @"[\&]", occurrence: 1));

        IReadOnlyList<string>? split = rx.RegexpSplitToArray("one, two;  three", @"[,;\s]+");
        Assert.NotNull(split);
        Assert.Equal(new[] { "one", "two", "three" }, split);

        Assert.Equal<bool?>(true, rx.LikeMatch("hello\nworld", "HELLO%WORLD", caseInsensitive: true));
        Assert.Equal<bool?>(true, rx.LikeMatch("100%_ok", @"100\%\_o_", escapeChar: '\\'));
        Assert.Equal<bool?>(false, rx.LikeMatch("100xxok", @"100\%\_ok", escapeChar: '\\'));
        Assert.True(rx.CachedPatternCount > 0);

        StrataStorageException badFlag = Assert.Throws<StrataStorageException>(() => { _ = rx.RegexpLike("a", "a", "q"); });
        Assert.Equal("ST4310", badFlag.Code);
        StrataStorageException badPat = Assert.Throws<StrataStorageException>(() => { _ = rx.RegexpLike("a", "[unclosed"); });
        Assert.Equal("ST4311", badPat.Code);
        StrataStorageException badGroup = Assert.Throws<StrataStorageException>(() => { _ = rx.RegexpSubstr("12", @"(\d+)", subexpression: 2); });
        Assert.Equal("ST4317", badGroup.Code);
        StrataStorageException badLike = Assert.Throws<StrataStorageException>(() => { _ = rx.LikeMatch("a", @"abc\", escapeChar: '\\'); });
        Assert.Equal("ST4318", badLike.Code);
    }

    [Fact]
    public void SoundexAndPhoneticHelper_ShouldComputeSoundexMetaphoneNysiisAndJaroWinkler()
    {
        SoundexAndPhoneticHelper phonetic = new();

        Assert.Equal("R163", phonetic.Soundex("Robert"));
        Assert.Equal("R163", phonetic.Soundex("Rupert"));
        Assert.Equal("R150", phonetic.Soundex("Rubin"));
        Assert.Equal("A261", phonetic.Soundex("Ashcraft"));
        Assert.Equal("A261", phonetic.Soundex("Ashcroft"));
        Assert.Equal("T522", phonetic.Soundex("Tymczak"));
        Assert.Equal("P236", phonetic.Soundex("Pfister"));
        Assert.Equal("H555", phonetic.Soundex("Honeyman"));
        Assert.Equal("0000", phonetic.Soundex("12345"));
        Assert.Equal(string.Empty, phonetic.Soundex("12345", emptyReturnsZeros: false));
        Assert.Null(phonetic.Soundex(null));

        Assert.Equal<int?>(4, phonetic.Difference("Smith", "Smythe"));
        Assert.Equal<int?>(0, phonetic.Difference("123", "Robert"));
        Assert.Equal<bool?>(true, phonetic.ArePhoneticallyEquivalent("Smith", "Smythe"));
        Assert.Equal<bool?>(false, phonetic.ArePhoneticallyEquivalent("Robert", "Zebra"));

        Assert.Equal("NT", phonetic.Metaphone("Knight"));
        Assert.Equal("NT", phonetic.Metaphone("Night"));
        Assert.Equal("SM0", phonetic.Metaphone("Smith"));
        Assert.Equal("H", phonetic.Metaphone("High"));
        Assert.Equal("FNKXN", phonetic.Metaphone("Function", maxCodeLength: 6));
        Assert.Null(phonetic.Metaphone(null));

        Assert.Equal("NAGT", phonetic.Nysiis("Knight"));
        Assert.Equal("SNAD", phonetic.Nysiis("Schmidt"));
        Assert.Equal("MCART", phonetic.Nysiis("MacArthur", maxLength: 5));
        Assert.Null(phonetic.Nysiis(null));

        double? jwExact = phonetic.JaroWinklerSimilarity("MARTHA", "MARHTA");
        Assert.True(jwExact.HasValue);
        Assert.Equal(0.961, jwExact.GetValueOrDefault(), 3);
        double? jwDiff = phonetic.JaroWinklerSimilarity("ABC", "XYZ");
        Assert.True(jwDiff.HasValue);
        Assert.Equal(0.0, jwDiff.GetValueOrDefault(), 6);
        Assert.Null(phonetic.JaroWinklerSimilarity(null, "ABC"));

        StrataStorageException badMeta = Assert.Throws<StrataStorageException>(() => { _ = phonetic.Metaphone("abc", 0); });
        Assert.Equal("ST4320", badMeta.Code);
        StrataStorageException badNysiis = Assert.Throws<StrataStorageException>(() => { _ = phonetic.Nysiis("abc", 65); });
        Assert.Equal("ST4321", badNysiis.Code);
        StrataStorageException badScale = Assert.Throws<StrataStorageException>(() => { _ = phonetic.JaroWinklerSimilarity("a", "b", 0.3); });
        Assert.Equal("ST4322", badScale.Code);
    }

    [Fact]
    public void UnicodeSlugNormalizer_ShouldNormalizeUnaccentSlugifyAndSanitizeIdentifiers()
    {
        UnicodeSlugNormalizer normalizer = new();

        string decomposed = "Cafe\u0301";
        string? composed = normalizer.NormalizeUnicode(decomposed, SqlUnicodeForm.Nfc);
        Assert.Equal("Café", composed);
        Assert.Equal<bool?>(true, normalizer.IsNormalized(composed, SqlUnicodeForm.Nfc));
        Assert.Equal<bool?>(false, normalizer.IsNormalized(decomposed, SqlUnicodeForm.Nfc));

        Assert.Equal("Sao Joao & Strasse AEther", normalizer.Unaccent("São João & Straße Æther"));
        Assert.Equal("aether", normalizer.Unaccent("æther"));
        Assert.Equal("strasse café", normalizer.CaseFold("STRAẞE\u00A0CAFÉ"));
        Assert.Equal("hello world", normalizer.CollapseWhitespace("  hello \t\n\u00A0 world  "));
        Assert.Equal("ab\nc", normalizer.StripControlCharacters("a\u0007b\nc\u200B", preserveNewlinesAndTabs: true));

        SlugOptions customSlug = new(
            Separator: "-",
            MaxLength: 24,
            CustomTransliterations: new Dictionary<char, string> { ['&'] = " e " });
        Assert.Equal("cafe-e-pao-de-queijo", normalizer.Slugify("  Café & Pão de Queijo!! ", customSlug));
        Assert.Equal("cafe-e-pao", normalizer.Slugify("Café & Pão de Queijo", new SlugOptions(MaxLength: 10, CustomTransliterations: customSlug.CustomTransliterations)));
        Assert.Equal("user_table_name", normalizer.Slugify("User_Table Name", new SlugOptions(Separator: "_", PreserveUnderscores: true)));

        Assert.Equal("Tabela_Preco_2026", normalizer.SanitizeSqlIdentifier("Tabela Preço (2026)!"));
        Assert.Equal("_2026_Vendas", normalizer.SanitizeSqlIdentifier("2026 Vendas"));
        Assert.Equal("_", normalizer.SanitizeSqlIdentifier("9abc", maxLength: 1));

        StrataStorageException badForm = Assert.Throws<StrataStorageException>(() => { _ = normalizer.NormalizeUnicode("a", (SqlUnicodeForm)99); });
        Assert.Equal("ST4330", badForm.Code);
        StrataStorageException badMax = Assert.Throws<StrataStorageException>(() => { _ = normalizer.Slugify("a", new SlugOptions(MaxLength: 0)); });
        Assert.Equal("ST4331", badMax.Code);
        StrataStorageException badSep = Assert.Throws<StrataStorageException>(() => { _ = normalizer.Slugify("a", new SlugOptions(Separator: " - ")); });
        Assert.Equal("ST4332", badSep.Code);
        StrataStorageException badId = Assert.Throws<StrataStorageException>(() => { _ = normalizer.SanitizeSqlIdentifier("!!!"); });
        Assert.Equal("ST4333", badId.Code);
        StrataStorageException badIdLen = Assert.Throws<StrataStorageException>(() => { _ = normalizer.SanitizeSqlIdentifier("abc", 0); });
        Assert.Equal("ST4334", badIdLen.Code);
    }

    [Fact]
    public void FormatMaskRenderer_ShouldRenderPostgresFormatNumericMasksPatternMasksAndPii()
    {
        FormatMaskRenderer renderer = new();

        Assert.Equal(
            "SELECT \"First Name\", 'O''Brien', NULL, 42   %!",
            renderer.FormatPostgres(
                "SELECT %I, %L, %L, %-4s %%!",
                "First Name",
                "O'Brien",
                null,
                42));
        Assert.Equal("b then a", renderer.FormatPostgres("%2$s then %1$s", "a", "b"));
        Assert.Equal("[   hi] [hi   ]", renderer.FormatPostgres("[%5s] [%*s]", "hi", -5, "hi"));
        Assert.Equal("orders", renderer.FormatPostgres("%I", "orders"));
        Assert.Equal("\"select\"", renderer.FormatPostgres("%I", "select"));

        Assert.Equal("$1,234.50", renderer.RenderNumericMask(1234.5m, "FM$9,990.00"));
        Assert.Equal("5.5", renderer.RenderNumericMask(5.5m, "FM9,999.99"));
        Assert.Equal("0", renderer.RenderNumericMask(0m, "FM999.99"));
        Assert.Equal("   .00", renderer.RenderNumericMask(0m, "999.99"));
        Assert.Equal("<12.34>", renderer.RenderNumericMask(-12.34m, "FM999.99PR"));
        Assert.Equal("+042.0", renderer.RenderNumericMask(42m, "S000.0"));
        Assert.Equal("42.5-", renderer.RenderNumericMask(-42.5m, "FM999.9MI"));
        Assert.Equal("1235", renderer.RenderNumericMask(12.346m, "FM9999V99"));
        Assert.Equal("##,###.##", renderer.RenderNumericMask(123456.78m, "99,999.99"));
        Assert.Equal("1.234,50", renderer.RenderNumericMask(1234.5m, "FM9G990D00", new CultureInfo("pt-BR")));
        Assert.Null(renderer.RenderNumericMask((decimal?)null, "999.99"));

        Assert.Equal("(555) 123-4567", renderer.ApplyPatternMask("5551234567", "(###) ###-####"));
        Assert.Equal("ABC#12", renderer.ApplyPatternMask("ABC12", @"@@@\###"));

        Assert.Equal("41**********1111", renderer.MaskSensitive("4111111111111111", visiblePrefix: 2, visibleSuffix: 4));
        Assert.Equal("****", renderer.MaskSensitive("1234", visiblePrefix: 2, visibleSuffix: 2));
        Assert.Equal("a****@strata.io", renderer.MaskEmail("alice@strata.io"));
        Assert.Equal("*@x.io", renderer.MaskEmail("a@x.io"));

        StrataStorageException nullIdent = Assert.Throws<StrataStorageException>(() => { _ = renderer.FormatPostgres("%I", new object?[] { null }); });
        Assert.Equal("ST4340", nullIdent.Code);
        StrataStorageException badSpec = Assert.Throws<StrataStorageException>(() => { _ = renderer.FormatPostgres("%Z", "x"); });
        Assert.Equal("ST4341", badSpec.Code);
        StrataStorageException badArgIdx = Assert.Throws<StrataStorageException>(() => { _ = renderer.FormatPostgres("%3$s", "a"); });
        Assert.Equal("ST4342", badArgIdx.Code);
        StrataStorageException maskOverflow = Assert.Throws<StrataStorageException>(() => { _ = renderer.RenderNumericMask(999m, "99", throwOnOverflow: true); });
        Assert.Equal("ST4343", maskOverflow.Code);
        StrataStorageException badMask = Assert.Throws<StrataStorageException>(() => { _ = renderer.RenderNumericMask(1m, "ABC"); });
        Assert.Equal("ST4344", badMask.Code);
        StrataStorageException dupDot = Assert.Throws<StrataStorageException>(() => { _ = renderer.RenderNumericMask(1m, "9.9.9"); });
        Assert.Equal("ST4345", dupDot.Code);
        StrataStorageException badPatternInput = Assert.Throws<StrataStorageException>(() => { _ = renderer.ApplyPatternMask("12A", "###"); });
        Assert.Equal("ST4346", badPatternInput.Code);
        StrataStorageException badMaskCount = Assert.Throws<StrataStorageException>(() => { _ = renderer.MaskSensitive("abc", -1, 0); });
        Assert.Equal("ST4347", badMaskCount.Code);
        StrataStorageException badEmail = Assert.Throws<StrataStorageException>(() => { _ = renderer.MaskEmail("invalid-email"); });
        Assert.Equal("ST4348", badEmail.Code);
    }
}
