using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Strata.Core.Storage;

namespace Strata.Core.Catalog;

public enum ColumnType
{
    Int = 1,
    Text = 2,
    Real = 3,
    Bool = 4
}

public sealed record ColumnDefinition(
    string Name,
    ColumnType Type,
    bool IsPrimaryKey = false,
    bool IsNullable = true);

public sealed record TableSchema(
    string Name,
    IReadOnlyList<ColumnDefinition> Columns,
    int FirstDataPageId)
{
    [JsonIgnore]
    public ColumnDefinition? PrimaryKeyColumn => Columns.FirstOrDefault(c => c.IsPrimaryKey);
}

/// <summary>
/// Catálogo relacional persistido em páginas do banco, mantendo definições de tabelas e colunas.
/// </summary>
public sealed class SchemaCatalog
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    private readonly Dictionary<string, TableSchema> _tables = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyCollection<TableSchema> Tables => _tables.Values;

    public void RegisterTable(TableSchema schema)
    {
        ArgumentNullException.ThrowIfNull(schema);
        if (string.IsNullOrWhiteSpace(schema.Name))
        {
            throw new StrataStorageException("ST0101", "Nome de tabela não pode ser vazio.");
        }
        if (schema.Columns.Count == 0)
        {
            throw new StrataStorageException("ST0102", $"Tabela '{schema.Name}' deve possuir ao menos uma coluna.");
        }
        if (_tables.ContainsKey(schema.Name))
        {
            throw new StrataStorageException("ST0103", $"Tabela '{schema.Name}' já existe no catálogo.");
        }
        _tables[schema.Name] = schema;
    }

    public bool TryGetTable(string tableName, out TableSchema? schema)
    {
        return _tables.TryGetValue(tableName, out schema);
    }

    public TableSchema GetTableOrThrow(string tableName)
    {
        if (!_tables.TryGetValue(tableName, out TableSchema? schema) || schema is null)
        {
            throw new StrataStorageException("ST0104", $"Tabela '{tableName}' não encontrada no catálogo.");
        }
        return schema;
    }

    public void SaveTo(PageManager pages)
    {
        ArgumentNullException.ThrowIfNull(pages);
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(_tables.Values.ToArray(), JsonOptions);
        if (payload.Length + SlottedPage.HeaderSize + SlottedPage.SlotEntrySize > PageManager.PageSize)
        {
            throw new StrataStorageException("ST0105", "Catálogo excedeu o tamanho de página única nesta versão.");
        }

        PageId root = pages.CatalogRootPage;
        if (!root.IsValid)
        {
            root = pages.AllocatePage();
            pages.SetCatalogRootPage(root);
        }

        SlottedPage page = SlottedPage.InitializeNew();
        if (!page.TryInsert(payload, out _))
        {
            throw new StrataStorageException("ST0106", "Falha ao serializar catálogo na página raiz.");
        }
        pages.WritePage(root, page.RawBytes);
    }

    public static SchemaCatalog LoadFrom(PageManager pages)
    {
        ArgumentNullException.ThrowIfNull(pages);
        SchemaCatalog catalog = new();
        PageId root = pages.CatalogRootPage;
        if (!root.IsValid)
        {
            return catalog;
        }

        byte[] buffer = new byte[PageManager.PageSize];
        pages.ReadPage(root, buffer);
        SlottedPage page = new(buffer);
        if (!page.TryGetRecord(0, out ReadOnlySpan<byte> payload))
        {
            return catalog;
        }

        TableSchema[]? loaded = JsonSerializer.Deserialize<TableSchema[]>(payload, JsonOptions);
        if (loaded is null)
        {
            throw new StrataStorageException("ST0107", "Dados do catálogo corrompidos.");
        }

        foreach (TableSchema table in loaded)
        {
            catalog._tables[table.Name] = table;
        }
        return catalog;
    }
}
