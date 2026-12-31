using System;
using System.Collections.Generic;

namespace Strata.Core.Index.Hash
{
    public sealed record LinearBucketSnapshot(
        int BucketIndex,
        int PrimaryCount,
        int OverflowCount,
        int OverflowChainLength);

    public sealed class LinearHashingDirectory
    {
        private sealed record LinearEntry(ulong HashCode, byte[] Key, long RecordId);

        private readonly int _initialBucketCount;
        private readonly int _bucketCapacity;
        private readonly double _highLoadThreshold;
        private readonly double _lowLoadThreshold;
        private readonly Func<byte[], ulong> _hasher;
        private readonly List<List<LinearEntry>> _buckets = new List<List<LinearEntry>>();
        private int _level;
        private int _splitPointer;
        private int _count;
        private int _splitCount;
        private int _mergeCount;

        public LinearHashingDirectory(
            int initialBucketCount = 4,
            int bucketCapacity = 4,
            double highLoadThreshold = 0.80,
            double lowLoadThreshold = 0.40,
            Func<byte[], ulong>? hasher = null)
        {
            if (initialBucketCount < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(initialBucketCount), "Initial bucket count must be at least 1.");
            }
            if (bucketCapacity < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(bucketCapacity), "Bucket capacity must be at least 1.");
            }
            if (highLoadThreshold <= 0.0 || highLoadThreshold > 1.0)
            {
                throw new ArgumentOutOfRangeException(nameof(highLoadThreshold), "High load threshold must be in (0, 1].");
            }
            if (lowLoadThreshold < 0.0 || lowLoadThreshold >= highLoadThreshold)
            {
                throw new ArgumentOutOfRangeException(nameof(lowLoadThreshold), "Low load threshold must be in [0, highLoadThreshold).");
            }

            _initialBucketCount = initialBucketCount;
            _bucketCapacity = bucketCapacity;
            _highLoadThreshold = highLoadThreshold;
            _lowLoadThreshold = lowLoadThreshold;
            _hasher = hasher ?? ExtendibleHashIndex.DefaultHash;

            for (int i = 0; i < initialBucketCount; i++)
            {
                _buckets.Add(new List<LinearEntry>());
            }
        }

        public int InitialBucketCount => _initialBucketCount;
        public int BucketCapacity => _bucketCapacity;
        public double HighLoadThreshold => _highLoadThreshold;
        public double LowLoadThreshold => _lowLoadThreshold;
        public int Level => _level;
        public int SplitPointer => _splitPointer;
        public int BucketCount => _buckets.Count;
        public int Count => _count;
        public int SplitCount => _splitCount;
        public int MergeCount => _mergeCount;

        public double LoadFactor => (double)_count / (_buckets.Count * _bucketCapacity);

        public int ResolveBucketIndex(ulong hash)
        {
            int levelSpan = _initialBucketCount * (1 << _level);
            int index = (int)(hash % (ulong)levelSpan);
            if (index < _splitPointer)
            {
                index = (int)(hash % (ulong)(levelSpan * 2));
            }
            return index;
        }

        public void Insert(byte[] key, long recordId)
        {
            if (key is null)
            {
                throw new ArgumentNullException(nameof(key));
            }

            ulong hash = _hasher(key);
            int bucketIndex = ResolveBucketIndex(hash);
            var bucket = _buckets[bucketIndex];

            for (int i = 0; i < bucket.Count; i++)
            {
                if (bucket[i].Key.AsSpan().SequenceEqual(key.AsSpan()))
                {
                    throw new InvalidOperationException("Duplicate key cannot be inserted into linear hash directory.");
                }
            }

            bucket.Add(new LinearEntry(hash, (byte[])key.Clone(), recordId));
            _count++;

            if (LoadFactor > _highLoadThreshold)
            {
                PerformSplit();
            }
        }

        public bool Upsert(byte[] key, long recordId)
        {
            if (key is null)
            {
                throw new ArgumentNullException(nameof(key));
            }

            ulong hash = _hasher(key);
            int bucketIndex = ResolveBucketIndex(hash);
            var bucket = _buckets[bucketIndex];

            for (int i = 0; i < bucket.Count; i++)
            {
                if (bucket[i].Key.AsSpan().SequenceEqual(key.AsSpan()))
                {
                    bucket[i] = new LinearEntry(hash, bucket[i].Key, recordId);
                    return false;
                }
            }

            bucket.Add(new LinearEntry(hash, (byte[])key.Clone(), recordId));
            _count++;
            if (LoadFactor > _highLoadThreshold)
            {
                PerformSplit();
            }
            return true;
        }

        public bool TryGet(byte[] key, out long recordId)
        {
            if (key is null)
            {
                throw new ArgumentNullException(nameof(key));
            }

            ulong hash = _hasher(key);
            var bucket = _buckets[ResolveBucketIndex(hash)];
            for (int i = 0; i < bucket.Count; i++)
            {
                if (bucket[i].Key.AsSpan().SequenceEqual(key.AsSpan()))
                {
                    recordId = bucket[i].RecordId;
                    return true;
                }
            }

            recordId = 0;
            return false;
        }

        public bool ContainsKey(byte[] key)
        {
            return TryGet(key, out _);
        }

        public bool Remove(byte[] key)
        {
            if (key is null)
            {
                throw new ArgumentNullException(nameof(key));
            }

            ulong hash = _hasher(key);
            var bucket = _buckets[ResolveBucketIndex(hash)];
            for (int i = 0; i < bucket.Count; i++)
            {
                if (bucket[i].Key.AsSpan().SequenceEqual(key.AsSpan()))
                {
                    bucket.RemoveAt(i);
                    _count--;
                    while (_buckets.Count > _initialBucketCount && LoadFactor < _lowLoadThreshold)
                    {
                        TryMerge();
                    }
                    return true;
                }
            }

            return false;
        }

        public void ForceSplit()
        {
            PerformSplit();
        }

        public bool TryMerge()
        {
            if (_buckets.Count <= _initialBucketCount)
            {
                return false;
            }

            if (_splitPointer == 0)
            {
                _level--;
                _splitPointer = (_initialBucketCount * (1 << _level)) - 1;
            }
            else
            {
                _splitPointer--;
            }

            int tailIndex = _buckets.Count - 1;
            var tailBucket = _buckets[tailIndex];
            _buckets.RemoveAt(tailIndex);
            _buckets[_splitPointer].AddRange(tailBucket);
            _mergeCount++;
            return true;
        }

        public int GetOverflowChainLength(int bucketIndex)
        {
            if (bucketIndex < 0 || bucketIndex >= _buckets.Count)
            {
                throw new ArgumentOutOfRangeException(nameof(bucketIndex), "Bucket index out of range.");
            }

            int entryCount = _buckets[bucketIndex].Count;
            if (entryCount <= _bucketCapacity)
            {
                return 0;
            }
            int overflowItems = entryCount - _bucketCapacity;
            return (overflowItems + _bucketCapacity - 1) / _bucketCapacity;
        }

        public IReadOnlyList<LinearBucketSnapshot> GetBucketSnapshots()
        {
            var snapshots = new List<LinearBucketSnapshot>(_buckets.Count);
            for (int i = 0; i < _buckets.Count; i++)
            {
                int total = _buckets[i].Count;
                int primary = Math.Min(total, _bucketCapacity);
                int overflow = Math.Max(0, total - _bucketCapacity);
                int chainLength = overflow == 0 ? 0 : (overflow + _bucketCapacity - 1) / _bucketCapacity;
                snapshots.Add(new LinearBucketSnapshot(i, primary, overflow, chainLength));
            }
            return snapshots;
        }

        public void Clear()
        {
            _buckets.Clear();
            for (int i = 0; i < _initialBucketCount; i++)
            {
                _buckets.Add(new List<LinearEntry>());
            }
            _level = 0;
            _splitPointer = 0;
            _count = 0;
        }

        private void PerformSplit()
        {
            int levelSpan = _initialBucketCount * (1 << _level);
            int splitBucketIndex = _splitPointer;
            var newBucket = new List<LinearEntry>();
            _buckets.Add(newBucket);

            var oldBucket = _buckets[splitBucketIndex];
            var retained = new List<LinearEntry>(oldBucket.Count);
            int nextSpan = levelSpan * 2;

            for (int i = 0; i < oldBucket.Count; i++)
            {
                var entry = oldBucket[i];
                int target = (int)(entry.HashCode % (ulong)nextSpan);
                if (target == splitBucketIndex)
                {
                    retained.Add(entry);
                }
                else
                {
                    newBucket.Add(entry);
                }
            }

            oldBucket.Clear();
            oldBucket.AddRange(retained);

            _splitPointer++;
            if (_splitPointer == levelSpan)
            {
                _splitPointer = 0;
                _level++;
            }
            _splitCount++;
        }
    }
}
