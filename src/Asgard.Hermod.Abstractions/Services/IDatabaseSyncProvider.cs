namespace Asgard.Hermod.Abstractions.Services;

/// <summary>协议模块负责连接路由、目录发现和标识符转义。</summary>
public interface IDatabaseSyncProvider
{
    /// <summary>已保存的数据库类型标识。</summary>
    string TypeId { get; }
    /// <summary>发现此配置可访问的数据库。</summary>
    Task<IReadOnlyList<string>> ListDatabasesAsync(InstanceConnectionOptions options, CancellationToken token);
    /// <summary>发现数据库的可用命名空间。</summary>
    Task<IReadOnlyList<string>> ListSchemasAsync(InstanceConnectionOptions options, string database, CancellationToken token);
    /// <summary>打开专用物理会话，包括配置指定的 TLS 验证和 SSH 路由。</summary>
    Task<IDatabaseSyncSession> OpenAsync(InstanceConnectionOptions options, string database, CancellationToken token);
    /// <summary>转义一个原始标识符；限定名称的各部分分别调用。</summary>
    string Quote(string identifier);
}
