using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace Strata.Core.Storage;

public sealed class StrataStorageException : Exception
{
    public string Code { get; }

    public StrataStorageException(string code, string message)
        : base(message)
    {
        Code = code;
    }
}

public readonly record struct PageId(int Value)
{
    public static readonly PageId Invalid = new(-1);
    public bool IsValid => Value >= 0;
    public override string ToString() => Value.ToString();
}

/// <summary>
/// Gerencia páginas fixas de 4.096 bytes em disco com cabeçalho versionado,
/// detecção de corrupção por checksum FNV-1a e alocação segura.
/// </summary>
public sealed class PageManager : IDisposable
{
    public const int PageSize = 4096;
    public const int FormatVersion = 1;
    private static readonly byte[] MagicBytes = Encoding.ASCII.GetBytes("STRT");
    private const int HeaderMagicOffset = 0;
    private const int HeaderVersionOffset = 4;
    private const int HeaderPageCountOffset = 8;
    private const int HeaderCatalogRootOffset = 12;
    private const int HeaderChecksumOffset = 16;
    private const int HeaderReservedBytes = 64;

    private readonly string _filePath;
    private FileStream _stream;
    private int _pageCount;
    private int _catalogRootPage;
    private bool _disposed;

    private PageManager(string filePath, FileStream stream, int pageCount, int catalogRootPage)
    {
        _filePath = filePath;
        _stream = stream;
        _pageCount = pageCount;
        _catalogRootPage = catalogRootPage;
    }

    public string FilePath => _filePath;
    public int PageCount => _pageCount;
    public PageId CatalogRootPage => new(_catalogRootPage);

    public static PageManager OpenOrCreate(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new StrataStorageException("ST0001", "Caminho de arquivo do banco inválido.");
        }

        string fullPath = Path.GetFullPath(filePath);
        string? dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        bool exists = File.Exists(fullPath) && new FileInfo(fullPath).Length > 0;
        FileStream stream = new(fullPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

        try
        {
            if (!exists)
            {
                byte[] headerPage = new byte[PageSize];
                WriteHeaderBytes(headerPage, FormatVersion, pageCount: 1, catalogRootPage: -1);
                stream.Seek(0, SeekOrigin.Begin);
                stream.Write(headerPage, 0, PageSize);
                stream.Flush(flushToDisk: true);
                return new PageManager(fullPath, stream, 1, -1);
            }

            if (stream.Length < PageSize)
            {
                throw new StrataStorageException("ST0002", $"Arquivo '{fullPath}' truncado ou corrompido (tamanho menor que uma página).");
            }

            byte[] firstPage = new byte[PageSize];
            stream.Seek(0, SeekOrigin.Begin);
            ReadExact(stream, firstPage);

            if (!firstPage.AsSpan(HeaderMagicOffset, 4).SequenceEqual(MagicBytes))
            {
                throw new StrataStorageException("ST0003", "Cabeçalho inválido: arquivo não é um banco strata-sql válido.");
            }

            int version = BinaryPrimitives.ReadInt32LittleEndian(firstPage.AsSpan(HeaderVersionOffset, 4));
            if (version != FormatVersion)
            {
                throw new StrataStorageException("ST0004", $"Versão de formato incompatível: v{version} (esperada: v{FormatVersion}).");
            }

            uint storedChecksum = BinaryPrimitives.ReadUInt32LittleEndian(firstPage.AsSpan(HeaderChecksumOffset, 4));
            uint computedChecksum = ComputeHeaderChecksum(firstPage);
            if (storedChecksum != computedChecksum)
            {
                throw new StrataStorageException("ST0005", "Checksum do cabeçalho inválido (dados corrompidos).");
            }

            int pageCount = BinaryPrimitives.ReadInt32LittleEndian(firstPage.AsSpan(HeaderPageCountOffset, 4));
            int catalogRoot = BinaryPrimitives.ReadInt32LittleEndian(firstPage.AsSpan(HeaderCatalogRootOffset, 4));
            if (pageCount < 1 || stream.Length < (long)pageCount * PageSize)
            {
                throw new StrataStorageException("ST0006", "Contagem de páginas inconsistente com o tamanho do arquivo.");
            }

            return new PageManager(fullPath, stream, pageCount, catalogRoot);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    public PageId AllocatePage()
    {
        EnsureOpen();
        int newId = _pageCount;
        byte[] blank = new byte[PageSize];
        long offset = (long)newId * PageSize;
        _stream.Seek(offset, SeekOrigin.Begin);
        _stream.Write(blank, 0, PageSize);
        _pageCount += 1;
        FlushHeader();
        return new PageId(newId);
    }

    public void SetCatalogRootPage(PageId pageId)
    {
        EnsureOpen();
        if (pageId.Value >= _pageCount)
        {
            throw new StrataStorageException("ST0007", $"Página de catálogo {pageId} fora dos limites.");
        }
        _catalogRootPage = pageId.Value;
        FlushHeader();
    }

    public void ReadPage(PageId pageId, Span<byte> destination)
    {
        EnsureOpen();
        if (!pageId.IsValid || pageId.Value >= _pageCount)
        {
            throw new StrataStorageException("ST0008", $"Leitura fora dos limites: página {pageId}.");
        }
        if (destination.Length < PageSize)
        {
            throw new ArgumentException($"Buffer de destino deve ter pelo menos {PageSize} bytes.", nameof(destination));
        }

        _stream.Seek((long)pageId.Value * PageSize, SeekOrigin.Begin);
        ReadExact(_stream, destination[..PageSize]);
    }

    public void WritePage(PageId pageId, ReadOnlySpan<byte> source)
    {
        EnsureOpen();
        if (!pageId.IsValid || pageId.Value >= _pageCount)
        {
            throw new StrataStorageException("ST0009", $"Gravação fora dos limites: página {pageId}.");
        }
        if (source.Length != PageSize)
        {
            throw new ArgumentException($"Página deve ter exatamente {PageSize} bytes.", nameof(source));
        }

        _stream.Seek((long)pageId.Value * PageSize, SeekOrigin.Begin);
        _stream.Write(source);
        _stream.Flush(flushToDisk: true);
    }

    public void Flush()
    {
        EnsureOpen();
        _stream.Flush(flushToDisk: true);
    }

    private void FlushHeader()
    {
        byte[] headerPage = new byte[PageSize];
        _stream.Seek(0, SeekOrigin.Begin);
        ReadExact(_stream, headerPage);
        WriteHeaderBytes(headerPage, FormatVersion, _pageCount, _catalogRootPage);
        _stream.Seek(0, SeekOrigin.Begin);
        _stream.Write(headerPage, 0, PageSize);
        _stream.Flush(flushToDisk: true);
    }

    private static void WriteHeaderBytes(byte[] page, int version, int pageCount, int catalogRootPage)
    {
        MagicBytes.CopyTo(page, HeaderMagicOffset);
        BinaryPrimitives.WriteInt32LittleEndian(page.AsSpan(HeaderVersionOffset, 4), version);
        BinaryPrimitives.WriteInt32LittleEndian(page.AsSpan(HeaderPageCountOffset, 4), pageCount);
        BinaryPrimitives.WriteInt32LittleEndian(page.AsSpan(HeaderCatalogRootOffset, 4), catalogRootPage);
        uint checksum = ComputeHeaderChecksum(page);
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(HeaderChecksumOffset, 4), checksum);
    }

    private static uint ComputeHeaderChecksum(ReadOnlySpan<byte> page)
    {
        const uint offsetBasis = 2166136261u;
        const uint prime = 16777619u;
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

    private static void ReadExact(FileStream stream, Span<byte> buffer)
    {
        int readTotal = 0;
        while (readTotal < buffer.Length)
        {
            int n = stream.Read(buffer[readTotal..]);
            if (n == 0)
            {
                throw new StrataStorageException("ST0010", "Fim inesperado de arquivo ao ler página.");
            }
            readTotal += n;
        }
    }

    private void EnsureOpen()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(PageManager));
        }
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            _stream.Dispose();
            _disposed = true;
        }
    }
}
