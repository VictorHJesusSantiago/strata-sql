using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Runtime.ExprEval;

public sealed class RegexpDfaMatcher
{
    private const int AlphabetSize = 128;
    private readonly int[] _transitions;
    private readonly bool[] _accepting;
    private readonly int _startState;

    private RegexpDfaMatcher(int[] transitions, bool[] accepting, int startState)
    {
        _transitions = transitions;
        _accepting = accepting;
        _startState = startState;
    }

    public int StateCount => _accepting.Length;

    public bool IsAccepting(int state)
    {
        if (state < 0 || state >= _accepting.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(state));
        }

        return _accepting[state];
    }

    public static RegexpDfaMatcher Compile(string pattern, int maxStates = 1024)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        if (maxStates <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxStates), "maxStates must be positive.");
        }

        var parser = new RegexParser(pattern);
        NfaFragment nfa = parser.Parse();
        return BuildDfa(nfa, maxStates);
    }

    public bool IsFullMatch(string input)
    {
        ArgumentNullException.ThrowIfNull(input);
        return IsFullMatch(input.AsSpan());
    }

    public bool IsFullMatch(ReadOnlySpan<char> input)
    {
        int state = _startState;
        for (int i = 0; i < input.Length; i++)
        {
            char c = input[i];
            if (c >= AlphabetSize)
            {
                return false;
            }

            state = _transitions[(state * AlphabetSize) + c];
            if (state < 0)
            {
                return false;
            }
        }

        return _accepting[state];
    }

    public bool? ContainsMatchNullable(string? input)
    {
        return input is null ? null : ContainsMatch(input.AsSpan());
    }

    public bool ContainsMatch(ReadOnlySpan<char> input)
    {
        return FindFirstMatch(input).HasValue;
    }

    public (int Start, int Length)? FindFirstMatch(ReadOnlySpan<char> input)
    {
        for (int start = 0; start <= input.Length; start++)
        {
            int state = _startState;
            int lastAcceptLen = _accepting[state] ? 0 : -1;

            for (int pos = start; pos < input.Length; pos++)
            {
                char c = input[pos];
                if (c >= AlphabetSize)
                {
                    break;
                }

                state = _transitions[(state * AlphabetSize) + c];
                if (state < 0)
                {
                    break;
                }

                if (_accepting[state])
                {
                    lastAcceptLen = pos - start + 1;
                }
            }

            if (lastAcceptLen >= 0)
            {
                return (start, lastAcceptLen);
            }
        }

        return null;
    }

    private sealed class NfaState
    {
        public int Id { get; init; }
        public List<NfaState> Epsilon { get; } = new();
        public List<(bool[] Matches, NfaState Target)> Edges { get; } = new();
    }

    private readonly record struct NfaFragment(NfaState Start, NfaState Accept);

    private static RegexpDfaMatcher BuildDfa(NfaFragment nfa, int maxStates)
    {
        List<bool[]> acceptingList = new();
        List<int[]> transitionRows = new();
        Dictionary<string, int> stateMap = new(StringComparer.Ordinal);
        Queue<int[]> queue = new();

        int[] startClosure = ComputeEpsilonClosure(new[] { nfa.Start });
        int startId = RegisterState(startClosure);

        while (queue.Count > 0)
        {
            int[] currentSet = queue.Dequeue();
            int[] row = new int[AlphabetSize];
            Array.Fill(row, -1);

            for (int c = 0; c < AlphabetSize; c++)
            {
                List<NfaState> move = new();
                foreach (int sid in currentSet)
                {
                    NfaState ns = _statePool[sid];
                    foreach ((bool[] matches, NfaState target) in ns.Edges)
                    {
                        if (matches[c])
                        {
                            move.Add(target);
                        }
                    }
                }

                if (move.Count == 0)
                {
                    continue;
                }

                int[] nextClosure = ComputeEpsilonClosure(move);
                row[c] = RegisterState(nextClosure);
            }

            transitionRows.Add(row);
        }

        int[] flat = new int[transitionRows.Count * AlphabetSize];
        for (int i = 0; i < transitionRows.Count; i++)
        {
            Array.Copy(transitionRows[i], 0, flat, i * AlphabetSize, AlphabetSize);
        }

        return new RegexpDfaMatcher(flat, acceptingList.Select(static a => a[0]).ToArray(), startId);

        int RegisterState(int[] closure)
        {
            string key = EncodeSet(closure);
            if (stateMap.TryGetValue(key, out int existing))
            {
                return existing;
            }

            if (stateMap.Count >= maxStates)
            {
                throw new InvalidOperationException($"DFA state limit ({maxStates}) exceeded during subset construction.");
            }

            int id = stateMap.Count;
            stateMap[key] = id;
            bool isAccept = Array.BinarySearch(closure, nfa.Accept.Id) >= 0;
            acceptingList.Add(new[] { isAccept });
            queue.Enqueue(closure);
            return id;
        }
    }

    [ThreadStatic]
    private static List<NfaState>? _currentPool;

    private static List<NfaState> _statePool => _currentPool ?? throw new InvalidOperationException("NFA pool not initialized.");

    private static int[] ComputeEpsilonClosure(IEnumerable<NfaState> seeds)
    {
        HashSet<int> visited = new();
        Stack<NfaState> stack = new();
        foreach (NfaState s in seeds)
        {
            if (visited.Add(s.Id))
            {
                stack.Push(s);
            }
        }

        while (stack.Count > 0)
        {
            NfaState current = stack.Pop();
            foreach (NfaState next in current.Epsilon)
            {
                if (visited.Add(next.Id))
                {
                    stack.Push(next);
                }
            }
        }

        int[] arr = visited.ToArray();
        Array.Sort(arr);
        return arr;
    }

    private static string EncodeSet(int[] sortedIds)
    {
        return string.Join(',', sortedIds);
    }

    private sealed class RegexParser
    {
        private readonly string _pattern;
        private readonly List<NfaState> _pool = new();
        private int _pos;

        public RegexParser(string pattern)
        {
            _pattern = pattern;
            _currentPool = _pool;
        }

        public NfaFragment Parse()
        {
            NfaFragment result = ParseAlternation();
            if (_pos != _pattern.Length)
            {
                throw new FormatException($"Unexpected character '{_pattern[_pos]}' at position {_pos}.");
            }

            return result;
        }

        private NfaState NewState()
        {
            NfaState state = new() { Id = _pool.Count };
            _pool.Add(state);
            return state;
        }

        private NfaFragment ParseAlternation()
        {
            NfaFragment left = ParseConcat();
            while (_pos < _pattern.Length && _pattern[_pos] == '|')
            {
                _pos++;
                NfaFragment right = ParseConcat();
                NfaState start = NewState();
                NfaState accept = NewState();
                start.Epsilon.Add(left.Start);
                start.Epsilon.Add(right.Start);
                left.Accept.Epsilon.Add(accept);
                right.Accept.Epsilon.Add(accept);
                left = new NfaFragment(start, accept);
            }

            return left;
        }

        private NfaFragment ParseConcat()
        {
            NfaFragment? current = null;
            while (_pos < _pattern.Length && _pattern[_pos] != '|' && _pattern[_pos] != ')')
            {
                NfaFragment next = ParseQuantifier();
                if (current is null)
                {
                    current = next;
                }
                else
                {
                    current.Value.Accept.Epsilon.Add(next.Start);
                    current = new NfaFragment(current.Value.Start, next.Accept);
                }
            }

            if (current is null)
            {
                NfaState s = NewState();
                return new NfaFragment(s, s);
            }

            return current.Value;
        }

        private NfaFragment ParseQuantifier()
        {
            NfaFragment atom = ParseAtom();
            if (_pos >= _pattern.Length)
            {
                return atom;
            }

            char q = _pattern[_pos];
            if (q is '*' or '+' or '?')
            {
                _pos++;
                NfaState start = NewState();
                NfaState accept = NewState();
                if (q == '*')
                {
                    start.Epsilon.Add(atom.Start);
                    start.Epsilon.Add(accept);
                    atom.Accept.Epsilon.Add(atom.Start);
                    atom.Accept.Epsilon.Add(accept);
                }
                else if (q == '+')
                {
                    start.Epsilon.Add(atom.Start);
                    atom.Accept.Epsilon.Add(atom.Start);
                    atom.Accept.Epsilon.Add(accept);
                }
                else
                {
                    start.Epsilon.Add(atom.Start);
                    start.Epsilon.Add(accept);
                    atom.Accept.Epsilon.Add(accept);
                }

                return new NfaFragment(start, accept);
            }

            return atom;
        }

        private NfaFragment ParseAtom()
        {
            if (_pos >= _pattern.Length)
            {
                throw new FormatException("Unexpected end of regular expression.");
            }

            char c = _pattern[_pos];
            if (c == '(')
            {
                _pos++;
                NfaFragment inner = ParseAlternation();
                if (_pos >= _pattern.Length || _pattern[_pos] != ')')
                {
                    throw new FormatException("Unclosed '(' in regular expression.");
                }

                _pos++;
                return inner;
            }

            bool[] classMask;
            if (c == '[')
            {
                classMask = ParseCharClass();
            }
            else if (c == '.')
            {
                _pos++;
                classMask = new bool[AlphabetSize];
                Array.Fill(classMask, true);
                classMask['\n'] = false;
            }
            else if (c == '\\')
            {
                classMask = ParseEscape();
            }
            else if (c is '*' or '+' or '?')
            {
                throw new FormatException($"Unexpected quantifier '{c}' at position {_pos}.");
            }
            else
            {
                _pos++;
                classMask = SingleChar(c);
            }

            NfaState start = NewState();
            NfaState accept = NewState();
            start.Edges.Add((classMask, accept));
            return new NfaFragment(start, accept);
        }

        private bool[] ParseCharClass()
        {
            _pos++;
            bool negate = false;
            if (_pos < _pattern.Length && _pattern[_pos] == '^')
            {
                negate = true;
                _pos++;
            }

            bool[] mask = new bool[AlphabetSize];
            bool closed = false;
            while (_pos < _pattern.Length)
            {
                if (_pattern[_pos] == ']')
                {
                    _pos++;
                    closed = true;
                    break;
                }

                char start = ReadClassChar();
                if (_pos + 1 < _pattern.Length && _pattern[_pos] == '-' && _pattern[_pos + 1] != ']')
                {
                    _pos++;
                    char end = ReadClassChar();
                    if (end < start)
                    {
                        throw new FormatException($"Invalid character range '{start}-{end}' in character class.");
                    }

                    for (int ch = start; ch <= end && ch < AlphabetSize; ch++)
                    {
                        mask[ch] = true;
                    }
                }
                else if (start < AlphabetSize)
                {
                    mask[start] = true;
                }
            }

            if (!closed)
            {
                throw new FormatException("Unclosed '[' in character class.");
            }

            if (negate)
            {
                for (int i = 0; i < AlphabetSize; i++)
                {
                    mask[i] = !mask[i];
                }
            }

            return mask;
        }

        private char ReadClassChar()
        {
            if (_pattern[_pos] == '\\' && _pos + 1 < _pattern.Length)
            {
                _pos++;
            }

            return _pattern[_pos++];
        }

        private bool[] ParseEscape()
        {
            _pos++;
            if (_pos >= _pattern.Length)
            {
                throw new FormatException("Dangling backslash at end of regular expression.");
            }

            char e = _pattern[_pos++];
            return e switch
            {
                'd' => BuildMask(static ch => ch >= '0' && ch <= '9'),
                'D' => BuildMask(static ch => !(ch >= '0' && ch <= '9')),
                'w' => BuildMask(static ch => (ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') || (ch >= '0' && ch <= '9') || ch == '_'),
                'W' => BuildMask(static ch => !((ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') || (ch >= '0' && ch <= '9') || ch == '_')),
                's' => BuildMask(static ch => ch is ' ' or '\t' or '\r' or '\n'),
                'S' => BuildMask(static ch => ch is not (' ' or '\t' or '\r' or '\n')),
                _ => SingleChar(e)
            };
        }

        private static bool[] SingleChar(char c)
        {
            bool[] mask = new bool[AlphabetSize];
            if (c < AlphabetSize)
            {
                mask[c] = true;
            }

            return mask;
        }

        private static bool[] BuildMask(Func<int, bool> predicate)
        {
            bool[] mask = new bool[AlphabetSize];
            for (int i = 0; i < AlphabetSize; i++)
            {
                mask[i] = predicate(i);
            }

            return mask;
        }
    }
}
