using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Strata.Core.Execution.HashJoin
{
    public sealed record SpillStats(
        int SpillCount,
        long SpilledRows,
        long SpilledBytes,
        int MaxDepthReached,
        int RecursiveSplits);

    public sealed record SpillJoinResult(
        List<Dictionary<string, object?>> Rows,
        SpillStats Stats);

    public sealed class SpillBucketHashJoin
    {
        private const byte TagNull = 0;
        private const byte TagBool = 1;
        private const byte TagInt32 = 2;
        private const byte TagInt64 = 3;
        private const byte TagDouble = 4;
        private const byte TagDecimal = 5;
        private const byte TagString = 6;

        public long MemoryBudgetBytes { get; }
        public int SubPartitionCount { get; }
        public int MaxRecursionDepth { get; }

        public SpillBucketHashJoin(
            long memoryBudgetBytes = 64 * 1024,
            int subPartitionCount = 4,
            int maxRecursionDepth = 4)
        {
            if (memoryBudgetBytes <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(memoryBudgetBytes), "Memory budget must be positive.");
            }
            if (subPartitionCount <= 1 || (subPartitionCount & (subPartitionCount - 1)) != 0)
            {
                throw new ArgumentOutOfRangeException(nameof(subPartitionCount), "Sub-partition count must be a power of two greater than 1.");
            }
            if (maxRecursionDepth < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxRecursionDepth), "Max recursion depth cannot be negative.");
            }

            MemoryBudgetBytes = memoryBudgetBytes;
            SubPartitionCount = subPartitionCount;
            MaxRecursionDepth = maxRecursionDepth;
        }

        public SpillJoinResult ExecutePartitionJoin(
            IReadOnlyList<IReadOnlyDictionary<string, object?>> leftRows,
            IReadOnlyList<IReadOnlyDictionary<string, object?>> rightRows,
            IReadOnlyList<string> leftKeyColumns,
            IReadOnlyList<string> rightKeyColumns,
            bool nullSafe = false,
            string rightPrefix = "right.",
            Func<IReadOnlyDictionary<string, object?>, IReadOnlyDictionary<string, object?>, bool>? residualPredicate = null)
        {
            ArgumentNullException.ThrowIfNull(leftRows);
            ArgumentNullException.ThrowIfNull(rightRows);
            ArgumentNullException.ThrowIfNull(leftKeyColumns);
            ArgumentNullException.ThrowIfNull(rightKeyColumns);
            if (leftKeyColumns.Count == 0 || leftKeyColumns.Count != rightKeyColumns.Count)
            {
                throw new ArgumentException("Left and right key column lists must be non-empty and of equal length.");
            }

            List<Dictionary<string, object?>> output = new List<Dictionary<string, object?>>();
            MutableSpillCounter counter = new MutableSpillCounter();
            ExecuteRecursive(
                leftRows,
                rightRows,
                leftKeyColumns,
                rightKeyColumns,
                nullSafe,
                rightPrefix,
                residualPredicate,
                depth: 0,
                output,
                counter);

            return new SpillJoinResult(output, counter.ToStats());
        }

        private void ExecuteRecursive(
            IReadOnlyList<IReadOnlyDictionary<string, object?>> leftRows,
            IReadOnlyList<IReadOnlyDictionary<string, object?>> rightRows,
            IReadOnlyList<string> leftKeyColumns,
            IReadOnlyList<string> rightKeyColumns,
            bool nullSafe,
            string rightPrefix,
            Func<IReadOnlyDictionary<string, object?>, IReadOnlyDictionary<string, object?>, bool>? residualPredicate,
            int depth,
            List<Dictionary<string, object?>> output,
            MutableSpillCounter counter)
        {
            if (depth > counter.MaxDepthReached)
            {
                counter.MaxDepthReached = depth;
            }
            if (leftRows.Count == 0 || rightRows.Count == 0)
            {
                return;
            }

            long buildBytes = EstimateBatchBytes(rightRows);
            if (buildBytes > MemoryBudgetBytes && depth < MaxRecursionDepth)
            {
                byte[] spilledLeft = SerializeBucket(leftRows);
                byte[] spilledRight = SerializeBucket(rightRows);
                counter.SpillCount += 2;
                counter.SpilledRows += leftRows.Count + rightRows.Count;
                counter.SpilledBytes += spilledLeft.Length + spilledRight.Length;
                counter.RecursiveSplits++;

                List<Dictionary<string, object?>> restoredLeft = DeserializeBucket(spilledLeft);
                List<Dictionary<string, object?>> restoredRight = DeserializeBucket(spilledRight);

                PartitionedHashBuilder builder = new PartitionedHashBuilder(SubPartitionCount);
                PartitionedBatch leftBatch = builder.PartitionRows(restoredLeft, leftKeyColumns, nullSafe, depth + 1);
                PartitionedBatch rightBatch = builder.PartitionRows(restoredRight, rightKeyColumns, nullSafe, depth + 1);

                for (int p = 0; p < SubPartitionCount; p++)
                {
                    ExecuteRecursive(
                        leftBatch.Partitions[p],
                        rightBatch.Partitions[p],
                        leftKeyColumns,
                        rightKeyColumns,
                        nullSafe,
                        rightPrefix,
                        residualPredicate,
                        depth + 1,
                        output,
                        counter);
                }
                return;
            }

            PartitionedHashBuilder hashBuilder = new PartitionedHashBuilder(SubPartitionCount);
            Dictionary<CompositeJoinKey, List<IReadOnlyDictionary<string, object?>>> buildTable =
                hashBuilder.BuildHashTable(rightRows, rightKeyColumns, nullSafe);

            for (int i = 0; i < leftRows.Count; i++)
            {
                IReadOnlyDictionary<string, object?> leftRow = leftRows[i];
                object?[] probeKeyValues = PartitionedHashBuilder.ExtractKeyValues(leftRow, leftKeyColumns);
                if (!nullSafe && PartitionedHashBuilder.HasNullComponent(probeKeyValues))
                {
                    continue;
                }

                CompositeJoinKey probeKey = new CompositeJoinKey(probeKeyValues, nullSafe);
                if (!buildTable.TryGetValue(probeKey, out List<IReadOnlyDictionary<string, object?>>? matches))
                {
                    continue;
                }

                for (int m = 0; m < matches.Count; m++)
                {
                    IReadOnlyDictionary<string, object?> rightRow = matches[m];
                    if (residualPredicate is not null && !residualPredicate(leftRow, rightRow))
                    {
                        continue;
                    }
                    output.Add(MergeRows(leftRow, rightRow, rightPrefix));
                }
            }
        }

        public static byte[] SerializeBucket(IReadOnlyList<IReadOnlyDictionary<string, object?>> rows)
        {
            ArgumentNullException.ThrowIfNull(rows);
            using MemoryStream stream = new MemoryStream();
            using BinaryWriter writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);

            writer.Write(rows.Count);
            for (int r = 0; r < rows.Count; r++)
            {
                IReadOnlyDictionary<string, object?> row = rows[r];
                writer.Write(row.Count);
                foreach (KeyValuePair<string, object?> kvp in row)
                {
                    writer.Write(kvp.Key);
                    WriteTypedValue(writer, kvp.Value);
                }
            }
            writer.Flush();
            return stream.ToArray();
        }

        public static List<Dictionary<string, object?>> DeserializeBucket(byte[] payload)
        {
            ArgumentNullException.ThrowIfNull(payload);
            using MemoryStream stream = new MemoryStream(payload);
            using BinaryReader reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);

            int rowCount = reader.ReadInt32();
            List<Dictionary<string, object?>> rows = new List<Dictionary<string, object?>>(rowCount);
            for (int r = 0; r < rowCount; r++)
            {
                int colCount = reader.ReadInt32();
                Dictionary<string, object?> row = new Dictionary<string, object?>(colCount, StringComparer.Ordinal);
                for (int c = 0; c < colCount; c++)
                {
                    string key = reader.ReadString();
                    object? value = ReadTypedValue(reader);
                    row[key] = value;
                }
                rows.Add(row);
            }
            return rows;
        }

        public static Dictionary<string, object?> MergeRows(
            IReadOnlyDictionary<string, object?> left,
            IReadOnlyDictionary<string, object?> right,
            string rightPrefix = "right.")
        {
            ArgumentNullException.ThrowIfNull(left);
            ArgumentNullException.ThrowIfNull(right);
            ArgumentNullException.ThrowIfNull(rightPrefix);

            Dictionary<string, object?> merged = new Dictionary<string, object?>(left.Count + right.Count, StringComparer.Ordinal);
            foreach (KeyValuePair<string, object?> kvp in left)
            {
                merged[kvp.Key] = kvp.Value;
            }
            foreach (KeyValuePair<string, object?> kvp in right)
            {
                string targetKey = merged.ContainsKey(kvp.Key) ? rightPrefix + kvp.Key : kvp.Key;
                merged[targetKey] = kvp.Value;
            }
            return merged;
        }

        private static long EstimateBatchBytes(IReadOnlyList<IReadOnlyDictionary<string, object?>> rows)
        {
            long bytes = 0;
            for (int i = 0; i < rows.Count; i++)
            {
                bytes += PartitionedHashBuilder.EstimateRowBytes(rows[i]);
            }
            return bytes;
        }

        private static void WriteTypedValue(BinaryWriter writer, object? value)
        {
            switch (value)
            {
                case null or DBNull:
                    writer.Write(TagNull);
                    break;
                case bool b:
                    writer.Write(TagBool);
                    writer.Write(b);
                    break;
                case int i:
                    writer.Write(TagInt32);
                    writer.Write(i);
                    break;
                case long l:
                    writer.Write(TagInt64);
                    writer.Write(l);
                    break;
                case double d:
                    writer.Write(TagDouble);
                    writer.Write(d);
                    break;
                case decimal dec:
                    writer.Write(TagDecimal);
                    writer.Write(dec);
                    break;
                case string s:
                    writer.Write(TagString);
                    writer.Write(s);
                    break;
                default:
                    throw new NotSupportedException($"Unsupported spill serialization type: {value.GetType().FullName}");
            }
        }

        private static object? ReadTypedValue(BinaryReader reader)
        {
            byte tag = reader.ReadByte();
            return tag switch
            {
                TagNull => null,
                TagBool => reader.ReadBoolean(),
                TagInt32 => reader.ReadInt32(),
                TagInt64 => reader.ReadInt64(),
                TagDouble => reader.ReadDouble(),
                TagDecimal => reader.ReadDecimal(),
                TagString => reader.ReadString(),
                _ => throw new InvalidDataException($"Unknown spill serialization tag: {tag}")
            };
        }

        private sealed class MutableSpillCounter
        {
            public int SpillCount { get; set; }
            public long SpilledRows { get; set; }
            public long SpilledBytes { get; set; }
            public int MaxDepthReached { get; set; }
            public int RecursiveSplits { get; set; }

            public SpillStats ToStats()
            {
                return new SpillStats(SpillCount, SpilledRows, SpilledBytes, MaxDepthReached, RecursiveSplits);
            }
        }
    }
}
