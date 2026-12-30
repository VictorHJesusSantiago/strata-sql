using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Analytics.Grouping
{
    public enum GroupingTermKind
    {
        SingleSet,
        Rollup,
        Cube,
        GroupingSets
    }

    public sealed record GroupingTerm
    {
        public GroupingTermKind Kind { get; }
        public IReadOnlyList<IReadOnlyList<string>> Elements { get; }
        public IReadOnlyList<GroupingTerm> NestedTerms { get; }

        private GroupingTerm(
            GroupingTermKind kind,
            IReadOnlyList<IReadOnlyList<string>> elements,
            IReadOnlyList<GroupingTerm> nestedTerms)
        {
            Kind = kind;
            Elements = elements;
            NestedTerms = nestedTerms;
        }

        public static GroupingTerm SingleSet(params string[] columns)
        {
            ArgumentNullException.ThrowIfNull(columns);
            string[] normalized = NormalizeColumns(columns);
            return new GroupingTerm(
                GroupingTermKind.SingleSet,
                normalized.Length == 0 ? Array.Empty<IReadOnlyList<string>>() : new IReadOnlyList<string>[] { normalized },
                Array.Empty<GroupingTerm>());
        }

        public static GroupingTerm GrandTotal() =>
            new(GroupingTermKind.SingleSet, Array.Empty<IReadOnlyList<string>>(), Array.Empty<GroupingTerm>());

        public static GroupingTerm Rollup(params string[] columns)
        {
            ArgumentNullException.ThrowIfNull(columns);
            if (columns.Length == 0)
            {
                throw new ArgumentException("ROLLUP requires at least one column.", nameof(columns));
            }
            string[] normalized = NormalizeColumns(columns);
            var elements = new IReadOnlyList<string>[normalized.Length];
            for (int i = 0; i < normalized.Length; i++)
            {
                elements[i] = new[] { normalized[i] };
            }
            return new GroupingTerm(GroupingTermKind.Rollup, elements, Array.Empty<GroupingTerm>());
        }

        public static GroupingTerm RollupComposite(IReadOnlyList<IReadOnlyList<string>> elements)
        {
            ArgumentNullException.ThrowIfNull(elements);
            if (elements.Count == 0)
            {
                throw new ArgumentException("ROLLUP requires at least one element.", nameof(elements));
            }
            return new GroupingTerm(GroupingTermKind.Rollup, NormalizeElements(elements), Array.Empty<GroupingTerm>());
        }

        public static GroupingTerm Cube(params string[] columns)
        {
            ArgumentNullException.ThrowIfNull(columns);
            if (columns.Length == 0)
            {
                throw new ArgumentException("CUBE requires at least one column.", nameof(columns));
            }
            string[] normalized = NormalizeColumns(columns);
            var elements = new IReadOnlyList<string>[normalized.Length];
            for (int i = 0; i < normalized.Length; i++)
            {
                elements[i] = new[] { normalized[i] };
            }
            return new GroupingTerm(GroupingTermKind.Cube, elements, Array.Empty<GroupingTerm>());
        }

        public static GroupingTerm CubeComposite(IReadOnlyList<IReadOnlyList<string>> elements)
        {
            ArgumentNullException.ThrowIfNull(elements);
            if (elements.Count == 0)
            {
                throw new ArgumentException("CUBE requires at least one element.", nameof(elements));
            }
            return new GroupingTerm(GroupingTermKind.Cube, NormalizeElements(elements), Array.Empty<GroupingTerm>());
        }

        public static GroupingTerm GroupingSets(params GroupingTerm[] nestedTerms)
        {
            ArgumentNullException.ThrowIfNull(nestedTerms);
            if (nestedTerms.Length == 0)
            {
                throw new ArgumentException("GROUPING SETS requires at least one term.", nameof(nestedTerms));
            }
            foreach (GroupingTerm term in nestedTerms)
            {
                ArgumentNullException.ThrowIfNull(term);
            }
            return new GroupingTerm(
                GroupingTermKind.GroupingSets,
                Array.Empty<IReadOnlyList<string>>(),
                nestedTerms.ToArray());
        }

        private static string[] NormalizeColumns(IEnumerable<string> columns)
        {
            var result = new List<string>();
            foreach (string col in columns)
            {
                if (string.IsNullOrWhiteSpace(col))
                {
                    throw new ArgumentException("Column name cannot be null or whitespace.", nameof(columns));
                }
                result.Add(col.Trim());
            }
            return result.ToArray();
        }

        private static IReadOnlyList<IReadOnlyList<string>> NormalizeElements(IReadOnlyList<IReadOnlyList<string>> elements)
        {
            var result = new IReadOnlyList<string>[elements.Count];
            for (int i = 0; i < elements.Count; i++)
            {
                IReadOnlyList<string> element = elements[i]
                    ?? throw new ArgumentException("Composite element cannot be null.", nameof(elements));
                if (element.Count == 0)
                {
                    throw new ArgumentException("Composite element must contain at least one column.", nameof(elements));
                }
                result[i] = NormalizeColumns(element);
            }
            return result;
        }
    }

    public sealed record ExpandedGroupingSet(IReadOnlyList<string> Columns, long GroupingId)
    {
        public bool IsGrandTotal => Columns.Count == 0;

        public bool ContainsColumn(string column)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(column);
            return Columns.Any(c => string.Equals(c, column.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        public string ToKey() =>
            string.Join(",", Columns.Select(c => c.ToUpperInvariant()).OrderBy(c => c, StringComparer.Ordinal));
    }

    public sealed class GroupingSetsExpander
    {
        private readonly int _maxExpandedSets;
        private readonly StringComparer _comparer;

        public GroupingSetsExpander(int maxExpandedSets = 1024, StringComparer? comparer = null)
        {
            if (maxExpandedSets <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxExpandedSets), "Maximum expanded sets must be positive.");
            }
            _maxExpandedSets = maxExpandedSets;
            _comparer = comparer ?? StringComparer.OrdinalIgnoreCase;
        }

        public IReadOnlyList<ExpandedGroupingSet> Expand(
            IReadOnlyList<GroupingTerm> terms,
            IReadOnlyList<string>? groupingIdColumns = null,
            bool deduplicate = true)
        {
            ArgumentNullException.ThrowIfNull(terms);
            if (terms.Count == 0)
            {
                return new[] { new ExpandedGroupingSet(Array.Empty<string>(), ComputeGroupingId(Array.Empty<string>(), groupingIdColumns)) };
            }

            List<List<string>> current = new() { new List<string>() };
            foreach (GroupingTerm term in terms)
            {
                ArgumentNullException.ThrowIfNull(term);
                List<List<string>> termSets = ExpandTerm(term);
                current = CrossProduct(current, termSets);
            }

            if (deduplicate)
            {
                current = DeduplicateSets(current);
            }

            var output = new List<ExpandedGroupingSet>(current.Count);
            foreach (List<string> set in current)
            {
                long id = ComputeGroupingId(set, groupingIdColumns);
                output.Add(new ExpandedGroupingSet(set.ToArray(), id));
            }
            return output;
        }

        public long ComputeGroupingId(IReadOnlyList<string> groupedColumns, IReadOnlyList<string>? idColumns)
        {
            ArgumentNullException.ThrowIfNull(groupedColumns);
            if (idColumns is null || idColumns.Count == 0)
            {
                return 0L;
            }
            if (idColumns.Count > 62)
            {
                throw new ArgumentException("GROUPING_ID supports at most 62 columns.", nameof(idColumns));
            }

            var present = new HashSet<string>(groupedColumns, _comparer);
            long mask = 0L;
            for (int i = 0; i < idColumns.Count; i++)
            {
                string col = idColumns[i];
                if (string.IsNullOrWhiteSpace(col))
                {
                    throw new ArgumentException("GROUPING_ID column name cannot be null or whitespace.", nameof(idColumns));
                }
                mask <<= 1;
                if (!present.Contains(col.Trim()))
                {
                    mask |= 1L;
                }
            }
            return mask;
        }

        public int ComputeGroupingIndicator(IReadOnlyList<string> groupedColumns, string targetColumn)
        {
            ArgumentNullException.ThrowIfNull(groupedColumns);
            ArgumentException.ThrowIfNullOrWhiteSpace(targetColumn);
            string trimmed = targetColumn.Trim();
            foreach (string col in groupedColumns)
            {
                if (_comparer.Equals(col, trimmed))
                {
                    return 0;
                }
            }
            return 1;
        }

        private List<List<string>> ExpandTerm(GroupingTerm term)
        {
            return term.Kind switch
            {
                GroupingTermKind.SingleSet => ExpandSingleSet(term),
                GroupingTermKind.Rollup => ExpandRollup(term),
                GroupingTermKind.Cube => ExpandCube(term),
                GroupingTermKind.GroupingSets => ExpandUnion(term),
                _ => throw new InvalidOperationException($"Unsupported grouping term kind: {term.Kind}.")
            };
        }

        private List<List<string>> ExpandSingleSet(GroupingTerm term)
        {
            if (term.Elements.Count == 0)
            {
                return new List<List<string>> { new() };
            }
            return new List<List<string>> { MergeDistinct(term.Elements[0], Array.Empty<string>()) };
        }

        private List<List<string>> ExpandRollup(GroupingTerm term)
        {
            var result = new List<List<string>>(term.Elements.Count + 1);
            for (int prefixLen = term.Elements.Count; prefixLen >= 0; prefixLen--)
            {
                var set = new List<string>();
                for (int i = 0; i < prefixLen; i++)
                {
                    AddDistinct(set, term.Elements[i]);
                }
                EnsureWithinLimit(result.Count + 1);
                result.Add(set);
            }
            return result;
        }

        private List<List<string>> ExpandCube(GroupingTerm term)
        {
            int count = term.Elements.Count;
            if (count >= 30)
            {
                throw new InvalidOperationException($"CUBE with {count} elements exceeds expansion limit of {_maxExpandedSets}.");
            }
            int total = 1 << count;
            EnsureWithinLimit(total);

            var result = new List<List<string>>(total);
            for (int mask = total - 1; mask >= 0; mask--)
            {
                var set = new List<string>();
                for (int bit = 0; bit < count; bit++)
                {
                    if ((mask & (1 << (count - 1 - bit))) != 0)
                    {
                        AddDistinct(set, term.Elements[bit]);
                    }
                }
                result.Add(set);
            }
            return result;
        }

        private List<List<string>> ExpandUnion(GroupingTerm term)
        {
            var combined = new List<List<string>>();
            foreach (GroupingTerm nested in term.NestedTerms)
            {
                List<List<string>> expanded = ExpandTerm(nested);
                EnsureWithinLimit(combined.Count + expanded.Count);
                combined.AddRange(expanded);
            }
            return combined;
        }

        private List<List<string>> CrossProduct(List<List<string>> left, List<List<string>> right)
        {
            long expected = (long)left.Count * right.Count;
            if (expected > _maxExpandedSets)
            {
                throw new InvalidOperationException(
                    $"Grouping set expansion produced {expected} sets, exceeding limit of {_maxExpandedSets}.");
            }

            var result = new List<List<string>>((int)expected);
            foreach (List<string> l in left)
            {
                foreach (List<string> r in right)
                {
                    result.Add(MergeDistinct(l, r));
                }
            }
            return result;
        }

        private List<List<string>> DeduplicateSets(List<List<string>> sets)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var unique = new List<List<string>>(sets.Count);
            foreach (List<string> set in sets)
            {
                string key = string.Join(
                    "\u001f",
                    set.Select(c => c.ToUpperInvariant()).OrderBy(c => c, StringComparer.Ordinal));
                if (seen.Add(key))
                {
                    unique.Add(set);
                }
            }
            return unique;
        }

        private List<string> MergeDistinct(IReadOnlyList<string> first, IReadOnlyList<string> second)
        {
            var merged = new List<string>(first.Count + second.Count);
            AddDistinct(merged, first);
            AddDistinct(merged, second);
            return merged;
        }

        private void AddDistinct(List<string> target, IReadOnlyList<string> source)
        {
            foreach (string col in source)
            {
                if (!target.Any(existing => _comparer.Equals(existing, col)))
                {
                    target.Add(col);
                }
            }
        }

        private void EnsureWithinLimit(int count)
        {
            if (count > _maxExpandedSets)
            {
                throw new InvalidOperationException(
                    $"Grouping set expansion exceeded maximum allowed limit of {_maxExpandedSets}.");
            }
        }
    }
}
