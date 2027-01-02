using System;
using System.Collections.Generic;
using Strata.Core.Runtime.ExprEval;
using Xunit;

namespace Strata.Core.Tests.Runtime.ExprEval;

public sealed class ExprEvalTests
{
    [Fact]
    public void NullPropagatingAlu_ArithmeticAndNulls()
    {
        Assert.Equal(15L, NullPropagatingAlu.Add(10L, 5L));
        Assert.Null(NullPropagatingAlu.Add(10L, null));
        Assert.Null(NullPropagatingAlu.Subtract(null, 3L));
        Assert.Equal(20L, NullPropagatingAlu.Multiply(4L, 5L));
        Assert.Equal(3L, NullPropagatingAlu.Divide(10L, 3L));
        Assert.Equal(1L, NullPropagatingAlu.Modulo(10L, 3L));
        Assert.Equal(-7L, NullPropagatingAlu.Negate(7L));
        Assert.Null(NullPropagatingAlu.Negate((long?)null));
        Assert.Throws<DivideByZeroException>(() => NullPropagatingAlu.Divide(5L, 0L));
        Assert.Throws<DivideByZeroException>(() => NullPropagatingAlu.Modulo(5L, 0L));
        Assert.Throws<OverflowException>(() => NullPropagatingAlu.Add(long.MaxValue, 1L));
        Assert.Null(NullPropagatingAlu.SafeDivide(10.0, 0.0));
        Assert.Equal(2.5, NullPropagatingAlu.SafeDivide(5.0, 2.0));
    }

    [Fact]
    public void NullPropagatingAlu_ThreeValuedLogicAndComparisons()
    {
        Assert.False(NullPropagatingAlu.And(false, null));
        Assert.Null(NullPropagatingAlu.And(true, null));
        Assert.True(NullPropagatingAlu.And(true, true));
        Assert.True(NullPropagatingAlu.Or(true, null));
        Assert.Null(NullPropagatingAlu.Or(false, null));
        Assert.False(NullPropagatingAlu.Or(false, false));
        Assert.Null(NullPropagatingAlu.Not(null));
        Assert.True(NullPropagatingAlu.Not(false));

        Assert.Null(NullPropagatingAlu.Compare(AluCompareOp.Equal, 5L, null));
        Assert.True(NullPropagatingAlu.Compare(AluCompareOp.LessThan, 3L, 5L));
        Assert.False(NullPropagatingAlu.IsDistinctFrom(null, null));
        Assert.True(NullPropagatingAlu.IsDistinctFrom(null, 1L));
        Assert.True(NullPropagatingAlu.IsNotDistinctFrom(null, null));
        Assert.True(NullPropagatingAlu.Between(5L, 1L, 10L));
        Assert.Null(NullPropagatingAlu.Between(null, 1L, 10L));
        Assert.Null(NullPropagatingAlu.NullIf(5L, 5L));
        Assert.Equal(5L, NullPropagatingAlu.NullIf(5L, 6L));
        Assert.Null(NullPropagatingAlu.Concat("abc", null));
        Assert.Equal("abcdef", NullPropagatingAlu.Concat("abc", "def"));
        Assert.Equal("fallback", NullPropagatingAlu.Coalesce(new string?[] { null, "fallback", "later" }));
    }

    [Fact]
    public void StackBytecodeExprCompiler_InfixAndPeepholeOptimization()
    {
        var slots = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["a"] = 0,
            ["b"] = 1,
            ["flag"] = 2
        };

        CompiledBytecodeProgram prog = StackBytecodeExprCompiler.CompileInfix("(a + b) * (2 + 3) >= 25 AND NOT flag", slots);
        Assert.Equal(true, prog.Execute(new object?[] { 2L, 3L, false }));
        Assert.Equal(false, prog.Execute(new object?[] { 1L, 2L, false }));
        Assert.Null(prog.Execute(new object?[] { null, 3L, false }));
        Assert.Equal(false, prog.Execute(new object?[] { null, 3L, true }));

        var constantFold = StackBytecodeExprCompiler.CompileInfix("10 + 20 * 2", slots);
        Assert.Equal(50L, constantFold.Execute(new object?[] { 0L, 0L, false }));
        Assert.Equal(2, constantFold.InstructionCount);
    }

    [Fact]
    public void StackBytecodeExprCompiler_JumpsLabelsAndValidationErrors()
    {
        var compiler = new StackBytecodeExprCompiler();
        int elseLabel = compiler.DefineLabel();
        int endLabel = compiler.DefineLabel();

        compiler.EmitLoadSlot(0);
        compiler.EmitPushConst(0L);
        compiler.Emit(ExprOpCode.Gt);
        compiler.EmitJump(ExprOpCode.JumpIfFalse, elseLabel);
        compiler.EmitPushConst("pos");
        compiler.EmitJump(ExprOpCode.Jump, endLabel);
        compiler.MarkLabel(elseLabel);
        compiler.EmitPushConst("nonpos");
        compiler.MarkLabel(endLabel);

        CompiledBytecodeProgram program = compiler.Compile();
        Assert.Equal("pos", program.Execute(new object?[] { 5L }));
        Assert.Equal("nonpos", program.Execute(new object?[] { -2L }));
        Assert.Equal("nonpos", program.Execute(new object?[] { null }));

        var bad = new StackBytecodeExprCompiler();
        bad.Emit(ExprOpCode.Add);
        Assert.Throws<InvalidOperationException>(() => bad.Compile());

        var unmarked = new StackBytecodeExprCompiler();
        int missing = unmarked.DefineLabel();
        unmarked.EmitJump(ExprOpCode.Jump, missing);
        Assert.Throws<InvalidOperationException>(() => unmarked.Compile());

        Assert.Throws<KeyNotFoundException>(() =>
            StackBytecodeExprCompiler.CompileInfix("unknown_col + 1", new Dictionary<string, int>()));
    }

    [Fact]
    public void CompiledPredicateEvaluator_ShortCircuitCostReorderAndBatchFilter()
    {
        var expensive = new RegexpPredicate(1, "[a-z]+@[a-z]+\\.[a-z]+");
        var cheap = new NullCheckPredicate(0, expectNull: false);
        var ageCheck = new CompareLiteralPredicate(2, AluCompareOp.GreaterThanOrEqual, 18L);
        var roleCheck = new InListPredicate(3, new object?[] { "admin", "editor", null });

        var andNode = new AndPredicate(new PredicateNode[] { expensive, roleCheck, ageCheck, cheap }, reorderByCost: true);
        Assert.Same(cheap, andNode.Children[0]);

        var evaluator = new CompiledPredicateEvaluator(andNode);
        var stats = new PredicateEvaluationStats();

        var rows = new List<object?[]>
        {
            new object?[] { null, "alice@example.com", 25L, "admin" },
            new object?[] { 1L, "bob@example.com", 30L, "admin" },
            new object?[] { 2L, "not-an-email", 30L, "admin" },
            new object?[] { 3L, "carol@example.com", 22L, "guest" }
        };

        bool[] mask = evaluator.EvaluateMask(rows, stats);
        Assert.Equal(new[] { false, true, false, false }, mask);
        Assert.Equal(4, stats.RowsEvaluated);
        Assert.True(stats.ShortCircuits >= 1);

        Assert.Null(roleCheck.Evaluate(new object?[] { 0L, "", 20L, "guest" }, null));
        Assert.True(roleCheck.Evaluate(new object?[] { 0L, "", 20L, "admin" }, null));

        List<object?[]> filtered = evaluator.FilterRows(rows);
        Assert.Single(filtered);
        Assert.Equal(1L, filtered[0][0]);
    }

    [Fact]
    public void FastStringLikeAutomaton_FastPathsEscapesAndPrefixExtraction()
    {
        var exact = FastStringLikeAutomaton.Compile("hello");
        Assert.True(exact.IsMatch("hello"));
        Assert.False(exact.IsMatch("Hello"));
        Assert.Equal("hello", exact.TryExtractPrefix());

        var prefix = FastStringLikeAutomaton.Compile("foo%%%", caseSensitive: false);
        Assert.True(prefix.IsMatch("FOOBAR"));
        Assert.False(prefix.IsMatch("BARFOO"));
        Assert.Equal("foo", prefix.TryExtractPrefix());

        var suffix = FastStringLikeAutomaton.Compile("%bar");
        Assert.True(suffix.IsMatch("foobar"));
        Assert.False(suffix.IsMatch("barfoo"));
        Assert.Null(suffix.TryExtractPrefix());

        var contains = FastStringLikeAutomaton.Compile("%mid%");
        Assert.True(contains.IsMatch("premidpost"));
        Assert.False(contains.IsMatch("prepost"));

        var both = FastStringLikeAutomaton.Compile("ab%yz");
        Assert.True(both.IsMatch("abyz"));
        Assert.True(both.IsMatch("ab12345yz"));
        Assert.False(both.IsMatch("abz"));

        var general = FastStringLikeAutomaton.Compile("a_c%e_g", caseSensitive: false, escapeChar: '\\');
        Assert.True(general.IsMatch("ABCxxxEFG"));
        Assert.False(general.IsMatch("acxxxefg"));
        Assert.Null(general.EvaluateNullable(null));

        var escaped = FastStringLikeAutomaton.Compile(@"100\%\_done", caseSensitive: true, escapeChar: '\\');
        Assert.True(escaped.IsMatch("100%_done"));
        Assert.False(escaped.IsMatch("100XYdone"));

        Assert.Throws<FormatException>(() => FastStringLikeAutomaton.Compile(@"abc\", escapeChar: '\\'));
    }

    [Fact]
    public void RegexpDfaMatcher_PatternsFindFirstAndErrorHandling()
    {
        var email = RegexpDfaMatcher.Compile(@"[a-z]+@[a-z]+\.(com|org)");
        Assert.True(email.IsFullMatch("alice@strata.com"));
        Assert.True(email.IsFullMatch("bob@data.org"));
        Assert.False(email.IsFullMatch("bob@data.net"));
        Assert.True(email.ContainsMatch("contact: alice@strata.com today"));
        Assert.Null(email.ContainsMatchNullable(null));

        var match = email.FindFirstMatch("prefix bob@data.org suffix");
        Assert.NotNull(match);
        Assert.Equal((7, 12), match.Value);

        var digits = RegexpDfaMatcher.Compile(@"\d+");
        Assert.True(digits.IsFullMatch("12345"));
        Assert.False(digits.IsFullMatch("12a45"));

        var negated = RegexpDfaMatcher.Compile(@"[^0-9]+");
        Assert.True(negated.IsFullMatch("abc"));
        Assert.False(negated.IsFullMatch("ab1"));

        var optional = RegexpDfaMatcher.Compile(@"colou?r");
        Assert.True(optional.IsFullMatch("color"));
        Assert.True(optional.IsFullMatch("colour"));
        Assert.False(optional.IsFullMatch("colouur"));

        Assert.Throws<FormatException>(() => RegexpDfaMatcher.Compile("(abc"));
        Assert.Throws<FormatException>(() => RegexpDfaMatcher.Compile("[z-a]"));
        Assert.Throws<FormatException>(() => RegexpDfaMatcher.Compile("*abc"));
        Assert.Throws<InvalidOperationException>(() => RegexpDfaMatcher.Compile("(a|b)*a(a|b)(a|b)(a|b)(a|b)", maxStates: 4));
    }
}
