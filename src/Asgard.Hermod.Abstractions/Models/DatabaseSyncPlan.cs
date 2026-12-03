namespace Asgard.Hermod.Abstractions.Models;

/// <summary>一次比较固定的实例、数据库和命名空间；MySQL 的命名空间就是数据库。</summary>
public sealed record DatabaseSyncEndpoint(string InstanceId, string Database, string Schema);

/// <summary>用户选择的比较范围。</summary>
public enum DatabaseSyncMode { Structure, Data, StructureAndData }

/// <summary>单个表或字段的差异；描述使用当前界面语言。</summary>
public sealed record DatabaseSyncDifference(string Table, string Description, bool Actionable)
{
    /// <summary>相同端点和比较模式内可识别同一操作的不透明标识，仅供界面恢复勾选状态。</summary>
    public string ChangeKey { get; init; } = "";
    /// <summary>可供检查和复制的具体 DDL 或列定义，不包含行值。</summary>
    public string Detail { get; init; } = "";
}

/// <summary>展示给用户的只读预览；执行时服务会再次核验原始计划。</summary>
public class DatabaseSyncPlan(DatabaseSyncEndpoint source, DatabaseSyncEndpoint target, DatabaseSyncMode mode,
    IReadOnlyList<DatabaseSyncDifference> differences)
{
    /// <summary>读取结构与数据的来源。</summary>
    public DatabaseSyncEndpoint Source { get; } = source;
    /// <summary>确认后写入的目标。</summary>
    public DatabaseSyncEndpoint Target { get; } = target;
    /// <summary>本次比较的范围。</summary>
    public DatabaseSyncMode Mode { get; } = mode;
    /// <summary>按表名称排列的差异摘要。</summary>
    public IReadOnlyList<DatabaseSyncDifference> Differences { get; } = differences;
    /// <summary>至少有一项可执行的目标变更。</summary>
    public bool CanApply => Differences.Any(item => item.Actionable);
}
