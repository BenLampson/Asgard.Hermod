namespace Asgard.Hermod.Abstractions.Services;

/// <summary>在同类关系型数据库之间比较结构与数据，并执行一次用户确认过的计划。</summary>
public interface IDatabaseSyncService
{
    /// <summary>返回已配置且支持同步的实例。</summary>
    IReadOnlyList<InstanceSummary> GetInstances();
    /// <summary>列出实例中可供选择的数据库。</summary>
    Task<IReadOnlyList<string>> ListDatabasesAsync(string instanceId, CancellationToken token);
    /// <summary>列出选定数据库的命名空间。</summary>
    Task<IReadOnlyList<string>> ListSchemasAsync(string instanceId, string database, CancellationToken token);
    /// <summary>只读比较两个端点；预览不持有连接和行值。</summary>
    Task<DatabaseSyncPlan> CompareAsync(DatabaseSyncEndpoint source, DatabaseSyncEndpoint target,
        DatabaseSyncMode mode, CancellationToken token);
    /// <summary>重新验证并执行原计划；任何执行尝试后都需要重新比较。</summary>
    Task ApplyAsync(DatabaseSyncPlan plan, CancellationToken token);
    /// <summary>仅执行原预览中指定的可执行差异。索引从零开始，对应 Differences 的原始顺序。</summary>
    Task ApplyAsync(DatabaseSyncPlan plan, IReadOnlyList<int> selectedIndices, CancellationToken token);
}
