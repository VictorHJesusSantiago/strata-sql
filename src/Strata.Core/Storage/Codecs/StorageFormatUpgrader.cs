using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using Strata.Core.Catalog;
using Strata.Core.Engine;
using Strata.Core.Storage;

namespace Strata.Core.Storage.Codecs;

public enum StorageRecordFormat
{
    Unknown = 0,
    LegacyJsonV1 = 1,
    CompactBinaryV2 = 2,
    CompactBinaryCheckedV2 = 3
}

public sealed record RecordUpgradeResult(
    StorageRecordFormat SourceFormat,
    StorageRecordFormat TargetFormat,
    byte[] UpgradedBytes,
    int BytesBefore,
    int BytesAfter,
    bool AlreadyAtTarget);

public sealed record PageUpgradeReport(
    int PageId,
    int LiveRecordsScanned,
    int UpgradedCount,
    int AlreadyCurrentCount,
    int BytesBefore,
    int BytesAfter,
    int FreeSpaceAfter);

public sealed record DatabaseUpgradeReport(
    string ScopeName,
    int PagesScanned,
    int PagesModified,
    int RecordsUpgraded,
    int RecordsAlreadyCurrent,
    long TotalBytesBefore,
    long TotalBytesAfter,
    bool DryRun);

public sealed record FileHeaderInfo(
    string Magic,
    int FormatVersion,
    int PageCount,
    int CatalogRootPageId,
    uint StoredChecksum,
    uint ComputedChecksum,
    bool IsChecksumValid);

/// <summary>
/// Utilitário de migração e atualização de formato de armazenamento: converte registros legados
/// em JSON (V1) para tuplas binárias compactas (V2) preservando IDs de slot em SlottedPages,
/// executa rollback seguro por página em falhas e valida/migra cabeçalhos de arquivos .strata.
/// </summary>
public static class StorageFormatUpgrader
{
    private const int HeaderReservedBytes = 64;
    private const int HeaderChecksumOffset = 16;
    private static readonly byte[] FileMagicBytes = Encoding.ASCII.GetBytes("STRT");

    public static StorageRecordFormat DetectRecordFormat(ReadOnlySpan<byte> recordBytes)
    {
        if (recordBytes.IsEmpty)
        {
            return StorageRecordFormat.Unknown;
        }

        if (recordBytes[0] == RowTupleBinaryCodec.TupleMagic)
        {
            try
            {
                EncodedTupleInfo info = RowTupleBinaryCodec.InspectHeader(recordBytes);
                return info.HasChecksum
                    ? StorageRecordFormat.CompactBinaryCheckedV2
                    : StorageRecordFormat.CompactBinaryV2;
            }
            catch (StrataStorageException)
            {
                return StorageRecordFormat.Unknown;
            }
        }

        ReadOnlySpan<byte> trimmed = TrimLeadingWhitespace(recordBytes);
        if (!trimmed.IsEmpty && trimmed[0] == (byte)'[')
        {
            try
            {
                DbValue[]? decoded = JsonSerializer.Deserialize<DbValue[]>(recordBytes);
                return decoded is not null ? StorageRecordFormat.LegacyJsonV1 : StorageRecordFormat.Unknown;
            }
            catch (JsonException)
            {
                return StorageRecordFormat.Unknown;
            }
        }

        return StorageRecordFormat.Unknown;
    }

    public static DbValue[] DecodeAnyFormat(
        TableSchema schema,
        ReadOnlySpan<byte> recordBytes,
        out StorageRecordFormat detectedFormat,
        RowTupleBinaryCodec? codec = null)
    {
        ArgumentNullException.ThrowIfNull(schema);
        detectedFormat = DetectRecordFormat(recordBytes);

        switch (detectedFormat)
        {
            case StorageRecordFormat.LegacyJsonV1:
                DbValue[]? jsonValues;
                try
                {
                    jsonValues = JsonSerializer.Deserialize<DbValue[]>(recordBytes);
                }
                catch (JsonException ex)
                {
                    throw new StrataStorageException("ST6081", $"JSON legado inválido ao decodificar registro: {ex.Message}");
                }

                if (jsonValues is null)
                {
                    throw new StrataStorageException("ST6081", "Registro JSON legado nulo.");
                }
                ValidateAgainstSchema(schema, jsonValues);
                return jsonValues;

            case StorageRecordFormat.CompactBinaryV2:
            case StorageRecordFormat.CompactBinaryCheckedV2:
                RowTupleBinaryCodec activeCodec = codec ?? new RowTupleBinaryCodec();
                return activeCodec.Decode(schema, recordBytes);

            default:
                throw new StrataStorageException("ST6080", "Formato de registro desconhecido ou corrompido durante atualização.");
        }
    }

    public static RecordUpgradeResult UpgradeRecord(
        TableSchema schema,
        ReadOnlySpan<byte> recordBytes,
        RowTupleBinaryCodec targetCodec,
        bool forceReencodeCurrent = false)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(targetCodec);

        DbValue[] values = DecodeAnyFormat(schema, recordBytes, out StorageRecordFormat sourceFormat, targetCodec);
        StorageRecordFormat targetFormat = targetCodec.Options.AppendChecksum
            ? StorageRecordFormat.CompactBinaryCheckedV2
            : StorageRecordFormat.CompactBinaryV2;

        if (!forceReencodeCurrent && sourceFormat == targetFormat)
        {
            byte[] existingCopy = recordBytes.ToArray();
            return new RecordUpgradeResult(
                sourceFormat,
                targetFormat,
                existingCopy,
                recordBytes.Length,
                existingCopy.Length,
                AlreadyAtTarget: true);
        }

        byte[] upgraded = targetCodec.Encode(schema, values);
        return new RecordUpgradeResult(
            sourceFormat,
            targetFormat,
            upgraded,
            recordBytes.Length,
            upgraded.Length,
            AlreadyAtTarget: false);
    }

    public static PageUpgradeReport UpgradeSlottedPage(
        TableSchema schema,
        SlottedPage page,
        RowTupleBinaryCodec targetCodec,
        bool compactAfterUpgrade = true,
        bool dryRun = false,
        int pageId = 0)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(page);
        ArgumentNullException.ThrowIfNull(targetCodec);

        byte[]? rollbackSnapshot = dryRun ? null : (byte[])page.RawBytes.Clone();
        int liveScanned = 0;
        int upgradedCount = 0;
        int alreadyCurrent = 0;
        int bytesBefore = 0;
        int bytesAfter = 0;

        try
        {
            int slotCount = page.SlotCount;
            for (int slotIdx = 0; slotIdx < slotCount; slotIdx++)
            {
                if (!page.TryGetRecord(slotIdx, out ReadOnlySpan<byte> currentBytes))
                {
                    continue;
                }

                liveScanned += 1;
                RecordUpgradeResult result = UpgradeRecord(schema, currentBytes, targetCodec);
                bytesBefore += result.BytesBefore;
                bytesAfter += result.BytesAfter;

                if (result.AlreadyAtTarget)
                {
                    alreadyCurrent += 1;
                    continue;
                }

                upgradedCount += 1;
                if (!dryRun)
                {
                    if (!SlottedPageCompactor.TryReplaceRecordInPage(page, slotIdx, result.UpgradedBytes))
                    {
                        throw new StrataStorageException(
                            "ST6084",
                            $"Espaço insuficiente na página {pageId} (slot {slotIdx}) após atualização para tupla binária.");
                    }
                }
            }

            if (!dryRun && compactAfterUpgrade && upgradedCount > 0)
            {
                _ = SlottedPageCompactor.CompactPreservingSlotIds(page);
            }

            int projectedFree = dryRun
                ? page.FreeSpaceBytes + Math.Max(0, bytesBefore - bytesAfter)
                : page.FreeSpaceBytes;

            return new PageUpgradeReport(
                pageId,
                liveScanned,
                upgradedCount,
                alreadyCurrent,
                bytesBefore,
                bytesAfter,
                projectedFree);
        }
        catch
        {
            if (rollbackSnapshot is not null)
            {
                rollbackSnapshot.CopyTo(page.RawBytes, 0);
            }
            throw;
        }
    }

    public static DatabaseUpgradeReport UpgradeTablePages(
        PageManager pages,
        TableSchema schema,
        RowTupleBinaryCodec targetCodec,
        bool dryRun = false)
    {
        ArgumentNullException.ThrowIfNull(pages);
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(targetCodec);

        HashSet<int> visited = new();
        PageId current = new(schema.FirstDataPageId);
        byte[] buffer = new byte[PageManager.PageSize];

        int pagesScanned = 0;
        int pagesModified = 0;
        int recordsUpgraded = 0;
        int recordsAlreadyCurrent = 0;
        long bytesBefore = 0;
        long bytesAfter = 0;

        while (current.IsValid)
        {
            if (!visited.Add(current.Value))
            {
                throw new StrataStorageException(
                    "ST6085",
                    $"Ciclo detectado na cadeia de páginas da tabela '{schema.Name}' na página {current}.");
            }
            if (current.Value >= pages.PageCount)
            {
                throw new StrataStorageException(
                    "ST6086",
                    $"Tabela '{schema.Name}' referencia página inexistente {current} (total={pages.PageCount}).");
            }

            pages.ReadPage(current, buffer);
            SlottedPage slotted = new(buffer);
            PageUpgradeReport pageReport = UpgradeSlottedPage(
                schema,
                slotted,
                targetCodec,
                compactAfterUpgrade: true,
                dryRun: dryRun,
                pageId: current.Value);

            pagesScanned += 1;
            recordsUpgraded += pageReport.UpgradedCount;
            recordsAlreadyCurrent += pageReport.AlreadyCurrentCount;
            bytesBefore += pageReport.BytesBefore;
            bytesAfter += pageReport.BytesAfter;

            if (pageReport.UpgradedCount > 0)
            {
                pagesModified += 1;
                if (!dryRun)
                {
                    pages.WritePage(current, slotted.RawBytes);
                }
            }

            current = slotted.NextPageId;
        }

        return new DatabaseUpgradeReport(
            schema.Name,
            pagesScanned,
            pagesModified,
            recordsUpgraded,
            recordsAlreadyCurrent,
            bytesBefore,
            bytesAfter,
            dryRun);
    }

    public static DatabaseUpgradeReport UpgradeDatabase(
        PageManager pages,
        SchemaCatalog catalog,
        RowTupleBinaryCodec targetCodec,
        bool dryRun = false)
    {
        ArgumentNullException.ThrowIfNull(pages);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(targetCodec);

        int pagesScanned = 0;
        int pagesModified = 0;
        int recordsUpgraded = 0;
        int recordsAlreadyCurrent = 0;
        long bytesBefore = 0;
        long bytesAfter = 0;

        foreach (TableSchema table in catalog.Tables)
        {
            DatabaseUpgradeReport tableRep = UpgradeTablePages(pages, table, targetCodec, dryRun);
            pagesScanned += tableRep.PagesScanned;
            pagesModified += tableRep.PagesModified;
            recordsUpgraded += tableRep.RecordsUpgraded;
            recordsAlreadyCurrent += tableRep.RecordsAlreadyCurrent;
            bytesBefore += tableRep.TotalBytesBefore;
            bytesAfter += tableRep.TotalBytesAfter;
        }

        return new DatabaseUpgradeReport(
            "database",
            pagesScanned,
            pagesModified,
            recordsUpgraded,
            recordsAlreadyCurrent,
            bytesBefore,
            bytesAfter,
            dryRun);
    }

    public static FileHeaderInfo InspectFileHeader(ReadOnlySpan<byte> headerPageBytes)
    {
        if (headerPageBytes.Length != PageManager.PageSize)
        {
            throw new StrataStorageException(
                "ST6087",
                $"Página de cabeçalho deve ter exatamente {PageManager.PageSize} bytes.");
        }

        if (!headerPageBytes[..4].SequenceEqual(FileMagicBytes))
        {
            throw new StrataStorageException("ST6087", "Cabeçalho inválido: magic bytes 'STRT' não encontrados.");
        }

        string magic = Encoding.ASCII.GetString(headerPageBytes[..4]);
        int version = BinaryPrimitives.ReadInt32LittleEndian(headerPageBytes.Slice(4, 4));
        int pageCount = BinaryPrimitives.ReadInt32LittleEndian(headerPageBytes.Slice(8, 4));
        int catalogRoot = BinaryPrimitives.ReadInt32LittleEndian(headerPageBytes.Slice(12, 4));
        uint storedChecksum = BinaryPrimitives.ReadUInt32LittleEndian(headerPageBytes.Slice(HeaderChecksumOffset, 4));
        uint computedChecksum = ComputeHeaderChecksum(headerPageBytes);

        return new FileHeaderInfo(
            magic,
            version,
            pageCount,
            catalogRoot,
            storedChecksum,
            computedChecksum,
            storedChecksum == computedChecksum);
    }

    public static FileHeaderInfo MigrateFileHeaderVersion(Span<byte> headerPageBytes, int targetFormatVersion)
    {
        if (targetFormatVersion <= 0)
        {
            throw new StrataStorageException("ST6088", $"Versão de destino inválida para cabeçalho: {targetFormatVersion}.");
        }

        FileHeaderInfo current = InspectFileHeader(headerPageBytes);
        if (!current.IsChecksumValid)
        {
            throw new StrataStorageException(
                "ST6089",
                $"Não é possível migrar cabeçalho corrompido (checksum esperado 0x{current.StoredChecksum:X8}, obtido 0x{current.ComputedChecksum:X8}).");
        }

        BinaryPrimitives.WriteInt32LittleEndian(headerPageBytes.Slice(4, 4), targetFormatVersion);
        uint updatedChecksum = ComputeHeaderChecksum(headerPageBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(headerPageBytes.Slice(HeaderChecksumOffset, 4), updatedChecksum);
        return InspectFileHeader(headerPageBytes);
    }

    public static string FormatUpgradeSummary(DatabaseUpgradeReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        long saved = Math.Max(0L, report.TotalBytesBefore - report.TotalBytesAfter);
        double ratioPct = report.TotalBytesBefore > 0
            ? (saved * 100.0) / report.TotalBytesBefore
            : 0.0;

        string mode = report.DryRun ? "SIMULAÇÃO (dry-run)" : "APLICADO";
        return $"[{mode}] Escopo='{report.ScopeName}' | Páginas={report.PagesScanned} (mod={report.PagesModified}) | " +
               $"Registros atualizados={report.RecordsUpgraded}, já atuais={report.RecordsAlreadyCurrent} | " +
               $"Bytes={report.TotalBytesBefore}->{report.TotalBytesAfter} (economia={ratioPct:F1}%)";
    }

    private static void ValidateAgainstSchema(TableSchema schema, DbValue[] values)
    {
        if (values.Length != schema.Columns.Count)
        {
            throw new StrataStorageException(
                "ST6082",
                $"Registro legado da tabela '{schema.Name}' tem {values.Length} coluna(s), esperado {schema.Columns.Count}.");
        }

        for (int i = 0; i < schema.Columns.Count; i++)
        {
            ColumnDefinition col = schema.Columns[i];
            DbValue val = values[i];
            if (!col.IsNullable && val.IsNull)
            {
                throw new StrataStorageException("ST6082", $"Registro legado contém NULL inválido na coluna NOT NULL '{col.Name}'.");
            }
            if (!val.IsNull && val.Type != col.Type)
            {
                throw new StrataStorageException(
                    "ST6082",
                    $"Tipo divergente na coluna '{col.Name}': esperado {col.Type}, obtido {val.Type}.");
            }
        }
    }

    private static ReadOnlySpan<byte> TrimLeadingWhitespace(ReadOnlySpan<byte> data)
    {
        int i = 0;
        while (i < data.Length && (data[i] == (byte)' ' || data[i] == (byte)'\t' || data[i] == (byte)'\r' || data[i] == (byte)'\n'))
        {
            i++;
        }
        return data[i..];
    }

    private static uint ComputeHeaderChecksum(ReadOnlySpan<byte> page)
    {
        const uint offsetBasis = 2166136261U;
        const uint prime = 16777619U;
        uint hash = offsetBasis;
        for (int i = 0; i < HeaderReservedBytes; i++)
        {
            if (i >= HeaderChecksumOffset && i < HeaderChecksumOffset + 4)
            {
                continue;
            }
            hash ^= page[i];
            hash *= prime;
        }
        return hash;
    }
}
