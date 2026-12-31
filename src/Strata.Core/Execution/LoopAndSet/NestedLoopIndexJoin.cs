using System;
using System.Collections.Generic;

namespace Strata.Core.Execution.LoopAndSet
{
    public sealed class NestedLoopIndexJoin
    {
        public enum JoinKind
        {
            Inner,
            LeftOuter,
            LeftSemi,
            LeftAnti
        }

        public readonly record struct JoinMetrics(
            long OuterRowsRead,
            long IndexProbes,
            long IndexHits,
            long MatchesEmitted,
            long ResidualFiltered,
            long OutputRows);

        private readonly int _maxProbeCacheEntries;
        private readonly bool _treatNullKeyAsNoMatch;

        public NestedLoopIndexJoin(int maxProbeCacheEntries = 0, bool treatNullKeyAsNoMatch = true)
        {
            if (maxProbeCacheEntries < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxProbeCacheEntries), "Probe cache size cannot be negative.");
            }

            _maxProbeCacheEntries = maxProbeCacheEntries;
            _treatNullKeyAsNoMatch = treatNullKeyAsNoMatch;
        }

        public JoinMetrics LastMetrics { get; private set; }

        public int MaxProbeCacheEntries => _maxProbeCacheEntries;

        public bool TreatNullKeyAsNoMatch => _treatNullKeyAsNoMatch;

        public List<TResult> Execute<TOuter, TInner, TKey, TResult>(
            IEnumerable<TOuter> outerRows,
            Func<TOuter, TKey> outerKeySelector,
            Func<TKey, IReadOnlyList<TInner>> indexLookup,
            Func<TOuter, TInner?, bool, TResult> resultSelector,
            JoinKind joinKind = JoinKind.Inner,
            Func<TOuter, TInner, bool>? residualPredicate = null,
            IEqualityComparer<TKey>? keyComparer = null)
        {
            ArgumentNullException.ThrowIfNull(outerRows);
            ArgumentNullException.ThrowIfNull(outerKeySelector);
            ArgumentNullException.ThrowIfNull(indexLookup);
            ArgumentNullException.ThrowIfNull(resultSelector);

            var results = new List<TResult>();
            var probeCache = _maxProbeCacheEntries > 0
                ? new Dictionary<object, IReadOnlyList<TInner>>(new KeyBoxComparer<TKey>(keyComparer ?? EqualityComparer<TKey>.Default))
                : null;

            long outerRead = 0;
            long indexProbes = 0;
            long indexHits = 0;
            long matchesEmitted = 0;
            long residualFiltered = 0;

            foreach (var outer in outerRows)
            {
                outerRead++;
                var key = outerKeySelector(outer);
                bool matchedAny = false;

                if (!(_treatNullKeyAsNoMatch && key is null))
                {
                    IReadOnlyList<TInner> candidates = ProbeIndex(
                        key,
                        indexLookup,
                        probeCache,
                        ref indexProbes,
                        ref indexHits);

                    for (int i = 0; i < candidates.Count; i++)
                    {
                        var inner = candidates[i];
                        if (residualPredicate is not null && !residualPredicate(outer, inner))
                        {
                            residualFiltered++;
                            continue;
                        }

                        matchedAny = true;
                        if (joinKind == JoinKind.LeftAnti)
                        {
                            break;
                        }

                        if (joinKind == JoinKind.LeftSemi)
                        {
                            results.Add(resultSelector(outer, default, true));
                            matchesEmitted++;
                            break;
                        }

                        results.Add(resultSelector(outer, inner, true));
                        matchesEmitted++;
                    }
                }

                if (!matchedAny)
                {
                    if (joinKind == JoinKind.LeftOuter || joinKind == JoinKind.LeftAnti)
                    {
                        results.Add(resultSelector(outer, default, false));
                    }
                }
            }

            LastMetrics = new JoinMetrics(
                outerRead,
                indexProbes,
                indexHits,
                matchesEmitted,
                residualFiltered,
                results.Count);

            return results;
        }

        public static Func<TKey, IReadOnlyList<TInner>> BuildIndexProbe<TInner, TKey>(
            IEnumerable<TInner> innerRows,
            Func<TInner, TKey> innerKeySelector,
            IEqualityComparer<TKey>? keyComparer = null)
            where TKey : notnull
        {
            ArgumentNullException.ThrowIfNull(innerRows);
            ArgumentNullException.ThrowIfNull(innerKeySelector);

            var comparer = keyComparer ?? EqualityComparer<TKey>.Default;
            var index = new Dictionary<TKey, List<TInner>>(comparer);

            foreach (var row in innerRows)
            {
                var key = innerKeySelector(row);
                if (key is null)
                {
                    continue;
                }

                if (!index.TryGetValue(key, out var bucket))
                {
                    bucket = new List<TInner>(1);
                    index[key] = bucket;
                }

                bucket.Add(row);
            }

            IReadOnlyList<TInner> empty = Array.Empty<TInner>();
            return key => key is not null && index.TryGetValue(key, out var bucket) ? bucket : empty;
        }

        public static double EstimateCost(
            long outerCardinality,
            long innerCardinality,
            double indexHeight,
            double expectedSelectivity)
        {
            if (outerCardinality < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(outerCardinality));
            }

            if (innerCardinality < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(innerCardinality));
            }

            if (indexHeight < 0 || double.IsNaN(indexHeight))
            {
                throw new ArgumentOutOfRangeException(nameof(indexHeight));
            }

            if (expectedSelectivity < 0 || expectedSelectivity > 1 || double.IsNaN(expectedSelectivity))
            {
                throw new ArgumentOutOfRangeException(nameof(expectedSelectivity));
            }

            double probeCost = outerCardinality * (indexHeight + 1.0);
            double fetchCost = outerCardinality * innerCardinality * expectedSelectivity;
            return probeCost + fetchCost;
        }

        private IReadOnlyList<TInner> ProbeIndex<TKey, TInner>(
            TKey key,
            Func<TKey, IReadOnlyList<TInner>> indexLookup,
            Dictionary<object, IReadOnlyList<TInner>>? probeCache,
            ref long indexProbes,
            ref long indexHits)
        {
            if (probeCache is not null && key is not null && probeCache.TryGetValue(key, out var cached))
            {
                if (cached.Count > 0)
                {
                    indexHits++;
                }

                return cached;
            }

            indexProbes++;
            var matches = indexLookup(key) ?? Array.Empty<TInner>();
            if (matches.Count > 0)
            {
                indexHits++;
            }

            if (probeCache is not null && key is not null && probeCache.Count < _maxProbeCacheEntries)
            {
                probeCache[key] = matches;
            }

            return matches;
        }

        private sealed class KeyBoxComparer<TKey> : IEqualityComparer<object>
        {
            private readonly IEqualityComparer<TKey> _inner;

            public KeyBoxComparer(IEqualityComparer<TKey> inner)
            {
                _inner = inner;
            }

            public new bool Equals(object? x, object? y)
            {
                if (ReferenceEquals(x, y))
                {
                    return true;
                }

                if (x is not TKey left || y is not TKey right)
                {
                    return false;
                }

                return _inner.Equals(left, right);
            }

            public int GetHashCode(object obj)
            {
                return obj is TKey key ? _inner.GetHashCode(key) : obj.GetHashCode();
            }
        }
    }
}
