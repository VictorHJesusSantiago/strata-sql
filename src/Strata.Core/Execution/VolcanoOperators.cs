using System;
using System.Collections.Generic;
using Strata.Core.Engine;

namespace Strata.Core.Execution;

public interface IRowOperator : IDisposable
{
    IReadOnlyList<string> OutputColumns { get; }
    void Open();
    bool TryNext(out DbValue[] row);
    void Close();
}

/// <summary>
/// Operador físico Volcano de varredura sequencial sobre uma tabela do StrataDatabase.
/// </summary>
public sealed class TableScanOperator : IRowOperator
{
    private readonly StrataDatabase _db;
    private readonly string _tableName;
    private IReadOnlyList<DbValue[]> _rows = Array.Empty<DbValue[]>();
    private int _cursor;

    public TableScanOperator(StrataDatabase db, string tableName)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _tableName = tableName ?? throw new ArgumentNullException(nameof(tableName));
        var schema = _db.Catalog.GetTableOrThrow(_tableName);
        var cols = new List<string>(schema.Columns.Count);
        foreach (var c in schema.Columns)
        {
            cols.Add(c.Name);
        }
        OutputColumns = cols;
    }

    public IReadOnlyList<string> OutputColumns { get; }

    public void Open()
    {
        _rows = _db.ScanTable(_tableName);
        _cursor = 0;
    }

    public bool TryNext(out DbValue[] row)
    {
        if (_cursor >= _rows.Count)
        {
            row = Array.Empty<DbValue>();
            return false;
        }
        row = _rows[_cursor++];
        return true;
    }

    public void Close() => _cursor = 0;

    public void Dispose() => Close();
}

/// <summary>
/// Operador físico de filtragem por predicado em pipeline Volcano.
/// </summary>
public sealed class FilterOperator : IRowOperator
{
    private readonly IRowOperator _input;
    private readonly Func<DbValue[], bool> _predicate;

    public FilterOperator(IRowOperator input, Func<DbValue[], bool> predicate)
    {
        _input = input ?? throw new ArgumentNullException(nameof(input));
        _predicate = predicate ?? throw new ArgumentNullException(nameof(predicate));
    }

    public IReadOnlyList<string> OutputColumns => _input.OutputColumns;

    public void Open() => _input.Open();

    public bool TryNext(out DbValue[] row)
    {
        while (_input.TryNext(out DbValue[] candidate))
        {
            if (_predicate(candidate))
            {
                row = candidate;
                return true;
            }
        }
        row = Array.Empty<DbValue>();
        return false;
    }

    public void Close() => _input.Close();

    public void Dispose() => _input.Dispose();
}

/// <summary>
/// Operador físico de projeção de colunas e controle de limite (LIMIT/OFFSET).
/// </summary>
public sealed class ProjectionLimitOperator : IRowOperator
{
    private readonly IRowOperator _input;
    private readonly int[] _columnIndices;
    private readonly int _offset;
    private readonly int? _limit;
    private int _seen;
    private int _emitted;

    public ProjectionLimitOperator(
        IRowOperator input,
        IReadOnlyList<string> outputNames,
        int[] columnIndices,
        int offset = 0,
        int? limit = null)
    {
        _input = input ?? throw new ArgumentNullException(nameof(input));
        OutputColumns = outputNames ?? throw new ArgumentNullException(nameof(outputNames));
        _columnIndices = columnIndices ?? throw new ArgumentNullException(nameof(columnIndices));
        _offset = Math.Max(0, offset);
        _limit = limit;
    }

    public IReadOnlyList<string> OutputColumns { get; }

    public void Open()
    {
        _seen = 0;
        _emitted = 0;
        _input.Open();
    }

    public bool TryNext(out DbValue[] row)
    {
        if (_limit.HasValue && _emitted >= _limit.Value)
        {
            row = Array.Empty<DbValue>();
            return false;
        }

        while (_input.TryNext(out DbValue[] src))
        {
            if (_seen++ < _offset)
            {
                continue;
            }
            DbValue[] projected = new DbValue[_columnIndices.Length];
            for (int i = 0; i < _columnIndices.Length; i++)
            {
                projected[i] = src[_columnIndices[i]];
            }
            _emitted += 1;
            row = projected;
            return true;
        }

        row = Array.Empty<DbValue>();
        return false;
    }

    public void Close() => _input.Close();

    public void Dispose() => _input.Dispose();
}
