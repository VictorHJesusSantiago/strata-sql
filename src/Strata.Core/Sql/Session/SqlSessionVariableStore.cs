using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Strata.Core.Sql.Session
{
    public enum SessionVariableType
    {
        String,
        Integer,
        Double,
        Boolean
    }

    public enum VariableScope
    {
        Session,
        TransactionLocal
    }

    public sealed record SessionVariableDefinition(
        string Name,
        SessionVariableType Type,
        string DefaultValue,
        bool ReadOnly,
        string Description,
        double? MinNumeric = null,
        double? MaxNumeric = null,
        IReadOnlyList<string>? AllowedValues = null);

    public sealed record SessionVariableEntry(
        string Name,
        string Value,
        VariableScope Scope,
        SessionVariableType Type,
        bool IsModified);

    public sealed class SqlSessionVariableStore
    {
        private readonly Dictionary<string, SessionVariableDefinition> _definitions = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _sessionValues = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _localValues = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<(string Name, Dictionary<string, string> Snapshot)> _savepoints = new();
        private bool _inTransaction;

        public SqlSessionVariableStore()
        {
            RegisterDefaults();
        }

        public bool InTransaction => _inTransaction;
        public int SavepointDepth => _savepoints.Count;

        public void RegisterDefinition(SessionVariableDefinition definition)
        {
            ArgumentNullException.ThrowIfNull(definition);
            if (string.IsNullOrWhiteSpace(definition.Name))
            {
                throw new ArgumentException("Variable name cannot be empty.", nameof(definition));
            }

            var key = definition.Name.Trim().ToLowerInvariant();
            var normalized = definition with { Name = key };
            ValidateValue(normalized, normalized.DefaultValue);
            _definitions[key] = normalized;
        }

        public void Set(string name, string value, VariableScope scope = VariableScope.Session)
        {
            var definition = GetDefinition(name);
            if (definition.ReadOnly)
            {
                throw new InvalidOperationException($"Session variable '{definition.Name}' is read-only.");
            }

            if (scope == VariableScope.TransactionLocal && !_inTransaction)
            {
                throw new InvalidOperationException("SET LOCAL requires an active transaction.");
            }

            var normalized = ValidateValue(definition, value);
            if (scope == VariableScope.TransactionLocal)
            {
                _localValues[definition.Name] = normalized;
            }
            else
            {
                _sessionValues[definition.Name] = normalized;
            }
        }

        public string Get(string name)
        {
            var definition = GetDefinition(name);
            if (_localValues.TryGetValue(definition.Name, out var localValue))
            {
                return localValue;
            }

            if (_sessionValues.TryGetValue(definition.Name, out var sessionValue))
            {
                return sessionValue;
            }

            return definition.DefaultValue;
        }

        public int GetInt(string name)
        {
            var definition = GetDefinition(name);
            if (definition.Type != SessionVariableType.Integer)
            {
                throw new InvalidOperationException($"Variable '{definition.Name}' is of type {definition.Type}, not Integer.");
            }

            return int.Parse(Get(definition.Name), CultureInfo.InvariantCulture);
        }

        public double GetDouble(string name)
        {
            var definition = GetDefinition(name);
            if (definition.Type != SessionVariableType.Double && definition.Type != SessionVariableType.Integer)
            {
                throw new InvalidOperationException($"Variable '{definition.Name}' is of type {definition.Type}, not numeric.");
            }

            return double.Parse(Get(definition.Name), CultureInfo.InvariantCulture);
        }

        public bool GetBool(string name)
        {
            var definition = GetDefinition(name);
            if (definition.Type != SessionVariableType.Boolean)
            {
                throw new InvalidOperationException($"Variable '{definition.Name}' is of type {definition.Type}, not Boolean.");
            }

            return ParseBoolean(Get(definition.Name));
        }

        public void Reset(string name)
        {
            var definition = GetDefinition(name);
            if (definition.ReadOnly)
            {
                throw new InvalidOperationException($"Session variable '{definition.Name}' is read-only.");
            }

            _localValues.Remove(definition.Name);
            _sessionValues.Remove(definition.Name);
        }

        public void ResetAll()
        {
            _localValues.Clear();
            _sessionValues.Clear();
        }

        public void BeginTransaction()
        {
            if (_inTransaction)
            {
                throw new InvalidOperationException("A transaction is already active.");
            }

            _inTransaction = true;
            _localValues.Clear();
            _savepoints.Clear();
        }

        public void CreateSavepoint(string name)
        {
            if (!_inTransaction)
            {
                throw new InvalidOperationException("Cannot create a savepoint outside a transaction.");
            }

            if (string.IsNullOrWhiteSpace(name))
            {
                throw new ArgumentException("Savepoint name cannot be empty.", nameof(name));
            }

            var snapshot = new Dictionary<string, string>(_localValues, StringComparer.OrdinalIgnoreCase);
            _savepoints.Add((name.Trim(), snapshot));
        }

        public void RollbackToSavepoint(string name)
        {
            if (!_inTransaction)
            {
                throw new InvalidOperationException("Cannot roll back to a savepoint outside a transaction.");
            }

            var index = _savepoints.FindLastIndex(sp => string.Equals(sp.Name, name?.Trim(), StringComparison.OrdinalIgnoreCase));
            if (index < 0)
            {
                throw new KeyNotFoundException($"Savepoint '{name}' does not exist.");
            }

            var target = _savepoints[index];
            _localValues.Clear();
            foreach (var pair in target.Snapshot)
            {
                _localValues[pair.Key] = pair.Value;
            }

            _savepoints.RemoveRange(index + 1, _savepoints.Count - index - 1);
        }

        public void CommitTransaction()
        {
            if (!_inTransaction)
            {
                throw new InvalidOperationException("No active transaction to commit.");
            }

            _localValues.Clear();
            _savepoints.Clear();
            _inTransaction = false;
        }

        public void RollbackTransaction()
        {
            if (!_inTransaction)
            {
                throw new InvalidOperationException("No active transaction to roll back.");
            }

            _localValues.Clear();
            _savepoints.Clear();
            _inTransaction = false;
        }

        public IReadOnlyList<SessionVariableEntry> ListAll()
        {
            return _definitions.Values
                .OrderBy(d => d.Name, StringComparer.Ordinal)
                .Select(d =>
                {
                    if (_localValues.TryGetValue(d.Name, out var localValue))
                    {
                        return new SessionVariableEntry(d.Name, localValue, VariableScope.TransactionLocal, d.Type, true);
                    }

                    if (_sessionValues.TryGetValue(d.Name, out var sessionValue))
                    {
                        return new SessionVariableEntry(d.Name, sessionValue, VariableScope.Session, d.Type, true);
                    }

                    return new SessionVariableEntry(d.Name, d.DefaultValue, VariableScope.Session, d.Type, false);
                })
                .ToArray();
        }

        public IReadOnlyDictionary<string, string> ExportModified()
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in ListAll())
            {
                if (entry.IsModified)
                {
                    result[entry.Name] = entry.Value;
                }
            }

            return result;
        }

        private SessionVariableDefinition GetDefinition(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new ArgumentException("Variable name cannot be empty.", nameof(name));
            }

            if (!_definitions.TryGetValue(name.Trim(), out var definition))
            {
                throw new KeyNotFoundException($"Unknown session variable '{name}'.");
            }

            return definition;
        }

        private static string ValidateValue(SessionVariableDefinition definition, string rawValue)
        {
            if (rawValue is null)
            {
                throw new ArgumentNullException(nameof(rawValue));
            }

            var value = rawValue.Trim();
            if (definition.AllowedValues is { Count: > 0 })
            {
                var match = definition.AllowedValues.FirstOrDefault(
                    allowed => string.Equals(allowed, value, StringComparison.OrdinalIgnoreCase));
                if (match is null)
                {
                    throw new ArgumentException(
                        $"Value '{value}' is not valid for '{definition.Name}'. Allowed: {string.Join(", ", definition.AllowedValues)}.");
                }

                value = match;
            }

            switch (definition.Type)
            {
                case SessionVariableType.Integer:
                    if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var intVal))
                    {
                        throw new FormatException($"Variable '{definition.Name}' expects an integer, got '{value}'.");
                    }

                    CheckBounds(definition, intVal);
                    return intVal.ToString(CultureInfo.InvariantCulture);

                case SessionVariableType.Double:
                    if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var dblVal))
                    {
                        throw new FormatException($"Variable '{definition.Name}' expects a number, got '{value}'.");
                    }

                    CheckBounds(definition, dblVal);
                    return dblVal.ToString(CultureInfo.InvariantCulture);

                case SessionVariableType.Boolean:
                    return ParseBoolean(value) ? "true" : "false";

                default:
                    return value;
            }
        }

        private static void CheckBounds(SessionVariableDefinition definition, double numericValue)
        {
            if (definition.MinNumeric.HasValue && numericValue < definition.MinNumeric.Value)
            {
                throw new ArgumentOutOfRangeException(
                    definition.Name,
                    $"Value {numericValue} for '{definition.Name}' is below minimum {definition.MinNumeric.Value}.");
            }

            if (definition.MaxNumeric.HasValue && numericValue > definition.MaxNumeric.Value)
            {
                throw new ArgumentOutOfRangeException(
                    definition.Name,
                    $"Value {numericValue} for '{definition.Name}' exceeds maximum {definition.MaxNumeric.Value}.");
            }
        }

        private static bool ParseBoolean(string value)
        {
            return value.ToLowerInvariant() switch
            {
                "true" or "on" or "1" or "yes" => true,
                "false" or "off" or "0" or "no" => false,
                _ => throw new FormatException($"Invalid boolean literal '{value}'.")
            };
        }

        private void RegisterDefaults()
        {
            RegisterDefinition(new SessionVariableDefinition(
                "search_path", SessionVariableType.String, "public", false, "Active schema resolution path."));
            RegisterDefinition(new SessionVariableDefinition(
                "statement_timeout_ms", SessionVariableType.Integer, "30000", false, "Maximum statement duration in milliseconds.", 0, 3_600_000));
            RegisterDefinition(new SessionVariableDefinition(
                "lock_timeout_ms", SessionVariableType.Integer, "5000", false, "Maximum lock wait duration in milliseconds.", 0, 600_000));
            RegisterDefinition(new SessionVariableDefinition(
                "work_mem_kb", SessionVariableType.Integer, "4096", false, "Per-operator memory budget in kilobytes.", 64, 4_194_304));
            RegisterDefinition(new SessionVariableDefinition(
                "enable_seqscan", SessionVariableType.Boolean, "true", false, "Allow planner to select sequential scans."));
            RegisterDefinition(new SessionVariableDefinition(
                "row_security", SessionVariableType.Boolean, "true", false, "Enforce row-level security policies."));
            RegisterDefinition(new SessionVariableDefinition(
                "isolation_level", SessionVariableType.String, "read committed", false, "Default transaction isolation level.",
                AllowedValues: new[] { "read uncommitted", "read committed", "repeatable read", "serializable" }));
            RegisterDefinition(new SessionVariableDefinition(
                "client_encoding", SessionVariableType.String, "UTF8", false, "Client character encoding.",
                AllowedValues: new[] { "UTF8", "LATIN1", "SQL_ASCII" }));
            RegisterDefinition(new SessionVariableDefinition(
                "application_name", SessionVariableType.String, "strata-client", false, "Client application identifier."));
            RegisterDefinition(new SessionVariableDefinition(
                "server_version", SessionVariableType.String, "1.0.0-strata", true, "Read-only Strata SQL engine version."));
        }
    }
}
