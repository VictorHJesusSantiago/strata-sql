using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Strata.Core.Connectors.Fdw;

public enum ForeignWrapperType
{
    Csv,
    Json,
    Parquet,
    Postgres,
    HttpApi,
    Custom
}

public sealed record ForeignServerDefinition(
    string Name,
    ForeignWrapperType WrapperType,
    string Endpoint,
    IReadOnlyDictionary<string, string> Options,
    bool IsEnabled,
    DateTimeOffset RegisteredAtUtc);

public sealed record UserMappingEntry(
    string ServerName,
    string LocalRole,
    IReadOnlyDictionary<string, string> Credentials);

public sealed class ForeignServerCatalog
{
    private readonly Lock _sync = new();
    private readonly Dictionary<string, ForeignServerDefinition> _servers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string Server, string Role), UserMappingEntry> _userMappings = new();

    public ForeignServerDefinition RegisterServer(
        string name,
        ForeignWrapperType wrapperType,
        string endpoint,
        IReadOnlyDictionary<string, string>? options = null,
        bool isEnabled = true)
    {
        string normalizedName = NormalizeRequired(name, nameof(name));
        string normalizedEndpoint = NormalizeRequired(endpoint, nameof(endpoint));
        ValidateEndpoint(wrapperType, normalizedEndpoint);

        Dictionary<string, string> copiedOptions = CopyOptions(options);
        ForeignServerDefinition definition = new(
            normalizedName,
            wrapperType,
            normalizedEndpoint,
            copiedOptions,
            isEnabled,
            DateTimeOffset.UtcNow);

        lock (_sync)
        {
            if (!_servers.TryAdd(normalizedName, definition))
            {
                throw new InvalidOperationException($"Foreign server '{normalizedName}' is already registered.");
            }
        }

        return definition;
    }

    public bool TryGetServer(string name, out ForeignServerDefinition? server)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            server = null;
            return false;
        }

        lock (_sync)
        {
            return _servers.TryGetValue(name.Trim(), out server);
        }
    }

    public ForeignServerDefinition GetServer(string name)
    {
        if (TryGetServer(name, out ForeignServerDefinition? server) && server is not null)
        {
            return server;
        }

        throw new KeyNotFoundException($"Foreign server '{name}' was not found.");
    }

    public ForeignServerDefinition UpdateServerOptions(
        string name,
        IReadOnlyDictionary<string, string> updates,
        bool replaceAll = false)
    {
        ArgumentNullException.ThrowIfNull(updates);
        string normalizedName = NormalizeRequired(name, nameof(name));

        lock (_sync)
        {
            if (!_servers.TryGetValue(normalizedName, out ForeignServerDefinition? existing))
            {
                throw new KeyNotFoundException($"Foreign server '{normalizedName}' was not found.");
            }

            Dictionary<string, string> nextOptions = replaceAll
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(existing.Options, StringComparer.OrdinalIgnoreCase);

            foreach (KeyValuePair<string, string> pair in updates)
            {
                string key = NormalizeRequired(pair.Key, nameof(updates));
                nextOptions[key] = pair.Value ?? string.Empty;
            }

            ForeignServerDefinition updated = existing with { Options = nextOptions };
            _servers[normalizedName] = updated;
            return updated;
        }
    }

    public ForeignServerDefinition SetServerEnabled(string name, bool isEnabled)
    {
        string normalizedName = NormalizeRequired(name, nameof(name));

        lock (_sync)
        {
            if (!_servers.TryGetValue(normalizedName, out ForeignServerDefinition? existing))
            {
                throw new KeyNotFoundException($"Foreign server '{normalizedName}' was not found.");
            }

            ForeignServerDefinition updated = existing with { IsEnabled = isEnabled };
            _servers[normalizedName] = updated;
            return updated;
        }
    }

    public bool RemoveServer(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        string normalizedName = name.Trim();
        lock (_sync)
        {
            if (!_servers.Remove(normalizedName))
            {
                return false;
            }

            List<(string Server, string Role)> keysToRemove = _userMappings.Keys
                .Where(k => string.Equals(k.Server, normalizedName, StringComparison.OrdinalIgnoreCase))
                .ToList();

            foreach ((string Server, string Role) key in keysToRemove)
            {
                _userMappings.Remove(key);
            }

            return true;
        }
    }

    public IReadOnlyList<ForeignServerDefinition> ListServers(
        ForeignWrapperType? filterType = null,
        bool onlyEnabled = false)
    {
        lock (_sync)
        {
            IEnumerable<ForeignServerDefinition> query = _servers.Values;
            if (filterType.HasValue)
            {
                query = query.Where(s => s.WrapperType == filterType.Value);
            }

            if (onlyEnabled)
            {
                query = query.Where(s => s.IsEnabled);
            }

            return query.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }
    }

    public UserMappingEntry RegisterUserMapping(
        string serverName,
        string localRole,
        IReadOnlyDictionary<string, string> credentials)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        string normalizedServer = NormalizeRequired(serverName, nameof(serverName));
        string normalizedRole = NormalizeRequired(localRole, nameof(localRole));
        Dictionary<string, string> copied = CopyOptions(credentials);

        lock (_sync)
        {
            if (!_servers.ContainsKey(normalizedServer))
            {
                throw new KeyNotFoundException($"Foreign server '{normalizedServer}' was not found.");
            }

            (string, string) key = (normalizedServer.ToUpperInvariant(), normalizedRole.ToUpperInvariant());
            UserMappingEntry entry = new(normalizedServer, normalizedRole, copied);
            _userMappings[key] = entry;
            return entry;
        }
    }

    public bool TryGetUserMapping(string serverName, string localRole, out UserMappingEntry? mapping)
    {
        if (string.IsNullOrWhiteSpace(serverName) || string.IsNullOrWhiteSpace(localRole))
        {
            mapping = null;
            return false;
        }

        (string, string) key = (serverName.Trim().ToUpperInvariant(), localRole.Trim().ToUpperInvariant());
        lock (_sync)
        {
            return _userMappings.TryGetValue(key, out mapping);
        }
    }

    public IReadOnlyDictionary<string, string> GetEffectiveOptions(string serverName, string? localRole = null)
    {
        string normalizedServer = NormalizeRequired(serverName, nameof(serverName));

        lock (_sync)
        {
            if (!_servers.TryGetValue(normalizedServer, out ForeignServerDefinition? server))
            {
                throw new KeyNotFoundException($"Foreign server '{normalizedServer}' was not found.");
            }

            Dictionary<string, string> merged = new(server.Options, StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(localRole))
            {
                (string, string) key = (normalizedServer.ToUpperInvariant(), localRole.Trim().ToUpperInvariant());
                if (_userMappings.TryGetValue(key, out UserMappingEntry? mapping))
                {
                    foreach (KeyValuePair<string, string> pair in mapping.Credentials)
                    {
                        merged[pair.Key] = pair.Value;
                    }
                }
            }

            return merged;
        }
    }

    public static void ValidateEndpoint(ForeignWrapperType wrapperType, string endpoint)
    {
        string trimmed = NormalizeRequired(endpoint, nameof(endpoint));
        switch (wrapperType)
        {
            case ForeignWrapperType.HttpApi:
                if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? httpUri) ||
                    (httpUri.Scheme != Uri.UriSchemeHttp && httpUri.Scheme != Uri.UriSchemeHttps))
                {
                    throw new ArgumentException($"HTTP API endpoint '{trimmed}' must be an absolute http/https URI.", nameof(endpoint));
                }
                break;

            case ForeignWrapperType.Postgres:
                if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? pgUri) ||
                    (!string.Equals(pgUri.Scheme, "postgres", StringComparison.OrdinalIgnoreCase) &&
                     !string.Equals(pgUri.Scheme, "postgresql", StringComparison.OrdinalIgnoreCase)))
                {
                    throw new ArgumentException($"Postgres endpoint '{trimmed}' must use postgres:// or postgresql:// scheme.", nameof(endpoint));
                }
                break;

            case ForeignWrapperType.Csv:
            case ForeignWrapperType.Json:
            case ForeignWrapperType.Parquet:
                if (trimmed.Contains('\0'))
                {
                    throw new ArgumentException("File-based endpoint cannot contain null characters.", nameof(endpoint));
                }
                break;

            case ForeignWrapperType.Custom:
            default:
                break;
        }
    }

    private static Dictionary<string, string> CopyOptions(IReadOnlyDictionary<string, string>? source)
    {
        Dictionary<string, string> result = new(StringComparer.OrdinalIgnoreCase);
        if (source is null)
        {
            return result;
        }

        foreach (KeyValuePair<string, string> pair in source)
        {
            string key = NormalizeRequired(pair.Key, nameof(source));
            result[key] = pair.Value ?? string.Empty;
        }

        return result;
    }

    private static string NormalizeRequired(string value, string paramName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException($"'{paramName}' cannot be null or whitespace.", paramName);
        }

        return value.Trim();
    }
}
