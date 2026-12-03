using System.Data.Common;
using Asgard.Hermod.Core;

namespace Asgard.Hermod.Sync.Tests;

/// <summary>校验实际服务对端点身份、结构变更、用户确认与计划时效的约束；测试无需数据库服务器。</summary>
public sealed class DatabaseComparisonTests
{
    private static readonly DatabaseSyncEndpoint Source = new("first", "a", "a");
    private static readonly DatabaseSyncEndpoint Target = new("second", "b", "b");
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task SameEndpointAndMixedEnginesAreRejectedBeforeOpeningAConnection()
    {
        var my = new Provider("mysql");
        var pg = new Provider("postgresql");
        var service = new DatabaseSyncService(new Configurations("postgresql"), [my, pg]);
        var same = await Assert.ThrowsAsync<InvalidOperationException>(() => service.CompareAsync(Source, Source, DatabaseSyncMode.Data, Token));
        Assert.Equal("DbSyncSameEndpoint", same.Data["Hermod.ResourceKey"]);
        var mixed = await Assert.ThrowsAsync<InvalidOperationException>(() => service.CompareAsync(Source, Target, DatabaseSyncMode.Data, Token));
        Assert.Equal("DbSyncEngineMismatch", mixed.Data["Hermod.ResourceKey"]);
        var duplicate = new DatabaseSyncService(new Configurations("mysql"), [my]);
        var alias = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            duplicate.CompareAsync(Source, Source with { InstanceId = Target.InstanceId }, DatabaseSyncMode.Data, Token));
        Assert.Equal("DbSyncSameEndpoint", alias.Data["Hermod.ResourceKey"]);
        Assert.Equal(0, my.Opens + pg.Opens);
    }

    [Fact]
    public async Task StructurePreviewOnlyOffersFaithfulCreatesAndCompatibleTrailingColumns()
    {
        var provider = new Provider("mysql");
        DatabaseSyncColumn id = new("id", "int", "int", false);
        DatabaseSyncColumn note = new("note", "text", "text", true);
        provider.Left.AddRange([Table("new", id), Table("append", id, note), Table("modified", id, note),
            Table("infix", note, id), Table("complex", id) with { CreateDefinition = null }]);
        provider.Right.AddRange([Table("append", id), Table("modified", id with { Signature = "bigint" }), Table("infix", id),
            Table("target only", id)]);
        var service = new DatabaseSyncService(new Configurations("mysql"), [provider]);
        var preview = await service.CompareAsync(Source, Target, DatabaseSyncMode.Structure, Token);
        Assert.Equal(["append", "new"], preview.Differences.Where(d => d.Actionable).Select(d => d.Table));
        Assert.Contains(preview.Differences, d => !d.Actionable && d.Table == "complex");
        Assert.Contains(preview.Differences, d => !d.Actionable && d.Table == "target only");
        var data = await service.CompareAsync(Source, Target, DatabaseSyncMode.Data, Token);
        Assert.False(data.CanApply);
    }

    [Fact]
    public async Task AChangedTargetInvalidatesThePlanAndConsumesItsApproval()
    {
        var provider = new Provider("mysql");
        DatabaseSyncColumn id = new("id", "int", "int", false);
        provider.Left.Add(Table("created", id));
        var service = new DatabaseSyncService(new Configurations("mysql"), [provider]);
        var plan = await service.CompareAsync(Source, Target, DatabaseSyncMode.Structure, Token);
        provider.Right.Add(Table("created", id));
        var stale = await Assert.ThrowsAsync<InvalidOperationException>(() => service.ApplyAsync(plan, Token));
        Assert.Equal("DbSyncStale", stale.Data["Hermod.ResourceKey"]);
        int opened = provider.Opens;
        provider.Right.Clear();
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ApplyAsync(plan, Token));
        Assert.Equal(opened, provider.Opens);
    }

    private static DatabaseSyncTable Table(string name, params DatabaseSyncColumn[] columns) =>
        new(name, columns, ["id"], "simple", true, "definition");

    private sealed class Provider(string type) : IDatabaseSyncProvider
    {
        public string TypeId => type;
        internal List<DatabaseSyncTable> Left { get; } = [];
        internal List<DatabaseSyncTable> Right { get; } = [];
        internal int Opens { get; private set; }

        public Task<IDatabaseSyncSession> OpenAsync(InstanceConnectionOptions options, string database, CancellationToken token)
        {
            Opens++;
            return Task.FromResult<IDatabaseSyncSession>(new Session(database == Source.Database ? Left : Right));
        }

        public string Quote(string identifier) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> ListDatabasesAsync(InstanceConnectionOptions options, CancellationToken token) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> ListSchemasAsync(InstanceConnectionOptions options, string database, CancellationToken token) => throw new NotSupportedException();
    }

    private sealed class Session(IReadOnlyList<DatabaseSyncTable> tables) : IDatabaseSyncSession
    {
        public DbConnection Connection => throw new InvalidOperationException("Unexpected database I/O.");
        public Task<IReadOnlyList<DatabaseSyncTable>> ReadTablesAsync(string schema, DbTransaction? transaction, CancellationToken token) =>
            Task.FromResult(tables);
        public string? CreateTableSql(string schema, DatabaseSyncTable source) => source.CreateDefinition;
        public string? AddColumnSql(string schema, string table, DatabaseSyncColumn column) => column.Definition;
        public Task ApplySchemaAsync(string schema, IReadOnlyList<DatabaseSyncSchemaChange> changes, CancellationToken token) =>
            throw new InvalidOperationException("Unexpected schema write.");
        public Task LockTableAsync(string schema, string table, DbTransaction transaction, CancellationToken token) =>
            throw new InvalidOperationException("Unexpected target lock.");
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Configurations(string secondType) : IInstanceConfigurationService
    {
        public Task<InstanceConnectionOptions?> GetConnectionAsync(string instanceId, CancellationToken cancellationToken = default) =>
            Task.FromResult<InstanceConnectionOptions?>(new()
            {
                TypeId = instanceId == Source.InstanceId ? "mysql" : secondType,
                ProviderId = "direct",
                Parameters = new Dictionary<string, string>()
            });
        public IReadOnlyList<InstanceSummary> GetInstances() => [];
        public Task<InstanceSummary> CreateAsync(InstanceConfigurationDraft draft, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
