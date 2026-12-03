using System.Security.Cryptography;
using System.Text.Json;

namespace Asgard.Hermod.Core;

/// <summary>以目标端方言生成增量计划，无法无损应用的差异仍展示给用户。</summary>
internal sealed class DatabaseSyncComparison
{
    internal sealed record SchemaChange(string Table, string Sql, string SourceStamp, string? TargetStamp);
    internal sealed record RowChange(string Table, string TableStamp, string Fingerprint);
    internal List<DatabaseSyncDifference> Differences { get; } = [];
    internal List<SchemaChange> Schema { get; } = [];
    internal List<RowChange> Rows { get; } = [];
    private readonly Dictionary<string, DatabaseSyncTable?> _targetBaselines = new(StringComparer.Ordinal);

    internal DatabaseSyncSchemaChange[] SchemaBatches() => Schema.GroupBy(change => change.Table, StringComparer.Ordinal)
        .Select(group => new DatabaseSyncSchemaChange(group.Key, _targetBaselines[group.Key], group.Select(c => c.Sql).ToArray())).ToArray();

    internal static async Task<DatabaseSyncComparison> ReadAsync(IDatabaseSyncProvider provider,
        IDatabaseSyncSession source, string sourceSchema, IDatabaseSyncSession target, string targetSchema,
        DatabaseSyncMode mode, CancellationToken token)
    {
        var result = new DatabaseSyncComparison();
        var left = (await source.ReadTablesAsync(sourceSchema, null, token).ConfigureAwait(false)).ToDictionary(t => t.Name, StringComparer.Ordinal);
        var right = (await target.ReadTablesAsync(targetSchema, null, token).ConfigureAwait(false)).ToDictionary(t => t.Name, StringComparer.Ordinal);
        foreach (string name in left.Keys.Union(right.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            if (!left.TryGetValue(name, out var table))
            {
                result.Note(name, "DbSyncTargetTable");
                continue;
            }
            right.TryGetValue(name, out var destination);
            bool structureMatches = result.CompareStructure(target, targetSchema, table, destination, mode);
            if (mode == DatabaseSyncMode.Structure) continue;
            if (!structureMatches || destination is null)
            {
                result.Note(name, "DbSyncDataNeedsStructure");
                continue;
            }
            if (!table.CanSyncRows || !destination.CanSyncRows || table.PrimaryKey.Count == 0)
            {
                result.Note(name, "DbSyncDataUnsupported");
                continue;
            }
            var delta = await DatabaseSyncRows.CompareAsync(provider, table, source, sourceSchema, target, targetSchema, null, token).ConfigureAwait(false);
            if (delta is null)
            {
                result.Note(name, "DbSyncDataLimit", DatabaseSyncRows.RowLimit, DatabaseSyncRows.ByteLimit / (1024 * 1024));
                continue;
            }
            if (delta.Changes.Count > 0)
            {
                result.Differences.Add(new(name, Text.Format("DbSyncRowCounts", delta.Inserts, delta.Changes.Count - delta.Inserts), true));
                result.Rows.Add(new(name, Stamp(table), delta.Fingerprint));
            }
            if (delta.Retained > 0) result.Note(name, "DbSyncRowsRetained", delta.Retained);
        }
        return result;
    }

    private bool CompareStructure(IDatabaseSyncSession target, string targetSchema, DatabaseSyncTable source,
        DatabaseSyncTable? destination, DatabaseSyncMode mode)
    {
        bool showStructure = mode != DatabaseSyncMode.Data;
        if (destination is null)
        {
            if (showStructure)
            {
                string? sql = target.CreateTableSql(targetSchema, source);
                if (sql is null) Note(source.Name, "DbSyncCreateManual");
                else Add(source, null, sql, Text.Get("DbSyncCreateTable"));
            }
            return false;
        }

        bool sameProperties = source.Signature == destination.Signature && source.PrimaryKey.SequenceEqual(destination.PrimaryKey);
        var existing = destination.Columns.ToDictionary(c => c.Name, StringComparer.Ordinal);
        var expected = source.Columns.ToDictionary(c => c.Name, StringComparer.Ordinal);
        bool matchingPrefix = destination.Columns.Count <= source.Columns.Count &&
            destination.Columns.Select((c, i) => c.Name == source.Columns[i].Name && c.Signature == source.Columns[i].Signature).All(equal => equal);
        bool identical = sameProperties && matchingPrefix && destination.Columns.Count == source.Columns.Count;
        if (identical || !showStructure) return identical;
        if (!sameProperties) Note(source.Name, "DbSyncTableProperties");
        foreach (var column in destination.Columns.Where(c => !expected.ContainsKey(c.Name)))
            Note(source.Name, "DbSyncTargetColumn", column.Name);
        if (!source.Columns.Where(c => existing.ContainsKey(c.Name)).Select(c => c.Name)
            .SequenceEqual(destination.Columns.Where(c => expected.ContainsKey(c.Name)).Select(c => c.Name)))
            Note(source.Name, "DbSyncColumnOrder");
        bool canAppend = sameProperties && matchingPrefix;
        foreach (var column in source.Columns)
        {
            if (existing.TryGetValue(column.Name, out var current))
            {
                if (column.Signature != current.Signature)
                {
                    string detail = column.Definition is not null && current.Definition is not null && column.Definition != current.Definition
                        ? Text.Format("DbSyncColumnDefinitions", column.Definition, current.Definition) : "";
                    Differences.Add(new(source.Name, Text.Format("DbSyncColumnChanged", column.Name), false) { Detail = detail });
                }
                continue;
            }
            string? sql = canAppend && column.CanAdd ? target.AddColumnSql(targetSchema, source.Name, column) : null;
            if (sql is null)
            {
                canAppend = false;
                Note(source.Name, "DbSyncColumnManual", column.Name);
            }
            else Add(source, destination, sql, Text.Format("DbSyncAddColumn", column.Name));
        }
        return false;
    }

    private void Add(DatabaseSyncTable source, DatabaseSyncTable? destination, string sql, string description)
    {
        _targetBaselines[source.Name] = destination;
        Schema.Add(new(source.Name, sql, Stamp(source), destination is null ? null : Stamp(destination)));
        Differences.Add(new(source.Name, description, true) { Detail = sql });
    }

    private void Note(string table, string key, params object?[] args) =>
        Differences.Add(new(table, Text.Format(key, args), false));

    // 字符串列表使用有边界的序列化，再做摘要；不依赖当前区域或集合引用相等。
    internal static string Stamp(DatabaseSyncTable table) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            table.Name,
            Columns = table.Columns.Select(c => new { c.Name, c.Signature }),
            table.PrimaryKey,
            table.Signature,
            table.CanSyncRows
        })));
}
