using System.Data.Common;

namespace Asgard.Hermod.Abstractions.Services;

/// <summary>专供一次比较或同步使用的数据库会话；释放时同时关闭路由。</summary>
public interface IDatabaseSyncSession : IAsyncDisposable
{
    /// <summary>执行参数化数据查询的已打开专用连接。</summary>
    DbConnection Connection { get; }
    /// <summary>读取选定命名空间内的表、列和表级约束。</summary>
    Task<IReadOnlyList<DatabaseSyncTable>> ReadTablesAsync(string schema, DbTransaction? transaction, CancellationToken token);
    /// <summary>返回经协议层验证的建表语句；无法完整复制时返回空值。</summary>
    string? CreateTableSql(string schema, DatabaseSyncTable source);
    /// <summary>返回可安全追加到已有表的列定义；不支持时返回空值。</summary>
    string? AddColumnSql(string schema, string table, DatabaseSyncColumn column);
    /// <summary>按协议持锁核验目标表后应用 DDL；只执行计划内的语句。</summary>
    Task ApplySchemaAsync(string schema, IReadOnlyList<DatabaseSyncSchemaChange> changes, CancellationToken token);
    /// <summary>将已读取的值绑定到目标列；使用协议文本投影的类型由协议模块恢复。</summary>
    void BindParameter(DbParameter parameter, DatabaseSyncColumn column, object? value) => parameter.Value = value ?? DBNull.Value;
    /// <summary>在读取事务快照前锁定目标表元数据，持锁到行写入事务结束。</summary>
    Task LockTableAsync(string schema, string table, DbTransaction transaction, CancellationToken token);
}
