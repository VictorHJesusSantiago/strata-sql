using System;
using System.Collections.Generic;
using System.Numerics;
using Strata.Core.Catalog;
using Strata.Core.Engine;
using Strata.Core.Storage;

namespace Strata.Core.Functions.Window;

public enum AggregateFunctionKind
{
    CountStar = 1,
    Count = 2,
    Sum = 3,
    Avg = 4,
    Min = 5,
    Max = 6,
    BoolAnd = 7,
    BoolOr = 8,
    StringAgg = 9,
    VariancePop = 10,
    VarianceSamp = 11,
    StdDevPop = 12,
    StdDevSamp = 13
}

public sealed record AggregateAccumulatorOptions(
    AggregateFunctionKind Kind,
    ColumnType InputType = ColumnType.Int,
    string Separator = ",",
    bool Distinct = false);

public interface IAggregateAccumulator
{
    AggregateFunctionKind Kind { get; }
    ColumnType ResultType { get; }
    bool SupportsInverse { get; }
    long TotalRows { get; }
    long NonNullCount { get; }
    void Accumulate(DbValue value);
    bool TryRetract(DbValue value);
    DbValue GetResult();
    void Reset();
    IAggregateAccumulator CreateFresh();
}

/// <summary>
/// Factory and incremental accumulator suite for SQL aggregate functions, supporting
/// COUNT(*)/COUNT, SUM, AVG, MIN, MAX, BOOL_AND, BOOL_OR, STRING_AGG, VAR_POP/VAR_SAMP,
/// STDDEV_POP/STDDEV_SAMP, DISTINCT deduplication, and O(1)/O(log N) inverse transitions
/// for sliding window frames.
/// </summary>
public sealed class AggregateAccumulatorFactory
{
    private static readonly Dictionary<string, AggregateFunctionKind> NameAliases =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["COUNT_STAR"] = AggregateFunctionKind.CountStar,
            ["COUNT*"] = AggregateFunctionKind.CountStar,
            ["COUNT"] = AggregateFunctionKind.Count,
            ["SUM"] = AggregateFunctionKind.Sum,
            ["AVG"] = AggregateFunctionKind.Avg,
            ["MIN"] = AggregateFunctionKind.Min,
            ["MAX"] = AggregateFunctionKind.Max,
            ["BOOL_AND"] = AggregateFunctionKind.BoolAnd,
            ["EVERY"] = AggregateFunctionKind.BoolAnd,
            ["BOOL_OR"] = AggregateFunctionKind.BoolOr,
            ["STRING_AGG"] = AggregateFunctionKind.StringAgg,
            ["VAR_POP"] = AggregateFunctionKind.VariancePop,
            ["VARIANCE_POP"] = AggregateFunctionKind.VariancePop,
            ["VAR_SAMP"] = AggregateFunctionKind.VarianceSamp,
            ["VARIANCE"] = AggregateFunctionKind.VarianceSamp,
            ["STDDEV_POP"] = AggregateFunctionKind.StdDevPop,
            ["STDDEV_SAMP"] = AggregateFunctionKind.StdDevSamp,
            ["STDDEV"] = AggregateFunctionKind.StdDevSamp
        };

    public AggregateFunctionKind ParseKind(string functionName)
    {
        if (string.IsNullOrWhiteSpace(functionName))
        {
            throw new StrataStorageException("ST5140", "Aggregate function name cannot be empty.");
        }
        if (!NameAliases.TryGetValue(functionName.Trim(), out AggregateFunctionKind kind))
        {
            throw new StrataStorageException("ST5140", $"Unknown aggregate function '{functionName}'.");
        }
        return kind;
    }

    public ColumnType GetResultType(AggregateFunctionKind kind, ColumnType inputType)
    {
        return kind switch
        {
            AggregateFunctionKind.CountStar or AggregateFunctionKind.Count => ColumnType.Int,
            AggregateFunctionKind.Sum => inputType == ColumnType.Real ? ColumnType.Real : ColumnType.Int,
            AggregateFunctionKind.Avg or AggregateFunctionKind.VariancePop or AggregateFunctionKind.VarianceSamp or AggregateFunctionKind.StdDevPop or AggregateFunctionKind.StdDevSamp => ColumnType.Real,
            AggregateFunctionKind.Min or AggregateFunctionKind.Max => inputType,
            AggregateFunctionKind.BoolAnd or AggregateFunctionKind.BoolOr => ColumnType.Bool,
            AggregateFunctionKind.StringAgg => ColumnType.Text,
            _ => throw new StrataStorageException("ST5140", $"Unsupported aggregate kind: {kind}.")
        };
    }

    public void ValidateOptions(AggregateAccumulatorOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Kind == AggregateFunctionKind.CountStar && options.Distinct)
        {
            throw new StrataStorageException("ST5141", "COUNT(*) does not support DISTINCT.");
        }
        if (options.Kind is AggregateFunctionKind.Sum or AggregateFunctionKind.Avg or AggregateFunctionKind.VariancePop or AggregateFunctionKind.VarianceSamp or AggregateFunctionKind.StdDevPop or AggregateFunctionKind.StdDevSamp)
        {
            if (options.InputType is not (ColumnType.Int or ColumnType.Real))
            {
                throw new StrataStorageException("ST5142", $"Aggregate {options.Kind} requires numeric input (Int or Real), got {options.InputType}.");
            }
        }
        if (options.Kind is AggregateFunctionKind.BoolAnd or AggregateFunctionKind.BoolOr)
        {
            if (options.InputType != ColumnType.Bool)
            {
                throw new StrataStorageException("ST5142", $"Aggregate {options.Kind} requires Bool input, got {options.InputType}.");
            }
        }
        if (options.Kind == AggregateFunctionKind.StringAgg)
        {
            if (options.InputType != ColumnType.Text)
            {
                throw new StrataStorageException("ST5142", $"Aggregate STRING_AGG requires Text input, got {options.InputType}.");
            }
            if (options.Separator is null)
            {
                throw new StrataStorageException("ST5142", "STRING_AGG separator cannot be null.");
            }
        }
    }

    public IAggregateAccumulator Create(AggregateAccumulatorOptions options)
    {
        ValidateOptions(options);
        return options.Kind switch
        {
            AggregateFunctionKind.CountStar => new CountAccumulator(countNulls: true, options.Distinct),
            AggregateFunctionKind.Count => new CountAccumulator(countNulls: false, options.Distinct),
            AggregateFunctionKind.Sum => new SumAccumulator(options.InputType, options.Distinct),
            AggregateFunctionKind.Avg => new AvgAccumulator(options.InputType, options.Distinct),
            AggregateFunctionKind.Min => new ExtremeAccumulator(isMax: false, options.InputType),
            AggregateFunctionKind.Max => new ExtremeAccumulator(isMax: true, options.InputType),
            AggregateFunctionKind.BoolAnd => new BooleanAccumulator(isAnd: true),
            AggregateFunctionKind.BoolOr => new BooleanAccumulator(isAnd: false),
            AggregateFunctionKind.StringAgg => new StringAggAccumulator(options.Separator, options.Distinct),
            AggregateFunctionKind.VariancePop => new VarianceStdDevAccumulator(options.Kind, isPopulation: true, isStdDev: false, options.Distinct),
            AggregateFunctionKind.VarianceSamp => new VarianceStdDevAccumulator(options.Kind, isPopulation: false, isStdDev: false, options.Distinct),
            AggregateFunctionKind.StdDevPop => new VarianceStdDevAccumulator(options.Kind, isPopulation: true, isStdDev: true, options.Distinct),
            AggregateFunctionKind.StdDevSamp => new VarianceStdDevAccumulator(options.Kind, isPopulation: false, isStdDev: true, options.Distinct),
            _ => throw new StrataStorageException("ST5140", $"Unsupported aggregate kind: {options.Kind}.")
        };
    }

    public IAggregateAccumulator Create(
        string functionName,
        ColumnType inputType = ColumnType.Int,
        string separator = ",",
        bool distinct = false)
    {
        AggregateFunctionKind kind = ParseKind(functionName);
        return Create(new AggregateAccumulatorOptions(kind, inputType, separator, distinct));
    }

    public DbValue Evaluate(AggregateAccumulatorOptions options, IEnumerable<DbValue> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        IAggregateAccumulator acc = Create(options);
        foreach (DbValue val in values)
        {
            acc.Accumulate(val);
        }
        return acc.GetResult();
    }

    internal static string BuildDistinctKey(DbValue value)
    {
        string display = value.FormatDisplay();
        return $"{(int)value.Type}:{display.Length}:{display}";
    }

    private static void EnsureNumericCompatibility(DbValue value, ColumnType expectedType, string aggregateName)
    {
        if (value.Type == expectedType)
        {
            return;
        }
        if (expectedType == ColumnType.Real && value.Type == ColumnType.Int)
        {
            return;
        }
        throw new StrataStorageException("ST5142", $"Aggregate {aggregateName} expected {expectedType}, got {value.Type}.");
    }

    private sealed class DistinctTracker
    {
        private readonly Dictionary<string, int> _counts = new(StringComparer.Ordinal);

        public bool AddAndCheckIsNew(DbValue value)
        {
            string key = BuildDistinctKey(value);
            if (_counts.TryGetValue(key, out int existing))
            {
                _counts[key] = existing + 1;
                return false;
            }
            _counts[key] = 1;
            return true;
        }

        public bool RemoveAndCheckIsGone(DbValue value)
        {
            string key = BuildDistinctKey(value);
            if (!_counts.TryGetValue(key, out int existing))
            {
                throw new StrataStorageException("ST5143", "Cannot retract distinct aggregate value that is not currently tracked.");
            }
            if (existing <= 1)
            {
                _counts.Remove(key);
                return true;
            }
            _counts[key] = existing - 1;
            return false;
        }

        public void Clear() => _counts.Clear();
    }

    private sealed class CountAccumulator : IAggregateAccumulator
    {
        private readonly bool _countNulls;
        private readonly bool _distinct;
        private readonly DistinctTracker? _tracker;
        private long _totalRows;
        private long _nonNullCount;
        private long _distinctCount;

        public CountAccumulator(bool countNulls, bool distinct)
        {
            _countNulls = countNulls;
            _distinct = distinct;
            _tracker = distinct ? new DistinctTracker() : null;
        }

        public AggregateFunctionKind Kind => _countNulls ? AggregateFunctionKind.CountStar : AggregateFunctionKind.Count;
        public ColumnType ResultType => ColumnType.Int;
        public bool SupportsInverse => true;
        public long TotalRows => _totalRows;
        public long NonNullCount => _nonNullCount;

        public void Accumulate(DbValue value)
        {
            ArgumentNullException.ThrowIfNull(value);
            _totalRows++;
            if (value.IsNull)
            {
                return;
            }
            _nonNullCount++;
            if (!_distinct || _tracker!.AddAndCheckIsNew(value))
            {
                _distinctCount++;
            }
        }

        public bool TryRetract(DbValue value)
        {
            ArgumentNullException.ThrowIfNull(value);
            if (_totalRows <= 0)
            {
                throw new StrataStorageException("ST5143", "Cannot retract from an empty COUNT accumulator.");
            }
            _totalRows--;
            if (value.IsNull)
            {
                return true;
            }
            if (_nonNullCount <= 0)
            {
                throw new StrataStorageException("ST5143", "Cannot retract non-null value when NonNullCount is zero.");
            }
            _nonNullCount--;
            if (!_distinct || _tracker!.RemoveAndCheckIsGone(value))
            {
                _distinctCount--;
            }
            return true;
        }

        public DbValue GetResult()
        {
            if (_countNulls)
            {
                return DbValue.FromInt(_totalRows);
            }
            return DbValue.FromInt(_distinct ? _distinctCount : _nonNullCount);
        }

        public void Reset()
        {
            _totalRows = 0;
            _nonNullCount = 0;
            _distinctCount = 0;
            _tracker?.Clear();
        }

        public IAggregateAccumulator CreateFresh() => new CountAccumulator(_countNulls, _distinct);
    }

    private sealed class SumAccumulator : IAggregateAccumulator
    {
        private readonly ColumnType _inputType;
        private readonly bool _distinct;
        private readonly DistinctTracker? _tracker;
        private BigInteger _intSum;
        private double _realSum;
        private long _totalRows;
        private long _nonNullCount;
        private long _effectiveCount;

        public SumAccumulator(ColumnType inputType, bool distinct)
        {
            _inputType = inputType;
            _distinct = distinct;
            _tracker = distinct ? new DistinctTracker() : null;
        }

        public AggregateFunctionKind Kind => AggregateFunctionKind.Sum;
        public ColumnType ResultType => _inputType == ColumnType.Real ? ColumnType.Real : ColumnType.Int;
        public bool SupportsInverse => true;
        public long TotalRows => _totalRows;
        public long NonNullCount => _nonNullCount;

        public void Accumulate(DbValue value)
        {
            ArgumentNullException.ThrowIfNull(value);
            _totalRows++;
            if (value.IsNull)
            {
                return;
            }
            EnsureNumericCompatibility(value, _inputType, "SUM");
            _nonNullCount++;
            if (_distinct && !_tracker!.AddAndCheckIsNew(value))
            {
                return;
            }
            _effectiveCount++;
            if (_inputType == ColumnType.Real)
            {
                _realSum += value.Type == ColumnType.Int ? value.IntValue : value.RealValue;
            }
            else
            {
                _intSum += value.IntValue;
            }
        }

        public bool TryRetract(DbValue value)
        {
            ArgumentNullException.ThrowIfNull(value);
            if (_totalRows <= 0)
            {
                throw new StrataStorageException("ST5143", "Cannot retract from an empty SUM accumulator.");
            }
            _totalRows--;
            if (value.IsNull)
            {
                return true;
            }
            _nonNullCount--;
            if (_distinct && !_tracker!.RemoveAndCheckIsGone(value))
            {
                return true;
            }
            _effectiveCount--;
            if (_inputType == ColumnType.Real)
            {
                _realSum -= value.Type == ColumnType.Int ? value.IntValue : value.RealValue;
            }
            else
            {
                _intSum -= value.IntValue;
            }
            return true;
        }

        public DbValue GetResult()
        {
            if (_effectiveCount == 0)
            {
                return DbValue.Null(ResultType);
            }
            if (ResultType == ColumnType.Real)
            {
                return DbValue.FromReal(_realSum);
            }
            if (_intSum < long.MinValue || _intSum > long.MaxValue)
            {
                throw new StrataStorageException("ST5144", $"SUM overflow: {_intSum} exceeds Int64 range.");
            }
            return DbValue.FromInt((long)_intSum);
        }

        public void Reset()
        {
            _intSum = BigInteger.Zero;
            _realSum = 0.0;
            _totalRows = 0;
            _nonNullCount = 0;
            _effectiveCount = 0;
            _tracker?.Clear();
        }

        public IAggregateAccumulator CreateFresh() => new SumAccumulator(_inputType, _distinct);
    }

    private sealed class AvgAccumulator : IAggregateAccumulator
    {
        private readonly ColumnType _inputType;
        private readonly bool _distinct;
        private readonly DistinctTracker? _tracker;
        private BigInteger _intSum;
        private double _realSum;
        private long _totalRows;
        private long _nonNullCount;
        private long _effectiveCount;

        public AvgAccumulator(ColumnType inputType, bool distinct)
        {
            _inputType = inputType;
            _distinct = distinct;
            _tracker = distinct ? new DistinctTracker() : null;
        }

        public AggregateFunctionKind Kind => AggregateFunctionKind.Avg;
        public ColumnType ResultType => ColumnType.Real;
        public bool SupportsInverse => true;
        public long TotalRows => _totalRows;
        public long NonNullCount => _nonNullCount;

        public void Accumulate(DbValue value)
        {
            ArgumentNullException.ThrowIfNull(value);
            _totalRows++;
            if (value.IsNull)
            {
                return;
            }
            EnsureNumericCompatibility(value, _inputType, "AVG");
            _nonNullCount++;
            if (_distinct && !_tracker!.AddAndCheckIsNew(value))
            {
                return;
            }
            _effectiveCount++;
            if (_inputType == ColumnType.Real)
            {
                _realSum += value.Type == ColumnType.Int ? value.IntValue : value.RealValue;
            }
            else
            {
                _intSum += value.IntValue;
            }
        }

        public bool TryRetract(DbValue value)
        {
            ArgumentNullException.ThrowIfNull(value);
            if (_totalRows <= 0)
            {
                throw new StrataStorageException("ST5143", "Cannot retract from an empty AVG accumulator.");
            }
            _totalRows--;
            if (value.IsNull)
            {
                return true;
            }
            _nonNullCount--;
            if (_distinct && !_tracker!.RemoveAndCheckIsGone(value))
            {
                return true;
            }
            _effectiveCount--;
            if (_inputType == ColumnType.Real)
            {
                _realSum -= value.Type == ColumnType.Int ? value.IntValue : value.RealValue;
            }
            else
            {
                _intSum -= value.IntValue;
            }
            return true;
        }

        public DbValue GetResult()
        {
            if (_effectiveCount == 0)
            {
                return DbValue.Null(ColumnType.Real);
            }
            double sum = _inputType == ColumnType.Real ? _realSum : (double)_intSum;
            return DbValue.FromReal(sum / _effectiveCount);
        }

        public void Reset()
        {
            _intSum = BigInteger.Zero;
            _realSum = 0.0;
            _totalRows = 0;
            _nonNullCount = 0;
            _effectiveCount = 0;
            _tracker?.Clear();
        }

        public IAggregateAccumulator CreateFresh() => new AvgAccumulator(_inputType, _distinct);
    }

    private sealed class DbValueOrderComparer : IComparer<DbValue>, IEqualityComparer<DbValue>
    {
        public static readonly DbValueOrderComparer Instance = new();

        public int Compare(DbValue? x, DbValue? y)
        {
            if (ReferenceEquals(x, y)) return 0;
            if (x is null) return -1;
            if (y is null) return 1;
            return WindowValueComparer.CompareNonNull(x, y);
        }

        public bool Equals(DbValue? x, DbValue? y)
        {
            if (ReferenceEquals(x, y)) return true;
            if (x is null || y is null) return false;
            return WindowValueComparer.CompareNonNull(x, y) == 0;
        }

        public int GetHashCode(DbValue obj)
        {
            if (obj.IsNull) return 0;
            return obj.Type switch
            {
                ColumnType.Int => obj.IntValue.GetHashCode(),
                ColumnType.Real => obj.RealValue.GetHashCode(),
                ColumnType.Bool => obj.BoolValue.GetHashCode(),
                ColumnType.Text => StringComparer.Ordinal.GetHashCode(obj.TextValue ?? string.Empty),
                _ => obj.GetHashCode()
            };
        }
    }

    private sealed class ExtremeAccumulator : IAggregateAccumulator
    {
        private readonly bool _isMax;
        private readonly ColumnType _inputType;
        private readonly SortedSet<DbValue> _ordered = new(DbValueOrderComparer.Instance);
        private readonly Dictionary<DbValue, int> _counts = new(DbValueOrderComparer.Instance);
        private long _totalRows;
        private long _nonNullCount;

        public ExtremeAccumulator(bool isMax, ColumnType inputType)
        {
            _isMax = isMax;
            _inputType = inputType;
        }

        public AggregateFunctionKind Kind => _isMax ? AggregateFunctionKind.Max : AggregateFunctionKind.Min;
        public ColumnType ResultType => _inputType;
        public bool SupportsInverse => true;
        public long TotalRows => _totalRows;
        public long NonNullCount => _nonNullCount;

        public void Accumulate(DbValue value)
        {
            ArgumentNullException.ThrowIfNull(value);
            _totalRows++;
            if (value.IsNull)
            {
                return;
            }
            if (value.Type != _inputType)
            {
                throw new StrataStorageException("ST5142", $"Aggregate {Kind} expected {_inputType}, got {value.Type}.");
            }
            _nonNullCount++;
            if (_counts.TryGetValue(value, out int existing))
            {
                _counts[value] = existing + 1;
            }
            else
            {
                _counts[value] = 1;
                _ordered.Add(value);
            }
        }

        public bool TryRetract(DbValue value)
        {
            ArgumentNullException.ThrowIfNull(value);
            if (_totalRows <= 0)
            {
                throw new StrataStorageException("ST5143", "Cannot retract from an empty MIN/MAX accumulator.");
            }
            _totalRows--;
            if (value.IsNull)
            {
                return true;
            }
            if (!_counts.TryGetValue(value, out int existing))
            {
                throw new StrataStorageException("ST5143", "Cannot retract value not present in MIN/MAX multiset.");
            }
            _nonNullCount--;
            if (existing <= 1)
            {
                _counts.Remove(value);
                _ordered.Remove(value);
            }
            else
            {
                _counts[value] = existing - 1;
            }
            return true;
        }

        public DbValue GetResult()
        {
            if (_ordered.Count == 0)
            {
                return DbValue.Null(_inputType);
            }
            DbValue? selected = _isMax ? _ordered.Max : _ordered.Min;
            return selected ?? DbValue.Null(_inputType);
        }

        public void Reset()
        {
            _ordered.Clear();
            _counts.Clear();
            _totalRows = 0;
            _nonNullCount = 0;
        }

        public IAggregateAccumulator CreateFresh() => new ExtremeAccumulator(_isMax, _inputType);
    }

    private sealed class BooleanAccumulator : IAggregateAccumulator
    {
        private readonly bool _isAnd;
        private long _totalRows;
        private long _trueCount;
        private long _falseCount;

        public BooleanAccumulator(bool isAnd)
        {
            _isAnd = isAnd;
        }

        public AggregateFunctionKind Kind => _isAnd ? AggregateFunctionKind.BoolAnd : AggregateFunctionKind.BoolOr;
        public ColumnType ResultType => ColumnType.Bool;
        public bool SupportsInverse => true;
        public long TotalRows => _totalRows;
        public long NonNullCount => _trueCount + _falseCount;

        public void Accumulate(DbValue value)
        {
            ArgumentNullException.ThrowIfNull(value);
            _totalRows++;
            if (value.IsNull)
            {
                return;
            }
            if (value.Type != ColumnType.Bool)
            {
                throw new StrataStorageException("ST5142", $"Aggregate {Kind} expected Bool, got {value.Type}.");
            }
            if (value.BoolValue) _trueCount++;
            else _falseCount++;
        }

        public bool TryRetract(DbValue value)
        {
            ArgumentNullException.ThrowIfNull(value);
            if (_totalRows <= 0)
            {
                throw new StrataStorageException("ST5143", "Cannot retract from an empty boolean accumulator.");
            }
            _totalRows--;
            if (value.IsNull)
            {
                return true;
            }
            if (value.BoolValue)
            {
                if (_trueCount <= 0) throw new StrataStorageException("ST5143", "True count underflow in boolean accumulator.");
                _trueCount--;
            }
            else
            {
                if (_falseCount <= 0) throw new StrataStorageException("ST5143", "False count underflow in boolean accumulator.");
                _falseCount--;
            }
            return true;
        }

        public DbValue GetResult()
        {
            if (NonNullCount == 0)
            {
                return DbValue.Null(ColumnType.Bool);
            }
            bool res = _isAnd ? _falseCount == 0 : _trueCount > 0;
            return DbValue.FromBool(res);
        }

        public void Reset()
        {
            _totalRows = 0;
            _trueCount = 0;
            _falseCount = 0;
        }

        public IAggregateAccumulator CreateFresh() => new BooleanAccumulator(_isAnd);
    }

    private sealed class StringAggAccumulator : IAggregateAccumulator
    {
        private readonly string _separator;
        private readonly bool _distinct;
        private readonly List<string> _items = new();
        private readonly HashSet<string>? _seen;
        private long _totalRows;
        private long _nonNullCount;

        public StringAggAccumulator(string separator, bool distinct)
        {
            _separator = separator;
            _distinct = distinct;
            _seen = distinct ? new HashSet<string>(StringComparer.Ordinal) : null;
        }

        public AggregateFunctionKind Kind => AggregateFunctionKind.StringAgg;
        public ColumnType ResultType => ColumnType.Text;
        public bool SupportsInverse => false;
        public long TotalRows => _totalRows;
        public long NonNullCount => _nonNullCount;

        public void Accumulate(DbValue value)
        {
            ArgumentNullException.ThrowIfNull(value);
            _totalRows++;
            if (value.IsNull)
            {
                return;
            }
            if (value.Type != ColumnType.Text)
            {
                throw new StrataStorageException("ST5142", $"Aggregate STRING_AGG expected Text, got {value.Type}.");
            }
            _nonNullCount++;
            string text = value.TextValue ?? string.Empty;
            if (!_distinct || _seen!.Add(text))
            {
                _items.Add(text);
            }
        }

        public bool TryRetract(DbValue value) => false;

        public DbValue GetResult()
        {
            if (_items.Count == 0)
            {
                return DbValue.Null(ColumnType.Text);
            }
            return DbValue.FromText(string.Join(_separator, _items));
        }

        public void Reset()
        {
            _items.Clear();
            _seen?.Clear();
            _totalRows = 0;
            _nonNullCount = 0;
        }

        public IAggregateAccumulator CreateFresh() => new StringAggAccumulator(_separator, _distinct);
    }

    private sealed class VarianceStdDevAccumulator : IAggregateAccumulator
    {
        private readonly AggregateFunctionKind _kind;
        private readonly bool _isPopulation;
        private readonly bool _isStdDev;
        private readonly bool _distinct;
        private readonly DistinctTracker? _tracker;
        private long _totalRows;
        private long _nonNullCount;
        private long _n;
        private double _mean;
        private double _m2;

        public VarianceStdDevAccumulator(AggregateFunctionKind kind, bool isPopulation, bool isStdDev, bool distinct)
        {
            _kind = kind;
            _isPopulation = isPopulation;
            _isStdDev = isStdDev;
            _distinct = distinct;
            _tracker = distinct ? new DistinctTracker() : null;
        }

        public AggregateFunctionKind Kind => _kind;
        public ColumnType ResultType => ColumnType.Real;
        public bool SupportsInverse => false;
        public long TotalRows => _totalRows;
        public long NonNullCount => _nonNullCount;

        public void Accumulate(DbValue value)
        {
            ArgumentNullException.ThrowIfNull(value);
            _totalRows++;
            if (value.IsNull)
            {
                return;
            }
            EnsureNumericCompatibility(value, ColumnType.Real, _kind.ToString());
            _nonNullCount++;
            if (_distinct && !_tracker!.AddAndCheckIsNew(value))
            {
                return;
            }

            double x = value.Type == ColumnType.Int ? value.IntValue : value.RealValue;
            _n++;
            double delta = x - _mean;
            _mean += delta / _n;
            double delta2 = x - _mean;
            _m2 += delta * delta2;
        }

        public bool TryRetract(DbValue value) => false;

        public DbValue GetResult()
        {
            if (_n == 0 || (!_isPopulation && _n < 2))
            {
                return DbValue.Null(ColumnType.Real);
            }
            double variance = _isPopulation ? _m2 / _n : _m2 / (_n - 1);
            if (variance < 0.0)
            {
                variance = 0.0;
            }
            return DbValue.FromReal(_isStdDev ? System.Math.Sqrt(variance) : variance);
        }

        public void Reset()
        {
            _totalRows = 0;
            _nonNullCount = 0;
            _n = 0;
            _mean = 0.0;
            _m2 = 0.0;
            _tracker?.Clear();
        }

        public IAggregateAccumulator CreateFresh() => new VarianceStdDevAccumulator(_kind, _isPopulation, _isStdDev, _distinct);
    }
}
