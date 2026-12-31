using System;
using System.Collections.Generic;
using System.Numerics;

namespace Strata.Core.Index.Bitmap;

public sealed class RoaringBitmapLite
{
    public const int ArrayToBitmapThreshold = 4096;
    private const int BitmapWordCount = 1024;
    private const int ContainerCapacity = 65536;

    private readonly List<ushort> _keys;
    private readonly List<Container> _containers;

    public RoaringBitmapLite()
    {
        _keys = new List<ushort>();
        _containers = new List<Container>();
    }

    private RoaringBitmapLite(List<ushort> keys, List<Container> containers)
    {
        _keys = keys;
        _containers = containers;
    }

    public long Cardinality
    {
        get
        {
            long total = 0;
            for (int i = 0; i < _containers.Count; i++)
            {
                total += _containers[i].Cardinality;
            }
            return total;
        }
    }

    public int ContainerCount => _keys.Count;

    public bool IsEmpty => _keys.Count == 0;

    public static RoaringBitmapLite FromValues(IEnumerable<uint> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var bitmap = new RoaringBitmapLite();
        foreach (uint value in values)
        {
            bitmap.Add(value);
        }
        return bitmap;
    }

    public bool Add(uint value)
    {
        ushort high = (ushort)(value >> 16);
        ushort low = (ushort)(value & 0xFFFF);
        int index = _keys.BinarySearch(high);
        if (index >= 0)
        {
            Container container = _containers[index];
            bool added = container.Add(low, out Container replacement);
            if (!ReferenceEquals(container, replacement))
            {
                _containers[index] = replacement;
            }
            return added;
        }

        int insertAt = ~index;
        var array = new ArrayContainer();
        array.Add(low, out _);
        _keys.Insert(insertAt, high);
        _containers.Insert(insertAt, array);
        return true;
    }

    public bool Remove(uint value)
    {
        ushort high = (ushort)(value >> 16);
        ushort low = (ushort)(value & 0xFFFF);
        int index = _keys.BinarySearch(high);
        if (index < 0)
        {
            return false;
        }

        Container container = _containers[index];
        bool removed = container.Remove(low, out Container? replacement);
        if (!removed)
        {
            return false;
        }

        if (replacement is null)
        {
            _keys.RemoveAt(index);
            _containers.RemoveAt(index);
        }
        else if (!ReferenceEquals(container, replacement))
        {
            _containers[index] = replacement;
        }

        return true;
    }

    public bool Contains(uint value)
    {
        ushort high = (ushort)(value >> 16);
        ushort low = (ushort)(value & 0xFFFF);
        int index = _keys.BinarySearch(high);
        return index >= 0 && _containers[index].Contains(low);
    }

    public void Clear()
    {
        _keys.Clear();
        _containers.Clear();
    }

    public RoaringBitmapLite Clone()
    {
        var keys = new List<ushort>(_keys);
        var containers = new List<Container>(_containers.Count);
        for (int i = 0; i < _containers.Count; i++)
        {
            containers.Add(_containers[i].Clone());
        }
        return new RoaringBitmapLite(keys, containers);
    }

    public RoaringBitmapLite And(RoaringBitmapLite other)
    {
        ArgumentNullException.ThrowIfNull(other);
        var keys = new List<ushort>();
        var containers = new List<Container>();
        int i = 0;
        int j = 0;

        while (i < _keys.Count && j < other._keys.Count)
        {
            ushort k1 = _keys[i];
            ushort k2 = other._keys[j];
            if (k1 == k2)
            {
                Container? result = _containers[i].And(other._containers[j]);
                if (result is not null && result.Cardinality > 0)
                {
                    keys.Add(k1);
                    containers.Add(result);
                }
                i++;
                j++;
            }
            else if (k1 < k2)
            {
                i++;
            }
            else
            {
                j++;
            }
        }

        return new RoaringBitmapLite(keys, containers);
    }

    public RoaringBitmapLite Or(RoaringBitmapLite other)
    {
        ArgumentNullException.ThrowIfNull(other);
        var keys = new List<ushort>();
        var containers = new List<Container>();
        int i = 0;
        int j = 0;

        while (i < _keys.Count && j < other._keys.Count)
        {
            ushort k1 = _keys[i];
            ushort k2 = other._keys[j];
            if (k1 == k2)
            {
                keys.Add(k1);
                containers.Add(_containers[i].Or(other._containers[j]));
                i++;
                j++;
            }
            else if (k1 < k2)
            {
                keys.Add(k1);
                containers.Add(_containers[i].Clone());
                i++;
            }
            else
            {
                keys.Add(k2);
                containers.Add(other._containers[j].Clone());
                j++;
            }
        }

        while (i < _keys.Count)
        {
            keys.Add(_keys[i]);
            containers.Add(_containers[i].Clone());
            i++;
        }

        while (j < other._keys.Count)
        {
            keys.Add(other._keys[j]);
            containers.Add(other._containers[j].Clone());
            j++;
        }

        return new RoaringBitmapLite(keys, containers);
    }

    public RoaringBitmapLite AndNot(RoaringBitmapLite other)
    {
        ArgumentNullException.ThrowIfNull(other);
        var keys = new List<ushort>();
        var containers = new List<Container>();
        int i = 0;
        int j = 0;

        while (i < _keys.Count && j < other._keys.Count)
        {
            ushort k1 = _keys[i];
            ushort k2 = other._keys[j];
            if (k1 == k2)
            {
                Container? result = _containers[i].AndNot(other._containers[j]);
                if (result is not null && result.Cardinality > 0)
                {
                    keys.Add(k1);
                    containers.Add(result);
                }
                i++;
                j++;
            }
            else if (k1 < k2)
            {
                keys.Add(k1);
                containers.Add(_containers[i].Clone());
                i++;
            }
            else
            {
                j++;
            }
        }

        while (i < _keys.Count)
        {
            keys.Add(_keys[i]);
            containers.Add(_containers[i].Clone());
            i++;
        }

        return new RoaringBitmapLite(keys, containers);
    }

    public RoaringBitmapLite Xor(RoaringBitmapLite other)
    {
        ArgumentNullException.ThrowIfNull(other);
        var keys = new List<ushort>();
        var containers = new List<Container>();
        int i = 0;
        int j = 0;

        while (i < _keys.Count && j < other._keys.Count)
        {
            ushort k1 = _keys[i];
            ushort k2 = other._keys[j];
            if (k1 == k2)
            {
                Container? result = _containers[i].Xor(other._containers[j]);
                if (result is not null && result.Cardinality > 0)
                {
                    keys.Add(k1);
                    containers.Add(result);
                }
                i++;
                j++;
            }
            else if (k1 < k2)
            {
                keys.Add(k1);
                containers.Add(_containers[i].Clone());
                i++;
            }
            else
            {
                keys.Add(k2);
                containers.Add(other._containers[j].Clone());
                j++;
            }
        }

        while (i < _keys.Count)
        {
            keys.Add(_keys[i]);
            containers.Add(_containers[i].Clone());
            i++;
        }

        while (j < other._keys.Count)
        {
            keys.Add(other._keys[j]);
            containers.Add(other._containers[j].Clone());
            j++;
        }

        return new RoaringBitmapLite(keys, containers);
    }

    public IEnumerable<uint> EnumerateValues()
    {
        for (int i = 0; i < _keys.Count; i++)
        {
            uint high = (uint)_keys[i] << 16;
            foreach (ushort low in _containers[i].EnumerateLow())
            {
                yield return high | low;
            }
        }
    }

    public uint[] ToArray()
    {
        var result = new uint[Cardinality];
        int offset = 0;
        foreach (uint value in EnumerateValues())
        {
            result[offset++] = value;
        }
        return result;
    }

    public long EstimateSizeBytes()
    {
        long bytes = _keys.Count * sizeof(ushort);
        for (int i = 0; i < _containers.Count; i++)
        {
            bytes += _containers[i].SizeInBytes;
        }
        return bytes;
    }

    public (int ArrayContainers, int BitmapContainers) GetContainerStats()
    {
        int arrays = 0;
        int bitmaps = 0;
        for (int i = 0; i < _containers.Count; i++)
        {
            if (_containers[i] is ArrayContainer)
            {
                arrays++;
            }
            else
            {
                bitmaps++;
            }
        }
        return (arrays, bitmaps);
    }

    private abstract class Container
    {
        public abstract int Cardinality { get; }
        public abstract int SizeInBytes { get; }
        public abstract bool Add(ushort value, out Container replacement);
        public abstract bool Remove(ushort value, out Container? replacement);
        public abstract bool Contains(ushort value);
        public abstract Container Clone();
        public abstract IEnumerable<ushort> EnumerateLow();
        public abstract Container? And(Container other);
        public abstract Container Or(Container other);
        public abstract Container? AndNot(Container other);
        public abstract Container? Xor(Container other);

        protected static Container FromBitmapIfCompact(BitmapContainer bitmap)
        {
            return bitmap.Cardinality <= ArrayToBitmapThreshold ? bitmap.ToArrayContainer() : bitmap;
        }
    }

    private sealed class ArrayContainer : Container
    {
        private readonly List<ushort> _values;

        public ArrayContainer()
        {
            _values = new List<ushort>();
        }

        public ArrayContainer(List<ushort> values)
        {
            _values = values;
        }

        public override int Cardinality => _values.Count;

        public override int SizeInBytes => _values.Count * sizeof(ushort);

        public override bool Add(ushort value, out Container replacement)
        {
            int index = _values.BinarySearch(value);
            if (index >= 0)
            {
                replacement = this;
                return false;
            }

            if (_values.Count >= ArrayToBitmapThreshold)
            {
                BitmapContainer bitmap = ToBitmapContainer();
                bitmap.Add(value, out replacement);
                return true;
            }

            _values.Insert(~index, value);
            replacement = this;
            return true;
        }

        public override bool Remove(ushort value, out Container? replacement)
        {
            int index = _values.BinarySearch(value);
            if (index < 0)
            {
                replacement = this;
                return false;
            }

            _values.RemoveAt(index);
            replacement = _values.Count == 0 ? null : this;
            return true;
        }

        public override bool Contains(ushort value) => _values.BinarySearch(value) >= 0;

        public override Container Clone() => new ArrayContainer(new List<ushort>(_values));

        public override IEnumerable<ushort> EnumerateLow() => _values;

        public BitmapContainer ToBitmapContainer()
        {
            var words = new ulong[BitmapWordCount];
            for (int i = 0; i < _values.Count; i++)
            {
                ushort v = _values[i];
                words[v >> 6] |= 1UL << (v & 63);
            }
            return new BitmapContainer(words, _values.Count);
        }

        public override Container? And(Container other)
        {
            if (other is ArrayContainer arrayOther)
            {
                var result = new List<ushort>();
                int i = 0;
                int j = 0;
                while (i < _values.Count && j < arrayOther._values.Count)
                {
                    ushort a = _values[i];
                    ushort b = arrayOther._values[j];
                    if (a == b)
                    {
                        result.Add(a);
                        i++;
                        j++;
                    }
                    else if (a < b)
                    {
                        i++;
                    }
                    else
                    {
                        j++;
                    }
                }
                return result.Count == 0 ? null : new ArrayContainer(result);
            }

            var bitmapOther = (BitmapContainer)other;
            var filtered = new List<ushort>();
            for (int i = 0; i < _values.Count; i++)
            {
                if (bitmapOther.Contains(_values[i]))
                {
                    filtered.Add(_values[i]);
                }
            }
            return filtered.Count == 0 ? null : new ArrayContainer(filtered);
        }

        public override Container Or(Container other)
        {
            if (other is BitmapContainer bitmapOther)
            {
                return bitmapOther.Or(this);
            }

            var arrayOther = (ArrayContainer)other;
            var merged = new List<ushort>(_values.Count + arrayOther._values.Count);
            int i = 0;
            int j = 0;
            while (i < _values.Count && j < arrayOther._values.Count)
            {
                ushort a = _values[i];
                ushort b = arrayOther._values[j];
                if (a == b)
                {
                    merged.Add(a);
                    i++;
                    j++;
                }
                else if (a < b)
                {
                    merged.Add(a);
                    i++;
                }
                else
                {
                    merged.Add(b);
                    j++;
                }
            }
            while (i < _values.Count)
            {
                merged.Add(_values[i++]);
            }
            while (j < arrayOther._values.Count)
            {
                merged.Add(arrayOther._values[j++]);
            }

            if (merged.Count > ArrayToBitmapThreshold)
            {
                return new ArrayContainer(merged).ToBitmapContainer();
            }
            return new ArrayContainer(merged);
        }

        public override Container? AndNot(Container other)
        {
            var result = new List<ushort>(_values.Count);
            if (other is ArrayContainer arrayOther)
            {
                int i = 0;
                int j = 0;
                while (i < _values.Count && j < arrayOther._values.Count)
                {
                    ushort a = _values[i];
                    ushort b = arrayOther._values[j];
                    if (a == b)
                    {
                        i++;
                        j++;
                    }
                    else if (a < b)
                    {
                        result.Add(a);
                        i++;
                    }
                    else
                    {
                        j++;
                    }
                }
                while (i < _values.Count)
                {
                    result.Add(_values[i++]);
                }
            }
            else
            {
                var bitmapOther = (BitmapContainer)other;
                for (int i = 0; i < _values.Count; i++)
                {
                    if (!bitmapOther.Contains(_values[i]))
                    {
                        result.Add(_values[i]);
                    }
                }
            }

            return result.Count == 0 ? null : new ArrayContainer(result);
        }

        public override Container? Xor(Container other)
        {
            if (other is BitmapContainer bitmapOther)
            {
                return bitmapOther.Xor(this);
            }

            var arrayOther = (ArrayContainer)other;
            var result = new List<ushort>();
            int i = 0;
            int j = 0;
            while (i < _values.Count && j < arrayOther._values.Count)
            {
                ushort a = _values[i];
                ushort b = arrayOther._values[j];
                if (a == b)
                {
                    i++;
                    j++;
                }
                else if (a < b)
                {
                    result.Add(a);
                    i++;
                }
                else
                {
                    result.Add(b);
                    j++;
                }
            }
            while (i < _values.Count)
            {
                result.Add(_values[i++]);
            }
            while (j < arrayOther._values.Count)
            {
                result.Add(arrayOther._values[j++]);
            }

            if (result.Count == 0)
            {
                return null;
            }
            return result.Count > ArrayToBitmapThreshold
                ? new ArrayContainer(result).ToBitmapContainer()
                : new ArrayContainer(result);
        }
    }

    private sealed class BitmapContainer : Container
    {
        private readonly ulong[] _words;
        private int _cardinality;

        public BitmapContainer(ulong[] words, int cardinality)
        {
            _words = words;
            _cardinality = cardinality;
        }

        public override int Cardinality => _cardinality;

        public override int SizeInBytes => BitmapWordCount * sizeof(ulong);

        public override bool Add(ushort value, out Container replacement)
        {
            int wordIndex = value >> 6;
            ulong mask = 1UL << (value & 63);
            if ((_words[wordIndex] & mask) != 0)
            {
                replacement = this;
                return false;
            }

            _words[wordIndex] |= mask;
            _cardinality++;
            replacement = this;
            return true;
        }

        public override bool Remove(ushort value, out Container? replacement)
        {
            int wordIndex = value >> 6;
            ulong mask = 1UL << (value & 63);
            if ((_words[wordIndex] & mask) == 0)
            {
                replacement = this;
                return false;
            }

            _words[wordIndex] &= ~mask;
            _cardinality--;
            if (_cardinality == 0)
            {
                replacement = null;
            }
            else if (_cardinality <= ArrayToBitmapThreshold)
            {
                replacement = ToArrayContainer();
            }
            else
            {
                replacement = this;
            }
            return true;
        }

        public override bool Contains(ushort value)
        {
            return (_words[value >> 6] & (1UL << (value & 63))) != 0;
        }

        public override Container Clone()
        {
            var copy = new ulong[BitmapWordCount];
            Array.Copy(_words, copy, BitmapWordCount);
            return new BitmapContainer(copy, _cardinality);
        }

        public override IEnumerable<ushort> EnumerateLow()
        {
            for (int w = 0; w < BitmapWordCount; w++)
            {
                ulong word = _words[w];
                while (word != 0)
                {
                    int bit = BitOperations.TrailingZeroCount(word);
                    yield return (ushort)((w << 6) + bit);
                    word &= word - 1;
                }
            }
        }

        public ArrayContainer ToArrayContainer()
        {
            var values = new List<ushort>(_cardinality);
            foreach (ushort low in EnumerateLow())
            {
                values.Add(low);
            }
            return new ArrayContainer(values);
        }

        public override Container? And(Container other)
        {
            if (other is ArrayContainer arrayOther)
            {
                return arrayOther.And(this);
            }

            var bitmapOther = (BitmapContainer)other;
            var words = new ulong[BitmapWordCount];
            int count = 0;
            for (int i = 0; i < BitmapWordCount; i++)
            {
                ulong w = _words[i] & bitmapOther._words[i];
                words[i] = w;
                count += BitOperations.PopCount(w);
            }

            return count == 0 ? null : FromBitmapIfCompact(new BitmapContainer(words, count));
        }

        public override Container Or(Container other)
        {
            var words = new ulong[BitmapWordCount];
            Array.Copy(_words, words, BitmapWordCount);
            int count = _cardinality;

            if (other is ArrayContainer arrayOther)
            {
                foreach (ushort v in arrayOther.EnumerateLow())
                {
                    int wordIndex = v >> 6;
                    ulong mask = 1UL << (v & 63);
                    if ((words[wordIndex] & mask) == 0)
                    {
                        words[wordIndex] |= mask;
                        count++;
                    }
                }
                return new BitmapContainer(words, count);
            }

            var bitmapOther = (BitmapContainer)other;
            count = 0;
            for (int i = 0; i < BitmapWordCount; i++)
            {
                ulong w = words[i] | bitmapOther._words[i];
                words[i] = w;
                count += BitOperations.PopCount(w);
            }
            return new BitmapContainer(words, count);
        }

        public override Container? AndNot(Container other)
        {
            var words = new ulong[BitmapWordCount];
            Array.Copy(_words, words, BitmapWordCount);
            int count = _cardinality;

            if (other is ArrayContainer arrayOther)
            {
                foreach (ushort v in arrayOther.EnumerateLow())
                {
                    int wordIndex = v >> 6;
                    ulong mask = 1UL << (v & 63);
                    if ((words[wordIndex] & mask) != 0)
                    {
                        words[wordIndex] &= ~mask;
                        count--;
                    }
                }
            }
            else
            {
                var bitmapOther = (BitmapContainer)other;
                count = 0;
                for (int i = 0; i < BitmapWordCount; i++)
                {
                    ulong w = words[i] & ~bitmapOther._words[i];
                    words[i] = w;
                    count += BitOperations.PopCount(w);
                }
            }

            return count == 0 ? null : FromBitmapIfCompact(new BitmapContainer(words, count));
        }

        public override Container? Xor(Container other)
        {
            var words = new ulong[BitmapWordCount];
            Array.Copy(_words, words, BitmapWordCount);
            int count = _cardinality;

            if (other is ArrayContainer arrayOther)
            {
                foreach (ushort v in arrayOther.EnumerateLow())
                {
                    int wordIndex = v >> 6;
                    ulong mask = 1UL << (v & 63);
                    if ((words[wordIndex] & mask) != 0)
                    {
                        words[wordIndex] &= ~mask;
                        count--;
                    }
                    else
                    {
                        words[wordIndex] |= mask;
                        count++;
                    }
                }
            }
            else
            {
                var bitmapOther = (BitmapContainer)other;
                count = 0;
                for (int i = 0; i < BitmapWordCount; i++)
                {
                    ulong w = words[i] ^ bitmapOther._words[i];
                    words[i] = w;
                    count += BitOperations.PopCount(w);
                }
            }

            if (count == 0)
            {
                return null;
            }
            if (count > ContainerCapacity)
            {
                count = ContainerCapacity;
            }
            return FromBitmapIfCompact(new BitmapContainer(words, count));
        }
    }
}
