using System;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace Strata.Core.Storage;

public sealed record BackupManifest(
    int FormatVersion,
    DateTimeOffset CreatedAtUtc,
    string DatabaseFileName,
    string DatabaseSha256,
    long DatabaseSizeBytes);

/// <summary>
/// Gerenciador de backup consistente em disco com manifesto SHA-256,
/// gravação atômica via arquivo temporário e restauração segura.
/// </summary>
public static class ConsistentBackupManager
{
    public const int ManifestVersion = 1;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static BackupManifest CreateBackup(string sourceDbPath, string backupDirectory)
    {
        if (string.IsNullOrWhiteSpace(sourceDbPath) || !File.Exists(sourceDbPath))
        {
            throw new StrataStorageException("ST0901", $"Arquivo de banco '{sourceDbPath}' não encontrado para backup.");
        }
        if (string.IsNullOrWhiteSpace(backupDirectory))
        {
            throw new StrataStorageException("ST0902", "Diretório de backup inválido.");
        }

        Directory.CreateDirectory(backupDirectory);
        string dbFileName = Path.GetFileName(sourceDbPath);
        string destDbPath = Path.Combine(backupDirectory, dbFileName);
        string tempDbPath = destDbPath + $".tmp.{Guid.NewGuid():N}";

        byte[] dbBytes = File.ReadAllBytes(sourceDbPath);
        string sha256 = Convert.ToHexString(SHA256.HashData(dbBytes));

        File.WriteAllBytes(tempDbPath, dbBytes);
        File.Move(tempDbPath, destDbPath, overwrite: true);

        BackupManifest manifest = new(
            ManifestVersion,
            DateTimeOffset.UtcNow,
            dbFileName,
            sha256,
            dbBytes.LongLength);

        string manifestPath = Path.Combine(backupDirectory, $"{dbFileName}.manifest.json");
        string tempManifestPath = manifestPath + $".tmp.{Guid.NewGuid():N}";
        File.WriteAllBytes(tempManifestPath, JsonSerializer.SerializeToUtf8Bytes(manifest, JsonOptions));
        File.Move(tempManifestPath, manifestPath, overwrite: true);

        return manifest;
    }

    public static bool VerifyBackup(string backupDirectory, string dbFileName)
    {
        string dbPath = Path.Combine(backupDirectory, dbFileName);
        string manifestPath = Path.Combine(backupDirectory, $"{dbFileName}.manifest.json");
        if (!File.Exists(dbPath) || !File.Exists(manifestPath))
        {
            return false;
        }

        BackupManifest? manifest = JsonSerializer.Deserialize<BackupManifest>(File.ReadAllText(manifestPath), JsonOptions);
        if (manifest is null || manifest.FormatVersion != ManifestVersion)
        {
            return false;
        }

        byte[] actualBytes = File.ReadAllBytes(dbPath);
        string actualSha = Convert.ToHexString(SHA256.HashData(actualBytes));
        return string.Equals(actualSha, manifest.DatabaseSha256, StringComparison.OrdinalIgnoreCase);
    }

    public static void RestoreBackup(string backupDirectory, string dbFileName, string targetDbPath)
    {
        if (!VerifyBackup(backupDirectory, dbFileName))
        {
            throw new StrataStorageException("ST0903", "Backup inválido ou corrompido: restauração abortada.");
        }

        string sourceBackup = Path.Combine(backupDirectory, dbFileName);
        string fullTarget = Path.GetFullPath(targetDbPath);
        string? dir = Path.GetDirectoryName(fullTarget);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string tempTarget = fullTarget + $".tmp.{Guid.NewGuid():N}";
        File.Copy(sourceBackup, tempTarget, overwrite: true);
        File.Move(tempTarget, fullTarget, overwrite: true);

        string sourceWal = sourceBackup + ".wal";
        if (File.Exists(sourceWal))
        {
            string targetWal = fullTarget + ".wal";
            string tempWal = targetWal + $".tmp.{Guid.NewGuid():N}";
            File.Copy(sourceWal, tempWal, overwrite: true);
            File.Move(tempWal, targetWal, overwrite: true);
        }
    }

    public static System.Collections.Generic.IReadOnlyList<BackupManifest> ListManifests(string backupDirectory)
    {
        if (string.IsNullOrWhiteSpace(backupDirectory) || !Directory.Exists(backupDirectory))
        {
            return Array.Empty<BackupManifest>();
        }
        System.Collections.Generic.List<BackupManifest> list = new();
        foreach (string path in Directory.GetFiles(backupDirectory, "*.manifest.json"))
        {
            try
            {
                BackupManifest? manifest = JsonSerializer.Deserialize<BackupManifest>(File.ReadAllText(path), JsonOptions);
                if (manifest is not null && manifest.FormatVersion == ManifestVersion)
                {
                    list.Add(manifest);
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException)
            {
            }
        }
        return list;
    }

    public static int CleanupOrphanTempFiles(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return 0;
        }
        int deleted = 0;
        foreach (string file in Directory.GetFiles(directory, "*.tmp.*"))
        {
            try
            {
                File.Delete(file);
                deleted += 1;
            }
            catch (IOException)
            {
            }
        }
        return deleted;
    }
}
