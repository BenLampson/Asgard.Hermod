using System.Security.Cryptography;
using System.Text.Json;

namespace Asgard.Hermod.Core;

/// <summary>以目标端方言生成增量计划，无法无损应用的差异仍展示给用户。</summary>
internal sealed class DatabaseSyncComparison
{
    internal abstract record Change(string Table);
    internal sealed record SchemaChange(string Table, string? Column, string Sql, string SourceStamp, string? TargetStamp) : Change(Table);
    internal sealed record RowChange(string Table, string SourceStamp, string TargetStamp, string Fingerprint) : Change(Table);
    internal List<DatabaseSyncDifference> Differences { get; } = [];
    private readonly Dictionary<int, Change> _actions = [];
    private readonly Dictionary<string, DatabaseSyncTable?> _targetBaselines = new(StringComparer.Ordinal);

    internal Change[] AllActions() => _actions.OrderBy(pair => pair.Key).Select(pair => pair.Value).ToArray();

    internal Change[] SelectActions(IReadOnlyList<int>? indices)
    {
        // 按预览的原始顺序复制动作，之后不再读取调用方可能改动的勾选集合。
        if (indices is null || indices.Count == 0 || indices.Count > _actions.Count)
            throw Text.Exception("DbSyncChangesInvalid");
        var unique = new SortedSet<int>();
        foreach (int index in indices)
        {
            if (!_actions.ContainsKey(index) || !unique.Add(index)) throw Text.Exception("DbSyncChangesInvalid");
        }
        return unique.Select(index => _actions[index]).ToArray();
    }

    internal DatabaseSyncSchemaChange[] SchemaBatches(IEnumerable<SchemaChange> changes) => changes.GroupBy(change => change.Table, StringComparer.Ordinal)
        .Select(group => new DatabaseSyncSchemaChange(group.Key, _targetBaselines[group.Key], group.Select(c => c.Sql).ToArray())).ToArray();

    internal static async Task<DatabaseSyncComparison> ReadAsync(IDatabaseSyncProvider provider,
        IDatabaseSyncSession source, string sourceSchema, IDatabaseSyncSession target, string targetSchema,
        DatabaseSyncMode mode, IReadOnlyList<Change>? selected, CancellationToken token)
    {
        var result = new DatabaseSyncComparison();
        var left = (await source.ReadTablesAsync(sourceSchema, null, token).ConfigureAwait(false)).ToDictionary(t => t.Name, StringComparer.Ordinal);
        var right = (await target.ReadTablesAsync(targetSchema, null, token).ConfigureAwait(false)).ToDictionary(t => t.Name, StringComparer.Ordinal);
        var selectedTables = selected?.Select(change => change.Table).ToHashSet(StringComparer.Ordinal);
        var rowTables = selected?.OfType<RowChange>().Select(change => change.Table).ToHashSet(StringComparer.Ordinal);
        IEnumerable<string> names = selectedTables is null ? left.Keys.Union(right.Keys, StringComparer.Ordinal) : selectedTables;
        foreach (string name in names.Order(StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            if (!left.TryGetValue(name, out var table))
            {
                result.Note(name, "DbSyncTargetTable");
                continue;
            }
            right.TryGetValue(name, out var destination);
            bool structureMatches = result.CompareStructure(target, targetSchema, table, destination, mode);
            if (mode == DatabaseSyncMode.Structure || rowTables is not null && !rowTables.Contains(name)) continue;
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
                result._actions.Add(result.Differences.Count, new RowChange(name, Stamp(table), Stamp(destination), delta.Fingerprint));
                result.Differences.Add(new(name, Text.Format("DbSyncRowCounts", delta.Inserts, delta.Changes.Count - delta.Inserts), true)
                { ChangeKey = ActionKey("rows", name, null) });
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
                else Add(source, null, null, sql, Text.Get("DbSyncCreateTable"));
            }
            return false;
        }

        bool sameProperties = source.Signature == destination.Signature && source.PrimaryKey.SequenceEqual(destination.PrimaryKey);
        var existing = destination.Columns.ToDictionary(c => c.Name, StringComparer.Ordinal);
        var expected = source.Columns.ToDictionary(c => c.Name, StringComparer.Ordinal);
        bool matchingExisting = destination.Columns.All(c => expected.TryGetValue(c.Name, out var original) && c.Signature == original.Signature);
        bool dataCompatible = sameProperties && matchingExisting && destination.Columns.Count == source.Columns.Count;
        bool commonOrderMatches = source.Columns.Where(c => existing.ContainsKey(c.Name)).Select(c => c.Name)
            .SequenceEqual(destination.Columns.Where(c => expected.ContainsKey(c.Name)).Select(c => c.Name));
        if (!showStructure || dataCompatible && commonOrderMatches) return dataCompatible;
        if (!sameProperties) Note(source.Name, "DbSyncTableProperties");
        foreach (var column in destination.Columns.Where(c => !expected.ContainsKey(c.Name)))
            Note(source.Name, "DbSyncTargetColumn", column.Name);
        if (!commonOrderMatches) Note(source.Name, "DbSyncColumnOrder");
        // 可独立追加的字段允许单独勾选。行操作按列名投影，即使附加顺序不同也能继续同步。
        bool canAppend = sameProperties && matchingExisting;
        bool appended = false, appendsBeforeExisting = false;
        foreach (var column in source.Columns)
        {
            if (existing.TryGetValue(column.Name, out var current))
            {
                appendsBeforeExisting |= appended;
                if (column.Signature != current.Signature)
                {
                    string detail = column.Definition is not null && current.Definition is not null && column.Definition != current.Definition
                        ? Text.Format("DbSyncColumnDefinitions", column.Definition, current.Definition) : "";
                    Differences.Add(new(source.Name, Text.Format("DbSyncColumnChanged", column.Name), false) { Detail = detail });
                }
                continue;
            }
            string? sql = canAppend && column.CanAdd ? target.AddColumnSql(targetSchema, source.Name, column) : null;
            if (sql is null) Note(source.Name, "DbSyncColumnManual", column.Name);
            else
            {
                Add(source, destination, column.Name, sql, Text.Format("DbSyncAddColumn", column.Name));
                appended = true;
            }
        }
        if (commonOrderMatches && appendsBeforeExisting) Note(source.Name, "DbSyncAppendOrder");
        return dataCompatible;
    }

    private void Add(DatabaseSyncTable source, DatabaseSyncTable? destination, string? column, string sql, string description)
    {
        _targetBaselines[source.Name] = destination;
        _actions.Add(Differences.Count, new SchemaChange(source.Name, column, sql, Stamp(source), destination is null ? null : Stamp(destination)));
        Differences.Add(new(source.Name, description, true) { Detail = sql, ChangeKey = ActionKey("schema", source.Name, column) });
    }

    private static string ActionKey(string kind, string table, string? column) =>
        JsonSerializer.Serialize(new[] { kind, table, column });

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
