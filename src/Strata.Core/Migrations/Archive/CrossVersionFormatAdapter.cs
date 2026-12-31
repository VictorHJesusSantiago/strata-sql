using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Migrations.Archive;

public readonly record struct ArchiveFormatVersion(int Major, int Minor, int Patch)
    : IComparable<ArchiveFormatVersion>
{
    public int CompareTo(ArchiveFormatVersion other)
    {
        var cmp = Major.CompareTo(other.Major);
        if (cmp != 0)
        {
            return cmp;
        }

        cmp = Minor.CompareTo(other.Minor);
        return cmp != 0 ? cmp : Patch.CompareTo(other.Patch);
    }

    public static ArchiveFormatVersion Parse(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new FormatException("Format version cannot be null or whitespace.");
        }

        var parts = text.Trim().Split('.');
        if (parts.Length != 3
            || !int.TryParse(parts[0], out var major)
            || !int.TryParse(parts[1], out var minor)
            || !int.TryParse(parts[2], out var patch)
            || major < 0
            || minor < 0
            || patch < 0)
        {
            throw new FormatException($"Invalid archive format version '{text}'. Expected non-negative major.minor.patch.");
        }

        return new ArchiveFormatVersion(major, minor, patch);
    }

    public override string ToString() => $"{Major}.{Minor}.{Patch}";
}

public sealed record ArchivePayloadRecord(
    string Kind,
    string Key,
    IReadOnlyDictionary<string, string?> Fields);

public sealed record ArchiveEnvelope(
    ArchiveFormatVersion Version,
    string Engine,
    IReadOnlyDictionary<string, string> Metadata,
    IReadOnlyList<ArchivePayloadRecord> Records);

public sealed record AdaptationReport(
    ArchiveFormatVersion SourceVersion,
    ArchiveFormatVersion TargetVersion,
    int AppliedSteps,
    IReadOnlyList<string> Warnings,
    ArchiveEnvelope Result);

public sealed record FormatMigrationStep(
    ArchiveFormatVersion From,
    ArchiveFormatVersion To,
    Func<ArchiveEnvelope, List<string>, ArchiveEnvelope> Transform);

public sealed class CrossVersionFormatAdapter
{
    private readonly List<FormatMigrationStep> _steps = new();

    public CrossVersionFormatAdapter(bool includeDefaultSteps = true)
    {
        if (includeDefaultSteps)
        {
            RegisterDefaultSteps();
        }
    }

    public void RegisterStep(FormatMigrationStep step)
    {
        ArgumentNullException.ThrowIfNull(step);
        if (step.From.Equals(step.To))
        {
            throw new ArgumentException($"Migration step cannot map version {step.From} to itself.", nameof(step));
        }

        if (_steps.Any(s => s.From.Equals(step.From) && s.To.Equals(step.To)))
        {
            throw new InvalidOperationException($"Migration step from {step.From} to {step.To} is already registered.");
        }

        _steps.Add(step);
    }

    public bool CanAdapt(ArchiveFormatVersion source, ArchiveFormatVersion target)
    {
        if (source.Equals(target))
        {
            return true;
        }

        return FindPath(source, target) is not null;
    }

    public AdaptationReport Adapt(ArchiveEnvelope envelope, ArchiveFormatVersion targetVersion)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        var warnings = new List<string>();

        if (envelope.Version.Equals(targetVersion))
        {
            return new AdaptationReport(
                envelope.Version,
                targetVersion,
                0,
                warnings,
                CloneEnvelope(envelope));
        }

        var path = FindPath(envelope.Version, targetVersion);
        if (path is null)
        {
            throw new NotSupportedException($"No migration path exists from archive format {envelope.Version} to {targetVersion}.");
        }

        var current = CloneEnvelope(envelope);
        foreach (var step in path)
        {
            current = step.Transform(current, warnings);
            current = current with { Version = step.To };
        }

        return new AdaptationReport(
            envelope.Version,
            targetVersion,
            path.Count,
            warnings,
            current);
    }

    private List<FormatMigrationStep>? FindPath(ArchiveFormatVersion start, ArchiveFormatVersion target)
    {
        var queue = new Queue<(ArchiveFormatVersion Version, List<FormatMigrationStep> Path)>();
        var visited = new HashSet<ArchiveFormatVersion> { start };
        queue.Enqueue((start, new List<FormatMigrationStep>()));

        while (queue.Count > 0)
        {
            var (current, path) = queue.Dequeue();
            foreach (var step in _steps.Where(s => s.From.Equals(current)))
            {
                if (!visited.Add(step.To))
                {
                    continue;
                }

                var nextPath = new List<FormatMigrationStep>(path) { step };
                if (step.To.Equals(target))
                {
                    return nextPath;
                }

                queue.Enqueue((step.To, nextPath));
            }
        }

        return null;
    }

    private void RegisterDefaultSteps()
    {
        var v100 = new ArchiveFormatVersion(1, 0, 0);
        var v110 = new ArchiveFormatVersion(1, 1, 0);
        var v200 = new ArchiveFormatVersion(2, 0, 0);
        var v210 = new ArchiveFormatVersion(2, 1, 0);

        RegisterStep(new FormatMigrationStep(v100, v110, Upgrade100To110));
        RegisterStep(new FormatMigrationStep(v110, v200, Upgrade110To200));
        RegisterStep(new FormatMigrationStep(v200, v210, Upgrade200To210));
    }

    private static ArchiveEnvelope Upgrade100To110(ArchiveEnvelope env, List<string> warnings)
    {
        var meta = new Dictionary<string, string>(env.Metadata, StringComparer.OrdinalIgnoreCase);
        if (meta.Remove("created", out var createdValue))
        {
            meta["created_utc"] = createdValue;
        }

        if (!meta.ContainsKey("checksum_algo"))
        {
            meta["checksum_algo"] = "SHA256";
        }

        var records = env.Records
            .Select(r => new ArchivePayloadRecord(
                r.Kind.Trim().ToLowerInvariant(),
                r.Key,
                new Dictionary<string, string?>(r.Fields, StringComparer.OrdinalIgnoreCase)))
            .ToList();

        return env with { Metadata = meta, Records = records };
    }

    private static ArchiveEnvelope Upgrade110To200(ArchiveEnvelope env, List<string> warnings)
    {
        var meta = new Dictionary<string, string>(env.Metadata, StringComparer.OrdinalIgnoreCase);
        if (meta.Remove("engine_version", out var engineVersion))
        {
            meta["source_engine_version"] = engineVersion;
        }

        if (meta.ContainsKey("legacy_flags"))
        {
            warnings.Add("Deprecated metadata key 'legacy_flags' retained during 1.1.0 -> 2.0.0 upgrade.");
        }

        var records = new List<ArchivePayloadRecord>(env.Records.Count);
        foreach (var record in env.Records)
        {
            var fields = new Dictionary<string, string?>(record.Fields, StringComparer.OrdinalIgnoreCase);
            if (string.Equals(record.Kind, "table", StringComparison.OrdinalIgnoreCase))
            {
                if (fields.Remove("type", out var rawType))
                {
                    fields["logical_type"] = rawType;
                }

                if (!fields.ContainsKey("nullable"))
                {
                    fields["nullable"] = "true";
                }
            }

            records.Add(record with { Fields = fields });
        }

        return env with { Metadata = meta, Records = records };
    }

    private static ArchiveEnvelope Upgrade200To210(ArchiveEnvelope env, List<string> warnings)
    {
        var meta = new Dictionary<string, string>(env.Metadata, StringComparer.OrdinalIgnoreCase);
        meta["adapted_from"] = env.Version.ToString();

        var records = new List<ArchivePayloadRecord>(env.Records.Count);
        foreach (var record in env.Records)
        {
            if (string.IsNullOrWhiteSpace(record.Key))
            {
                throw new InvalidOperationException($"Record of kind '{record.Kind}' has an empty key.");
            }

            var fields = new Dictionary<string, string?>(record.Fields, StringComparer.OrdinalIgnoreCase);
            if (string.Equals(record.Kind, "data", StringComparison.OrdinalIgnoreCase) && !fields.ContainsKey("encoding"))
            {
                fields["encoding"] = "utf-8";
            }

            records.Add(record with { Fields = fields });
        }

        return env with { Metadata = meta, Records = records };
    }

    private static ArchiveEnvelope CloneEnvelope(ArchiveEnvelope env)
    {
        var meta = new Dictionary<string, string>(env.Metadata, StringComparer.OrdinalIgnoreCase);
        var records = env.Records
            .Select(r => new ArchivePayloadRecord(
                r.Kind,
                r.Key,
                new Dictionary<string, string?>(r.Fields, StringComparer.OrdinalIgnoreCase)))
            .ToList();
        return new ArchiveEnvelope(env.Version, env.Engine, meta, records);
    }
}
