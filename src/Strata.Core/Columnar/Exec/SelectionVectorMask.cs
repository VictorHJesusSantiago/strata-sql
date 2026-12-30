using System;
using System.Collections.Generic;
using System.Numerics;

namespace Strata.Core.Columnar.Exec
{
    public sealed class SelectionVectorMask
    {
        private readonly ulong[] _words;
        private int[]? _cachedIndices;
        private int _selectedCount;

        public SelectionVectorMask(int rowCount, bool allSelected = false)
        {
            if (rowCount < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(rowCount), "Row count cannot be negative.");
            }

            RowCount = rowCount;
            int wordCount = (rowCount + 63) >> 6;
            _words = new ulong[wordCount];

            if (allSelected && rowCount > 0)
            {
                Array.Fill(_words, ulong.MaxValue);
                MaskTailWord();
                _selectedCount = rowCount;
            }
        }

        private SelectionVectorMask(int rowCount, ulong[] words, int selectedCount)
        {
            RowCount = rowCount;
            _words = words;
            _selectedCount = selectedCount;
        }

        public int RowCount { get; }

        public int SelectedCount => _selectedCount;

        public bool IsEmpty => _selectedCount == 0;

        public bool IsFull => _selectedCount == RowCount;

        public double Selectivity => RowCount == 0 ? 0.0 : (double)_selectedCount / RowCount;

        public static SelectionVectorMask FromIndices(int rowCount, ReadOnlySpan<int> indices, bool deduplicateAndSort = true)
        {
            SelectionVectorMask mask = new SelectionVectorMask(rowCount, false);
            if (indices.Length == 0)
            {
                return mask;
            }

            for (int i = 0; i < indices.Length; i++)
            {
                int idx = indices[i];
                if (idx < 0 || idx >= rowCount)
                {
                    throw new ArgumentOutOfRangeException(nameof(indices), $"Row index {idx} is outside [0, {rowCount}).");
                }

                mask.Select(idx);
            }

            if (deduplicateAndSort)
            {
                mask.RebuildCachedIndices();
            }

            return mask;
        }

        public static SelectionVectorMask FromBitmask(int rowCount, ReadOnlySpan<ulong> words)
        {
            if (rowCount < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(rowCount), "Row count cannot be negative.");
            }

            int requiredWords = (rowCount + 63) >> 6;
            if (words.Length < requiredWords)
            {
                throw new ArgumentException($"Expected at least {requiredWords} bitmask words for {rowCount} rows.", nameof(words));
            }

            ulong[] copy = new ulong[requiredWords];
            words.Slice(0, requiredWords).CopyTo(copy);
            SelectionVectorMask mask = new SelectionVectorMask(rowCount, copy, 0);
            mask.MaskTailWord();
            mask._selectedCount = CountBits(mask._words);
            return mask;
        }

        public bool Select(int rowIndex)
        {
            ValidateRowIndex(rowIndex);
            int wordIndex = rowIndex >> 6;
            ulong bit = 1UL << (rowIndex & 63);
            if ((_words[wordIndex] & bit) != 0)
            {
                return false;
            }

            _words[wordIndex] |= bit;
            _selectedCount++;
            _cachedIndices = null;
            return true;
        }

        public bool Deselect(int rowIndex)
        {
            ValidateRowIndex(rowIndex);
            int wordIndex = rowIndex >> 6;
            ulong bit = 1UL << (rowIndex & 63);
            if ((_words[wordIndex] & bit) == 0)
            {
                return false;
            }

            _words[wordIndex] &= ~bit;
            _selectedCount--;
            _cachedIndices = null;
            return true;
        }

        public bool IsSelected(int rowIndex)
        {
            ValidateRowIndex(rowIndex);
            int wordIndex = rowIndex >> 6;
            ulong bit = 1UL << (rowIndex & 63);
            return (_words[wordIndex] & bit) != 0;
        }

        public ReadOnlySpan<int> GetSelectedIndices()
        {
            if (_cachedIndices is null)
            {
                RebuildCachedIndices();
            }

            return _cachedIndices!;
        }

        public void CopyBitmaskTo(Span<ulong> destination)
        {
            if (destination.Length < _words.Length)
            {
                throw new ArgumentException($"Destination buffer must hold at least {_words.Length} words.", nameof(destination));
            }

            _words.AsSpan().CopyTo(destination);
        }

        public SelectionVectorMask Intersect(SelectionVectorMask other)
        {
            ValidateCompatible(other);
            ulong[] result = new ulong[_words.Length];
            int count = 0;
            for (int i = 0; i < result.Length; i++)
            {
                ulong word = _words[i] & other._words[i];
                result[i] = word;
                count += BitOperations.PopCount(word);
            }

            return new SelectionVectorMask(RowCount, result, count);
        }

        public SelectionVectorMask Union(SelectionVectorMask other)
        {
            ValidateCompatible(other);
            ulong[] result = new ulong[_words.Length];
            int count = 0;
            for (int i = 0; i < result.Length; i++)
            {
                ulong word = _words[i] | other._words[i];
                result[i] = word;
                count += BitOperations.PopCount(word);
            }

            return new SelectionVectorMask(RowCount, result, count);
        }

        public SelectionVectorMask Difference(SelectionVectorMask other)
        {
            ValidateCompatible(other);
            ulong[] result = new ulong[_words.Length];
            int count = 0;
            for (int i = 0; i < result.Length; i++)
            {
                ulong word = _words[i] & ~other._words[i];
                result[i] = word;
                count += BitOperations.PopCount(word);
            }

            return new SelectionVectorMask(RowCount, result, count);
        }

        public SelectionVectorMask Invert()
        {
            ulong[] result = new ulong[_words.Length];
            for (int i = 0; i < result.Length; i++)
            {
                result[i] = ~_words[i];
            }

            SelectionVectorMask inverted = new SelectionVectorMask(RowCount, result, 0);
            inverted.MaskTailWord();
            inverted._selectedCount = RowCount - _selectedCount;
            return inverted;
        }

        public int Compact<T>(ReadOnlySpan<T> source, Span<T> destination)
        {
            if (source.Length != RowCount)
            {
                throw new ArgumentException($"Source length ({source.Length}) must equal RowCount ({RowCount}).", nameof(source));
            }

            if (destination.Length < _selectedCount)
            {
                throw new ArgumentException($"Destination length ({destination.Length}) must be at least SelectedCount ({_selectedCount}).", nameof(destination));
            }

            ReadOnlySpan<int> indices = GetSelectedIndices();
            for (int i = 0; i < indices.Length; i++)
            {
                destination[i] = source[indices[i]];
            }

            return indices.Length;
        }

        public SelectionVectorMask Slice(int startRow, int length)
        {
            if (startRow < 0 || length < 0 || startRow + length > RowCount)
            {
                throw new ArgumentOutOfRangeException(nameof(length), "Slice range is outside mask bounds.");
            }

            SelectionVectorMask sliced = new SelectionVectorMask(length, false);
            int endRow = startRow + length;
            ReadOnlySpan<int> indices = GetSelectedIndices();
            for (int i = 0; i < indices.Length; i++)
            {
                int idx = indices[i];
                if (idx >= startRow && idx < endRow)
                {
                    sliced.Select(idx - startRow);
                }
            }

            return sliced;
        }

        public List<int> ToList()
        {
            ReadOnlySpan<int> indices = GetSelectedIndices();
            List<int> list = new List<int>(indices.Length);
            for (int i = 0; i < indices.Length; i++)
            {
                list.Add(indices[i]);
            }

            return list;
        }

        private void RebuildCachedIndices()
        {
            int[] indices = new int[_selectedCount];
            int pos = 0;
            for (int wordIndex = 0; wordIndex < _words.Length; wordIndex++)
            {
                ulong word = _words[wordIndex];
                int baseRow = wordIndex << 6;
                while (word != 0)
                {
                    int bitIndex = BitOperations.TrailingZeroCount(word);
                    indices[pos++] = baseRow + bitIndex;
                    word &= word - 1;
                }
            }

            _cachedIndices = indices;
        }

        private void MaskTailWord()
        {
            int remainder = RowCount & 63;
            if (remainder != 0 && _words.Length > 0)
            {
                ulong tailMask = (1UL << remainder) - 1UL;
                _words[_words.Length - 1] &= tailMask;
            }
        }

        private void ValidateRowIndex(int rowIndex)
        {
            if (rowIndex < 0 || rowIndex >= RowCount)
            {
                throw new ArgumentOutOfRangeException(nameof(rowIndex), $"Row index {rowIndex} is outside [0, {RowCount}).");
            }
        }

        private void ValidateCompatible(SelectionVectorMask other)
        {
            ArgumentNullException.ThrowIfNull(other);
            if (other.RowCount != RowCount)
            {
                throw new ArgumentException($"Mask row counts must match ({RowCount} vs {other.RowCount}).", nameof(other));
            }
        }

        private static int CountBits(ulong[] words)
        {
            int total = 0;
            for (int i = 0; i < words.Length; i++)
            {
                total += BitOperations.PopCount(words[i]);
            }

            return total;
        }
    }
}
