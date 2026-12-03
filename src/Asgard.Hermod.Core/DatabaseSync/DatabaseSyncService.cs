using System.Data;
using System.Security.Cryptography;
using System.Text.Json;

namespace Asgard.Hermod.Core;

/// <summary>组合现有实例配置与数据库协议模块；每次预览和写入均独立建立连接。</summary>
public sealed class DatabaseSyncService(IInstanceConfigurationService configurations, IEnumerable<IDatabaseSyncProvider> providers)
    : IDatabaseSyncService
{
    private readonly Dictionary<string, IDatabaseSyncProvider> _providers = providers.ToDictionary(p => p.TypeId, StringComparer.Ordinal);

    /// <inheritdoc/>
    public IReadOnlyList<InstanceSummary> GetInstances() =>
        configurations.GetInstances().Where(i => i.HasConfiguration && _providers.ContainsKey(i.TypeId)).ToArray();

    /// <inheritdoc/>
    public async Task<IReadOnlyList<string>> ListDatabasesAsync(string instanceId, CancellationToken token)
    {
        var (provider, options) = await ResolveAsync(instanceId, token).ConfigureAwait(false);
        return await provider.ListDatabasesAsync(options, token).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<string>> ListSchemasAsync(string instanceId, string database, CancellationToken token)
    {
        var (provider, options) = await ResolveAsync(instanceId, token).ConfigureAwait(false);
        return await provider.ListSchemasAsync(options, database, token).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public Task<DatabaseSyncPlan> CompareAsync(DatabaseSyncEndpoint source, DatabaseSyncEndpoint target,
        DatabaseSyncMode mode, CancellationToken token) => RunAsync(source, target, mode, null, null, token);

    /// <inheritdoc/>
    public async Task ApplyAsync(DatabaseSyncPlan plan, CancellationToken token)
    {
        var approved = Consume(plan);
        await RunAsync(plan.Source, plan.Target, plan.Mode, approved, null, token).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task ApplyAsync(DatabaseSyncPlan plan, IReadOnlyList<int> selectedIndices, CancellationToken token)
    {
        var approved = Consume(plan);
        var selected = approved.Comparison.SelectActions(selectedIndices);
        await RunAsync(plan.Source, plan.Target, plan.Mode, approved, selected, token).ConfigureAwait(false);
    }

    private ReviewedPlan Consume(DatabaseSyncPlan plan)
    {
        if (plan is not ReviewedPlan approved || !plan.CanApply || !approved.TryConsume(this))
            throw Text.Exception("DbSyncStale");
        return approved;
    }

    private async Task<DatabaseSyncPlan> RunAsync(DatabaseSyncEndpoint source, DatabaseSyncEndpoint target,
        DatabaseSyncMode mode, ReviewedPlan? approved, IReadOnlyList<DatabaseSyncComparison.Change>? selected, CancellationToken token)
    {
        if (source == target) throw Text.Exception("DbSyncSameEndpoint");
        if (!Enum.IsDefined(mode) || !Valid(source) || !Valid(target)) throw Text.Exception("DbSyncSelectionInvalid");
        var (provider, leftOptions) = await ResolveAsync(source.InstanceId, token).ConfigureAwait(false);
        var (rightProvider, rightOptions) = await ResolveAsync(target.InstanceId, token).ConfigureAwait(false);
        if (provider.TypeId != rightProvider.TypeId) throw Text.Exception("DbSyncEngineMismatch");

        string leftStamp = ConfigStamp(leftOptions);
        string rightStamp = ConfigStamp(rightOptions);
        if (source.Database == target.Database && source.Schema == target.Schema && leftStamp == rightStamp)
            throw Text.Exception("DbSyncSameEndpoint");
        string configurationStamp = leftStamp + rightStamp;
        if (approved is not null && approved.ConfigurationStamp != configurationStamp) throw Text.Exception("DbSyncStale");
        await using var left = await provider.OpenAsync(leftOptions, source.Database, token).ConfigureAwait(false);
        await using var right = await provider.OpenAsync(rightOptions, target.Database, token).ConfigureAwait(false);
        var current = await DatabaseSyncComparison.ReadAsync(provider, left, source.Schema, right, target.Schema, mode, selected, token).ConfigureAwait(false);
        if (approved is null) return new ReviewedPlan(this, source, target, mode, current, configurationStamp);

        var freshActions = current.AllActions();
        var requested = selected ?? approved.Comparison.AllActions();
        // 局部执行只核对原先选择的身份、SQL 和指纹；重新比较后的列表位置可能已经改变。
        bool valid = selected is null ? requested.SequenceEqual(freshActions) : requested.All(freshActions.ToHashSet().Contains);
        if (!valid) throw Text.Exception("DbSyncStale");

        var schemaBatches = current.SchemaBatches(requested.OfType<DatabaseSyncComparison.SchemaChange>());
        var rows = requested.OfType<DatabaseSyncComparison.RowChange>().ToArray();
        // DDL 在 MySQL 中隐式提交。写入失败或被取消后由新的预览核实已生效的操作，绝不自动重放。
        if (schemaBatches.Length > 0)
            await right.ApplySchemaAsync(target.Schema, schemaBatches, token).ConfigureAwait(false);
        if (rows.Length > 0)
            await ApplyRowsAsync(provider, left, source.Schema, right, target.Schema, rows, token).ConfigureAwait(false);
        return approved;
    }

    private static async Task ApplyRowsAsync(IDatabaseSyncProvider provider, IDatabaseSyncSession source, string sourceSchema,
        IDatabaseSyncSession target, string targetSchema, IReadOnlyList<DatabaseSyncComparison.RowChange> changes, CancellationToken token)
    {
        await using var transaction = await target.Connection.BeginTransactionAsync(IsolationLevel.Serializable, token).ConfigureAwait(false);
        // 先以稳定顺序获取目标表锁，再读取元数据和行，直到整批提交或回滚。
        foreach (var change in changes)
            await target.LockTableAsync(targetSchema, change.Table, transaction, token).ConfigureAwait(false);
        var tables = (await target.ReadTablesAsync(targetSchema, transaction, token).ConfigureAwait(false)).ToDictionary(t => t.Name, StringComparer.Ordinal);
        var sourceTables = (await source.ReadTablesAsync(sourceSchema, null, token).ConfigureAwait(false)).ToDictionary(t => t.Name, StringComparer.Ordinal);
        foreach (var change in changes)
        {
            if (!tables.TryGetValue(change.Table, out var table) || !sourceTables.TryGetValue(change.Table, out var left)
                || DatabaseSyncComparison.Stamp(table) != change.TargetStamp || DatabaseSyncComparison.Stamp(left) != change.SourceStamp)
                throw Text.Exception("DbSyncStale");

            var delta = await DatabaseSyncRows.CompareAsync(provider, left, source, sourceSchema, target, targetSchema, transaction, token).ConfigureAwait(false);
            if (delta is null || delta.Fingerprint != change.Fingerprint) throw Text.Exception("DbSyncStale");
            await DatabaseSyncRows.WriteAsync(provider, left, target, targetSchema, transaction, delta, token).ConfigureAwait(false);
        }
        await transaction.CommitAsync(token).ConfigureAwait(false);
    }

    private async Task<(IDatabaseSyncProvider Provider, InstanceConnectionOptions Options)> ResolveAsync(string id, CancellationToken token)
    {
        var options = await configurations.GetConnectionAsync(id, token).ConfigureAwait(false);
        if (options is null || !_providers.TryGetValue(options.TypeId, out var provider)) throw Text.Exception("DbSyncSelectionInvalid");
        return (provider, options);
    }

    private static bool Valid(DatabaseSyncEndpoint endpoint) =>
        !string.IsNullOrEmpty(endpoint.InstanceId) && !string.IsNullOrEmpty(endpoint.Database) && !string.IsNullOrEmpty(endpoint.Schema);

    private static string ConfigStamp(InstanceConnectionOptions options)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            options.TypeId,
            options.ProviderId,
            Parameters = options.Parameters.OrderBy(pair => pair.Key, StringComparer.Ordinal)
        });
        try { return Convert.ToHexString(SHA256.HashData(bytes)); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private sealed class ReviewedPlan(DatabaseSyncService owner, DatabaseSyncEndpoint source, DatabaseSyncEndpoint target,
        DatabaseSyncMode mode, DatabaseSyncComparison comparison, string configurationStamp)
        : DatabaseSyncPlan(source, target, mode, comparison.Differences.AsReadOnly())
    {
        private int _consumed;
        internal DatabaseSyncComparison Comparison { get; } = comparison;
        internal string ConfigurationStamp { get; } = configurationStamp;
        internal bool TryConsume(DatabaseSyncService caller) => ReferenceEquals(owner, caller) && Interlocked.Exchange(ref _consumed, 1) == 0;
    }
}
