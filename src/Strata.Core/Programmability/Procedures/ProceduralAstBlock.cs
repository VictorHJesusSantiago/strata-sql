using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Programmability.Procedures;

public enum ProceduralNodeKind
{
    Block,
    Declare,
    Assign,
    If,
    While,
    Return,
    Raise,
    TryCatch,
    Break,
    Continue
}

public abstract record ProceduralStatement(ProceduralNodeKind Kind, int LineNumber = 0);

public sealed record BlockStatement(
    IReadOnlyList<ProceduralStatement> Statements,
    int LineNumber = 0) : ProceduralStatement(ProceduralNodeKind.Block, LineNumber);

public sealed record DeclareStatement(
    string VariableName,
    string DataType,
    object? InitialValue = null,
    int LineNumber = 0) : ProceduralStatement(ProceduralNodeKind.Declare, LineNumber);

public sealed record AssignStatement(
    string VariableName,
    Func<IReadOnlyDictionary<string, object?>, object?> Expression,
    int LineNumber = 0) : ProceduralStatement(ProceduralNodeKind.Assign, LineNumber);

public sealed record IfStatement(
    Func<IReadOnlyDictionary<string, object?>, bool> Condition,
    ProceduralAstBlock ThenBlock,
    ProceduralAstBlock? ElseBlock = null,
    int LineNumber = 0) : ProceduralStatement(ProceduralNodeKind.If, LineNumber);

public sealed record WhileStatement(
    Func<IReadOnlyDictionary<string, object?>, bool> Condition,
    ProceduralAstBlock Body,
    int MaxIterations = 100_000,
    int LineNumber = 0) : ProceduralStatement(ProceduralNodeKind.While, LineNumber);

public sealed record ReturnStatement(
    Func<IReadOnlyDictionary<string, object?>, object?>? Expression = null,
    int LineNumber = 0) : ProceduralStatement(ProceduralNodeKind.Return, LineNumber);

public sealed record RaiseStatement(
    int ErrorCode,
    string ErrorMessage,
    string SqlState = "45000",
    int Severity = 16,
    int LineNumber = 0) : ProceduralStatement(ProceduralNodeKind.Raise, LineNumber);

public sealed record TryCatchStatement(
    ProceduralAstBlock TryBlock,
    ProceduralAstBlock CatchBlock,
    string? ErrorVariableName = null,
    int LineNumber = 0) : ProceduralStatement(ProceduralNodeKind.TryCatch, LineNumber);

public sealed record BreakStatement(int LineNumber = 0)
    : ProceduralStatement(ProceduralNodeKind.Break, LineNumber);

public sealed record ContinueStatement(int LineNumber = 0)
    : ProceduralStatement(ProceduralNodeKind.Continue, LineNumber);

public sealed class ProceduralAstBlock
{
    private readonly List<ProceduralStatement> _statements;

    public ProceduralAstBlock(
        IEnumerable<ProceduralStatement> statements,
        string? label = null,
        int startLine = 1)
    {
        ArgumentNullException.ThrowIfNull(statements);
        _statements = statements.ToList();
        if (_statements.Any(static s => s is null))
        {
            throw new ArgumentException("AST block cannot contain null statements.", nameof(statements));
        }

        Label = label;
        StartLine = startLine;
    }

    public IReadOnlyList<ProceduralStatement> Statements => _statements;

    public string? Label { get; }

    public int StartLine { get; }

    public int CountNodes()
    {
        int total = 0;
        foreach (ProceduralStatement statement in _statements)
        {
            total += CountStatementNodes(statement);
        }

        return total;
    }

    public bool ContainsNodeKind(ProceduralNodeKind kind)
    {
        return FlattenStatements().Any(s => s.Kind == kind);
    }

    public ProceduralStatement? FindFirst(Func<ProceduralStatement, bool> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        return FlattenStatements().FirstOrDefault(predicate);
    }

    public IReadOnlyList<ProceduralStatement> FlattenStatements()
    {
        var result = new List<ProceduralStatement>();
        FlattenInto(_statements, result);
        return result;
    }

    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        ValidateBlock(_statements, insideLoop: false, errors);
        return errors;
    }

    public void EnsureValid()
    {
        IReadOnlyList<string> errors = Validate();
        if (errors.Count > 0)
        {
            throw new InvalidOperationException(
                "Invalid procedural AST block: " + string.Join("; ", errors));
        }
    }

    private static int CountStatementNodes(ProceduralStatement statement)
    {
        int count = 1;
        switch (statement)
        {
            case BlockStatement block:
                foreach (ProceduralStatement nested in block.Statements)
                {
                    count += CountStatementNodes(nested);
                }
                break;
            case IfStatement ifStmt:
                count += ifStmt.ThenBlock.CountNodes();
                if (ifStmt.ElseBlock is not null)
                {
                    count += ifStmt.ElseBlock.CountNodes();
                }
                break;
            case WhileStatement whileStmt:
                count += whileStmt.Body.CountNodes();
                break;
            case TryCatchStatement tryCatch:
                count += tryCatch.TryBlock.CountNodes();
                count += tryCatch.CatchBlock.CountNodes();
                break;
        }

        return count;
    }

    private static void FlattenInto(
        IReadOnlyList<ProceduralStatement> statements,
        List<ProceduralStatement> output)
    {
        foreach (ProceduralStatement statement in statements)
        {
            output.Add(statement);
            switch (statement)
            {
                case BlockStatement block:
                    FlattenInto(block.Statements, output);
                    break;
                case IfStatement ifStmt:
                    FlattenInto(ifStmt.ThenBlock.Statements, output);
                    if (ifStmt.ElseBlock is not null)
                    {
                        FlattenInto(ifStmt.ElseBlock.Statements, output);
                    }
                    break;
                case WhileStatement whileStmt:
                    FlattenInto(whileStmt.Body.Statements, output);
                    break;
                case TryCatchStatement tryCatch:
                    FlattenInto(tryCatch.TryBlock.Statements, output);
                    FlattenInto(tryCatch.CatchBlock.Statements, output);
                    break;
            }
        }
    }

    private static void ValidateBlock(
        IReadOnlyList<ProceduralStatement> statements,
        bool insideLoop,
        List<string> errors)
    {
        var declaredInScope = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (ProceduralStatement statement in statements)
        {
            switch (statement)
            {
                case DeclareStatement declare:
                    if (string.IsNullOrWhiteSpace(declare.VariableName))
                    {
                        errors.Add($"Line {declare.LineNumber}: DECLARE variable name cannot be empty.");
                    }
                    else if (!declaredInScope.Add(declare.VariableName))
                    {
                        errors.Add($"Line {declare.LineNumber}: Duplicate variable '{declare.VariableName}' in same scope.");
                    }
                    if (string.IsNullOrWhiteSpace(declare.DataType))
                    {
                        errors.Add($"Line {declare.LineNumber}: DECLARE data type cannot be empty.");
                    }
                    break;
                case AssignStatement assign:
                    if (string.IsNullOrWhiteSpace(assign.VariableName))
                    {
                        errors.Add($"Line {assign.LineNumber}: SET variable name cannot be empty.");
                    }
                    break;
                case BreakStatement when !insideLoop:
                    errors.Add($"Line {statement.LineNumber}: BREAK statement is only valid inside a loop.");
                    break;
                case ContinueStatement when !insideLoop:
                    errors.Add($"Line {statement.LineNumber}: CONTINUE statement is only valid inside a loop.");
                    break;
                case RaiseStatement raise:
                    if (raise.ErrorCode <= 0)
                    {
                        errors.Add($"Line {raise.LineNumber}: RAISE error code must be positive.");
                    }
                    if (raise.Severity < 0 || raise.Severity > 25)
                    {
                        errors.Add($"Line {raise.LineNumber}: RAISE severity must be between 0 and 25.");
                    }
                    break;
                case BlockStatement nestedBlock:
                    ValidateBlock(nestedBlock.Statements, insideLoop, errors);
                    break;
                case IfStatement ifStmt:
                    ValidateBlock(ifStmt.ThenBlock.Statements, insideLoop, errors);
                    if (ifStmt.ElseBlock is not null)
                    {
                        ValidateBlock(ifStmt.ElseBlock.Statements, insideLoop, errors);
                    }
                    break;
                case WhileStatement whileStmt:
                    if (whileStmt.MaxIterations <= 0)
                    {
                        errors.Add($"Line {whileStmt.LineNumber}: WHILE MaxIterations must be positive.");
                    }
                    ValidateBlock(whileStmt.Body.Statements, insideLoop: true, errors);
                    break;
                case TryCatchStatement tryCatch:
                    ValidateBlock(tryCatch.TryBlock.Statements, insideLoop, errors);
                    ValidateBlock(tryCatch.CatchBlock.Statements, insideLoop, errors);
                    break;
            }
        }
    }
}
