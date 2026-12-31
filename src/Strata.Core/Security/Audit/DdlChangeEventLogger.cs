using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Strata.Core.Security.Audit;

public enum DdlOperation
{
    Unknown,
    Create,
    Alter,
    Drop,
    Truncate,
    Rename,
    Grant,
    Revoke
}

public enum DdlSeverity
{
    Info,
    Warning,
    Critical
}

public sealed record DdlChangeEvent(
    long EventId,
    DateTimeOffset TimestampUtc,
    string Actor,
    string DatabaseName,
    string SchemaName,
    string ObjectType,
    string ObjectName,
    DdlOperation Operation,
    DdlSeverity Severity,
    string Statement,
    string? PreviousDefinition,
    string? NewDefinition,
    string? CorrelationId);

public sealed record DdlChangeFilter(
    string? Actor = null,
    string? ObjectName = null,
    DdlOperation? Operation = null,
    DdlSeverity? MinimumSeverity = null,
    DateTimeOffset? FromUtc = null,
    DateTimeOffset? ToUtc = null);

public sealed class DdlChangeEventLogger
{
    private static readonly HashSet<string> KnownObjectTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "TABLE", "VIEW", "INDEX", "SCHEMA", "DATABASE", "FUNCTION",
        "PROCEDURE", "TRIGGER", "SEQUENCE", "TYPE", "ROLE", "USER"
    };

    private static readonly HashSet<string> NoiseTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "OR", "REPLACE", "TEMP", "TEMPORARY", "UNIQUE", "MATERIALIZED",
        "IF", "NOT", "EXISTS", "CONCURRENTLY", "ONLY", "TABLE"
    };

    private readonly object _sync = new();
    private readonly List<DdlChangeEvent> _events = new();
    private long _nextEventId = 1;

    public int Count
    {
        get
        {
            lock (_sync)
            {
                return _events.Count;
            }
        }
    }

    public DdlChangeEvent Record(
        string actor,
        string databaseName,
        string schemaName,
        string statement,
        string? previousDefinition = null,
        string? newDefinition = null,
        string? correlationId = null,
        DateTimeOffset? timestampUtc = null)
    {
        ValidateRequired(actor, nameof(actor));
        ValidateRequired(databaseName, nameof(databaseName));
        ValidateRequired(schemaName, nameof(schemaName));
        ValidateRequired(statement, nameof(statement));

        (DdlOperation operation, string objectType, string objectName) = ParseStatement(statement);
        DdlSeverity severity = ClassifySeverity(operation, statement);
        var normalizedTimestamp = (timestampUtc ?? DateTimeOffset.UtcNow).ToUniversalTime();

        lock (_sync)
        {
            var changeEvent = new DdlChangeEvent(
                _nextEventId++,
                normalizedTimestamp,
                actor,
                databaseName,
                schemaName,
                objectType,
                objectName,
                operation,
                severity,
                statement.Trim(),
                previousDefinition,
                newDefinition,
                correlationId);

            _events.Add(changeEvent);
            return changeEvent;
        }
    }

    public IReadOnlyList<DdlChangeEvent> GetAll()
    {
        lock (_sync)
        {
            return _events.ToArray();
        }
    }

    public IReadOnlyList<DdlChangeEvent> Query(DdlChangeFilter filter)
    {
        ArgumentNullException.ThrowIfNull(filter);

        lock (_sync)
        {
            IEnumerable<DdlChangeEvent> query = _events;

            if (!string.IsNullOrWhiteSpace(filter.Actor))
            {
                query = query.Where(e => string.Equals(e.Actor, filter.Actor, StringComparison.OrdinalIgnoreCase));
            }

            if (!string.IsNullOrWhiteSpace(filter.ObjectName))
            {
                query = query.Where(e => string.Equals(e.ObjectName, filter.ObjectName, StringComparison.OrdinalIgnoreCase));
            }

            if (filter.Operation.HasValue)
            {
                query = query.Where(e => e.Operation == filter.Operation.Value);
            }

            if (filter.MinimumSeverity.HasValue)
            {
                query = query.Where(e => e.Severity >= filter.MinimumSeverity.Value);
            }

            if (filter.FromUtc.HasValue)
            {
                DateTimeOffset from = filter.FromUtc.Value.ToUniversalTime();
                query = query.Where(e => e.TimestampUtc >= from);
            }

            if (filter.ToUtc.HasValue)
            {
                DateTimeOffset to = filter.ToUtc.Value.ToUniversalTime();
                query = query.Where(e => e.TimestampUtc <= to);
            }

            return query.ToArray();
        }
    }

    public IReadOnlyDictionary<DdlOperation, int> GetOperationCounts()
    {
        lock (_sync)
        {
            return _events
                .GroupBy(e => e.Operation)
                .ToDictionary(g => g.Key, g => g.Count());
        }
    }

    public IReadOnlyList<DdlChangeEvent> GetCriticalChanges(DateTimeOffset? sinceUtc = null)
    {
        return Query(new DdlChangeFilter(
            MinimumSeverity: DdlSeverity.Critical,
            FromUtc: sinceUtc));
    }

    public DdlChangeEvent? GetLatestForObject(string schemaName, string objectName)
    {
        ValidateRequired(schemaName, nameof(schemaName));
        ValidateRequired(objectName, nameof(objectName));

        lock (_sync)
        {
            for (int i = _events.Count - 1; i >= 0; i--)
            {
                DdlChangeEvent ev = _events[i];
                if (string.Equals(ev.SchemaName, schemaName, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(ev.ObjectName, objectName, StringComparison.OrdinalIgnoreCase))
                {
                    return ev;
                }
            }

            return null;
        }
    }

    public static (DdlOperation Operation, string ObjectType, string ObjectName) ParseStatement(string statement)
    {
        if (string.IsNullOrWhiteSpace(statement))
        {
            return (DdlOperation.Unknown, "UNKNOWN", "UNKNOWN");
        }

        List<string> tokens = Tokenize(statement);
        if (tokens.Count == 0)
        {
            return (DdlOperation.Unknown, "UNKNOWN", "UNKNOWN");
        }

        DdlOperation operation = tokens[0].ToUpperInvariant() switch
        {
            "CREATE" => DdlOperation.Create,
            "ALTER" => DdlOperation.Alter,
            "DROP" => DdlOperation.Drop,
            "TRUNCATE" => DdlOperation.Truncate,
            "RENAME" => DdlOperation.Rename,
            "GRANT" => DdlOperation.Grant,
            "REVOKE" => DdlOperation.Revoke,
            _ => DdlOperation.Unknown
        };

        if (operation is DdlOperation.Grant or DdlOperation.Revoke)
        {
            int onIndex = tokens.FindIndex(t => string.Equals(t, "ON", StringComparison.OrdinalIgnoreCase));
            if (onIndex >= 0 && onIndex + 1 < tokens.Count)
            {
                string target = NormalizeObjectName(tokens[onIndex + 1]);
                return (operation, "PRIVILEGE", target);
            }

            return (operation, "PRIVILEGE", "UNKNOWN");
        }

        string objectType = "UNKNOWN";
        string objectName = "UNKNOWN";
        int index = 1;

        while (index < tokens.Count)
        {
            string token = tokens[index];
            if (KnownObjectTypes.Contains(token) && objectType == "UNKNOWN")
            {
                objectType = token.ToUpperInvariant();
                index++;
                continue;
            }

            if (NoiseTokens.Contains(token))
            {
                index++;
                continue;
            }

            objectName = NormalizeObjectName(token);
            break;
        }

        if (operation == DdlOperation.Truncate && objectType == "UNKNOWN")
        {
            objectType = "TABLE";
        }

        return (operation, objectType, objectName);
    }

    public static DdlSeverity ClassifySeverity(DdlOperation operation, string statement)
    {
        if (operation is DdlOperation.Drop or DdlOperation.Truncate)
        {
            return DdlSeverity.Critical;
        }

        if (operation == DdlOperation.Alter && !string.IsNullOrWhiteSpace(statement))
        {
            List<string> tokens = Tokenize(statement);
            if (tokens.Any(t => string.Equals(t, "DROP", StringComparison.OrdinalIgnoreCase)
                || string.Equals(t, "CASCADE", StringComparison.OrdinalIgnoreCase)))
            {
                return DdlSeverity.Critical;
            }

            return DdlSeverity.Warning;
        }

        return operation switch
        {
            DdlOperation.Rename or DdlOperation.Revoke => DdlSeverity.Warning,
            _ => DdlSeverity.Info
        };
    }

    private static string NormalizeObjectName(string raw)
    {
        string trimmed = raw.Trim().TrimEnd(';');
        int dotIndex = trimmed.LastIndexOf('.');
        string candidate = dotIndex >= 0 ? trimmed[(dotIndex + 1)..] : trimmed;
        return StripQuotes(candidate);
    }

    private static string StripQuotes(string identifier)
    {
        string value = identifier.Trim();
        if (value.Length >= 2)
        {
            if ((value[0] == '"' && value[^1] == '"')
                || (value[0] == '`' && value[^1] == '`')
                || (value[0] == '[' && value[^1] == ']'))
            {
                return value[1..^1];
            }
        }

        return value;
    }

    private static List<string> Tokenize(string sql)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        char activeQuote = '\0';

        for (int i = 0; i < sql.Length; i++)
        {
            char c = sql[i];
            if (activeQuote != '\0')
            {
                current.Append(c);
                bool isClosing = activeQuote == '[' ? c == ']' : c == activeQuote;
                if (isClosing)
                {
                    activeQuote = '\0';
                }

                continue;
            }

            if (c is '"' or '`' or '[')
            {
                activeQuote = c;
                current.Append(c);
                continue;
            }

            if (char.IsWhiteSpace(c) || c is '(' or ')' or ',' or ';')
            {
                if (current.Length > 0)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                }

                continue;
            }

            current.Append(c);
        }

        if (current.Length > 0)
        {
            tokens.Add(current.ToString());
        }

        return tokens;
    }

    private static void ValidateRequired(string value, string paramName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException($"{paramName} cannot be null, empty, or whitespace.", paramName);
        }
    }
}
