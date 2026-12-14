using Text = Asgard.Hermod.Abstractions.Localization.Text;

namespace Asgard.Hermod.UI.Tests;

public sealed partial class DatabaseSyncWindowTests
{
    [Fact]
    public Task CanceledComparisonCannotRestoreItsPlanAfterTheNextExplicitRead() => fixture.RunOffscreenAsync(async () =>
    {
        var late = new TaskCompletionSource<DatabaseSyncPlan>();
        var service = new SyncService { DelayCompare = late };
        using var model = new DatabaseSyncViewModel(service, _ => true);
        SelectPostgres(model, service);
        Assert.Empty(service.Comparisons);
        model.CompareCommand.Execute(null);
        var old = Assert.Single(service.Comparisons);
        Assert.True(model.StopCommand.CanExecute(null));
        model.StopCommand.Execute(null);
        model.BackCommand.Execute(null);
        Assert.True(model.IsSetup);
        model.SwapCommand.Execute(null);
        Assert.Equal(old.Target, model.Source.Endpoint);
        Assert.Single(service.Comparisons);
        model.CompareCommand.Execute(null);
        var current = service.Comparisons[1];
        Assert.Equal(old.Target, current.Source);
        late.SetResult(new(old.Source, old.Target, old.Mode, [new("obsolete", "", true)]));
        await WpfTestFixture.DrainDispatcherAsync();
        Assert.True(model.IsSelecting);
        Assert.DoesNotContain(model.DifferenceItems, item => item.Table == "obsolete");
        model.SelectNoneCommand.Execute(null);
        model.DifferenceItems[2].IsChecked = true;
        model.NextCommand.Execute(null);
        await model.ApplyCommand.ExecuteAsync();
        var submitted = Assert.Single(service.Applied);
        Assert.Same(current, submitted.Plan);
        Assert.Equal([2], submitted.Indices);
    });

    [Fact]
    public Task SupersededCatalogReadDoesNotRestoreADifferentEngine() => fixture.RunOffscreenAsync(async () =>
    {
        var service = new SyncService();
        using var model = new DatabaseSyncViewModel(service, _ => true);
        SelectPostgres(model, service);
        model.CompareCommand.Execute(null);
        model.BackCommand.Execute(null);
        var late = new TaskCompletionSource<IReadOnlyList<string>>();
        service.DelaySchemas = late;
        model.Target.Database = SyncService.Development;
        model.Source.Instance = service.Instances[2];
        Assert.Null(model.Target.Instance);
        late.SetResult(["obsolete"]);
        await WpfTestFixture.DrainDispatcherAsync();
        Assert.Empty(model.Target.Schemas);
        Assert.Equal(service.Instances[2], Assert.Single(model.Target.Instances));
        Assert.False(model.NextCommand.CanExecute(null));
        Assert.False(model.ApplyCommand.CanExecute(null));
        Assert.Single(service.Comparisons);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task EmptyOrInformationalDifferencesCannotAdvance(bool includeNote) => fixture.RunOffscreenAsync(() =>
    {
        var service = new SyncService { Differences = includeNote ? [new("external", "retained", false)] : [] };
        using var model = new DatabaseSyncViewModel(service, _ => true);
        SelectPostgres(model, service);
        model.CompareCommand.Execute(null);
        Assert.True(model.IsSelecting);
        if (model.SelectAllCommand.CanExecute(null)) model.SelectAllCommand.Execute(null);
        Assert.False(model.NextCommand.CanExecute(null));
        Assert.False(model.ApplyCommand.CanExecute(null));
        Assert.All(model.DifferenceItems, item => Assert.False(item.IsChecked));
        Assert.Empty(service.Applied);
        return Task.CompletedTask;
    });

    [Fact]
    public Task RefreshKeepsApprovedChangesByIdentityAcrossReordering() => fixture.RunOffscreenAsync(() =>
    {
        var same = new DatabaseSyncDifference("orders", "shipped_at", true) { ChangeKey = "orders/v1" };
        var skipped = new DatabaseSyncDifference("items", "warehouse_code", true) { ChangeKey = "items/v1" };
        var replaced = new DatabaseSyncDifference("products", "updated_at", true) { ChangeKey = "products/v1" };
        var service = new SyncService { Differences = [same, skipped, replaced] };
        using var model = new DatabaseSyncViewModel(service, _ => true);
        SelectPostgres(model, service);
        model.CompareCommand.Execute(null);
        model.DifferenceItems[1].IsChecked = false;
        service.Differences = [replaced with { ChangeKey = "products/v2" }, skipped, same,
            new("stock", "quantity", true) { ChangeKey = "stock/v1" }];
        model.CompareCommand.Execute(null);
        Assert.True(model.IsSelecting);
        Assert.Equal([false, false, true, false], model.DifferenceItems.Select(item => item.IsChecked));
        model.NextCommand.Execute(null);
        Assert.Equal([same], model.PreviewItems);
        Assert.Empty(service.Applied);
        return Task.CompletedTask;
    });

    [Fact]
    public Task FailedWriteRequiresFreshComparisonAndHidesSdkDetails() => fixture.RunOffscreenAsync(async () =>
    {
        var service = new SyncService { FailApply = true };
        using var model = new DatabaseSyncViewModel(service, _ => true);
        SelectPostgres(model, service);
        model.CompareCommand.Execute(null);
        model.NextCommand.Execute(null);
        await model.ApplyCommand.ExecuteAsync();
        Assert.Single(service.Applied);
        Assert.Single(service.Comparisons);
        Assert.False(model.ApplyCommand.CanExecute(null));
        Assert.DoesNotContain("TEST-SECRET", model.Status);
        Assert.True(model.IsResult);
        await model.ApplyCommand.ExecuteAsync();
        Assert.Single(service.Applied);
    });

    [Fact]
    public Task SavedAddressChangeDuringConfirmationRevokesSelectedWrites() => fixture.RunOffscreenAsync(async () =>
    {
        var service = new SyncService();
        using var model = new DatabaseSyncViewModel(service, _ =>
        {
            service.Instances[1] = service.Instances[1] with { ConnectionAddress = "different.example:5432" };
            return true;
        });
        SelectPostgres(model, service);
        model.CompareCommand.Execute(null);
        model.NextCommand.Execute(null);
        await model.ApplyCommand.ExecuteAsync();
        Assert.Empty(service.Applied);
        Assert.Empty(model.PreviewItems);
        Assert.Null(model.Source.Instance);
        Assert.Null(model.Target.Instance);
        Assert.False(model.ApplyCommand.CanExecute(null));
    });

    private static void SelectPostgres(DatabaseSyncViewModel model, SyncService service)
    {
        model.Source.Instance = service.Instances[0];
        model.Source.Database = SyncService.Development;
        model.Source.Schema = "public";
        model.Target.Instance = service.Instances[1];
        model.Target.Database = SyncService.Staging;
        model.Target.Schema = "audit";
    }

    private sealed class SyncService : IDatabaseSyncService
    {
        internal const string Development = "orders_dev";
        internal const string Testing = "orders_qa";
        internal const string Staging = "orders_stage";
        internal InstanceSummary[] Instances { get; init; } =
        [
            new("pg1", "订单开发库", "", "", [], TypeId: "postgresql", ProviderId: "postgresql.direct") { ConnectionAddress = "pg-dev.example:5432" },
            new("pg2", "订单预发布库", "", "", [], TypeId: "postgresql", ProviderId: "postgresql.direct") { ConnectionAddress = "pg-stage.example:5432" },
            new("my", "Store", "", "", [], TypeId: "mysql", ProviderId: "mysql.direct")
        ];
        internal IReadOnlyList<DatabaseSyncDifference>? Differences { get; set; }
        internal List<DatabaseSyncPlan> Comparisons { get; } = [];
        internal List<(DatabaseSyncPlan Plan, IReadOnlyList<int> Indices)> Applied { get; } = [];
        internal TaskCompletionSource<DatabaseSyncPlan>? DelayCompare { get; set; }
        internal TaskCompletionSource<IReadOnlyList<string>>? DelaySchemas { get; set; }
        internal bool FailApply { get; init; }

        internal static SyncService MySql() => new()
        {
            Instances =
            [
                new("mysql-qa", "订单测试库", "", "", [], TypeId: "mysql", ProviderId: "mysql.direct") { ConnectionAddress = "mysql-qa.internal:3306" },
                new("mysql-stage", "订单预发布库", "", "", [], TypeId: "mysql", ProviderId: "mysql.direct") { ConnectionAddress = "mysql-stage.internal:3306" }
            ]
        };

        public IReadOnlyList<InstanceSummary> GetInstances() => Instances;

        public Task<IReadOnlyList<string>> ListDatabasesAsync(string instanceId, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<string>>(IsMySql(instanceId) ? [Testing, Staging] : [Development, Staging]);

        private bool IsMySql(string instanceId) => Instances.Single(item => item.Id == instanceId).TypeId == "mysql";

        public Task<IReadOnlyList<string>> ListSchemasAsync(string instanceId, string database, CancellationToken token)
        {
            if (DelaySchemas is not { } delay)
                return Task.FromResult<IReadOnlyList<string>>(IsMySql(instanceId) ? [database] : ["public", "audit"]);
            DelaySchemas = null;
            return delay.Task;
        }

        public Task<DatabaseSyncPlan> CompareAsync(DatabaseSyncEndpoint source, DatabaseSyncEndpoint target,
            DatabaseSyncMode mode, CancellationToken token)
        {
            bool mysql = IsMySql(target.InstanceId);
            string Table(string name) => mysql ? $"`{target.Schema}`.`{name}`" : $"\"{target.Schema}\".\"{name}\"";
            string datetime = mysql ? "datetime" : "timestamp with time zone";
            IReadOnlyList<DatabaseSyncDifference> differences = Differences ??
            [
                new("orders", Text.Format("DbSyncAddColumn", "shipped_at"), true) { Detail = $"ALTER TABLE {Table("orders")}\n  ADD COLUMN shipped_at {datetime} NULL;" },
                new("order_items", Text.Format("DbSyncAddColumn", "warehouse_code"), true) { Detail = $"ALTER TABLE {Table("order_items")}\n  ADD COLUMN warehouse_code varchar(32) NULL;" },
                new("payment_methods", Text.Get("DbSyncCreateTable"), true) { Detail = $"CREATE TABLE {Table("payment_methods")} (\n  id integer PRIMARY KEY,\n  name varchar(80) NOT NULL\n);" },
                new("orders_archive", Text.Get("DbSyncTargetTable"), false)
            ];
            if (!FailApply && Applied.LastOrDefault() is { Plan: { } applied, Indices: var indices }
                && applied.Source == source && applied.Target == target)
                differences = differences.Where((_, i) => !indices.Contains(i)).ToArray();
            var plan = new DatabaseSyncPlan(source, target, mode, differences);
            Comparisons.Add(plan);
            if (DelayCompare is not { } delay) return Task.FromResult(plan);
            DelayCompare = null;
            return delay.Task;
        }

        public Task ApplyAsync(DatabaseSyncPlan plan, CancellationToken token) =>
            throw new InvalidOperationException("The UI must submit the checked difference indices.");

        public Task ApplyAsync(DatabaseSyncPlan plan, IReadOnlyList<int> selectedIndices, CancellationToken token)
        {
            Applied.Add((plan, selectedIndices.ToArray()));
            return FailApply ? Task.FromException(new InvalidOperationException("TEST-SECRET")) : Task.CompletedTask;
        }
    }
}
