using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Strata.Core.Migrations.Engine;

public enum SimulationRiskLevel
{
    Low,
    Medium,
    High,
    Critical
}

public sealed record SimulatedStepResult(
    int Order,
    string Version,
    string Name,
    MigrationDirection Direction,
    int StatementCount,
    long EstimatedDurationMs,
    SimulationRiskLevel RiskLevel,
    bool Transactional,
    IReadOnlyList<string> Warnings);

public sealed record DryRunSimulationReport(
    MigrationDirection Direction,
    bool CanExecuteSafely,
    string? ProjectedVersion,
    int TotalStatements,
    long TotalEstimatedDurationMs,
    SimulationRiskLevel OverallRisk,
    IReadOnlyList<SimulatedStepResult> Steps,
    IReadOnlyList<string> BlockingErrors);

public sealed class DryRunPlanSimulator
{
    public DryRunSimulationReport Simulate(
        MigrationPlan plan,
        VersionLockTableManager lockManager,
        bool failOnDestructive = false)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(lockManager);

        var simulatedApplied = new HashSet<string>(
            lockManager.GetAppliedHistory().Select(r => r.Version),
            StringComparer.OrdinalIgnoreCase);

        var stepResults = new List<SimulatedStepResult>(plan.Steps.Count);
        var blockingErrors = new List<string>();
        int totalStatements = 0;
        long totalDurationMs = 0;
        SimulationRiskLevel overallRisk = SimulationRiskLevel.Low;

        foreach (PlannedMigrationStep step in plan.Steps)
        {
            var warnings = new List<string>();
            if (!step.Transactional)
            {
                warnings.Add($"Step '{step.Version}' runs outside a transaction and cannot be auto-rolled back on failure.");
            }

            if (step.Direction == MigrationDirection.Up)
            {
                if (!simulatedApplied.Add(step.Version))
                {
                    blockingErrors.Add($"Step '{step.Version}' cannot be applied because it is already applied.");
                }
            }
            else if (!simulatedApplied.Remove(step.Version))
            {
                blockingErrors.Add($"Step '{step.Version}' cannot be rolled back because it is not currently applied.");
            }

            IReadOnlyList<string> statements = SplitSqlStatements(step.Sql);
            if (statements.Count == 0)
            {
                blockingErrors.Add($"Step '{step.Version}' contains no executable SQL statements.");
            }

            SimulationRiskLevel stepRisk = AnalyzeStatements(step.Version, statements, warnings);
            if (failOnDestructive && stepRisk >= SimulationRiskLevel.High)
            {
                blockingErrors.Add($"Step '{step.Version}' was blocked due to {stepRisk} destructive risk.");
            }

            long estimatedMs = EstimateDurationMs(statements, stepRisk);
            totalStatements += statements.Count;
            totalDurationMs += estimatedMs;
            if (stepRisk > overallRisk)
            {
                overallRisk = stepRisk;
            }

            stepResults.Add(new SimulatedStepResult(
                step.Order,
                step.Version,
                step.Name,
                step.Direction,
                statements.Count,
                estimatedMs,
                stepRisk,
                step.Transactional,
                warnings));
        }

        string? projectedVersion = ResolveHighestVersion(simulatedApplied);
        return new DryRunSimulationReport(
            plan.Direction,
            blockingErrors.Count == 0,
            projectedVersion,
            totalStatements,
            totalDurationMs,
            overallRisk,
            stepResults,
            blockingErrors);
    }

    public static IReadOnlyList<string> SplitSqlStatements(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            return [];
        }

        var statements = new List<string>();
        var current = new StringBuilder();
        bool inSingleQuote = false;
        bool inLineComment = false;
        bool inBlockComment = false;

        for (int i = 0; i < sql.Length; i++)
        {
            char c = sql[i];
            char next = i + 1 < sql.Length ? sql[i + 1] : '\0';

            if (inLineComment)
            {
                if (c == '\n')
                {
                    inLineComment = false;
                }
                continue;
            }

            if (inBlockComment)
            {
                if (c == '*' && next == '/')
                {
                    inBlockComment = false;
                    i++;
                }
                continue;
            }

            if (inSingleQuote)
            {
                current.Append(c);
                if (c == '\'')
                {
                    if (next == '\'')
                    {
                        current.Append(next);
                        i++;
                    }
                    else
                    {
                        inSingleQuote = false;
                    }
                }
                continue;
            }

            if (c == '-' && next == '-')
            {
                inLineComment = true;
                i++;
                continue;
            }

            if (c == '/' && next == '*')
            {
                inBlockComment = true;
                i++;
                continue;
            }

            if (c == '\'')
            {
                inSingleQuote = true;
                current.Append(c);
                continue;
            }

            if (c == ';')
            {
                string statement = current.ToString().Trim();
                if (statement.Length > 0)
                {
                    statements.Add(statement);
                }
                current.Clear();
                continue;
            }

            current.Append(c);
        }

        string tail = current.ToString().Trim();
        if (tail.Length > 0)
        {
            statements.Add(tail);
        }

        return statements;
    }

    private static SimulationRiskLevel AnalyzeStatements(
        string version,
        IReadOnlyList<string> statements,
        List<string> warnings)
    {
        SimulationRiskLevel maxRisk = SimulationRiskLevel.Low;
        foreach (string stmt in statements)
        {
            string upper = stmt.ToUpperInvariant();
            if (upper.Contains("DROP TABLE", StringComparison.Ordinal) ||
                upper.Contains("DROP SCHEMA", StringComparison.Ordinal) ||
                upper.Contains("TRUNCATE", StringComparison.Ordinal))
            {
                maxRisk = SimulationRiskLevel.Critical;
                warnings.Add($"Step '{version}' contains destructive DDL/truncate operation.");
            }
            else if (upper.Contains("DELETE FROM", StringComparison.Ordinal) &&
                     !upper.Contains(" WHERE ", StringComparison.Ordinal) &&
                     !upper.Contains("\nWHERE ", StringComparison.Ordinal))
            {
                if (maxRisk < SimulationRiskLevel.High)
                {
                    maxRisk = SimulationRiskLevel.High;
                }
                warnings.Add($"Step '{version}' executes DELETE without a WHERE clause.");
            }
            else if (upper.Contains("DROP COLUMN", StringComparison.Ordinal) ||
                     upper.Contains("ALTER TABLE", StringComparison.Ordinal))
            {
                if (maxRisk < SimulationRiskLevel.Medium)
                {
                    maxRisk = SimulationRiskLevel.Medium;
                }
                warnings.Add($"Step '{version}' alters existing table structure.");
            }
        }

        return maxRisk;
    }

    private static long EstimateDurationMs(IReadOnlyList<string> statements, SimulationRiskLevel risk)
    {
        long baseMs = 0;
        foreach (string stmt in statements)
        {
            baseMs += 15 + (stmt.Length / 40);
        }

        return risk switch
        {
            SimulationRiskLevel.Critical => baseMs * 2,
            SimulationRiskLevel.High => (long)(baseMs * 1.5),
            SimulationRiskLevel.Medium => (long)(baseMs * 1.25),
            _ => baseMs
        };
    }

    private static string? ResolveHighestVersion(HashSet<string> versions)
    {
        if (versions.Count == 0)
        {
            return null;
        }

        List<string> sorted = versions.ToList();
        sorted.Sort(MigrationScriptManifest.CompareVersions);
        return sorted[^1];
    }
}
