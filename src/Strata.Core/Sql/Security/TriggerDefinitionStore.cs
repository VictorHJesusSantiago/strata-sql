using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Sql.Security
{
    public enum TriggerTiming
    {
        Before = 0,
        After = 1,
        InsteadOf = 2
    }

    public enum TriggerEvent
    {
        Insert = 0,
        Update = 1,
        Delete = 2
    }

    public enum TriggerScope
    {
        ForEachRow = 0,
        ForEachStatement = 1
    }

    public sealed record TriggerDefinition(
        string Name,
        string TableName,
        TriggerTiming Timing,
        TriggerEvent Event,
        TriggerScope Scope,
        int Priority,
        string ActionBody,
        bool Enabled = true,
        IReadOnlyList<string>? UpdateColumns = null,
        string? WhenPredicate = null);

    public sealed class TriggerDefinitionStore
    {
        private readonly object _sync = new object();
        private readonly Dictionary<string, TriggerDefinition> _byName =
            new Dictionary<string, TriggerDefinition>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, List<string>> _byTable =
            new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        public int Count
        {
            get
            {
                lock (_sync)
                {
                    return _byName.Count;
                }
            }
        }

        public void Register(TriggerDefinition definition, bool replaceIfExists = false)
        {
            TriggerDefinition normalized = ValidateAndNormalize(definition);

            lock (_sync)
            {
                if (_byName.TryGetValue(normalized.Name, out TriggerDefinition? existing))
                {
                    if (!replaceIfExists)
                    {
                        throw new InvalidOperationException($"Trigger '{normalized.Name}' is already registered.");
                    }

                    RemoveFromTableIndex(existing.TableName, existing.Name);
                }

                _byName[normalized.Name] = normalized;
                if (!_byTable.TryGetValue(normalized.TableName, out List<string>? names))
                {
                    names = new List<string>();
                    _byTable[normalized.TableName] = names;
                }

                names.Add(normalized.Name);
            }
        }

        public bool Drop(string name, bool ifExists = false)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new ArgumentException("Trigger name cannot be null or whitespace.", nameof(name));
            }

            lock (_sync)
            {
                if (!_byName.TryGetValue(name, out TriggerDefinition? existing))
                {
                    if (ifExists)
                    {
                        return false;
                    }

                    throw new KeyNotFoundException($"Trigger '{name}' does not exist.");
                }

                _byName.Remove(existing.Name);
                RemoveFromTableIndex(existing.TableName, existing.Name);
                return true;
            }
        }

        public void SetEnabled(string name, bool enabled)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new ArgumentException("Trigger name cannot be null or whitespace.", nameof(name));
            }

            lock (_sync)
            {
                if (!_byName.TryGetValue(name, out TriggerDefinition? existing))
                {
                    throw new KeyNotFoundException($"Trigger '{name}' does not exist.");
                }

                _byName[existing.Name] = existing with { Enabled = enabled };
            }
        }

        public TriggerDefinition Get(string name)
        {
            if (TryGet(name, out TriggerDefinition? definition) && definition is not null)
            {
                return definition;
            }

            throw new KeyNotFoundException($"Trigger '{name}' does not exist.");
        }

        public bool TryGet(string name, out TriggerDefinition? definition)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                definition = null;
                return false;
            }

            lock (_sync)
            {
                return _byName.TryGetValue(name, out definition);
            }
        }

        public IReadOnlyList<TriggerDefinition> ListForTable(string tableName)
        {
            if (string.IsNullOrWhiteSpace(tableName))
            {
                throw new ArgumentException("Table name cannot be null or whitespace.", nameof(tableName));
            }

            lock (_sync)
            {
                if (!_byTable.TryGetValue(tableName, out List<string>? names))
                {
                    return Array.Empty<TriggerDefinition>();
                }

                return names
                    .Select(n => _byName[n])
                    .OrderBy(t => t.Timing)
                    .ThenBy(t => t.Event)
                    .ThenBy(t => t.Priority)
                    .ThenBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
        }

        public IReadOnlyList<TriggerDefinition> GetMatchingTriggers(
            string tableName,
            TriggerTiming timing,
            TriggerEvent triggerEvent,
            IReadOnlyCollection<string>? changedColumns = null,
            bool includeDisabled = false)
        {
            if (string.IsNullOrWhiteSpace(tableName))
            {
                throw new ArgumentException("Table name cannot be null or whitespace.", nameof(tableName));
            }

            HashSet<string>? changedSet = changedColumns is null
                ? null
                : new HashSet<string>(changedColumns, StringComparer.OrdinalIgnoreCase);

            lock (_sync)
            {
                if (!_byTable.TryGetValue(tableName, out List<string>? names))
                {
                    return Array.Empty<TriggerDefinition>();
                }

                List<TriggerDefinition> matches = new List<TriggerDefinition>();
                foreach (string name in names)
                {
                    TriggerDefinition trigger = _byName[name];
                    if (!includeDisabled && !trigger.Enabled)
                    {
                        continue;
                    }

                    if (trigger.Timing != timing || trigger.Event != triggerEvent)
                    {
                        continue;
                    }

                    if (triggerEvent == TriggerEvent.Update &&
                        trigger.UpdateColumns is not null &&
                        trigger.UpdateColumns.Count > 0 &&
                        changedSet is not null &&
                        !trigger.UpdateColumns.Any(col => changedSet.Contains(col)))
                    {
                        continue;
                    }

                    matches.Add(trigger);
                }

                matches.Sort((a, b) =>
                {
                    int cmp = a.Priority.CompareTo(b.Priority);
                    return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
                });

                return matches;
            }
        }

        public int DropAllForTable(string tableName)
        {
            if (string.IsNullOrWhiteSpace(tableName))
            {
                throw new ArgumentException("Table name cannot be null or whitespace.", nameof(tableName));
            }

            lock (_sync)
            {
                if (!_byTable.TryGetValue(tableName, out List<string>? names))
                {
                    return 0;
                }

                int removed = names.Count;
                foreach (string name in names)
                {
                    _byName.Remove(name);
                }

                _byTable.Remove(tableName);
                return removed;
            }
        }

        public IReadOnlyList<TriggerDefinition> ListAll()
        {
            lock (_sync)
            {
                return _byName.Values
                    .OrderBy(t => t.TableName, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(t => t.Timing)
                    .ThenBy(t => t.Priority)
                    .ThenBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
        }

        private void RemoveFromTableIndex(string tableName, string triggerName)
        {
            if (!_byTable.TryGetValue(tableName, out List<string>? names))
            {
                return;
            }

            names.RemoveAll(n => string.Equals(n, triggerName, StringComparison.OrdinalIgnoreCase));
            if (names.Count == 0)
            {
                _byTable.Remove(tableName);
            }
        }

        private static TriggerDefinition ValidateAndNormalize(TriggerDefinition definition)
        {
            ArgumentNullException.ThrowIfNull(definition);

            if (string.IsNullOrWhiteSpace(definition.Name))
            {
                throw new ArgumentException("Trigger name cannot be null or whitespace.", nameof(definition));
            }

            if (string.IsNullOrWhiteSpace(definition.TableName))
            {
                throw new ArgumentException("Trigger table name cannot be null or whitespace.", nameof(definition));
            }

            if (string.IsNullOrWhiteSpace(definition.ActionBody))
            {
                throw new ArgumentException("Trigger action body cannot be null or whitespace.", nameof(definition));
            }

            if (!Enum.IsDefined(definition.Timing))
            {
                throw new ArgumentOutOfRangeException(nameof(definition), "Invalid trigger timing value.");
            }

            if (!Enum.IsDefined(definition.Event))
            {
                throw new ArgumentOutOfRangeException(nameof(definition), "Invalid trigger event value.");
            }

            if (!Enum.IsDefined(definition.Scope))
            {
                throw new ArgumentOutOfRangeException(nameof(definition), "Invalid trigger scope value.");
            }

            IReadOnlyList<string>? normalizedColumns = null;
            if (definition.UpdateColumns is not null && definition.UpdateColumns.Count > 0)
            {
                if (definition.Event != TriggerEvent.Update)
                {
                    throw new ArgumentException("UpdateColumns may only be specified for UPDATE triggers.", nameof(definition));
                }

                normalizedColumns = definition.UpdateColumns
                    .Where(c => !string.IsNullOrWhiteSpace(c))
                    .Select(c => c.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }

            return definition with
            {
                Name = definition.Name.Trim(),
                TableName = definition.TableName.Trim(),
                ActionBody = definition.ActionBody.Trim(),
                UpdateColumns = normalizedColumns,
                WhenPredicate = string.IsNullOrWhiteSpace(definition.WhenPredicate) ? null : definition.WhenPredicate.Trim()
            };
        }
    }
}
