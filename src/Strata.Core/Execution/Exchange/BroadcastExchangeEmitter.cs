using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

namespace Strata.Core.Execution.Exchange
{
    public sealed record BroadcastConsumerMetrics(
        int ConsumerId,
        bool IsClosed,
        int CurrentBacklog,
        long DeliveredCount,
        long ConsumedCount,
        long FilteredOutCount);

    public sealed class BroadcastExchangeEmitter<T>
    {
        private sealed class ConsumerState
        {
            public ConsumerState(int consumerId)
            {
                ConsumerId = consumerId;
                Queue = new Queue<T>();
            }

            public int ConsumerId { get; }
            public Queue<T> Queue { get; }
            public Func<T, bool>? Filter { get; set; }
            public bool IsClosed { get; set; }
            public long DeliveredCount { get; set; }
            public long ConsumedCount { get; set; }
            public long FilteredOutCount { get; set; }
        }

        private readonly ConsumerState[] _consumers;
        private readonly int _maxBacklogPerConsumer;
        private long _totalBroadcastEvents;
        private long _totalFanOutDeliveries;
        private long _backpressureRejections;
        private bool _isCompleted;

        public BroadcastExchangeEmitter(int consumerCount, int maxBacklogPerConsumer = int.MaxValue)
        {
            if (consumerCount < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(consumerCount), "Consumer count must be at least 1.");
            }
            if (maxBacklogPerConsumer < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(maxBacklogPerConsumer), "Max backlog per consumer must be at least 1.");
            }

            _maxBacklogPerConsumer = maxBacklogPerConsumer;
            _consumers = new ConsumerState[consumerCount];
            for (int i = 0; i < consumerCount; i++)
            {
                _consumers[i] = new ConsumerState(i);
            }
        }

        public int ConsumerCount => _consumers.Length;
        public long TotalBroadcastEvents => _totalBroadcastEvents;
        public long TotalFanOutDeliveries => _totalFanOutDeliveries;
        public long BackpressureRejections => _backpressureRejections;
        public bool IsCompleted => _isCompleted;

        public int ActiveConsumerCount
        {
            get
            {
                int count = 0;
                for (int i = 0; i < _consumers.Length; i++)
                {
                    if (!_consumers[i].IsClosed)
                    {
                        count++;
                    }
                }
                return count;
            }
        }

        public void RegisterFilter(int consumerId, Func<T, bool> predicate)
        {
            ValidateConsumerId(consumerId);
            ArgumentNullException.ThrowIfNull(predicate);
            _consumers[consumerId].Filter = predicate;
        }

        public void Emit(T item)
        {
            if (!TryEmit(item))
            {
                throw new InvalidOperationException($"Broadcast backpressure limit ({_maxBacklogPerConsumer}) reached on consumer {GetSlowestConsumerId()}.");
            }
        }

        public bool TryEmit(T item)
        {
            EnsureNotCompleted();
            bool[] matched = new bool[_consumers.Length];

            for (int i = 0; i < _consumers.Length; i++)
            {
                ConsumerState consumer = _consumers[i];
                if (consumer.IsClosed)
                {
                    continue;
                }
                if (consumer.Filter is not null && !consumer.Filter(item))
                {
                    continue;
                }
                if (consumer.Queue.Count >= _maxBacklogPerConsumer)
                {
                    _backpressureRejections++;
                    return false;
                }
                matched[i] = true;
            }

            _totalBroadcastEvents++;
            for (int i = 0; i < _consumers.Length; i++)
            {
                ConsumerState consumer = _consumers[i];
                if (consumer.IsClosed)
                {
                    continue;
                }
                if (matched[i])
                {
                    consumer.Queue.Enqueue(item);
                    consumer.DeliveredCount++;
                    _totalFanOutDeliveries++;
                }
                else
                {
                    consumer.FilteredOutCount++;
                }
            }
            return true;
        }

        public int EmitRange(IEnumerable<T> items)
        {
            ArgumentNullException.ThrowIfNull(items);
            int emitted = 0;
            foreach (T item in items)
            {
                if (!TryEmit(item))
                {
                    break;
                }
                emitted++;
            }
            return emitted;
        }

        public bool TryConsume(int consumerId, [MaybeNullWhen(false)] out T item)
        {
            ValidateConsumerId(consumerId);
            ConsumerState consumer = _consumers[consumerId];
            if (consumer.Queue.TryDequeue(out item))
            {
                consumer.ConsumedCount++;
                return true;
            }
            return false;
        }

        public IReadOnlyList<T> ConsumeBatch(int consumerId, int maxItems)
        {
            ValidateConsumerId(consumerId);
            if (maxItems < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(maxItems), "Max items must be at least 1.");
            }

            ConsumerState consumer = _consumers[consumerId];
            int take = Math.Min(maxItems, consumer.Queue.Count);
            if (take == 0)
            {
                return Array.Empty<T>();
            }

            var batch = new List<T>(take);
            for (int i = 0; i < take; i++)
            {
                batch.Add(consumer.Queue.Dequeue());
                consumer.ConsumedCount++;
            }
            return batch;
        }

        public void CloseConsumer(int consumerId)
        {
            ValidateConsumerId(consumerId);
            ConsumerState consumer = _consumers[consumerId];
            consumer.IsClosed = true;
            consumer.Queue.Clear();
        }

        public void Complete()
        {
            _isCompleted = true;
        }

        public int GetSlowestConsumerId()
        {
            int slowestId = -1;
            int maxBacklog = -1;
            for (int i = 0; i < _consumers.Length; i++)
            {
                ConsumerState consumer = _consumers[i];
                if (consumer.IsClosed)
                {
                    continue;
                }
                if (consumer.Queue.Count > maxBacklog)
                {
                    maxBacklog = consumer.Queue.Count;
                    slowestId = i;
                }
            }
            return slowestId;
        }

        public BroadcastConsumerMetrics GetConsumerMetrics(int consumerId)
        {
            ValidateConsumerId(consumerId);
            ConsumerState consumer = _consumers[consumerId];
            return new BroadcastConsumerMetrics(
                consumer.ConsumerId,
                consumer.IsClosed,
                consumer.Queue.Count,
                consumer.DeliveredCount,
                consumer.ConsumedCount,
                consumer.FilteredOutCount);
        }

        public IReadOnlyList<BroadcastConsumerMetrics> GetAllMetrics()
        {
            var metrics = new BroadcastConsumerMetrics[_consumers.Length];
            for (int i = 0; i < _consumers.Length; i++)
            {
                metrics[i] = GetConsumerMetrics(i);
            }
            return metrics;
        }

        private void ValidateConsumerId(int consumerId)
        {
            if (consumerId < 0 || consumerId >= _consumers.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(consumerId), $"Consumer id {consumerId} is out of range [0, {_consumers.Length - 1}].");
            }
        }

        private void EnsureNotCompleted()
        {
            if (_isCompleted)
            {
                throw new InvalidOperationException("Cannot emit items after the broadcast emitter has been completed.");
            }
        }
    }
}
