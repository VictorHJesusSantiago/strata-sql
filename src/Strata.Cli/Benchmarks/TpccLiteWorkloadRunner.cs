using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace Strata.Cli.Benchmarks
{
    public enum TpccTransactionKind
    {
        NewOrder,
        Payment,
        OrderStatus,
        Delivery,
        StockLevel
    }

    public sealed record TpccWorkloadConfig(
        int WarehouseCount = 2,
        int DistrictsPerWarehouse = 10,
        int ItemsPerWarehouse = 100,
        int CustomersPerDistrict = 50,
        int TransactionCount = 500,
        int Seed = 42,
        int NewOrderWeight = 45,
        int PaymentWeight = 43,
        int OrderStatusWeight = 4,
        int DeliveryWeight = 4,
        int StockLevelWeight = 4,
        int MaxRetries = 2);

    public sealed record TpccTransactionResult(
        TpccTransactionKind Kind,
        bool Committed,
        int Retries,
        long LatencyMicros,
        int WarehouseId,
        int DistrictId);

    public sealed record TpccWorkloadSummary(
        int TotalTransactions,
        int CommittedCount,
        int AbortedCount,
        int TotalRetries,
        double ElapsedMilliseconds,
        double ThroughputTps,
        double NewOrderTpmC,
        IReadOnlyDictionary<TpccTransactionKind, int> CountsByKind,
        LatencyPercentileSnapshot Latency);

    public interface ITpccExecutionTarget
    {
        bool Execute(
            TpccTransactionKind kind,
            int warehouseId,
            int districtId,
            int customerId,
            int[] itemIds,
            int[] quantities,
            decimal paymentAmount);
    }

    public sealed class InMemoryTpccState : ITpccExecutionTarget
    {
        private readonly int _warehouses;
        private readonly int _districts;
        private readonly int _items;
        private readonly int[,,] _stock;
        private readonly int[,] _nextOrderId;
        private readonly int[,] _lastDeliveredOrderId;
        private readonly decimal[,,] _customerBalance;
        private readonly decimal[] _warehouseYtd;
        private readonly List<int> _recentItemIds = new List<int>(256);

        public InMemoryTpccState(int warehouses, int districts, int items, int customers)
        {
            if (warehouses <= 0 || districts <= 0 || items <= 0 || customers <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(warehouses), "TPC-C dimensions must be strictly positive.");
            }

            _warehouses = warehouses;
            _districts = districts;
            _items = items;
            _stock = new int[warehouses, districts, items];
            _nextOrderId = new int[warehouses, districts];
            _lastDeliveredOrderId = new int[warehouses, districts];
            _customerBalance = new decimal[warehouses, districts, customers];
            _warehouseYtd = new decimal[warehouses];

            for (int w = 0; w < warehouses; w++)
            {
                for (int d = 0; d < districts; d++)
                {
                    _nextOrderId[w, d] = 1;
                    for (int i = 0; i < items; i++)
                    {
                        _stock[w, d, i] = 100;
                    }
                }
            }
        }

        public decimal GetWarehouseYtd(int warehouseId) => _warehouseYtd[warehouseId];

        public int GetNextOrderId(int warehouseId, int districtId) => _nextOrderId[warehouseId, districtId];

        public bool Execute(
            TpccTransactionKind kind,
            int warehouseId,
            int districtId,
            int customerId,
            int[] itemIds,
            int[] quantities,
            decimal paymentAmount)
        {
            ArgumentNullException.ThrowIfNull(itemIds);
            ArgumentNullException.ThrowIfNull(quantities);

            int w = Math.Clamp(warehouseId, 0, _warehouses - 1);
            int d = Math.Clamp(districtId, 0, _districts - 1);
            int c = Math.Clamp(customerId, 0, _customerBalance.GetLength(2) - 1);

            switch (kind)
            {
                case TpccTransactionKind.NewOrder:
                    return ExecuteNewOrder(w, d, c, itemIds, quantities);
                case TpccTransactionKind.Payment:
                    _warehouseYtd[w] += paymentAmount;
                    _customerBalance[w, d, c] -= paymentAmount;
                    return true;
                case TpccTransactionKind.OrderStatus:
                    return _nextOrderId[w, d] >= 1;
                case TpccTransactionKind.Delivery:
                    if (_lastDeliveredOrderId[w, d] + 1 < _nextOrderId[w, d])
                    {
                        _lastDeliveredOrderId[w, d]++;
                    }

                    return true;
                case TpccTransactionKind.StockLevel:
                    int lowStock = 0;
                    int scanLimit = Math.Min(_recentItemIds.Count, 20);
                    for (int i = _recentItemIds.Count - scanLimit; i < _recentItemIds.Count; i++)
                    {
                        int itemId = _recentItemIds[i];
                        if (_stock[w, d, itemId] < 20)
                        {
                            lowStock++;
                        }
                    }

                    return lowStock >= 0;
                default:
                    throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unsupported TPC-C transaction kind.");
            }
        }

        private bool ExecuteNewOrder(int w, int d, int c, int[] itemIds, int[] quantities)
        {
            decimal orderTotal = 0m;
            for (int idx = 0; idx < itemIds.Length; idx++)
            {
                int itemId = Math.Clamp(itemIds[idx], 0, _items - 1);
                int qty = Math.Max(1, quantities[idx]);
                if (_stock[w, d, itemId] < qty)
                {
                    _stock[w, d, itemId] += 90;
                    return false;
                }

                _stock[w, d, itemId] -= qty;
                orderTotal += qty * 1.50m;
                _recentItemIds.Add(itemId);
                if (_recentItemIds.Count > 256)
                {
                    _recentItemIds.RemoveAt(0);
                }
            }

            _customerBalance[w, d, c] += orderTotal;
            _nextOrderId[w, d]++;
            return true;
        }
    }

    public sealed class TpccLiteWorkloadRunner
    {
        public static void ValidateConfig(TpccWorkloadConfig config)
        {
            ArgumentNullException.ThrowIfNull(config);
            if (config.WarehouseCount <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(config), "WarehouseCount must be positive.");
            }

            if (config.DistrictsPerWarehouse <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(config), "DistrictsPerWarehouse must be positive.");
            }

            if (config.ItemsPerWarehouse <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(config), "ItemsPerWarehouse must be positive.");
            }

            if (config.CustomersPerDistrict <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(config), "CustomersPerDistrict must be positive.");
            }

            if (config.TransactionCount <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(config), "TransactionCount must be positive.");
            }

            if (config.MaxRetries < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(config), "MaxRetries cannot be negative.");
            }

            int totalWeight = config.NewOrderWeight + config.PaymentWeight + config.OrderStatusWeight +
                              config.DeliveryWeight + config.StockLevelWeight;
            if (totalWeight <= 0)
            {
                throw new ArgumentException("At least one TPC-C transaction weight must be positive.", nameof(config));
            }
        }

        public static TpccTransactionKind SelectTransactionKind(TpccWorkloadConfig config, Random rng)
        {
            ArgumentNullException.ThrowIfNull(config);
            ArgumentNullException.ThrowIfNull(rng);

            int totalWeight = config.NewOrderWeight + config.PaymentWeight + config.OrderStatusWeight +
                              config.DeliveryWeight + config.StockLevelWeight;
            int roll = rng.Next(totalWeight);

            if (roll < config.NewOrderWeight)
            {
                return TpccTransactionKind.NewOrder;
            }

            roll -= config.NewOrderWeight;
            if (roll < config.PaymentWeight)
            {
                return TpccTransactionKind.Payment;
            }

            roll -= config.PaymentWeight;
            if (roll < config.OrderStatusWeight)
            {
                return TpccTransactionKind.OrderStatus;
            }

            roll -= config.OrderStatusWeight;
            if (roll < config.DeliveryWeight)
            {
                return TpccTransactionKind.Delivery;
            }

            return TpccTransactionKind.StockLevel;
        }

        public static int ComputeNuRand(int a, int x, int y, int c, Random rng)
        {
            ArgumentNullException.ThrowIfNull(rng);
            if (y < x)
            {
                throw new ArgumentOutOfRangeException(nameof(y), "Upper bound must be greater than or equal to lower bound.");
            }

            int span = y - x + 1;
            int partA = rng.Next(0, Math.Max(1, a + 1));
            int partB = rng.Next(x, y + 1);
            return (((partA | partB) + c) % span) + x;
        }

        public TpccWorkloadSummary Run(TpccWorkloadConfig config, ITpccExecutionTarget? target = null)
        {
            ValidateConfig(config);
            ITpccExecutionTarget executor = target ?? new InMemoryTpccState(
                config.WarehouseCount,
                config.DistrictsPerWarehouse,
                config.ItemsPerWarehouse,
                config.CustomersPerDistrict);

            Random rng = new Random(config.Seed);
            LatencyPercentileTracker tracker = new LatencyPercentileTracker();
            Dictionary<TpccTransactionKind, int> counts = new Dictionary<TpccTransactionKind, int>
            {
                [TpccTransactionKind.NewOrder] = 0,
                [TpccTransactionKind.Payment] = 0,
                [TpccTransactionKind.OrderStatus] = 0,
                [TpccTransactionKind.Delivery] = 0,
                [TpccTransactionKind.StockLevel] = 0
            };

            int committed = 0;
            int aborted = 0;
            int totalRetries = 0;
            int newOrderCommitted = 0;

            Stopwatch overall = Stopwatch.StartNew();
            Stopwatch txWatch = new Stopwatch();

            for (int t = 0; t < config.TransactionCount; t++)
            {
                TpccTransactionKind kind = SelectTransactionKind(config, rng);
                counts[kind]++;

                int w = rng.Next(config.WarehouseCount);
                int d = rng.Next(config.DistrictsPerWarehouse);
                int customerId = ComputeNuRand(15, 0, config.CustomersPerDistrict - 1, 7, rng);
                int lineCount = kind == TpccTransactionKind.NewOrder ? rng.Next(1, 6) : 1;
                int[] itemIds = new int[lineCount];
                int[] quantities = new int[lineCount];
                for (int i = 0; i < lineCount; i++)
                {
                    itemIds[i] = ComputeNuRand(31, 0, config.ItemsPerWarehouse - 1, 13, rng);
                    quantities[i] = rng.Next(1, 11);
                }

                decimal paymentAmount = Math.Round((decimal)(rng.NextDouble() * 500.0 + 1.0), 2);
                bool ok = false;
                int retries = 0;

                txWatch.Restart();
                for (int attempt = 0; attempt <= config.MaxRetries; attempt++)
                {
                    ok = executor.Execute(kind, w, d, customerId, itemIds, quantities, paymentAmount);
                    if (ok)
                    {
                        break;
                    }

                    if (attempt < config.MaxRetries)
                    {
                        retries++;
                    }
                }
                txWatch.Stop();

                long micros = Math.Max(1L, (long)(txWatch.Elapsed.TotalMilliseconds * 1000.0));
                tracker.Record(micros);
                totalRetries += retries;

                if (ok)
                {
                    committed++;
                    if (kind == TpccTransactionKind.NewOrder)
                    {
                        newOrderCommitted++;
                    }
                }
                else
                {
                    aborted++;
                }
            }

            overall.Stop();
            double elapsedMs = Math.Max(0.001, overall.Elapsed.TotalMilliseconds);
            double tps = committed / (elapsedMs / 1000.0);
            double tpmC = newOrderCommitted / (elapsedMs / 60_000.0);

            return new TpccWorkloadSummary(
                TotalTransactions: config.TransactionCount,
                CommittedCount: committed,
                AbortedCount: aborted,
                TotalRetries: totalRetries,
                ElapsedMilliseconds: elapsedMs,
                ThroughputTps: tps,
                NewOrderTpmC: tpmC,
                CountsByKind: counts,
                Latency: tracker.Snapshot());
        }
    }
}
