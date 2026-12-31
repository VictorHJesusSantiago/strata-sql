using System;
using System.Collections.Generic;
using System.Globalization;

namespace Strata.Core.Runtime.ExprEval;

public enum ExprOpCode : byte
{
    PushConst = 1,
    LoadSlot = 2,
    Add = 3,
    Sub = 4,
    Mul = 5,
    Div = 6,
    Mod = 7,
    Neg = 8,
    Eq = 9,
    NotEq = 10,
    Lt = 11,
    Lte = 12,
    Gt = 13,
    Gte = 14,
    And = 15,
    Or = 16,
    Not = 17,
    IsNull = 18,
    IsNotNull = 19,
    Coalesce = 20,
    Concat = 21,
    Jump = 22,
    JumpIfFalse = 23,
    Halt = 24
}

public readonly record struct BytecodeInstruction(ExprOpCode OpCode, int Operand = 0);

public sealed class CompiledBytecodeProgram
{
    private readonly BytecodeInstruction[] _instructions;
    private readonly object?[] _constants;

    public CompiledBytecodeProgram(
        BytecodeInstruction[] instructions,
        object?[] constants,
        int slotCount,
        int maxStackDepth)
    {
        _instructions = instructions ?? throw new ArgumentNullException(nameof(instructions));
        _constants = constants ?? throw new ArgumentNullException(nameof(constants));
        SlotCount = slotCount;
        MaxStackDepth = maxStackDepth;
    }

    public int InstructionCount => _instructions.Length;
    public int ConstantCount => _constants.Length;
    public int SlotCount { get; }
    public int MaxStackDepth { get; }

    public ReadOnlySpan<BytecodeInstruction> Instructions => _instructions;

    public object? Execute(ReadOnlySpan<object?> row)
    {
        if (row.Length < SlotCount)
        {
            throw new ArgumentException($"Row has {row.Length} slots, expected at least {SlotCount}.", nameof(row));
        }

        object?[] stack = new object?[Math.Max(1, MaxStackDepth)];
        int sp = 0;
        int ip = 0;

        while (ip < _instructions.Length)
        {
            BytecodeInstruction ins = _instructions[ip];
            switch (ins.OpCode)
            {
                case ExprOpCode.PushConst:
                    stack[sp++] = _constants[ins.Operand];
                    ip++;
                    break;
                case ExprOpCode.LoadSlot:
                    stack[sp++] = row[ins.Operand];
                    ip++;
                    break;
                case ExprOpCode.Add:
                    ExecuteBinary(stack, ref sp, AluNumericOp.Add);
                    ip++;
                    break;
                case ExprOpCode.Sub:
                    ExecuteBinary(stack, ref sp, AluNumericOp.Subtract);
                    ip++;
                    break;
                case ExprOpCode.Mul:
                    ExecuteBinary(stack, ref sp, AluNumericOp.Multiply);
                    ip++;
                    break;
                case ExprOpCode.Div:
                    ExecuteBinary(stack, ref sp, AluNumericOp.Divide);
                    ip++;
                    break;
                case ExprOpCode.Mod:
                    ExecuteBinary(stack, ref sp, AluNumericOp.Modulo);
                    ip++;
                    break;
                case ExprOpCode.Neg:
                    object? v = stack[sp - 1];
                    stack[sp - 1] = v switch
                    {
                        null => null,
                        long l => NullPropagatingAlu.Negate(l),
                        int i => NullPropagatingAlu.Negate((long)i),
                        double d => NullPropagatingAlu.Negate(d),
                        _ => throw new InvalidOperationException($"Cannot negate operand of type '{v.GetType().Name}'.")
                    };
                    ip++;
                    break;
                case ExprOpCode.Eq:
                    ExecuteCompare(stack, ref sp, AluCompareOp.Equal);
                    ip++;
                    break;
                case ExprOpCode.NotEq:
                    ExecuteCompare(stack, ref sp, AluCompareOp.NotEqual);
                    ip++;
                    break;
                case ExprOpCode.Lt:
                    ExecuteCompare(stack, ref sp, AluCompareOp.LessThan);
                    ip++;
                    break;
                case ExprOpCode.Lte:
                    ExecuteCompare(stack, ref sp, AluCompareOp.LessThanOrEqual);
                    ip++;
                    break;
                case ExprOpCode.Gt:
                    ExecuteCompare(stack, ref sp, AluCompareOp.GreaterThan);
                    ip++;
                    break;
                case ExprOpCode.Gte:
                    ExecuteCompare(stack, ref sp, AluCompareOp.GreaterThanOrEqual);
                    ip++;
                    break;
                case ExprOpCode.And:
                    object? ar = stack[--sp];
                    object? al = stack[sp - 1];
                    stack[sp - 1] = NullPropagatingAlu.And(ToNullableBool(al), ToNullableBool(ar));
                    ip++;
                    break;
                case ExprOpCode.Or:
                    object? orr = stack[--sp];
                    object? orl = stack[sp - 1];
                    stack[sp - 1] = NullPropagatingAlu.Or(ToNullableBool(orl), ToNullableBool(orr));
                    ip++;
                    break;
                case ExprOpCode.Not:
                    stack[sp - 1] = NullPropagatingAlu.Not(ToNullableBool(stack[sp - 1]));
                    ip++;
                    break;
                case ExprOpCode.IsNull:
                    stack[sp - 1] = stack[sp - 1] is null;
                    ip++;
                    break;
                case ExprOpCode.IsNotNull:
                    stack[sp - 1] = stack[sp - 1] is not null;
                    ip++;
                    break;
                case ExprOpCode.Coalesce:
                    object? cr = stack[--sp];
                    object? cl = stack[sp - 1];
                    stack[sp - 1] = NullPropagatingAlu.CoalesceObject(cl, cr);
                    ip++;
                    break;
                case ExprOpCode.Concat:
                    object? sr = stack[--sp];
                    object? sl = stack[sp - 1];
                    stack[sp - 1] = NullPropagatingAlu.Concat(sl as string, sr as string);
                    ip++;
                    break;
                case ExprOpCode.Jump:
                    ip = ins.Operand;
                    break;
                case ExprOpCode.JumpIfFalse:
                    bool? cond = ToNullableBool(stack[--sp]);
                    ip = cond == true ? ip + 1 : ins.Operand;
                    break;
                case ExprOpCode.Halt:
                    return sp == 0 ? null : stack[sp - 1];
                default:
                    throw new InvalidOperationException($"Unknown opcode: {ins.OpCode}.");
            }
        }

        return sp == 0 ? null : stack[sp - 1];
    }

    private static void ExecuteBinary(object?[] stack, ref int sp, AluNumericOp op)
    {
        object? right = stack[--sp];
        object? left = stack[sp - 1];
        stack[sp - 1] = NullPropagatingAlu.EvaluateNumericDynamic(op, left, right);
    }

    private static void ExecuteCompare(object?[] stack, ref int sp, AluCompareOp op)
    {
        object? right = stack[--sp];
        object? left = stack[sp - 1];
        stack[sp - 1] = NullPropagatingAlu.Compare(op, left, right);
    }

    private static bool? ToNullableBool(object? value)
    {
        return value switch
        {
            null => null,
            bool b => b,
            _ => throw new InvalidOperationException($"Expected boolean operand, got '{value.GetType().Name}'.")
        };
    }
}

public sealed class StackBytecodeExprCompiler
{
    private readonly List<BytecodeInstruction> _instructions = new();
    private readonly List<object?> _constants = new();
    private readonly Dictionary<object, int> _constantMap = new();
    private readonly List<int> _labels = new();
    private int _nullConstIndex = -1;
    private int _maxSlot = -1;

    public int EmitPushConst(object? value)
    {
        int idx;
        if (value is null)
        {
            if (_nullConstIndex < 0)
            {
                _nullConstIndex = _constants.Count;
                _constants.Add(null);
            }

            idx = _nullConstIndex;
        }
        else if (!_constantMap.TryGetValue(value, out idx))
        {
            idx = _constants.Count;
            _constants.Add(value);
            _constantMap[value] = idx;
        }

        _instructions.Add(new BytecodeInstruction(ExprOpCode.PushConst, idx));
        return _instructions.Count - 1;
    }

    public int EmitLoadSlot(int slotIndex)
    {
        if (slotIndex < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(slotIndex), "Slot index must be non-negative.");
        }

        if (slotIndex > _maxSlot)
        {
            _maxSlot = slotIndex;
        }

        _instructions.Add(new BytecodeInstruction(ExprOpCode.LoadSlot, slotIndex));
        return _instructions.Count - 1;
    }

    public void Emit(ExprOpCode opCode)
    {
        _instructions.Add(new BytecodeInstruction(opCode));
    }

    public int DefineLabel()
    {
        int id = _labels.Count;
        _labels.Add(-1);
        return id;
    }

    public void MarkLabel(int labelId)
    {
        if (labelId < 0 || labelId >= _labels.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(labelId));
        }

        _labels[labelId] = _instructions.Count;
    }

    public void EmitJump(ExprOpCode jumpOp, int labelId)
    {
        if (jumpOp is not (ExprOpCode.Jump or ExprOpCode.JumpIfFalse))
        {
            throw new ArgumentException($"Opcode {jumpOp} is not a jump instruction.", nameof(jumpOp));
        }

        if (labelId < 0 || labelId >= _labels.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(labelId));
        }

        _instructions.Add(new BytecodeInstruction(jumpOp, -labelId - 1));
    }

    public CompiledBytecodeProgram Compile(bool optimize = true)
    {
        List<BytecodeInstruction> patched = new(_instructions.Count + 1);
        foreach (BytecodeInstruction ins in _instructions)
        {
            if (ins.OpCode is ExprOpCode.Jump or ExprOpCode.JumpIfFalse && ins.Operand < 0)
            {
                int labelId = -ins.Operand - 1;
                int target = _labels[labelId];
                if (target < 0)
                {
                    throw new InvalidOperationException($"Unmarked jump label {labelId}.");
                }

                patched.Add(new BytecodeInstruction(ins.OpCode, target));
            }
            else
            {
                patched.Add(ins);
            }
        }

        if (optimize)
        {
            patched = FoldPeepholes(patched);
        }

        if (patched.Count == 0 || patched[^1].OpCode != ExprOpCode.Halt)
        {
            patched.Add(new BytecodeInstruction(ExprOpCode.Halt));
        }

        int maxStack = ComputeAndValidateStackDepth(patched);
        return new CompiledBytecodeProgram(patched.ToArray(), _constants.ToArray(), _maxSlot + 1, maxStack);
    }

    public static CompiledBytecodeProgram CompileInfix(string expression, IReadOnlyDictionary<string, int> columnSlots)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expression);
        ArgumentNullException.ThrowIfNull(columnSlots);

        var compiler = new StackBytecodeExprCompiler();
        var parser = new InfixParser(expression, columnSlots, compiler);
        parser.ParseExpression();
        parser.ExpectEnd();
        return compiler.Compile(optimize: true);
    }

    private List<BytecodeInstruction> FoldPeepholes(List<BytecodeInstruction> input)
    {
        bool hasJumps = false;
        foreach (BytecodeInstruction ins in input)
        {
            if (ins.OpCode is ExprOpCode.Jump or ExprOpCode.JumpIfFalse)
            {
                hasJumps = true;
                break;
            }
        }

        if (hasJumps)
        {
            return input;
        }

        List<BytecodeInstruction> result = new(input.Count);
        foreach (BytecodeInstruction ins in input)
        {
            if (ins.OpCode is ExprOpCode.Neg && result.Count >= 1 && result[^1].OpCode == ExprOpCode.Neg)
            {
                result.RemoveAt(result.Count - 1);
                continue;
            }

            if (ins.OpCode is ExprOpCode.Not && result.Count >= 1 && result[^1].OpCode == ExprOpCode.Not)
            {
                result.RemoveAt(result.Count - 1);
                continue;
            }

            if (ins.OpCode is ExprOpCode.Add or ExprOpCode.Sub or ExprOpCode.Mul &&
                result.Count >= 2 &&
                result[^1].OpCode == ExprOpCode.PushConst &&
                result[^2].OpCode == ExprOpCode.PushConst)
            {
                object? right = _constants[result[^1].Operand];
                object? left = _constants[result[^2].Operand];
                AluNumericOp aluOp = ins.OpCode switch
                {
                    ExprOpCode.Add => AluNumericOp.Add,
                    ExprOpCode.Sub => AluNumericOp.Subtract,
                    _ => AluNumericOp.Multiply
                };
                object? folded = NullPropagatingAlu.EvaluateNumericDynamic(aluOp, left, right);
                result.RemoveAt(result.Count - 1);
                result.RemoveAt(result.Count - 1);
                int idx = AddOrReuseConstant(folded);
                result.Add(new BytecodeInstruction(ExprOpCode.PushConst, idx));
                continue;
            }

            result.Add(ins);
        }

        return result;
    }

    private int AddOrReuseConstant(object? value)
    {
        if (value is null)
        {
            if (_nullConstIndex < 0)
            {
                _nullConstIndex = _constants.Count;
                _constants.Add(null);
            }

            return _nullConstIndex;
        }

        if (!_constantMap.TryGetValue(value, out int idx))
        {
            idx = _constants.Count;
            _constants.Add(value);
            _constantMap[value] = idx;
        }

        return idx;
    }

    private static int ComputeAndValidateStackDepth(List<BytecodeInstruction> instructions)
    {
        int depth = 0;
        int maxDepth = 0;
        foreach (BytecodeInstruction ins in instructions)
        {
            int delta = ins.OpCode switch
            {
                ExprOpCode.PushConst or ExprOpCode.LoadSlot => 1,
                ExprOpCode.Add or ExprOpCode.Sub or ExprOpCode.Mul or ExprOpCode.Div or ExprOpCode.Mod => -1,
                ExprOpCode.Eq or ExprOpCode.NotEq or ExprOpCode.Lt or ExprOpCode.Lte or ExprOpCode.Gt or ExprOpCode.Gte => -1,
                ExprOpCode.And or ExprOpCode.Or or ExprOpCode.Coalesce or ExprOpCode.Concat => -1,
                ExprOpCode.Neg or ExprOpCode.Not or ExprOpCode.IsNull or ExprOpCode.IsNotNull => 0,
                ExprOpCode.JumpIfFalse => -1,
                ExprOpCode.Jump or ExprOpCode.Halt => 0,
                _ => throw new InvalidOperationException($"Unsupported opcode: {ins.OpCode}.")
            };

            int required = ins.OpCode switch
            {
                ExprOpCode.PushConst or ExprOpCode.LoadSlot or ExprOpCode.Jump or ExprOpCode.Halt => 0,
                ExprOpCode.Neg or ExprOpCode.Not or ExprOpCode.IsNull or ExprOpCode.IsNotNull or ExprOpCode.JumpIfFalse => 1,
                _ => 2
            };

            if (depth < required)
            {
                throw new InvalidOperationException($"Stack underflow on instruction {ins.OpCode}.");
            }

            depth += delta;
            if (depth < 0)
            {
                throw new InvalidOperationException($"Stack underflow on instruction {ins.OpCode}.");
            }

            if (depth > maxDepth)
            {
                maxDepth = depth;
            }
        }

        return maxDepth;
    }

    private sealed class InfixParser
    {
        private readonly string _text;
        private readonly IReadOnlyDictionary<string, int> _slots;
        private readonly StackBytecodeExprCompiler _compiler;
        private int _pos;

        public InfixParser(string text, IReadOnlyDictionary<string, int> slots, StackBytecodeExprCompiler compiler)
        {
            _text = text;
            _slots = slots;
            _compiler = compiler;
        }

        public void ParseExpression() => ParseOr();

        public void ExpectEnd()
        {
            SkipWs();
            if (_pos < _text.Length)
            {
                throw new FormatException($"Unexpected trailing token at position {_pos}: '{_text[_pos..]}'.");
            }
        }

        private void ParseOr()
        {
            ParseAnd();
            while (MatchKeyword("OR"))
            {
                ParseAnd();
                _compiler.Emit(ExprOpCode.Or);
            }
        }

        private void ParseAnd()
        {
            ParseNot();
            while (MatchKeyword("AND"))
            {
                ParseNot();
                _compiler.Emit(ExprOpCode.And);
            }
        }

        private void ParseNot()
        {
            if (MatchKeyword("NOT"))
            {
                ParseNot();
                _compiler.Emit(ExprOpCode.Not);
                return;
            }

            ParseComparison();
        }

        private void ParseComparison()
        {
            ParseAdditive();
            SkipWs();
            if (MatchSymbol("<=")) { ParseAdditive(); _compiler.Emit(ExprOpCode.Lte); }
            else if (MatchSymbol(">=")) { ParseAdditive(); _compiler.Emit(ExprOpCode.Gte); }
            else if (MatchSymbol("!=") || MatchSymbol("<>")) { ParseAdditive(); _compiler.Emit(ExprOpCode.NotEq); }
            else if (MatchSymbol("=")) { ParseAdditive(); _compiler.Emit(ExprOpCode.Eq); }
            else if (MatchSymbol("<")) { ParseAdditive(); _compiler.Emit(ExprOpCode.Lt); }
            else if (MatchSymbol(">")) { ParseAdditive(); _compiler.Emit(ExprOpCode.Gt); }
        }

        private void ParseAdditive()
        {
            ParseMultiplicative();
            while (true)
            {
                SkipWs();
                if (MatchSymbol("+")) { ParseMultiplicative(); _compiler.Emit(ExprOpCode.Add); }
                else if (MatchSymbol("-")) { ParseMultiplicative(); _compiler.Emit(ExprOpCode.Sub); }
                else break;
            }
        }

        private void ParseMultiplicative()
        {
            ParseUnary();
            while (true)
            {
                SkipWs();
                if (MatchSymbol("*")) { ParseUnary(); _compiler.Emit(ExprOpCode.Mul); }
                else if (MatchSymbol("/")) { ParseUnary(); _compiler.Emit(ExprOpCode.Div); }
                else if (MatchSymbol("%")) { ParseUnary(); _compiler.Emit(ExprOpCode.Mod); }
                else break;
            }
        }

        private void ParseUnary()
        {
            SkipWs();
            if (MatchSymbol("-"))
            {
                ParseUnary();
                _compiler.Emit(ExprOpCode.Neg);
                return;
            }

            ParsePrimary();
        }

        private void ParsePrimary()
        {
            SkipWs();
            if (MatchSymbol("("))
            {
                ParseExpression();
                SkipWs();
                if (!MatchSymbol(")"))
                {
                    throw new FormatException($"Expected ')' at position {_pos}.");
                }

                return;
            }

            if (_pos >= _text.Length)
            {
                throw new FormatException("Unexpected end of expression.");
            }

            if (char.IsDigit(_text[_pos]))
            {
                int start = _pos;
                bool isFloat = false;
                while (_pos < _text.Length && (char.IsDigit(_text[_pos]) || _text[_pos] == '.'))
                {
                    if (_text[_pos] == '.') isFloat = true;
                    _pos++;
                }

                string raw = _text[start.._pos];
                object num = isFloat
                    ? (object)double.Parse(raw, CultureInfo.InvariantCulture)
                    : long.Parse(raw, CultureInfo.InvariantCulture);
                _compiler.EmitPushConst(num);
                return;
            }

            string ident = ReadIdentifier();
            if (string.Equals(ident, "NULL", StringComparison.OrdinalIgnoreCase))
            {
                _compiler.EmitPushConst(null);
                return;
            }

            if (string.Equals(ident, "TRUE", StringComparison.OrdinalIgnoreCase))
            {
                _compiler.EmitPushConst(true);
                return;
            }

            if (string.Equals(ident, "FALSE", StringComparison.OrdinalIgnoreCase))
            {
                _compiler.EmitPushConst(false);
                return;
            }

            if (!_slots.TryGetValue(ident, out int slot))
            {
                throw new KeyNotFoundException($"Unknown column identifier '{ident}'.");
            }

            _compiler.EmitLoadSlot(slot);
        }

        private string ReadIdentifier()
        {
            int start = _pos;
            while (_pos < _text.Length && (char.IsLetterOrDigit(_text[_pos]) || _text[_pos] == '_'))
            {
                _pos++;
            }

            if (_pos == start)
            {
                throw new FormatException($"Expected identifier at position {_pos}, found '{_text[_pos]}'.");
            }

            return _text[start.._pos];
        }

        private bool MatchKeyword(string keyword)
        {
            SkipWs();
            if (_pos + keyword.Length > _text.Length)
            {
                return false;
            }

            if (!string.Equals(_text.Substring(_pos, keyword.Length), keyword, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            int after = _pos + keyword.Length;
            if (after < _text.Length && (char.IsLetterOrDigit(_text[after]) || _text[after] == '_'))
            {
                return false;
            }

            _pos = after;
            return true;
        }

        private bool MatchSymbol(string symbol)
        {
            if (_text.AsSpan(_pos).StartsWith(symbol, StringComparison.Ordinal))
            {
                _pos += symbol.Length;
                return true;
            }

            return false;
        }

        private void SkipWs()
        {
            while (_pos < _text.Length && char.IsWhiteSpace(_text[_pos]))
            {
                _pos++;
            }
        }
    }
}
