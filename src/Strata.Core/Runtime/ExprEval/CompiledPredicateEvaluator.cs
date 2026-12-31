using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Runtime.ExprEval;

public sealed class PredicateEvaluationStats
{
    public long RowsEvaluated { get; set; }
    public long AtomicChecksExecuted { get; set; }
    public long ShortCircuits { get; set; }
}

public abstract class PredicateNode
{
    public abstract double EstimatedCost { get; }
    public abstract bool? Evaluate(ReadOnlySpan<object?> row, PredicateEvaluationStats? stats);
}

public sealed class CompareLiteralPredicate : PredicateNode
{
    private readonly int _slot;
    private readonly AluCompareOp _op;
    private readonly object? _literal;

    public CompareLiteralPredicate(int slot, AluCompareOp op, object? literal)
    {
        if (slot < 0) throw new ArgumentOutOfRangeException(nameof(slot));
        _slot = slot;
        _op = op;
        _literal = literal;
    }

    public override double EstimatedCost => 1.0;

    public override bool? Evaluate(ReadOnlySpan<object?> row, PredicateEvaluationStats? stats)
    {
        if (stats is not null) stats.AtomicChecksExecuted++;
        return NullPropagatingAlu.Compare(_op, row[_slot], _literal);
    }
}

public sealed class CompareColumnsPredicate : PredicateNode
{
    private readonly int _leftSlot;
    private readonly AluCompareOp _op;
    private readonly int _rightSlot;

    public CompareColumnsPredicate(int leftSlot, AluCompareOp op, int rightSlot)
    {
        if (leftSlot < 0) throw new ArgumentOutOfRangeException(nameof(leftSlot));
        if (rightSlot < 0) throw new ArgumentOutOfRangeException(nameof(rightSlot));
        _leftSlot = leftSlot;
        _op = op;
        _rightSlot = rightSlot;
    }

    public override double EstimatedCost => 1.5;

    public override bool? Evaluate(ReadOnlySpan<object?> row, PredicateEvaluationStats? stats)
    {
        if (stats is not null) stats.AtomicChecksExecuted++;
        return NullPropagatingAlu.Compare(_op, row[_leftSlot], row[_rightSlot]);
    }
}

public sealed class NullCheckPredicate : PredicateNode
{
    private readonly int _slot;
    private readonly bool _expectNull;

    public NullCheckPredicate(int slot, bool expectNull)
    {
        if (slot < 0) throw new ArgumentOutOfRangeException(nameof(slot));
        _slot = slot;
        _expectNull = expectNull;
    }

    public override double EstimatedCost => 0.5;

    public override bool? Evaluate(ReadOnlySpan<object?> row, PredicateEvaluationStats? stats)
    {
        if (stats is not null) stats.AtomicChecksExecuted++;
        bool isNull = row[_slot] is null;
        return _expectNull ? isNull : !isNull;
    }
}

public sealed class InListPredicate : PredicateNode
{
    private readonly int _slot;
    private readonly object?[] _items;
    private readonly bool _containsNull;

    public InListPredicate(int slot, IEnumerable<object?> items)
    {
        if (slot < 0) throw new ArgumentOutOfRangeException(nameof(slot));
        ArgumentNullException.ThrowIfNull(items);
        _slot = slot;
        _items = items.ToArray();
        _containsNull = _items.Any(static x => x is null);
    }

    public override double EstimatedCost => 1.0 + (_items.Length * 0.25);

    public override bool? Evaluate(ReadOnlySpan<object?> row, PredicateEvaluationStats? stats)
    {
        if (stats is not null) stats.AtomicChecksExecuted++;
        object? target = row[_slot];
        if (target is null)
        {
            return null;
        }

        foreach (object? item in _items)
        {
            if (item is null)
            {
                continue;
            }

            if (NullPropagatingAlu.Compare(AluCompareOp.Equal, target, item) == true)
            {
                return true;
            }
        }

        return _containsNull ? null : false;
    }
}

public sealed class LikePredicate : PredicateNode
{
    private readonly int _slot;
    private readonly FastStringLikeAutomaton _automaton;

    public LikePredicate(int slot, string pattern, bool caseSensitive = true, char? escapeChar = null)
    {
        if (slot < 0) throw new ArgumentOutOfRangeException(nameof(slot));
        _slot = slot;
        _automaton = FastStringLikeAutomaton.Compile(pattern, caseSensitive, escapeChar);
    }

    public override double EstimatedCost => 4.0;

    public override bool? Evaluate(ReadOnlySpan<object?> row, PredicateEvaluationStats? stats)
    {
        if (stats is not null) stats.AtomicChecksExecuted++;
        object? value = row[_slot];
        return value is null ? null : _automaton.EvaluateNullable(value as string ?? value.ToString());
    }
}

public sealed class RegexpPredicate : PredicateNode
{
    private readonly int _slot;
    private readonly RegexpDfaMatcher _matcher;

    public RegexpPredicate(int slot, string pattern, int maxStates = 1024)
    {
        if (slot < 0) throw new ArgumentOutOfRangeException(nameof(slot));
        _slot = slot;
        _matcher = RegexpDfaMatcher.Compile(pattern, maxStates);
    }

    public override double EstimatedCost => 8.0;

    public override bool? Evaluate(ReadOnlySpan<object?> row, PredicateEvaluationStats? stats)
    {
        if (stats is not null) stats.AtomicChecksExecuted++;
        object? value = row[_slot];
        return value is null ? null : _matcher.ContainsMatchNullable(value as string ?? value.ToString());
    }
}

public sealed class AndPredicate : PredicateNode
{
    private readonly PredicateNode[] _children;

    public AndPredicate(IEnumerable<PredicateNode> children, bool reorderByCost = true)
    {
        ArgumentNullException.ThrowIfNull(children);
        PredicateNode[] arr = children.ToArray();
        if (arr.Length == 0)
        {
            throw new ArgumentException("AND predicate requires at least one child.", nameof(children));
        }

        _children = reorderByCost ? arr.OrderBy(static c => c.EstimatedCost).ToArray() : arr;
    }

    public IReadOnlyList<PredicateNode> Children => _children;
    public override double EstimatedCost => _children.Sum(static c => c.EstimatedCost);

    public override bool? Evaluate(ReadOnlySpan<object?> row, PredicateEvaluationStats? stats)
    {
        bool sawNull = false;
        for (int i = 0; i < _children.Length; i++)
        {
            bool? res = _children[i].Evaluate(row, stats);
            if (res == false)
            {
                if (stats is not null && i < _children.Length - 1)
                {
                    stats.ShortCircuits++;
                }

                return false;
            }

            if (res is null)
            {
                sawNull = true;
            }
        }

        return sawNull ? null : true;
    }
}

public sealed class OrPredicate : PredicateNode
{
    private readonly PredicateNode[] _children;

    public OrPredicate(IEnumerable<PredicateNode> children, bool reorderByCost = true)
    {
        ArgumentNullException.ThrowIfNull(children);
        PredicateNode[] arr = children.ToArray();
        if (arr.Length == 0)
        {
            throw new ArgumentException("OR predicate requires at least one child.", nameof(children));
        }

        _children = reorderByCost ? arr.OrderBy(static c => c.EstimatedCost).ToArray() : arr;
    }

    public IReadOnlyList<PredicateNode> Children => _children;
    public override double EstimatedCost => _children.Sum(static c => c.EstimatedCost);

    public override bool? Evaluate(ReadOnlySpan<object?> row, PredicateEvaluationStats? stats)
    {
        bool sawNull = false;
        for (int i = 0; i < _children.Length; i++)
        {
            bool? res = _children[i].Evaluate(row, stats);
            if (res == true)
            {
                if (stats is not null && i < _children.Length - 1)
                {
                    stats.ShortCircuits++;
                }

                return true;
            }

            if (res is null)
            {
                sawNull = true;
            }
        }

        return sawNull ? null : false;
    }
}

public sealed class NotPredicate : PredicateNode
{
    private readonly PredicateNode _inner;

    public NotPredicate(PredicateNode inner)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
    }

    public override double EstimatedCost => _inner.EstimatedCost + 0.1;

    public override bool? Evaluate(ReadOnlySpan<object?> row, PredicateEvaluationStats? stats)
    {
        return NullPropagatingAlu.Not(_inner.Evaluate(row, stats));
    }
}

public sealed class CompiledPredicateEvaluator
{
    private readonly PredicateNode _root;

    public CompiledPredicateEvaluator(PredicateNode root)
    {
        _root = root ?? throw new ArgumentNullException(nameof(root));
    }

    public PredicateNode Root => _root;

    public bool? EvaluateTriState(ReadOnlySpan<object?> row, PredicateEvaluationStats? stats = null)
    {
        if (stats is not null) stats.RowsEvaluated++;
        return _root.Evaluate(row, stats);
    }

    public bool MatchesWhere(ReadOnlySpan<object?> row, PredicateEvaluationStats? stats = null)
    {
        return EvaluateTriState(row, stats) == true;
    }

    public bool[] EvaluateMask(IReadOnlyList<object?[]> rows, PredicateEvaluationStats? stats = null)
    {
        ArgumentNullException.ThrowIfNull(rows);
        bool[] mask = new bool[rows.Count];
        for (int i = 0; i < rows.Count; i++)
        {
            mask[i] = MatchesWhere(rows[i], stats);
        }

        return mask;
    }

    public List<object?[]> FilterRows(IReadOnlyList<object?[]> rows, PredicateEvaluationStats? stats = null)
    {
        ArgumentNullException.ThrowIfNull(rows);
        List<object?[]> matched = new();
        for (int i = 0; i < rows.Count; i++)
        {
            if (MatchesWhere(rows[i], stats))
            {
                matched.Add(rows[i]);
            }
        }

        return matched;
    }
}
