using System;
using System.Collections.Generic;
using System.Data;
using Strata.Core.Sdk.Mapping;
using Xunit;

namespace Strata.Core.Tests.Sdk.Mapping;

public sealed class ObjectMapperTests
{
    private sealed record UserRecord(int UserId, string FirstName, string Email, bool IsActive);

    private sealed class MutableOrder
    {
        public int OrderId { get; set; }
        public string CustomerCode { get; set; } = string.Empty;
        public decimal TotalAmount { get; set; }
        public OrderStatus Status { get; set; }
        public DateOnly? ShippedDate { get; set; }
        public byte[]? Signature { get; set; }
    }

    private enum OrderStatus
    {
        Draft,
        Confirmed,
        Shipped
    }

    private sealed class FakeBackend : IUnitOfWorkBackend
    {
        public List<string> Operations { get; } = new();

        public void BeginTransaction(IsolationLevel isolationLevel) =>
            Operations.Add($"BEGIN:{isolationLevel}");

        public void Commit() => Operations.Add("COMMIT");

        public void Rollback() => Operations.Add("ROLLBACK");

        public void CreateSavepoint(string name) => Operations.Add($"SP_CREATE:{name}");

        public void RollbackToSavepoint(string name) => Operations.Add($"SP_ROLLBACK:{name}");

        public void ReleaseSavepoint(string name) => Operations.Add($"SP_RELEASE:{name}");
    }

    [Fact]
    public void ColumnNameCamelMapper_ConvertsBidirectionallyAndHandlesOverrides()
    {
        var mapper = new ColumnNameCamelMapper();
        Assert.Equal("UserId", mapper.ToPascalCase("user_id"));
        Assert.Equal("userId", mapper.ToCamelCase("user_id"));
        Assert.Equal("http_status_code", mapper.ToSnakeCase("HTTPStatusCode"));
        Assert.Equal("user_id", mapper.ToSnakeCase("UserID"));
        Assert.Equal("FirstName", mapper.ToPascalCase("first-name"));

        mapper.RegisterOverride("usr_nm", "DisplayName");
        Assert.Equal("DisplayName", mapper.ToPascalCase("usr_nm"));
        Assert.Equal("usr_nm", mapper.ToSnakeCase("DisplayName"));
        Assert.Equal(1, mapper.OverrideCount);

        IReadOnlyDictionary<string, string> map = mapper.BuildColumnToMemberMap(
            ["user_id", "usr_nm", "email"],
            ["UserId", "DisplayName", "Email"]);

        Assert.Equal("DisplayName", map["usr_nm"]);
        Assert.Throws<InvalidOperationException>(() => mapper.RegisterOverride("usr_nm", "OtherName"));
        Assert.Throws<InvalidOperationException>(() =>
            mapper.BuildColumnToMemberMap(["user_id", "userId"], ["UserId"]));

        mapper.ClearCache();
        Assert.Equal(0, mapper.CachedColumnCount);
    }

    [Fact]
    public void RowDictionaryConverter_HandlesDuplicatesDbNullProjectionAndDiff()
    {
        var strictConverter = new RowDictionaryConverter();
        Assert.Throws<ArgumentException>(() => strictConverter.ToDictionary(["a", "b"], [1]));
        Assert.Throws<ArgumentException>(() => strictConverter.ToDictionary(["a", "A"], [1, 2]));

        var suffixConverter = new RowDictionaryConverter(new RowConversionOptions
        {
            DuplicatePolicy = DuplicateColumnPolicy.Suffix,
            TrimStringValues = true,
            ExcludedColumns = ["secret"]
        });

        Dictionary<string, object?> row = suffixConverter.ToDictionary(
            ["id", "tag", "tag", "note", "secret"],
            [10, " alpha ", "beta", DBNull.Value, "hidden"]);

        Assert.Equal(10, row["id"]);
        Assert.Equal("alpha", row["tag"]);
        Assert.Equal("beta", row["tag_2"]);
        Assert.Null(row["note"]);
        Assert.False(row.ContainsKey("secret"));

        object?[] array = suffixConverter.ToRowArray(row, ["id", "note", "missing"]);
        Assert.Equal(new object?[] { 10, null, null }, array);
        Assert.Throws<KeyNotFoundException>(() => suffixConverter.ToRowArray(row, ["missing"], strictMissingColumns: true));

        Dictionary<string, object?> projected = suffixConverter.Project(row, ["id", "tag"]);
        Assert.Equal(2, projected.Count);

        Dictionary<string, object?> updated = suffixConverter.Merge(row, new Dictionary<string, object?>
        {
            ["tag"] = "gamma",
            ["note"] = null
        }, overwriteWithNull: false);

        Dictionary<string, (object? Before, object? After)> diff = suffixConverter.ComputeDiff(row, updated);
        Assert.Single(diff);
        Assert.Equal(("alpha", "gamma"), diff["tag"]);
    }

    [Fact]
    public void TypedRecordHydrator_HydratesRecordsAndMutableClassesWithConversions()
    {
        var hydrator = new TypedRecordHydrator();
        var recordRow = new Dictionary<string, object?>
        {
            ["user_id"] = "42",
            ["first_name"] = "Ada",
            ["email"] = "ada@example.com",
            ["is_active"] = 1,
            ["extra_col"] = "ignored"
        };

        HydrationResult<UserRecord> result = hydrator.HydrateWithDiagnostics<UserRecord>(recordRow);
        Assert.Equal(42, result.Value.UserId);
        Assert.Equal("Ada", result.Value.FirstName);
        Assert.True(result.Value.IsActive);
        Assert.Single(result.UnmappedColumns);

        var orderRow = new Dictionary<string, object?>
        {
            ["order_id"] = 7L,
            ["customer_code"] = "CUST-9",
            ["total_amount"] = "129.50",
            ["status"] = "shipped",
            ["shipped_date"] = "2026-12-01",
            ["signature"] = new byte[] { 1, 2, 3 }
        };

        MutableOrder order = hydrator.Hydrate<MutableOrder>(orderRow);
        Assert.Equal(7, order.OrderId);
        Assert.Equal(129.50m, order.TotalAmount);
        Assert.Equal(OrderStatus.Shipped, order.Status);
        Assert.Equal(new DateOnly(2026, 12, 1), order.ShippedDate);

        Dictionary<string, object?> extracted = hydrator.ExtractRow(order);
        Assert.Equal("CUST-9", extracted["customer_code"]);

        var strictHydrator = new TypedRecordHydrator(new HydrationOptions
        {
            RequireAllProperties = true,
            IgnoreUnmappedColumns = false
        });
        Assert.Throws<InvalidOperationException>(() =>
            strictHydrator.Hydrate<UserRecord>(new Dictionary<string, object?> { ["user_id"] = 1 }));
    }

    [Fact]
    public void BatchChangeTrackerLite_TracksLifecycleDetectAcceptAndReject()
    {
        var tracker = new BatchChangeTrackerLite(maxBatchSize: 10);
        var order = new MutableOrder
        {
            OrderId = 1,
            CustomerCode = "C1",
            TotalAmount = 50m,
            Status = OrderStatus.Draft,
            Signature = [9, 8]
        };

        tracker.TrackClean(1, order);
        Assert.Equal(TrackedEntityState.Unchanged, tracker.GetState(1));

        order.TotalAmount = 75m;
        order.Signature![0] = 7;
        Assert.Equal(1, tracker.DetectChanges());
        Assert.Equal(TrackedEntityState.Modified, tracker.GetState(1));

        IReadOnlyList<TrackedPropertyChange> propChanges = tracker.GetPropertyChanges(1);
        Assert.Equal(2, propChanges.Count);

        tracker.RejectChanges();
        Assert.Equal(50m, order.TotalAmount);
        Assert.Equal(new byte[] { 9, 8 }, order.Signature);
        Assert.Equal(TrackedEntityState.Unchanged, tracker.GetState(1));

        var temp = new MutableOrder { OrderId = 2, CustomerCode = "C2" };
        tracker.TrackAdded(2, temp);
        tracker.MarkDeleted(2);
        Assert.Equal(TrackedEntityState.Detached, tracker.GetState(2));

        tracker.MarkDeleted(1);
        Assert.Equal(1, tracker.AcceptChanges());
        Assert.Equal(0, tracker.TrackedCount);
    }

    [Fact]
    public void UnitOfWorkTxScope_ManagesCommitRollbackSavepointsAndHooks()
    {
        var backend = new FakeBackend();
        var events = new List<string>();
        var order = new MutableOrder { OrderId = 1, CustomerCode = "C1", TotalAmount = 10m };

        using (var scope = new UnitOfWorkTxScope(backend, IsolationLevel.Serializable))
        {
            scope.Changes.TrackClean(1, order);
            scope.BeginSavepoint("sp1");
            scope.BeginSavepoint("sp2");
            Assert.Equal(2, scope.SavepointDepth);

            scope.RollbackToSavepoint("sp1");
            Assert.Equal(1, scope.SavepointDepth);

            scope.ReleaseSavepoint("sp1");
            Assert.Equal(0, scope.SavepointDepth);

            order.TotalAmount = 25m;
            scope.OnBeforeCommit(changes => events.Add($"BEFORE:{changes.Count}"));
            scope.OnAfterCommit(() => events.Add("AFTER"));

            int accepted = scope.Commit();
            Assert.Equal(1, accepted);
            Assert.Equal(TxScopeState.Committed, scope.State);
            Assert.Throws<InvalidOperationException>(() => scope.Rollback());
        }

        Assert.Equal(["BEFORE:1", "AFTER"], events);
        Assert.Contains("BEGIN:Serializable", backend.Operations);
        Assert.Contains("COMMIT", backend.Operations);

        var failingBackend = new FakeBackend();
        bool rolledBackHook = false;
        using var failingScope = new UnitOfWorkTxScope(failingBackend);
        failingScope.Changes.TrackClean(1, order);
        order.TotalAmount = 99m;
        failingScope.OnBeforeCommit(_ => throw new InvalidOperationException("hook failure"));
        failingScope.OnAfterRollback(() => rolledBackHook = true);

        Assert.Throws<InvalidOperationException>(() => failingScope.Commit());
        Assert.True(rolledBackHook);
        Assert.Equal(25m, order.TotalAmount);
        Assert.Contains("ROLLBACK", failingBackend.Operations);
    }
}
