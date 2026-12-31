using System;
using System.Collections.Generic;
using System.Linq;

namespace Strata.Core.Migrations.Fixtures;

public enum FixtureColumnKind
{
    Int64,
    String,
    Email,
    Decimal,
    Boolean,
    DateTimeOffset,
    Bytes,
    ForeignKey
}

public sealed record FixtureColumnSpec(
    string Name,
    FixtureColumnKind Kind,
    bool IsPrimaryKey = false,
    bool IsNullable = false,
    double NullProbability = 0.0,
    int MinLength = 4,
    int MaxLength = 16);

public sealed record FixtureForeignKeySpec(
    string ChildTable,
    string ChildColumn,
    string ParentTable,
    string ParentColumn,
    double ZipfExponent = 0.0,
    double NullProbability = 0.0);

public sealed class FixtureTableSpec
{
    public FixtureTableSpec(string name, int rowCount, IReadOnlyList<FixtureColumnSpec> columns)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentOutOfRangeException.ThrowIfNegative(rowCount);
        ArgumentNullException.ThrowIfNull(columns);
        if (columns.Count == 0)
        {
            throw new ArgumentException("Table must declare at least one column.", nameof(columns));
        }

        Name = name;
        RowCount = rowCount;
        Columns = columns;
    }

    public string Name { get; }

    public int RowCount { get; }

    public IReadOnlyList<FixtureColumnSpec> Columns { get; }
}

public sealed class FixtureTableData
{
    public FixtureTableData(
        string tableName,
        IReadOnlyList<FixtureColumnSpec> columns,
        IReadOnlyList<object?[]> rows)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(rows);

        TableName = tableName;
        Columns = columns;
        Rows = rows;
    }

    public string TableName { get; }

    public IReadOnlyList<FixtureColumnSpec> Columns { get; }

    public IReadOnlyList<object?[]> Rows { get; }

    public int FindColumnIndex(string columnName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(columnName);
        for (int i = 0; i < Columns.Count; i++)
        {
            if (string.Equals(Columns[i].Name, columnName, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return -1;
    }
}

public sealed class FixtureDataset
{
    public FixtureDataset(
        ulong seed,
        string version,
        IReadOnlyList<FixtureTableData> tables,
        IReadOnlyList<FixtureForeignKeySpec> foreignKeys)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        ArgumentNullException.ThrowIfNull(tables);
        ArgumentNullException.ThrowIfNull(foreignKeys);

        Seed = seed;
        Version = version;
        Tables = tables;
        ForeignKeys = foreignKeys;
    }

    public ulong Seed { get; }

    public string Version { get; }

    public IReadOnlyList<FixtureTableData> Tables { get; }

    public IReadOnlyList<FixtureForeignKeySpec> ForeignKeys { get; }

    public FixtureTableData? GetTable(string tableName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        for (int i = 0; i < Tables.Count; i++)
        {
            if (string.Equals(Tables[i].TableName, tableName, StringComparison.OrdinalIgnoreCase))
            {
                return Tables[i];
            }
        }

        return null;
    }
}

public sealed class ReferentialDatasetBuilder
{
    private readonly Dictionary<string, FixtureTableSpec> _tables = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<FixtureForeignKeySpec> _foreignKeys = [];
    private string _version = "1.0.0";

    public ReferentialDatasetBuilder WithVersion(string version)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        _version = version;
        return this;
    }

    public ReferentialDatasetBuilder AddTable(FixtureTableSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        if (_tables.ContainsKey(spec.Name))
        {
            throw new InvalidOperationException($"Table '{spec.Name}' is already registered.");
        }

        HashSet<string> columnNames = new(StringComparer.OrdinalIgnoreCase);
        foreach (FixtureColumnSpec col in spec.Columns)
        {
            if (string.IsNullOrWhiteSpace(col.Name))
            {
                throw new ArgumentException($"Table '{spec.Name}' contains a column with an empty name.", nameof(spec));
            }

            if (!columnNames.Add(col.Name))
            {
                throw new InvalidOperationException($"Table '{spec.Name}' has duplicate column '{col.Name}'.");
            }
        }

        _tables.Add(spec.Name, spec);
        return this;
    }

    public ReferentialDatasetBuilder AddForeignKey(FixtureForeignKeySpec foreignKey)
    {
        ArgumentNullException.ThrowIfNull(foreignKey);
        if (double.IsNaN(foreignKey.ZipfExponent) || double.IsInfinity(foreignKey.ZipfExponent) || foreignKey.ZipfExponent < 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(foreignKey), foreignKey.ZipfExponent, "Zipf exponent must be non-negative and finite.");
        }

        if (foreignKey.NullProbability < 0.0 || foreignKey.NullProbability > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(foreignKey), foreignKey.NullProbability, "Null probability must be in [0, 1].");
        }

        _foreignKeys.Add(foreignKey);
        return this;
    }

    public FixtureDataset Build(ulong seed)
    {
        ValidateReferences();
        List<string> order = ResolveTopologicalOrder();
        DeterministicDataSeeder rootSeeder = new(seed);
        Dictionary<string, FixtureTableData> built = new(StringComparer.OrdinalIgnoreCase);
        List<FixtureTableData> orderedTables = new(order.Count);

        foreach (string tableName in order)
        {
            FixtureTableSpec spec = _tables[tableName];
            DeterministicDataSeeder tableSeeder = rootSeeder.DeriveSeeder($"table:{spec.Name}");
            FixtureTableData data = GenerateTable(spec, tableSeeder, built);
            built.Add(spec.Name, data);
            orderedTables.Add(data);
        }

        return new FixtureDataset(seed, _version, orderedTables, _foreignKeys.ToArray());
    }

    private void ValidateReferences()
    {
        foreach (FixtureForeignKeySpec fk in _foreignKeys)
        {
            if (!_tables.TryGetValue(fk.ChildTable, out FixtureTableSpec? child))
            {
                throw new InvalidOperationException($"Foreign key child table '{fk.ChildTable}' does not exist.");
            }

            if (!_tables.TryGetValue(fk.ParentTable, out FixtureTableSpec? parent))
            {
                throw new InvalidOperationException($"Foreign key parent table '{fk.ParentTable}' does not exist.");
            }

            if (!child.Columns.Any(c => string.Equals(c.Name, fk.ChildColumn, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException($"Child column '{fk.ChildTable}.{fk.ChildColumn}' does not exist.");
            }

            if (!parent.Columns.Any(c => string.Equals(c.Name, fk.ParentColumn, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException($"Parent column '{fk.ParentTable}.{fk.ParentColumn}' does not exist.");
            }
        }
    }

    private List<string> ResolveTopologicalOrder()
    {
        Dictionary<string, int> inDegree = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, List<string>> dependents = new(StringComparer.OrdinalIgnoreCase);

        foreach (string tableName in _tables.Keys)
        {
            inDegree[tableName] = 0;
            dependents[tableName] = [];
        }

        foreach (FixtureForeignKeySpec fk in _foreignKeys)
        {
            dependents[fk.ParentTable].Add(fk.ChildTable);
            inDegree[fk.ChildTable]++;
        }

        List<string> ready = inDegree
            .Where(pair => pair.Value == 0)
            .Select(pair => pair.Key)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        List<string> order = new(_tables.Count);
        while (ready.Count > 0)
        {
            string current = ready[0];
            ready.RemoveAt(0);
            order.Add(current);

            foreach (string child in dependents[current])
            {
                inDegree[child]--;
                if (inDegree[child] == 0)
                {
                    ready.Add(child);
                }
            }

            ready.Sort(StringComparer.OrdinalIgnoreCase);
        }

        if (order.Count != _tables.Count)
        {
            throw new InvalidOperationException("Foreign key graph contains a cycle and cannot be ordered topologically.");
        }

        return order;
    }

    private FixtureTableData GenerateTable(
        FixtureTableSpec spec,
        DeterministicDataSeeder tableSeeder,
        IReadOnlyDictionary<string, FixtureTableData> builtTables)
    {
        Dictionary<string, FixtureForeignKeySpec> fkByColumn = _foreignKeys
            .Where(fk => string.Equals(fk.ChildTable, spec.Name, StringComparison.OrdinalIgnoreCase))
            .ToDictionary(fk => fk.ChildColumn, StringComparer.OrdinalIgnoreCase);

        Dictionary<string, ZipfianKeyDistribution?> distributions = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, List<object?>> parentValues = new(StringComparer.OrdinalIgnoreCase);

        foreach (KeyValuePair<string, FixtureForeignKeySpec> entry in fkByColumn)
        {
            FixtureForeignKeySpec fk = entry.Value;
            FixtureTableData parent = builtTables[fk.ParentTable];
            int parentColIndex = parent.FindColumnIndex(fk.ParentColumn);
            List<object?> keys = parent.Rows
                .Select(row => row[parentColIndex])
                .Where(value => value is not null)
                .ToList();

            if (keys.Count == 0 && spec.RowCount > 0 && fk.NullProbability < 1.0)
            {
                throw new InvalidOperationException($"Parent table '{fk.ParentTable}' has no non-null keys for '{spec.Name}.{fk.ChildColumn}'.");
            }

            parentValues[entry.Key] = keys;
            distributions[entry.Key] = fk.ZipfExponent > 0.0 && keys.Count > 0
                ? new ZipfianKeyDistribution(keys.Count, fk.ZipfExponent, tableSeeder.DeriveSeeder($"zipf:{entry.Key}").Seed)
                : null;
        }

        List<object?[]> rows = new(spec.RowCount);
        for (int rowIndex = 0; rowIndex < spec.RowCount; rowIndex++)
        {
            object?[] values = new object?[spec.Columns.Count];
            for (int colIndex = 0; colIndex < spec.Columns.Count; colIndex++)
            {
                FixtureColumnSpec col = spec.Columns[colIndex];
                if (fkByColumn.TryGetValue(col.Name, out FixtureForeignKeySpec? fk))
                {
                    List<object?> keys = parentValues[col.Name];
                    if (keys.Count == 0 || (col.IsNullable && tableSeeder.NextBoolean(fk.NullProbability)))
                    {
                        values[colIndex] = null;
                    }
                    else
                    {
                        ZipfianKeyDistribution? zipf = distributions[col.Name];
                        int picked = zipf is not null ? zipf.NextIndex() : tableSeeder.NextInt32(0, keys.Count);
                        values[colIndex] = keys[picked];
                    }

                    continue;
                }

                values[colIndex] = GenerateColumnValue(col, rowIndex, tableSeeder);
            }

            rows.Add(values);
        }

        return new FixtureTableData(spec.Name, spec.Columns, rows);
    }

    private static object? GenerateColumnValue(FixtureColumnSpec col, int rowIndex, DeterministicDataSeeder seeder)
    {
        if (col.IsPrimaryKey && col.Kind == FixtureColumnKind.Int64)
        {
            return (long)(rowIndex + 1);
        }

        if (col.IsPrimaryKey && col.Kind == FixtureColumnKind.String)
        {
            return $"{col.Name}_{rowIndex + 1}";
        }

        if (col.IsNullable && seeder.NextBoolean(col.NullProbability))
        {
            return null;
        }

        return col.Kind switch
        {
            FixtureColumnKind.Int64 => seeder.NextInt64(1L, 1_000_000L),
            FixtureColumnKind.String => seeder.NextString(col.MinLength, col.MaxLength),
            FixtureColumnKind.Email => seeder.NextEmail($"user{rowIndex + 1}"),
            FixtureColumnKind.Decimal => seeder.NextDecimal(0.01m, 10000.00m, 2),
            FixtureColumnKind.Boolean => seeder.NextBoolean(),
            FixtureColumnKind.DateTimeOffset => seeder.NextDateTimeOffset(),
            FixtureColumnKind.Bytes => seeder.NextBytes(Math.Max(1, col.MinLength)),
            _ => throw new InvalidOperationException($"Unsupported fixture column kind '{col.Kind}' without foreign key binding.")
        };
    }
}
