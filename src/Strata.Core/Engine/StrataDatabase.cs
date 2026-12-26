using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using Strata.Core.Catalog;
using Strata.Core.Storage;

namespace Strata.Core.Engine;

public sealed record DbValue(ColumnType Type, long IntValue, string? TextValue, double RealValue, bool BoolValue, bool IsNull)
{
    public static DbValue Null(ColumnType type) => new(type, 0, null, 0.0, false, true);
    public static DbValue FromInt(long v) => new(ColumnType.Int, v, null, 0.0, false, false);
    public static DbValue FromText(string v) => new(ColumnType.Text, 0, v, 0.0, false, false);
    public static DbValue FromReal(double v) => new(ColumnType.Real, 0, null, v, false, false);
    public static DbValue FromBool(bool v) => new(ColumnType.Bool, 0, null, 0.0, v, false);

    public string FormatDisplay() => IsNull ? "NULL" : Type switch
    {
        ColumnType.Int => IntValue.ToString(),
        ColumnType.Text => TextValue ?? string.Empty,
        ColumnType.Real => RealValue.ToString("G", System.Globalization.CultureInfo.InvariantCulture),
        ColumnType.Bool => BoolValue ? "TRUE" : "FALSE",
        _ => "NULL"
    };
}

/// <summary>
/// Motor embarcado principal do strata-sql: gerencia abertura, criação de tabelas,
/// inserção em páginas encadeadas e recuperação por chave.
/// </summary>
public sealed class StrataDatabase : IDisposable
{
    private readonly PageManager _pages;
    private readonly SchemaCatalog _catalog;

    private StrataDatabase(PageManager pages, SchemaCatalog catalog)
    {
        _pages = pages;
        _catalog = catalog;
    }

    public SchemaCatalog Catalog => _catalog;
    public int PageCount => _pages.PageCount;

    public static StrataDatabase OpenOrCreate(string filePath)
    {
        PageManager pages = PageManager.OpenOrCreate(filePath);
        try
        {
            SchemaCatalog catalog = SchemaCatalog.LoadFrom(pages);
            return new StrataDatabase(pages, catalog);
        }
        catch
        {
            pages.Dispose();
            throw;
        }
    }

    public void CreateTable(string name, IReadOnlyList<ColumnDefinition> columns)
    {
        PageId firstPage = _pages.AllocatePage();
        SlottedPage empty = SlottedPage.InitializeNew();
        _pages.WritePage(firstPage, empty.RawBytes);

        TableSchema schema = new(name, columns, firstPage.Value);
        _catalog.RegisterTable(schema);
        _catalog.SaveTo(_pages);
    }

    public void InsertRow(string tableName, IReadOnlyList<DbValue> values)
    {
        TableSchema schema = _catalog.GetTableOrThrow(tableName);
        if (values.Count != schema.Columns.Count)
        {
            throw new StrataStorageException("ST0201", $"Tabela '{tableName}' espera {schema.Columns.Count} coluna(s), recebido {values.Count}.");
        }

        for (int i = 0; i < schema.Columns.Count; i++)
        {
            ColumnDefinition col = schema.Columns[i];
            DbValue val = values[i];
            if (!col.IsNullable && val.IsNull)
            {
                throw new StrataStorageException("ST0202", $"Coluna '{col.Name}' não aceita NULL.");
            }
            if (!val.IsNull && val.Type != col.Type)
            {
                throw new StrataStorageException("ST0203", $"Coluna '{col.Name}' espera tipo {col.Type}, recebido {val.Type}.");
            }
        }

        byte[] encoded = JsonSerializer.SerializeToUtf8Bytes(values);
        PageId currentId = new(schema.FirstDataPageId);
        byte[] buffer = new byte[PageManager.PageSize];

        while (true)
        {
            _pages.ReadPage(currentId, buffer);
            SlottedPage page = new(buffer);
            if (page.TryInsert(encoded, out _))
            {
                _pages.WritePage(currentId, page.RawBytes);
                return;
            }

            if (page.NextPageId.IsValid)
            {
                currentId = page.NextPageId;
                continue;
            }

            PageId nextId = _pages.AllocatePage();
            page.NextPageId = nextId;
            _pages.WritePage(currentId, page.RawBytes);

            SlottedPage newPage = SlottedPage.InitializeNew();
            if (!newPage.TryInsert(encoded, out _))
            {
                throw new StrataStorageException("ST0204", "Registro excede o tamanho máximo de uma página.");
            }
            _pages.WritePage(nextId, newPage.RawBytes);
            return;
        }
    }

    public IReadOnlyList<DbValue[]> ScanTable(string tableName)
    {
        TableSchema schema = _catalog.GetTableOrThrow(tableName);
        List<DbValue[]> rows = new();
        PageId currentId = new(schema.FirstDataPageId);
        byte[] buffer = new byte[PageManager.PageSize];

        while (currentId.IsValid)
        {
            _pages.ReadPage(currentId, buffer);
            SlottedPage page = new(buffer);
            foreach ((_, byte[] data) in page.EnumerateLiveRecords())
            {
                DbValue[]? decoded = JsonSerializer.Deserialize<DbValue[]>(data);
                if (decoded is not null)
                {
                    rows.Add(decoded);
                }
            }
            currentId = page.NextPageId;
        }
        return rows;
    }

    public DbValue[]? FindByPrimaryKey(string tableName, long key)
    {
        TableSchema schema = _catalog.GetTableOrThrow(tableName);
        int pkIndex = -1;
        for (int i = 0; i < schema.Columns.Count; i++)
        {
            if (schema.Columns[i].IsPrimaryKey)
            {
                pkIndex = i;
                break;
            }
        }
        if (pkIndex < 0)
        {
            throw new StrataStorageException("ST0205", $"Tabela '{tableName}' não possui chave primária definida.");
        }

        foreach (DbValue[] row in ScanTable(tableName))
        {
            if (pkIndex < row.Length && !row[pkIndex].IsNull && row[pkIndex].IntValue == key)
            {
                return row;
            }
        }
        return null;
    }

    public bool UpdateByPrimaryKey(string tableName, long key, IReadOnlyList<DbValue> newValues)
    {
        TableSchema schema = _catalog.GetTableOrThrow(tableName);
        int pkIndex = GetPrimaryKeyIndex(schema, tableName);
        if (newValues.Count != schema.Columns.Count)
        {
            throw new StrataStorageException("ST0201", $"Tabela '{tableName}' espera {schema.Columns.Count} coluna(s), recebido {newValues.Count}.");
        }

        byte[] encoded = JsonSerializer.SerializeToUtf8Bytes(newValues);
        PageId currentId = new(schema.FirstDataPageId);
        byte[] buffer = new byte[PageManager.PageSize];

        while (currentId.IsValid)
        {
            _pages.ReadPage(currentId, buffer);
            SlottedPage page = new(buffer);
            foreach ((int slotIdx, byte[] data) in page.EnumerateLiveRecords())
            {
                DbValue[]? row = JsonSerializer.Deserialize<DbValue[]>(data);
                if (row is not null && pkIndex < row.Length && !row[pkIndex].IsNull && row[pkIndex].IntValue == key)
                {
                    if (SlottedPageCompactor.TryReplaceRecordInPage(page, slotIdx, encoded))
                    {
                        _pages.WritePage(currentId, page.RawBytes);
                        return true;
                    }
                    page.DeleteRecord(slotIdx);
                    _pages.WritePage(currentId, page.RawBytes);
                    InsertRow(tableName, newValues);
                    return true;
                }
            }
            currentId = page.NextPageId;
        }
        return false;
    }

    public bool DeleteByPrimaryKey(string tableName, long key)
    {
        TableSchema schema = _catalog.GetTableOrThrow(tableName);
        int pkIndex = GetPrimaryKeyIndex(schema, tableName);
        PageId currentId = new(schema.FirstDataPageId);
        byte[] buffer = new byte[PageManager.PageSize];

        while (currentId.IsValid)
        {
            _pages.ReadPage(currentId, buffer);
            SlottedPage page = new(buffer);
            foreach ((int slotIdx, byte[] data) in page.EnumerateLiveRecords())
            {
                DbValue[]? row = JsonSerializer.Deserialize<DbValue[]>(data);
                if (row is not null && pkIndex < row.Length && !row[pkIndex].IsNull && row[pkIndex].IntValue == key)
                {
                    page.DeleteRecord(slotIdx);
                    _pages.WritePage(currentId, page.RawBytes);
                    return true;
                }
            }
            currentId = page.NextPageId;
        }
        return false;
    }

    public void InsertRowsBatch(string tableName, IReadOnlyList<IReadOnlyList<DbValue>> batch)
    {
        TableSchema schema = _catalog.GetTableOrThrow(tableName);
        PageId currentId = new(schema.FirstDataPageId);
        byte[] buffer = new byte[PageManager.PageSize];
        _pages.ReadPage(currentId, buffer);
        SlottedPage page = new(buffer);

        foreach (IReadOnlyList<DbValue> values in batch)
        {
            byte[] encoded = JsonSerializer.SerializeToUtf8Bytes(values);
            if (!page.TryInsert(encoded, out _))
            {
                while (page.NextPageId.IsValid)
                {
                    currentId = page.NextPageId;
                    _pages.ReadPage(currentId, buffer);
                    page = new SlottedPage(buffer);
                    if (page.TryInsert(encoded, out _))
                    {
                        goto NextRow;
                    }
                }

                PageId nextId = _pages.AllocatePage();
                page.NextPageId = nextId;
                _pages.WritePage(currentId, page.RawBytes);

                currentId = nextId;
                page = SlottedPage.InitializeNew();
                if (!page.TryInsert(encoded, out _))
                {
                    throw new StrataStorageException("ST0204", "Registro excede o tamanho máximo de uma página.");
                }
            }
            NextRow: ;
        }
        _pages.WritePage(currentId, page.RawBytes);
    }

    private static int GetPrimaryKeyIndex(TableSchema schema, string tableName)
    {
        for (int i = 0; i < schema.Columns.Count; i++)
        {
            if (schema.Columns[i].IsPrimaryKey)
            {
                return i;
            }
        }
        throw new StrataStorageException("ST0205", $"Tabela '{tableName}' não possui chave primária definida.");
    }

    public void Dispose()
    {
        _pages.Dispose();
    }
}
