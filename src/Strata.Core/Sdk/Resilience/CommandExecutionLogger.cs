using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Strata.Core.Sdk.Resilience;

public enum CommandLogLevel
{
    Debug = 0,
    Information = 1,
    Warning = 2,
    Error = 3
}

public sealed class CommandLoggerOptions
{
    public int MaxRetainedEntries { get; init; } = 500;

    public bool RedactParameterValues { get; init; } = true;

    public int MaxSqlLength { get; init; } = 2048;

    public CommandLogLevel MinimumLevel { get; init; } = CommandLogLevel.Debug;

    public IReadOnlyCollection<string> SensitiveParameterNames { get; init; } =
    [
        "password",
        "pwd",
        "token",
        "secret",
        "apikey",
        "api_key",
        "ssn",
        "credit_card"
    ];

    public void Validate()
    {
        if (MaxRetainedEntries <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxRetainedEntries), "MaxRetainedEntries must be positive.");
        }

        if (MaxSqlLength < 16)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxSqlLength), "MaxSqlLength must be at least 16.");
        }
    }
}

public sealed record CommandExecutionEntry(
    Guid ExecutionId,
    string NormalizedSql,
    IReadOnlyDictionary<string, string> Parameters,
    TimeSpan Duration,
    int RowsAffected,
    bool Succeeded,
    string? ErrorType,
    string? ErrorMessage,
    CommandLogLevel Level,
    DateTimeOffset TimestampUtc,
    IReadOnlyDictionary<string, string> Tags);

public sealed record CommandLogSummary(
    int TotalCommands,
    int SucceededCommands,
    int FailedCommands,
    TimeSpan AverageDuration,
    TimeSpan MaxDuration,
    TimeSpan P95Duration,
    long TotalRowsAffected);

public sealed class CommandExecutionLogger
{
    private const string RedactedPlaceholder = "***REDACTED***";

    private readonly object _gate = new();
    private readonly CommandLoggerOptions _options;
    private readonly Action<CommandExecutionEntry>? _sink;
    private readonly Func<DateTimeOffset> _clock;
    private readonly HashSet<string> _sensitiveNames;
    private readonly Queue<CommandExecutionEntry> _entries = new();

    public CommandExecutionLogger(
        CommandLoggerOptions? options = null,
        Action<CommandExecutionEntry>? sink = null,
        Func<DateTimeOffset>? clock = null)
    {
        _options = options ?? new CommandLoggerOptions();
        _options.Validate();
        _sink = sink;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _sensitiveNames = new HashSet<string>(_options.SensitiveParameterNames, StringComparer.OrdinalIgnoreCase);
    }

    public int EntryCount
    {
        get
        {
            lock (_gate)
            {
                return _entries.Count;
            }
        }
    }

    public CommandExecutionEntry LogSuccess(
        string commandText,
        TimeSpan duration,
        int rowsAffected = 0,
        IReadOnlyDictionary<string, object?>? parameters = null,
        IReadOnlyDictionary<string, string>? tags = null,
        CommandLogLevel level = CommandLogLevel.Information)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(commandText);
        if (duration < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(duration), "Duration cannot be negative.");
        }

        var entry = new CommandExecutionEntry(
            Guid.NewGuid(),
            NormalizeSql(commandText, _options.MaxSqlLength),
            SanitizeParameters(parameters),
            duration,
            rowsAffected,
            true,
            null,
            null,
            level,
            _clock(),
            CopyTags(tags));

        RecordEntry(entry);
        return entry;
    }

    public CommandExecutionEntry LogFailure(
        string commandText,
        TimeSpan duration,
        Exception exception,
        IReadOnlyDictionary<string, object?>? parameters = null,
        IReadOnlyDictionary<string, string>? tags = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(commandText);
        ArgumentNullException.ThrowIfNull(exception);
        if (duration < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(duration), "Duration cannot be negative.");
        }

        var entry = new CommandExecutionEntry(
            Guid.NewGuid(),
            NormalizeSql(commandText, _options.MaxSqlLength),
            SanitizeParameters(parameters),
            duration,
            0,
            false,
            exception.GetType().Name,
            exception.Message,
            CommandLogLevel.Error,
            _clock(),
            CopyTags(tags));

        RecordEntry(entry);
        return entry;
    }

    public T ExecuteLogged<T>(
        string commandText,
        Func<T> operation,
        IReadOnlyDictionary<string, object?>? parameters = null,
        Func<T, int>? rowsSelector = null,
        IReadOnlyDictionary<string, string>? tags = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(commandText);
        ArgumentNullException.ThrowIfNull(operation);
        var stopwatch = Stopwatch.StartNew();

        try
        {
            T result = operation();
            stopwatch.Stop();
            int rows = rowsSelector is not null ? rowsSelector(result) : 0;
            LogSuccess(commandText, stopwatch.Elapsed, rows, parameters, tags);
            return result;
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            LogFailure(commandText, stopwatch.Elapsed, ex, parameters, tags);
            throw;
        }
    }

    public async Task<T> ExecuteLoggedAsync<T>(
        string commandText,
        Func<CancellationToken, Task<T>> operation,
        IReadOnlyDictionary<string, object?>? parameters = null,
        Func<T, int>? rowsSelector = null,
        IReadOnlyDictionary<string, string>? tags = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(commandText);
        ArgumentNullException.ThrowIfNull(operation);
        var stopwatch = Stopwatch.StartNew();

        try
        {
            T result = await operation(cancellationToken).ConfigureAwait(false);
            stopwatch.Stop();
            int rows = rowsSelector is not null ? rowsSelector(result) : 0;
            LogSuccess(commandText, stopwatch.Elapsed, rows, parameters, tags);
            return result;
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            LogFailure(commandText, stopwatch.Elapsed, ex, parameters, tags);
            throw;
        }
    }

    public IReadOnlyList<CommandExecutionEntry> GetEntries(
        CommandLogLevel? minLevel = null,
        bool? succeededOnly = null)
    {
        lock (_gate)
        {
            IEnumerable<CommandExecutionEntry> query = _entries;
            if (minLevel.HasValue)
            {
                query = query.Where(e => e.Level >= minLevel.Value);
            }

            if (succeededOnly.HasValue)
            {
                query = query.Where(e => e.Succeeded == succeededOnly.Value);
            }

            return query.ToList();
        }
    }

    public CommandLogSummary GetSummary()
    {
        List<CommandExecutionEntry> snapshot;
        lock (_gate)
        {
            snapshot = _entries.ToList();
        }

        if (snapshot.Count == 0)
        {
            return new CommandLogSummary(0, 0, 0, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, 0);
        }

        int succeeded = snapshot.Count(static e => e.Succeeded);
        int failed = snapshot.Count - succeeded;
        long totalRows = snapshot.Sum(static e => (long)e.RowsAffected);
        double[] sortedMs = snapshot.Select(static e => e.Duration.TotalMilliseconds).OrderBy(static ms => ms).ToArray();
        double avgMs = sortedMs.Average();
        double maxMs = sortedMs[^1];
        int p95Index = (int)Math.Ceiling(0.95 * sortedMs.Length) - 1;
        double p95Ms = sortedMs[Math.Clamp(p95Index, 0, sortedMs.Length - 1)];

        return new CommandLogSummary(
            snapshot.Count,
            succeeded,
            failed,
            TimeSpan.FromMilliseconds(avgMs),
            TimeSpan.FromMilliseconds(maxMs),
            TimeSpan.FromMilliseconds(p95Ms),
            totalRows);
    }

    public void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
        }
    }

    public static string NormalizeSql(string sql, int maxLength)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sql);
        var builder = new StringBuilder(Math.Min(sql.Length, maxLength));
        bool inWhitespace = false;

        foreach (char ch in sql.Trim())
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!inWhitespace)
                {
                    builder.Append(' ');
                    inWhitespace = true;
                }
            }
            else
            {
                builder.Append(ch);
                inWhitespace = false;
            }
        }

        string collapsed = builder.ToString();
        if (collapsed.Length <= maxLength)
        {
            return collapsed;
        }

        return string.Concat(collapsed.AsSpan(0, maxLength - 3), "...");
    }

    private IReadOnlyDictionary<string, string> SanitizeParameters(IReadOnlyDictionary<string, object?>? parameters)
    {
        if (parameters is null || parameters.Count == 0)
        {
            return new Dictionary<string, string>();
        }

        var result = new Dictionary<string, string>(parameters.Count, StringComparer.OrdinalIgnoreCase);
        foreach ((string key, object? value) in parameters)
        {
            string normalizedKey = key.TrimStart('@', ':', '$');
            if (_sensitiveNames.Contains(normalizedKey))
            {
                result[key] = RedactedPlaceholder;
            }
            else if (value is null)
            {
                result[key] = "NULL";
            }
            else if (_options.RedactParameterValues)
            {
                result[key] = $"<{value.GetType().Name}:len={value.ToString()?.Length ?? 0}>";
            }
            else
            {
                result[key] = value.ToString() ?? string.Empty;
            }
        }

        return result;
    }

    private static IReadOnlyDictionary<string, string> CopyTags(IReadOnlyDictionary<string, string>? tags)
    {
        if (tags is null || tags.Count == 0)
        {
            return new Dictionary<string, string>();
        }

        return new Dictionary<string, string>(tags, StringComparer.OrdinalIgnoreCase);
    }

    private void RecordEntry(CommandExecutionEntry entry)
    {
        if (entry.Level < _options.MinimumLevel)
        {
            return;
        }

        lock (_gate)
        {
            _entries.Enqueue(entry);
            while (_entries.Count > _options.MaxRetainedEntries)
            {
                _entries.Dequeue();
            }
        }

        _sink?.Invoke(entry);
    }
}
