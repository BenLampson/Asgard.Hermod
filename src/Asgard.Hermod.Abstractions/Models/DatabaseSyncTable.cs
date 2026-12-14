namespace Asgard.Hermod.Abstractions.Models;

/// <summary>列的原始名称、精确定义签名与协议模块验证过的建列信息。</summary>
public sealed record DatabaseSyncColumn(string Name, string Signature, string? Definition, bool CanAdd)
{
    /// <summary>由服务器以稳定文本表示读出，避免驱动类型截断数据库原生精度或范围。</summary>
    public bool ReadAsText { get; init; }
}

/// <summary>表快照。表级签名和有序列、主键分别比较；结构信息不含用户行数据。</summary>
public sealed record DatabaseSyncTable(string Name, IReadOnlyList<DatabaseSyncColumn> Columns,
    IReadOnlyList<string> PrimaryKey, string Signature, bool CanSyncRows, string? CreateDefinition)
{
    /// <summary>比较有序字段定义、键、表选项和写入能力，不依赖集合对象引用。</summary>
    public bool SameDefinition(DatabaseSyncTable? other) => other is not null && Name == other.Name
        && Signature == other.Signature && CanSyncRows == other.CanSyncRows && PrimaryKey.SequenceEqual(other.PrimaryKey)
        && Columns.Count == other.Columns.Count && Columns.Zip(other.Columns).All(pair =>
            pair.First.Name == pair.Second.Name && pair.First.Signature == pair.Second.Signature);
}

/// <summary>同一张表已核准的有序 DDL 和目标端结构基线，目标不存在时基线为空。</summary>
public sealed record DatabaseSyncSchemaChange(string Table, DatabaseSyncTable? ExpectedTarget, IReadOnlyList<string> Statements);
