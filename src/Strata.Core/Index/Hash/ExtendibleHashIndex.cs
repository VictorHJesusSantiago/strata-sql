using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Index.Hash
{
    public sealed record ExtendibleBucketSnapshot(
        int BucketId,
        int LocalDepth,
        int EntryCount,
        int OverflowCount,
        int DirectoryReferenceCount);

    public sealed class ExtendibleHashIndex
    {
        private sealed class HashBucket
        {
            public int BucketId { get; }
            public int LocalDepth { get; set; }
            public List<KeyEntry> Entries { get; } = new List<KeyEntry>();

            public HashBucket(int bucketId, int localDepth)
            {
                BucketId = bucketId;
                LocalDepth = localDepth;
            }
        }

        private sealed record KeyEntry(ulong HashCode, byte[] Key, long RecordId);

        private readonly int _bucketCapacity;
        private readonly int _initialGlobalDepth;
        private readonly int _maxGlobalDepth;
        private readonly Func<byte[], ulong> _hasher;
        private readonly BucketSplitCoordinator? _coordinator;
        private readonly Dictionary<int, HashBucket> _buckets = new Dictionary<int, HashBucket>();
        private HashBucket[] _directory;
        private int _globalDepth;
        private int _nextBucketId;
        private int _count;
        private int _splitCount;
        private int _mergeCount;
        private int _directoryDoublingCount;

        public ExtendibleHashIndex(
            int bucketCapacity = 4,
            int initialGlobalDepth = 2,
            int maxGlobalDepth = 16,
            Func<byte[], ulong>? hasher = null,
            BucketSplitCoordinator? coordinator = null)
        {
            if (bucketCapacity < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(bucketCapacity), "Bucket capacity must be at least 1.");
            }
            if (initialGlobalDepth < 1 || initialGlobalDepth > 16)
            {
                throw new ArgumentOutOfRangeException(nameof(initialGlobalDepth), "Initial global depth must be between 1 and 16.");
            }
            if (maxGlobalDepth < initialGlobalDepth || maxGlobalDepth > 20)
            {
                throw new ArgumentOutOfRangeException(nameof(maxGlobalDepth), "Max global depth must be between initialGlobalDepth and 20.");
            }

            _bucketCapacity = bucketCapacity;
            _initialGlobalDepth = initialGlobalDepth;
            _maxGlobalDepth = maxGlobalDepth;
            _hasher = hasher ?? DefaultHash;
            _coordinator = coordinator;
            _globalDepth = initialGlobalDepth;

            int dirSize = 1 << _globalDepth;
            _directory = new HashBucket[dirSize];
            for (int i = 0; i < dirSize; i++)
            {
                var bucket = new HashBucket(_nextBucketId++, _globalDepth);
                _buckets[bucket.BucketId] = bucket;
                _directory[i] = bucket;
            }
        }

        public int GlobalDepth => _globalDepth;
        public int DirectorySize => _directory.Length;
        public int BucketCount => _buckets.Count;
        public int Count => _count;
        public int BucketCapacity => _bucketCapacity;
        public int MaxGlobalDepth => _maxGlobalDepth;
        public int SplitCount => _splitCount;
        public int MergeCount => _mergeCount;
        public int DirectoryDoublingCount => _directoryDoublingCount;

        public void Insert(byte[] key, long recordId)
        {
            if (key is null)
            {
                throw new ArgumentNullException(nameof(key));
            }

            ulong hash = _hasher(key);
            int dirIndex = GetDirectoryIndex(hash, _globalDepth);
            var bucket = _directory[dirIndex];

            for (int i = 0; i < bucket.Entries.Count; i++)
            {
                if (KeysEqual(bucket.Entries[i].Key, key))
                {
                    throw new InvalidOperationException("Duplicate key cannot be inserted into extendible hash index.");
                }
            }

            var entry = new KeyEntry(hash, (byte[])key.Clone(), recordId);
            InsertEntryWithSplit(entry);
            _count++;
        }

        public bool Upsert(byte[] key, long recordId)
        {
            if (key is null)
            {
                throw new ArgumentNullException(nameof(key));
            }

            ulong hash = _hasher(key);
            int dirIndex = GetDirectoryIndex(hash, _globalDepth);
            var bucket = _directory[dirIndex];

            for (int i = 0; i < bucket.Entries.Count; i++)
            {
                if (KeysEqual(bucket.Entries[i].Key, key))
                {
                    bucket.Entries[i] = new KeyEntry(hash, bucket.Entries[i].Key, recordId);
                    return false;
                }
            }

            InsertEntryWithSplit(new KeyEntry(hash, (byte[])key.Clone(), recordId));
            _count++;
            return true;
        }

        public bool TryGet(byte[] key, out long recordId)
        {
            if (key is null)
            {
                throw new ArgumentNullException(nameof(key));
            }

            ulong hash = _hasher(key);
            var bucket = _directory[GetDirectoryIndex(hash, _globalDepth)];
            for (int i = 0; i < bucket.Entries.Count; i++)
            {
                if (KeysEqual(bucket.Entries[i].Key, key))
                {
                    recordId = bucket.Entries[i].RecordId;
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
            int dirIndex = GetDirectoryIndex(hash, _globalDepth);
            var bucket = _directory[dirIndex];

            for (int i = 0; i < bucket.Entries.Count; i++)
            {
                if (KeysEqual(bucket.Entries[i].Key, key))
                {
                    bucket.Entries.RemoveAt(i);
                    _count--;
                    TryMergeAndShrink(dirIndex);
                    return true;
                }
            }

            return false;
        }

        public IReadOnlyList<ExtendibleBucketSnapshot> GetBucketSnapshots()
        {
            var refCounts = new Dictionary<int, int>(_buckets.Count);
            for (int i = 0; i < _directory.Length; i++)
            {
                int id = _directory[i].BucketId;
                refCounts[id] = refCounts.TryGetValue(id, out int existing) ? existing + 1 : 1;
            }

            var snapshots = new List<ExtendibleBucketSnapshot>(_buckets.Count);
            foreach (var bucket in _buckets.Values.OrderBy(b => b.BucketId))
            {
                int overflow = Math.Max(0, bucket.Entries.Count - _bucketCapacity);
                int refs = refCounts.TryGetValue(bucket.BucketId, out int rc) ? rc : 0;
                snapshots.Add(new ExtendibleBucketSnapshot(bucket.BucketId, bucket.LocalDepth, bucket.Entries.Count, overflow, refs));
            }
            return snapshots;
        }

        public IReadOnlyDictionary<int, int> GetDirectoryMap()
        {
            var map = new Dictionary<int, int>(_directory.Length);
            for (int i = 0; i < _directory.Length; i++)
            {
                map[i] = _directory[i].BucketId;
            }
            return map;
        }

        public void Clear()
        {
            _buckets.Clear();
            _globalDepth = _initialGlobalDepth;
            _nextBucketId = 0;
            _count = 0;
            int dirSize = 1 << _globalDepth;
            _directory = new HashBucket[dirSize];
            for (int i = 0; i < dirSize; i++)
            {
                var bucket = new HashBucket(_nextBucketId++, _globalDepth);
                _buckets[bucket.BucketId] = bucket;
                _directory[i] = bucket;
            }
        }

        private void InsertEntryWithSplit(KeyEntry entry)
        {
            while (true)
            {
                int dirIndex = GetDirectoryIndex(entry.HashCode, _globalDepth);
                var bucket = _directory[dirIndex];
                if (bucket.Entries.Count < _bucketCapacity || bucket.LocalDepth >= _maxGlobalDepth)
                {
                    bucket.Entries.Add(entry);
                    return;
                }

                if (!SplitBucket(dirIndex, bucket))
                {
                    bucket.Entries.Add(entry);
                    return;
                }
            }
        }

        private bool SplitBucket(int dirIndex, HashBucket bucket)
        {
            SplitPlan? plan = null;
            if (_coordinator is not null)
            {
                if (!_coordinator.TryBeginSplit(bucket.BucketId, bucket.LocalDepth, _globalDepth, _maxGlobalDepth, out plan) || plan is null)
                {
                    return false;
                }
            }

            if (bucket.LocalDepth == _globalDepth)
            {
                if (_globalDepth >= _maxGlobalDepth)
                {
                    if (plan is not null && _coordinator is not null)
                    {
                        _coordinator.AbortSplit(plan.SplitId, "Max global depth reached.");
                    }
                    return false;
                }
                DoubleDirectory();
                dirIndex = dirIndex & (_directory.Length - 1);
            }

            if (plan is not null && _coordinator is not null)
            {
                _coordinator.AdvancePhase(plan.SplitId, SplitPhase.Allocating);
            }

            int oldLocalDepth = bucket.LocalDepth;
            int newLocalDepth = oldLocalDepth + 1;
            var newBucket = new HashBucket(_nextBucketId++, newLocalDepth);
            _buckets[newBucket.BucketId] = newBucket;
            bucket.LocalDepth = newLocalDepth;

            if (plan is not null && _coordinator is not null)
            {
                _coordinator.AdvancePhase(plan.SplitId, SplitPhase.UpdatingDirectory);
            }

            int splitBit = 1 << oldLocalDepth;
            for (int i = 0; i < _directory.Length; i++)
            {
                if (ReferenceEquals(_directory[i], bucket) && (i & splitBit) != 0)
                {
                    _directory[i] = newBucket;
                }
            }

            if (plan is not null && _coordinator is not null)
            {
                _coordinator.AdvancePhase(plan.SplitId, SplitPhase.Rehashing);
            }

            var existing = bucket.Entries.ToList();
            bucket.Entries.Clear();
            int moved = 0;
            for (int i = 0; i < existing.Count; i++)
            {
                var item = existing[i];
                int targetDirIndex = GetDirectoryIndex(item.HashCode, _globalDepth);
                if (ReferenceEquals(_directory[targetDirIndex], newBucket))
                {
                    newBucket.Entries.Add(item);
                    moved++;
                }
                else
                {
                    bucket.Entries.Add(item);
                }
            }

            _splitCount++;
            if (plan is not null && _coordinator is not null)
            {
                _coordinator.CompleteSplit(plan.SplitId, newBucket.BucketId, moved, bucket.Entries.Count);
            }
            return true;
        }

        private void DoubleDirectory()
        {
            int oldSize = _directory.Length;
            var expanded = new HashBucket[oldSize * 2];
            for (int i = 0; i < oldSize; i++)
            {
                expanded[i] = _directory[i];
                expanded[i + oldSize] = _directory[i];
            }
            _directory = expanded;
            _globalDepth++;
            _directoryDoublingCount++;
        }

        private void TryMergeAndShrink(int dirIndex)
        {
            var bucket = _directory[dirIndex];
            while (bucket.LocalDepth > 1)
            {
                int buddyMask = 1 << (bucket.LocalDepth - 1);
                int buddyIndex = dirIndex ^ buddyMask;
                var buddy = _directory[buddyIndex];

                if (ReferenceEquals(bucket, buddy) || buddy.LocalDepth != bucket.LocalDepth)
                {
                    break;
                }
                if (bucket.Entries.Count + buddy.Entries.Count > _bucketCapacity)
                {
                    break;
                }

                var survivor = bucket.BucketId < buddy.BucketId ? bucket : buddy;
                var removed = ReferenceEquals(survivor, bucket) ? buddy : bucket;
                survivor.Entries.AddRange(removed.Entries);
                survivor.LocalDepth--;

                for (int i = 0; i < _directory.Length; i++)
                {
                    if (ReferenceEquals(_directory[i], removed))
                    {
                        _directory[i] = survivor;
                    }
                }

                _buckets.Remove(removed.BucketId);
                _mergeCount++;
                bucket = survivor;
            }

            while (_globalDepth > _initialGlobalDepth && CanShrinkDirectory())
            {
                int half = _directory.Length / 2;
                var shrunk = new HashBucket[half];
                Array.Copy(_directory, 0, shrunk, 0, half);
                _directory = shrunk;
                _globalDepth--;
            }
        }

        private bool CanShrinkDirectory()
        {
            foreach (var bucket in _buckets.Values)
            {
                if (bucket.LocalDepth >= _globalDepth)
                {
                    return false;
                }
            }
            return true;
        }

        private static int GetDirectoryIndex(ulong hash, int depth)
        {
            ulong mask = (1UL << depth) - 1UL;
            return (int)(hash & mask);
        }

        private static bool KeysEqual(byte[] a, byte[] b)
        {
            return a.AsSpan().SequenceEqual(b.AsSpan());
        }

        public static ulong DefaultHash(byte[] key)
        {
            const ulong offset = 14695981039346656037UL;
            const ulong prime = 1099511628211UL;
            ulong hash = offset;
            for (int i = 0; i < key.Length; i++)
            {
                hash ^= key[i];
                hash *= prime;
            }
            hash ^= hash >> 30;
            hash *= 0xbf58476d1ce4e5b9UL;
            hash ^= hash >> 27;
            hash *= 0x94d049bb133111ebUL;
            hash ^= hash >> 31;
            return hash;
        }
    }
}
