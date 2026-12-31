using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Programmability.Procedures;

public sealed class SqlProceduralException : Exception
{
    public SqlProceduralException(
        int errorCode,
        string message,
        string sqlState = "45000",
        int severity = 16,
        int lineNumber = 0,
        string? procedureName = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        ErrorCode = errorCode;
        SqlState = sqlState;
        Severity = severity;
        LineNumber = lineNumber;
        ProcedureName = procedureName;
    }

    public int ErrorCode { get; }

    public string SqlState { get; }

    public int Severity { get; }

    public int LineNumber { get; }

    public string? ProcedureName { get; }

    public bool IsRecoverable => Severity < 20;
}

public sealed record RaiseRecord(
    int ErrorCode,
    string Message,
    string SqlState,
    int Severity,
    int LineNumber,
    string? ProcedureName,
    bool Handled,
    DateTimeOffset TimestampUtc);

public sealed class ExceptionRaiseHandler
{
    private readonly List<RaiseRecord> _history = new();
    private readonly Stack<CatchScope> _catchScopes = new();
    private readonly int _maxHistory;

    public ExceptionRaiseHandler(int maxHistory = 256)
    {
        if (maxHistory <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxHistory), "History limit must be positive.");
        }

        _maxHistory = maxHistory;
    }

    public bool IsInCatchScope => _catchScopes.Count > 0;

    public RaiseRecord? LastError => _history.Count > 0 ? _history[^1] : null;

    public int HistoryCount => _history.Count;

    public void Raise(
        int errorCode,
        string message,
        string sqlState = "45000",
        int severity = 16,
        int lineNumber = 0,
        string? procedureName = null)
    {
        ValidateRaiseArguments(errorCode, message, sqlState, severity);

        var record = new RaiseRecord(
            errorCode,
            message,
            sqlState.ToUpperInvariant(),
            severity,
            lineNumber,
            procedureName,
            Handled: severity <= 10,
            DateTimeOffset.UtcNow);
        AppendRecord(record);

        if (severity <= 10)
        {
            return;
        }

        throw new SqlProceduralException(
            errorCode,
            message,
            record.SqlState,
            severity,
            lineNumber,
            procedureName);
    }

    public void Rethrow(SqlProceduralException? exception = null)
    {
        if (exception is null)
        {
            if (_catchScopes.Count == 0 || _catchScopes.Peek().ActiveException is null)
            {
                throw new InvalidOperationException("RETHROW cannot be executed outside an active CATCH scope.");
            }

            exception = _catchScopes.Peek().ActiveException!;
        }

        var record = new RaiseRecord(
            exception.ErrorCode,
            exception.Message,
            exception.SqlState,
            exception.Severity,
            exception.LineNumber,
            exception.ProcedureName,
            Handled: false,
            DateTimeOffset.UtcNow);
        AppendRecord(record);

        throw exception;
    }

    public void EnterCatchScope(string? procedureName, string? errorVariableName = null)
    {
        _catchScopes.Push(new CatchScope(procedureName, errorVariableName));
    }

    public void ExitCatchScope()
    {
        if (_catchScopes.Count == 0)
        {
            throw new InvalidOperationException("No active CATCH scope to exit.");
        }

        _catchScopes.Pop();
    }

    public void HandleException(
        SqlProceduralException exception,
        IDictionary<string, object?> targetScope)
    {
        ArgumentNullException.ThrowIfNull(exception);
        ArgumentNullException.ThrowIfNull(targetScope);

        if (_catchScopes.Count > 0)
        {
            CatchScope active = _catchScopes.Peek();
            active.ActiveException = exception;
            if (!string.IsNullOrWhiteSpace(active.ErrorVariableName))
            {
                targetScope[active.ErrorVariableName] = exception.Message;
            }
        }

        targetScope["ERROR_NUMBER"] = exception.ErrorCode;
        targetScope["ERROR_MESSAGE"] = exception.Message;
        targetScope["ERROR_STATE"] = exception.SqlState;
        targetScope["ERROR_SEVERITY"] = exception.Severity;
        targetScope["ERROR_LINE"] = exception.LineNumber;
        targetScope["ERROR_PROCEDURE"] = exception.ProcedureName;

        MarkLastMatchingHandled(exception);
    }

    public IReadOnlyList<RaiseRecord> GetHistory()
    {
        return _history.ToList();
    }

    public IReadOnlyList<RaiseRecord> GetUnhandledErrors()
    {
        return _history.Where(static r => !r.Handled && r.Severity > 10).ToList();
    }

    public void ClearHistory()
    {
        _history.Clear();
    }

    private void AppendRecord(RaiseRecord record)
    {
        if (_history.Count >= _maxHistory)
        {
            _history.RemoveAt(0);
        }

        _history.Add(record);
    }

    private void MarkLastMatchingHandled(SqlProceduralException exception)
    {
        for (int i = _history.Count - 1; i >= 0; i--)
        {
            RaiseRecord candidate = _history[i];
            if (!candidate.Handled
                && candidate.ErrorCode == exception.ErrorCode
                && string.Equals(candidate.SqlState, exception.SqlState, StringComparison.OrdinalIgnoreCase))
            {
                _history[i] = candidate with { Handled = true };
                break;
            }
        }
    }

    private static void ValidateRaiseArguments(
        int errorCode,
        string message,
        string sqlState,
        int severity)
    {
        if (errorCode <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(errorCode), "Error code must be positive.");
        }

        if (string.IsNullOrWhiteSpace(message))
        {
            throw new ArgumentException("Error message cannot be null or whitespace.", nameof(message));
        }

        if (string.IsNullOrWhiteSpace(sqlState) || sqlState.Length != 5 || !sqlState.All(char.IsAsciiLetterOrDigit))
        {
            throw new ArgumentException("SQLSTATE must be exactly 5 ASCII alphanumeric characters.", nameof(sqlState));
        }

        if (severity < 0 || severity > 25)
        {
            throw new ArgumentOutOfRangeException(nameof(severity), "Severity must be between 0 and 25.");
        }
    }

    private sealed class CatchScope
    {
        public CatchScope(string? procedureName, string? errorVariableName)
        {
            ProcedureName = procedureName;
            ErrorVariableName = errorVariableName;
        }

        public string? ProcedureName { get; }

        public string? ErrorVariableName { get; }

        public SqlProceduralException? ActiveException { get; set; }
    }
}
