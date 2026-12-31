using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Programmability.Procedures;

public enum ExecutionStatus
{
    Completed,
    Returned,
    Broken,
    Continued,
    Faulted
}

public sealed record ExecutionResult(
    ExecutionStatus Status,
    object? ReturnValue,
    IReadOnlyDictionary<string, object?> Variables,
    int ExecutedSteps,
    SqlProceduralException? Error = null);

public sealed record ProcedureInvocationResult(
    ExecutionResult Execution,
    IReadOnlyDictionary<string, object?> OutputParameters);

public sealed class ControlFlowInterpreter
{
    private readonly ExceptionRaiseHandler _exceptionHandler;
    private readonly int _maxSteps;

    public ControlFlowInterpreter(
        ExceptionRaiseHandler? exceptionHandler = null,
        int maxSteps = 500_000)
    {
        if (maxSteps <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxSteps), "Max steps must be positive.");
        }

        _exceptionHandler = exceptionHandler ?? new ExceptionRaiseHandler();
        _maxSteps = maxSteps;
    }

    public ExceptionRaiseHandler ExceptionHandler => _exceptionHandler;

    public ExecutionResult Execute(
        ProceduralAstBlock block,
        IReadOnlyDictionary<string, object?>? initialVariables = null,
        string? procedureName = null)
    {
        ArgumentNullException.ThrowIfNull(block);
        block.EnsureValid();

        var rootScope = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        if (initialVariables is not null)
        {
            foreach ((string key, object? value) in initialVariables)
            {
                rootScope[key] = value;
            }
        }

        var context = new ExecutionContext(rootScope, procedureName, _maxSteps);
        try
        {
            ExecutionStatus status = ExecuteBlock(block.Statements, context, pushScope: false);
            return new ExecutionResult(
                status == ExecutionStatus.Returned ? ExecutionStatus.Returned : ExecutionStatus.Completed,
                context.ReturnValue,
                new Dictionary<string, object?>(rootScope, StringComparer.OrdinalIgnoreCase),
                context.ExecutedSteps);
        }
        catch (SqlProceduralException ex)
        {
            return new ExecutionResult(
                ExecutionStatus.Faulted,
                ReturnValue: null,
                new Dictionary<string, object?>(rootScope, StringComparer.OrdinalIgnoreCase),
                context.ExecutedSteps,
                Error: ex);
        }
    }

    public ProcedureInvocationResult InvokeWithSignature(
        ProcedureSignatureCatalog catalog,
        string procedureName,
        ProceduralAstBlock body,
        IReadOnlyDictionary<string, object?>? namedArguments = null,
        IReadOnlyList<object?>? positionalArguments = null,
        string defaultSchema = "dbo")
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(body);

        ProcedureSignature signature = catalog.GetRequired(procedureName, defaultSchema);
        Dictionary<string, object?> bound = catalog.BindArguments(signature, namedArguments, positionalArguments);
        ExecutionResult execution = Execute(body, bound, signature.FullName);

        var outputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (ProcedureParameter param in signature.Parameters)
        {
            if (param.Direction is ParameterDirectionMode.Out or ParameterDirectionMode.InOut)
            {
                outputs[param.Name] = execution.Variables.TryGetValue(param.Name, out object? val)
                    ? val
                    : null;
            }
        }

        return new ProcedureInvocationResult(execution, outputs);
    }

    private ExecutionStatus ExecuteBlock(
        IReadOnlyList<ProceduralStatement> statements,
        ExecutionContext context,
        bool pushScope)
    {
        if (pushScope)
        {
            context.PushScope();
        }

        try
        {
            foreach (ProceduralStatement statement in statements)
            {
                context.IncrementStep();
                ExecutionStatus status = ExecuteStatement(statement, context);
                if (status != ExecutionStatus.Completed)
                {
                    return status;
                }
            }

            return ExecutionStatus.Completed;
        }
        finally
        {
            if (pushScope)
            {
                context.PopScope();
            }
        }
    }

    private ExecutionStatus ExecuteStatement(
        ProceduralStatement statement,
        ExecutionContext context)
    {
        switch (statement)
        {
            case BlockStatement nested:
                return ExecuteBlock(nested.Statements, context, pushScope: true);

            case DeclareStatement declare:
                context.Declare(declare.VariableName, declare.InitialValue);
                return ExecutionStatus.Completed;

            case AssignStatement assign:
                object? assignedValue = assign.Expression(context.CreateSnapshot());
                context.Assign(assign.VariableName, assignedValue);
                return ExecutionStatus.Completed;

            case IfStatement ifStmt:
                bool conditionMet = ifStmt.Condition(context.CreateSnapshot());
                if (conditionMet)
                {
                    return ExecuteBlock(ifStmt.ThenBlock.Statements, context, pushScope: true);
                }

                return ifStmt.ElseBlock is not null
                    ? ExecuteBlock(ifStmt.ElseBlock.Statements, context, pushScope: true)
                    : ExecutionStatus.Completed;

            case WhileStatement whileStmt:
                return ExecuteWhile(whileStmt, context);

            case BreakStatement:
                return ExecutionStatus.Broken;

            case ContinueStatement:
                return ExecutionStatus.Continued;

            case ReturnStatement returnStmt:
                context.ReturnValue = returnStmt.Expression is not null
                    ? returnStmt.Expression(context.CreateSnapshot())
                    : null;
                return ExecutionStatus.Returned;

            case RaiseStatement raiseStmt:
                _exceptionHandler.Raise(
                    raiseStmt.ErrorCode,
                    raiseStmt.ErrorMessage,
                    raiseStmt.SqlState,
                    raiseStmt.Severity,
                    raiseStmt.LineNumber,
                    context.ProcedureName);
                return ExecutionStatus.Completed;

            case TryCatchStatement tryCatch:
                return ExecuteTryCatch(tryCatch, context);

            default:
                throw new NotSupportedException($"Unsupported statement type: {statement.GetType().Name}.");
        }
    }

    private ExecutionStatus ExecuteWhile(WhileStatement whileStmt, ExecutionContext context)
    {
        int iterations = 0;
        while (whileStmt.Condition(context.CreateSnapshot()))
        {
            if (++iterations > whileStmt.MaxIterations)
            {
                throw new InvalidOperationException(
                    $"WHILE loop exceeded maximum iteration limit of {whileStmt.MaxIterations}.");
            }

            ExecutionStatus bodyStatus = ExecuteBlock(whileStmt.Body.Statements, context, pushScope: true);
            if (bodyStatus == ExecutionStatus.Broken)
            {
                return ExecutionStatus.Completed;
            }

            if (bodyStatus == ExecutionStatus.Returned)
            {
                return ExecutionStatus.Returned;
            }
        }

        return ExecutionStatus.Completed;
    }

    private ExecutionStatus ExecuteTryCatch(TryCatchStatement tryCatch, ExecutionContext context)
    {
        try
        {
            return ExecuteBlock(tryCatch.TryBlock.Statements, context, pushScope: true);
        }
        catch (SqlProceduralException ex)
        {
            _exceptionHandler.EnterCatchScope(context.ProcedureName, tryCatch.ErrorVariableName);
            try
            {
                context.PushScope();
                try
                {
                    _exceptionHandler.HandleException(ex, context.CurrentScope);
                    return ExecuteBlock(tryCatch.CatchBlock.Statements, context, pushScope: false);
                }
                finally
                {
                    context.PopScope();
                }
            }
            finally
            {
                _exceptionHandler.ExitCatchScope();
            }
        }
    }

    private sealed class ExecutionContext
    {
        private readonly Stack<Dictionary<string, object?>> _scopes = new();
        private readonly int _maxSteps;

        public ExecutionContext(
            Dictionary<string, object?> rootScope,
            string? procedureName,
            int maxSteps)
        {
            _scopes.Push(rootScope);
            ProcedureName = procedureName;
            _maxSteps = maxSteps;
        }

        public string? ProcedureName { get; }

        public int ExecutedSteps { get; private set; }

        public object? ReturnValue { get; set; }

        public Dictionary<string, object?> CurrentScope => _scopes.Peek();

        public void PushScope()
        {
            _scopes.Push(new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase));
        }

        public void PopScope()
        {
            if (_scopes.Count > 1)
            {
                _scopes.Pop();
            }
        }

        public void IncrementStep()
        {
            if (++ExecutedSteps > _maxSteps)
            {
                throw new InvalidOperationException(
                    $"Procedure execution exceeded maximum step budget of {_maxSteps}.");
            }
        }

        public void Declare(string name, object? value)
        {
            _scopes.Peek()[name] = value;
        }

        public void Assign(string name, object? value)
        {
            foreach (Dictionary<string, object?> scope in _scopes)
            {
                if (scope.ContainsKey(name))
                {
                    scope[name] = value;
                    return;
                }
            }

            throw new KeyNotFoundException($"Variable '{name}' has not been declared in scope.");
        }

        public IReadOnlyDictionary<string, object?> CreateSnapshot()
        {
            var snapshot = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            foreach (Dictionary<string, object?> scope in _scopes.Reverse())
            {
                foreach ((string key, object? value) in scope)
                {
                    snapshot[key] = value;
                }
            }

            return snapshot;
        }
    }
}
