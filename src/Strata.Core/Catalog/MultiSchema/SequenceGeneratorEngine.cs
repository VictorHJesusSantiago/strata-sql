using System;
using System.Collections.Generic;
using System.Linq;
using Strata.Core.Storage;

namespace Strata.Core.Catalog.MultiSchema;

public sealed record SequenceDefinition(
    string Name,
    long StartWith,
    long IncrementBy,
    long MinValue,
    long MaxValue,
    bool Cycle,
    int CacheSize);

public sealed record SequenceSnapshot(
    string Name,
    long NextOrCurrentValue,
    long PersistedHighWaterMark,
    int CacheRemaining,
    long TotalGenerated,
    bool HasBeenCalled,
    bool IsExhausted);

/// <summary>
/// Motor de geradores de sequência SQL (CREATE/ALTER/DROP SEQUENCE, NEXTVAL, CURRVAL,
/// SETVAL e reserva em lote) com aritmética segura contra overflow e cache pré-alocado.
/// </summary>
public sealed class SequenceGeneratorEngine
{
    private sealed class SequenceState
    {
        public SequenceDefinition Definition { get; set; }
        public long NextValue { get; set; }
        public long LastGenerated { get; set; }
        public long PersistedHighWaterMark { get; set; }
        public int CacheRemaining { get; set; }
        public long TotalGenerated { get; set; }
        public bool HasBeenCalled { get; set; }
        public bool CanEmitNext { get; set; }

        public SequenceState(SequenceDefinition definition)
        {
            Definition = definition;
            NextValue = definition.StartWith;
            PersistedHighWaterMark = definition.StartWith;
            CanEmitNext = true;
        }
    }

    private readonly Dictionary<string, SequenceState> _sequences = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Dictionary<string, long>> _sessionCurrVal = new(StringComparer.OrdinalIgnoreCase);

    public int SequenceCount => _sequences.Count;

    public SequenceDefinition CreateSequence(
        string name,
        long? startWith = null,
        long incrementBy = 1,
        long? minValue = null,
        long? maxValue = null,
        bool cycle = false,
        int cacheSize = 1,
        bool ifNotExists = false)
    {
        string normalized = NormalizeSequenceName(name);
        if (_sequences.TryGetValue(normalized, out SequenceState? existing))
        {
            if (ifNotExists)
            {
                return existing.Definition;
            }
            throw new StrataStorageException("ST2022", $"Sequência '{normalized}' já existe.");
        }

        SequenceDefinition def = BuildValidatedDefinition(normalized, startWith, incrementBy, minValue, maxValue, cycle, cacheSize);
        _sequences[normalized] = new SequenceState(def);
        return def;
    }

    public bool DropSequence(string name, bool ifExists = false)
    {
        string normalized = NormalizeSequenceName(name);
        if (!_sequences.Remove(normalized))
        {
            if (ifExists)
            {
                return false;
            }
            throw new StrataStorageException("ST2023", $"Sequência '{normalized}' não encontrada.");
        }
        foreach (Dictionary<string, long> sessionMap in _sessionCurrVal.Values)
        {
            sessionMap.Remove(normalized);
        }
        return true;
    }

    public long NextVal(string name, string sessionId = "default")
    {
        SequenceState state = GetStateOrThrow(name);
        string sessionKey = NormalizeSession(sessionId);
        if (state.CacheRemaining == 0)
        {
            RefillCacheBlock(state);
        }

        long issued = state.NextValue;
        state.LastGenerated = issued;
        state.HasBeenCalled = true;
        state.TotalGenerated++;
        state.CacheRemaining--;
        if (TryAdvance(issued, state.Definition, out long following))
        {
            state.NextValue = following;
            state.CanEmitNext = true;
        }
        else
        {
            state.CanEmitNext = false;
        }

        RecordSessionCurrVal(sessionKey, state.Definition.Name, issued);
        return issued;
    }

    public long CurrVal(string name, string sessionId = "default")
    {
        SequenceState state = GetStateOrThrow(name);
        string sessionKey = NormalizeSession(sessionId);
        if (!_sessionCurrVal.TryGetValue(sessionKey, out Dictionary<string, long>? map) ||
            !map.TryGetValue(state.Definition.Name, out long current))
        {
            throw new StrataStorageException(
                "ST2024",
                $"CURRVAL da sequência '{state.Definition.Name}' ainda não foi inicializado na sessão '{sessionKey}'.");
        }
        return current;
    }

    public long SetVal(string name, long value, bool isCalled = true, string sessionId = "default")
    {
        SequenceState state = GetStateOrThrow(name);
        SequenceDefinition def = state.Definition;
        if (value < def.MinValue || value > def.MaxValue)
        {
            throw new StrataStorageException(
                "ST2026",
                $"Valor {value} fora dos limites [{def.MinValue}, {def.MaxValue}] da sequência '{def.Name}'.");
        }

        state.CacheRemaining = 0;
        state.PersistedHighWaterMark = value;
        if (isCalled)
        {
            state.LastGenerated = value;
            state.HasBeenCalled = true;
            if (TryAdvance(value, def, out long next))
            {
                state.NextValue = next;
                state.CanEmitNext = true;
            }
            else
            {
                state.NextValue = value;
                state.CanEmitNext = false;
            }
            RecordSessionCurrVal(NormalizeSession(sessionId), def.Name, value);
        }
        else
        {
            state.NextValue = value;
            state.CanEmitNext = true;
        }
        return value;
    }

    public SequenceDefinition AlterSequence(
        string name,
        long? incrementBy = null,
        long? minValue = null,
        long? maxValue = null,
        bool? cycle = null,
        int? cacheSize = null,
        long? restartWith = null)
    {
        SequenceState state = GetStateOrThrow(name);
        SequenceDefinition oldDef = state.Definition;
        long newInc = incrementBy ?? oldDef.IncrementBy;
        long newMin = minValue ?? oldDef.MinValue;
        long newMax = maxValue ?? oldDef.MaxValue;
        bool newCycle = cycle ?? oldDef.Cycle;
        int newCache = cacheSize ?? oldDef.CacheSize;
        long candidateStart = restartWith ?? (oldDef.StartWith >= newMin && oldDef.StartWith <= newMax ? oldDef.StartWith : newInc > 0 ? newMin : newMax);

        SequenceDefinition updated = BuildValidatedDefinition(oldDef.Name, candidateStart, newInc, newMin, newMax, newCycle, newCache);
        if (restartWith.HasValue)
        {
            state.NextValue = restartWith.Value;
            state.CanEmitNext = true;
            state.HasBeenCalled = false;
            state.PersistedHighWaterMark = restartWith.Value;
        }
        else if (state.HasBeenCalled)
        {
            if (state.LastGenerated < updated.MinValue || state.LastGenerated > updated.MaxValue)
            {
                throw new StrataStorageException(
                    "ST2021",
                    $"Valor atual ({state.LastGenerated}) da sequência '{updated.Name}' é incompatível com os novos limites.");
            }
            if (TryAdvance(state.LastGenerated, updated, out long next))
            {
                state.NextValue = next;
                state.CanEmitNext = true;
            }
            else
            {
                state.CanEmitNext = false;
            }
        }
        else if (state.NextValue < updated.MinValue || state.NextValue > updated.MaxValue)
        {
            state.NextValue = updated.StartWith;
            state.CanEmitNext = true;
        }

        state.CacheRemaining = 0;
        state.Definition = updated;
        return updated;
    }

    public IReadOnlyList<long> ReserveBatch(string name, int count, string sessionId = "default")
    {
        if (count < 1)
        {
            throw new StrataStorageException("ST2021", "Quantidade de reserva em lote deve ser pelo menos 1.");
        }
        SequenceState state = GetStateOrThrow(name);
        if (!state.CanEmitNext)
        {
            throw new StrataStorageException("ST2025", $"Sequência '{state.Definition.Name}' esgotada.");
        }
        if (!state.Definition.Cycle && !HasAtLeastRemaining(state, count))
        {
            throw new StrataStorageException(
                "ST2025",
                $"Sequência '{state.Definition.Name}' não possui {count} valor(es) restante(s) antes do limite.");
        }

        long[] batch = new long[count];
        for (int i = 0; i < count; i++)
        {
            batch[i] = NextVal(state.Definition.Name, sessionId);
        }
        return batch;
    }

    public SequenceSnapshot GetSnapshot(string name)
    {
        SequenceState state = GetStateOrThrow(name);
        long displayVal = state.HasBeenCalled ? state.LastGenerated : state.NextValue;
        return new SequenceSnapshot(
            state.Definition.Name,
            displayVal,
            state.PersistedHighWaterMark,
            state.CacheRemaining,
            state.TotalGenerated,
            state.HasBeenCalled,
            !state.CanEmitNext && state.CacheRemaining == 0);
    }

    public IReadOnlyList<string> ListSequenceNames()
    {
        return _sequences.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static void RefillCacheBlock(SequenceState state)
    {
        if (!state.CanEmitNext)
        {
            throw new StrataStorageException("ST2025", $"Sequência '{state.Definition.Name}' atingiu seu limite e CYCLE está desabilitado.");
        }
        long cursor = state.NextValue;
        long last = cursor;
        int allocated = 1;
        while (allocated < state.Definition.CacheSize && TryAdvance(cursor, state.Definition, out long next))
        {
            cursor = next;
            last = cursor;
            allocated++;
        }
        state.PersistedHighWaterMark = last;
        state.CacheRemaining = allocated;
    }

    private static bool HasAtLeastRemaining(SequenceState state, int required)
    {
        Int128 diff = state.Definition.IncrementBy > 0
            ? (Int128)state.Definition.MaxValue - state.NextValue
            : (Int128)state.NextValue - state.Definition.MinValue;
        if (diff < 0)
        {
            return false;
        }
        Int128 stepAbs = Int128.Abs((Int128)state.Definition.IncrementBy);
        Int128 available = (diff / stepAbs) + 1;
        return available >= required;
    }

    private static bool TryAdvance(long current, SequenceDefinition def, out long next)
    {
        Int128 candidate = (Int128)current + def.IncrementBy;
        if (def.IncrementBy > 0)
        {
            if (candidate <= def.MaxValue)
            {
                next = (long)candidate;
                return true;
            }
            if (def.Cycle)
            {
                next = def.MinValue;
                return true;
            }
            next = current;
            return false;
        }
        if (candidate >= def.MinValue)
        {
            next = (long)candidate;
            return true;
        }
        if (def.Cycle)
        {
            next = def.MaxValue;
            return true;
        }
        next = current;
        return false;
    }

    private SequenceState GetStateOrThrow(string name)
    {
        string normalized = NormalizeSequenceName(name);
        if (!_sequences.TryGetValue(normalized, out SequenceState? state))
        {
            throw new StrataStorageException("ST2023", $"Sequência '{normalized}' não encontrada.");
        }
        return state;
    }

    private void RecordSessionCurrVal(string sessionId, string sequenceName, long value)
    {
        if (!_sessionCurrVal.TryGetValue(sessionId, out Dictionary<string, long>? map))
        {
            map = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            _sessionCurrVal[sessionId] = map;
        }
        map[sequenceName] = value;
    }

    private static SequenceDefinition BuildValidatedDefinition(
        string name,
        long? startWith,
        long incrementBy,
        long? minValue,
        long? maxValue,
        bool cycle,
        int cacheSize)
    {
        if (incrementBy == 0)
        {
            throw new StrataStorageException("ST2021", $"Incremento da sequência '{name}' não pode ser zero.");
        }
        if (cacheSize < 1)
        {
            throw new StrataStorageException("ST2021", $"CacheSize da sequência '{name}' deve ser >= 1.");
        }
        long effMin = minValue ?? (incrementBy > 0 ? (startWith is long swMin && swMin < 1 ? swMin : 1L) : long.MinValue);
        long effMax = maxValue ?? (incrementBy > 0 ? long.MaxValue : (startWith is long swMax && swMax > -1 ? swMax : -1L));
        long effStart = startWith ?? (incrementBy > 0 ? effMin : effMax);
        if (effMin > effMax)
        {
            throw new StrataStorageException("ST2021", $"MinValue ({effMin}) não pode exceder MaxValue ({effMax}).");
        }
        if (effStart < effMin || effStart > effMax)
        {
            throw new StrataStorageException("ST2021", $"StartWith ({effStart}) fora do intervalo [{effMin}, {effMax}].");
        }
        return new SequenceDefinition(name, effStart, incrementBy, effMin, effMax, cycle, cacheSize);
    }

    private static string NormalizeSequenceName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new StrataStorageException("ST2020", "Nome de sequência não pode ser vazio.");
        }
        return name.Trim();
    }

    private static string NormalizeSession(string sessionId)
    {
        return string.IsNullOrWhiteSpace(sessionId) ? "default" : sessionId.Trim();
    }
}
