using System;
using System.Collections.Generic;

namespace Strata.Core.Columnar.Exec
{
    public static class DictionaryFilterKernel
    {
        public static bool[] BuildPredicateMask(IReadOnlyList<string> dictionary, Func<string, bool> predicate)
        {
            ArgumentNullException.ThrowIfNull(dictionary);
            ArgumentNullException.ThrowIfNull(predicate);

            bool[] matches = new bool[dictionary.Count];
            for (int i = 0; i < dictionary.Count; i++)
            {
                matches[i] = predicate(dictionary[i]);
            }

            return matches;
        }

        public static SelectionVectorMask FilterEquals(
            IReadOnlyList<string> dictionary,
            ReadOnlySpan<int> codes,
            string target,
            StringComparison comparison = StringComparison.Ordinal,
            SelectionVectorMask? activeMask = null)
        {
            ArgumentNullException.ThrowIfNull(dictionary);
            ArgumentNullException.ThrowIfNull(target);

            bool[] dictMatches = new bool[dictionary.Count];
            for (int i = 0; i < dictionary.Count; i++)
            {
                dictMatches[i] = string.Equals(dictionary[i], target, comparison);
            }

            return EvaluateCodeMask(codes, dictMatches, nullCode: -1, includeNulls: false, activeMask);
        }

        public static SelectionVectorMask FilterInSet(
            IReadOnlyList<string> dictionary,
            ReadOnlySpan<int> codes,
            IEnumerable<string> targets,
            StringComparer? comparer = null,
            SelectionVectorMask? activeMask = null)
        {
            ArgumentNullException.ThrowIfNull(dictionary);
            ArgumentNullException.ThrowIfNull(targets);

            HashSet<string> lookup = new HashSet<string>(targets, comparer ?? StringComparer.Ordinal);
            bool[] dictMatches = new bool[dictionary.Count];
            for (int i = 0; i < dictionary.Count; i++)
            {
                dictMatches[i] = lookup.Contains(dictionary[i]);
            }

            return EvaluateCodeMask(codes, dictMatches, nullCode: -1, includeNulls: false, activeMask);
        }

        public static SelectionVectorMask FilterPrefix(
            IReadOnlyList<string> dictionary,
            ReadOnlySpan<int> codes,
            string prefix,
            StringComparison comparison = StringComparison.Ordinal,
            SelectionVectorMask? activeMask = null)
        {
            ArgumentNullException.ThrowIfNull(dictionary);
            ArgumentNullException.ThrowIfNull(prefix);

            bool[] dictMatches = new bool[dictionary.Count];
            for (int i = 0; i < dictionary.Count; i++)
            {
                dictMatches[i] = dictionary[i].StartsWith(prefix, comparison);
            }

            return EvaluateCodeMask(codes, dictMatches, nullCode: -1, includeNulls: false, activeMask);
        }

        public static SelectionVectorMask FilterRange(
            IReadOnlyList<string> dictionary,
            ReadOnlySpan<int> codes,
            string low,
            string high,
            bool inclusiveLow = true,
            bool inclusiveHigh = true,
            StringComparer? comparer = null,
            SelectionVectorMask? activeMask = null)
        {
            ArgumentNullException.ThrowIfNull(dictionary);
            ArgumentNullException.ThrowIfNull(low);
            ArgumentNullException.ThrowIfNull(high);

            StringComparer effectiveComparer = comparer ?? StringComparer.Ordinal;
            if (effectiveComparer.Compare(low, high) > 0)
            {
                throw new ArgumentException($"Lower bound '{low}' cannot exceed upper bound '{high}'.", nameof(low));
            }

            bool[] dictMatches = new bool[dictionary.Count];
            for (int i = 0; i < dictionary.Count; i++)
            {
                string value = dictionary[i];
                int cmpLow = effectiveComparer.Compare(value, low);
                int cmpHigh = effectiveComparer.Compare(value, high);
                bool aboveLow = inclusiveLow ? cmpLow >= 0 : cmpLow > 0;
                bool belowHigh = inclusiveHigh ? cmpHigh <= 0 : cmpHigh < 0;
                dictMatches[i] = aboveLow && belowHigh;
            }

            return EvaluateCodeMask(codes, dictMatches, nullCode: -1, includeNulls: false, activeMask);
        }

        public static SelectionVectorMask FilterByPredicate(
            IReadOnlyList<string> dictionary,
            ReadOnlySpan<int> codes,
            Func<string, bool> predicate,
            SelectionVectorMask? activeMask = null)
        {
            bool[] dictMatches = BuildPredicateMask(dictionary, predicate);
            return EvaluateCodeMask(codes, dictMatches, nullCode: -1, includeNulls: false, activeMask);
        }

        public static SelectionVectorMask FilterWithNullCode(
            IReadOnlyList<string> dictionary,
            ReadOnlySpan<int> codes,
            int nullCode,
            Func<string, bool> predicate,
            bool includeNulls = false,
            SelectionVectorMask? activeMask = null)
        {
            bool[] dictMatches = BuildPredicateMask(dictionary, predicate);
            return EvaluateCodeMask(codes, dictMatches, nullCode, includeNulls, activeMask);
        }

        public static SelectionVectorMask EvaluateCodeMask(
            ReadOnlySpan<int> codes,
            ReadOnlySpan<bool> dictMatches,
            int nullCode = -1,
            bool includeNulls = false,
            SelectionVectorMask? activeMask = null)
        {
            SelectionVectorMask result = new SelectionVectorMask(codes.Length, false);

            if (activeMask is not null)
            {
                if (activeMask.RowCount != codes.Length)
                {
                    throw new ArgumentException("Active mask length must match code column length.", nameof(activeMask));
                }

                ReadOnlySpan<int> indices = activeMask.GetSelectedIndices();
                for (int i = 0; i < indices.Length; i++)
                {
                    int row = indices[i];
                    if (MatchesCode(codes[row], dictMatches, nullCode, includeNulls))
                    {
                        result.Select(row);
                    }
                }

                return result;
            }

            for (int row = 0; row < codes.Length; row++)
            {
                if (MatchesCode(codes[row], dictMatches, nullCode, includeNulls))
                {
                    result.Select(row);
                }
            }

            return result;
        }

        public static Dictionary<string, int> CountMatchesByValue(
            IReadOnlyList<string> dictionary,
            ReadOnlySpan<int> codes,
            SelectionVectorMask? activeMask = null)
        {
            ArgumentNullException.ThrowIfNull(dictionary);

            int[] counts = new int[dictionary.Count];
            if (activeMask is not null)
            {
                if (activeMask.RowCount != codes.Length)
                {
                    throw new ArgumentException("Active mask length must match code column length.", nameof(activeMask));
                }

                ReadOnlySpan<int> indices = activeMask.GetSelectedIndices();
                for (int i = 0; i < indices.Length; i++)
                {
                    int code = codes[indices[i]];
                    ValidateCode(code, dictionary.Count);
                    counts[code]++;
                }
            }
            else
            {
                for (int i = 0; i < codes.Length; i++)
                {
                    int code = codes[i];
                    ValidateCode(code, dictionary.Count);
                    counts[code]++;
                }
            }

            Dictionary<string, int> summary = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < counts.Length; i++)
            {
                if (counts[i] > 0)
                {
                    summary[dictionary[i]] = summary.TryGetValue(dictionary[i], out int existing)
                        ? existing + counts[i]
                        : counts[i];
                }
            }

            return summary;
        }

        private static bool MatchesCode(int code, ReadOnlySpan<bool> dictMatches, int nullCode, bool includeNulls)
        {
            if (code == nullCode)
            {
                return includeNulls;
            }

            ValidateCode(code, dictMatches.Length);
            return dictMatches[code];
        }

        private static void ValidateCode(int code, int dictionaryLength)
        {
            if (code < 0 || code >= dictionaryLength)
            {
                throw new ArgumentOutOfRangeException(nameof(code), $"Dictionary code {code} is outside [0, {dictionaryLength}).");
            }
        }
    }
}
