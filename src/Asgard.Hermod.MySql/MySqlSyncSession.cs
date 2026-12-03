using System.Data.Common;

namespace Asgard.Hermod.MySql;

/// <summary>读取当前数据库的建表语句、触发器以及当前账号的目录可见性。</summary>
internal sealed class MySqlSyncSession(MySqlSession session) : IDatabaseSyncSession
{
    public DbConnection Connection => session.SyncConnection;

    public async Task LockTableAsync(string schema, string table, DbTransaction transaction, CancellationToken token)
    {
        CheckSchema(schema);
        // 事务内先取得元数据锁；随后完整锁定读检查行基线，两者均持有到提交。
        using var command = Command($"SELECT 1 FROM {Qualified(schema, table)} LIMIT 0 FOR UPDATE", transaction);
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
    }

    public async Task ApplySchemaAsync(string schema, IReadOnlyList<DatabaseSyncSchemaChange> changes, CancellationToken token)
    {
        CheckSchema(schema);
        foreach (var change in changes)
        {
            string table = Qualified(schema, change.Table);
            if (change.ExpectedTarget is null)
            {
                // 不使用 IF NOT EXISTS；并发创建同名表时由服务器原子拒绝。
                if (change.Statements.Count != 1) throw Text.Exception("DbSyncStale");
                await ExecuteAsync(change.Statements[0], token).ConfigureAwait(false);
                continue;
            }

            string prefix = $"ALTER TABLE {table} ";
            if (change.Statements.Count == 0 || change.Statements.Any(sql => !sql.StartsWith(prefix + "ADD COLUMN ", StringComparison.Ordinal)))
                throw Text.Exception("DbSyncStale");
            // 某些 ALTER 算法会在重建时释放表锁。把此表所有已批准的追加合并为单一原子操作。
            string sql = prefix + string.Join(", ", change.Statements.Select(statement => statement[prefix.Length..]));
            await ExecuteAsync($"LOCK TABLES {table} WRITE", token).ConfigureAwait(false);
            try
            {
                var observed = await ReadTablesCoreAsync(schema, change.Table, null, token).ConfigureAwait(false);
                if (!change.ExpectedTarget.SameDefinition(observed.SingleOrDefault())) throw Text.Exception("DbSyncStale");
                await ExecuteAsync(sql, token).ConfigureAwait(false);
            }
            finally
            {
                await ExecuteAsync("UNLOCK TABLES", CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    private async Task ExecuteAsync(string sql, CancellationToken token)
    {
        using var command = Command(sql, null);
        await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<DatabaseSyncTable>> ReadTablesAsync(string schema, DbTransaction? transaction, CancellationToken token) =>
        ReadTablesCoreAsync(schema, null, transaction, token);

    private async Task<IReadOnlyList<DatabaseSyncTable>> ReadTablesCoreAsync(string schema, string? tableName, DbTransaction? transaction, CancellationToken token)
    {
        CheckSchema(schema);
        var catalog = new List<(string Name, string Collation, bool CanSeeTriggers, bool HasCascadingUpdates)>();
        using (var command = Command("""
            WITH account AS (
                SELECT CONCAT(QUOTE(LEFT(CURRENT_USER(), CHAR_LENGTH(CURRENT_USER()) - CHAR_LENGTH(SUBSTRING_INDEX(CURRENT_USER(), '@', -1)) - 1)),
                              '@', QUOTE(SUBSTRING_INDEX(CURRENT_USER(), '@', -1))) AS grantee
            )
            SELECT t.TABLE_NAME, t.TABLE_COLLATION,
                   EXISTS(SELECT 1 FROM information_schema.USER_PRIVILEGES p WHERE BINARY p.GRANTEE=BINARY a.grantee AND p.PRIVILEGE_TYPE='TRIGGER')
                OR EXISTS(SELECT 1 FROM information_schema.SCHEMA_PRIVILEGES p WHERE BINARY p.GRANTEE=BINARY a.grantee AND BINARY p.TABLE_SCHEMA=BINARY t.TABLE_SCHEMA AND p.PRIVILEGE_TYPE='TRIGGER')
                OR EXISTS(SELECT 1 FROM information_schema.TABLE_PRIVILEGES p WHERE BINARY p.GRANTEE=BINARY a.grantee AND BINARY p.TABLE_SCHEMA=BINARY t.TABLE_SCHEMA AND BINARY p.TABLE_NAME=BINARY t.TABLE_NAME AND p.PRIVILEGE_TYPE='TRIGGER'),
                   EXISTS(SELECT 1 FROM information_schema.REFERENTIAL_CONSTRAINTS f
                          WHERE BINARY f.UNIQUE_CONSTRAINT_SCHEMA=BINARY t.TABLE_SCHEMA AND BINARY f.REFERENCED_TABLE_NAME=BINARY t.TABLE_NAME
                            AND f.UPDATE_RULE IN ('CASCADE', 'SET NULL', 'SET DEFAULT'))
            FROM information_schema.TABLES t CROSS JOIN account a
            WHERE BINARY t.TABLE_SCHEMA=BINARY @schema AND t.TABLE_TYPE='BASE TABLE'
              AND (@name IS NULL OR BINARY t.TABLE_NAME=BINARY @name)
            ORDER BY BINARY t.TABLE_NAME
            """, transaction))
        {
            command.Parameters.AddWithValue("@schema", schema);
            command.Parameters.AddWithValue("@name", tableName);
            await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
                catalog.Add((reader.GetString(0), reader.GetString(1), reader.GetBoolean(2), reader.GetBoolean(3)));
        }
        var triggers = new Dictionary<string, List<string[]>>(StringComparer.Ordinal);
        using (var command = Command("""
            SELECT EVENT_OBJECT_TABLE, TRIGGER_NAME, ACTION_TIMING, EVENT_MANIPULATION, ACTION_STATEMENT,
                   SQL_MODE, DEFINER, CHARACTER_SET_CLIENT, COLLATION_CONNECTION, DATABASE_COLLATION
            FROM information_schema.TRIGGERS WHERE BINARY TRIGGER_SCHEMA=BINARY @schema
              AND (@name IS NULL OR BINARY EVENT_OBJECT_TABLE=BINARY @name)
            ORDER BY BINARY EVENT_OBJECT_TABLE, ACTION_TIMING, EVENT_MANIPULATION, ACTION_ORDER
            """, transaction))
        {
            command.Parameters.AddWithValue("@schema", schema);
            command.Parameters.AddWithValue("@name", tableName);
            await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                string table = reader.GetString(0);
                if (!triggers.TryGetValue(table, out var entries)) triggers.Add(table, entries = []);
                entries.Add(Enumerable.Range(1, reader.FieldCount - 1).Select(reader.GetString).ToArray());
            }
        }

        var tables = new List<DatabaseSyncTable>(catalog.Count);
        foreach (var (name, collation, canSeeTriggers, hasCascadingUpdates) in catalog)
        {
            using var command = Command($"SHOW CREATE TABLE {Qualified(schema, name)}", transaction);
            await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            if (!await reader.ReadAsync(token).ConfigureAwait(false) || reader.GetName(1) != "Create Table")
                throw Text.Exception("MySqlRowUnavailable");
            var table = MySqlSyncDefinition.Parse(name, reader.GetString(1), collation, canSeeTriggers, triggers.GetValueOrDefault(name) ?? []);
            tables.Add(hasCascadingUpdates ? table with { CanSyncRows = false } : table);
        }
        return tables;
    }

    public string? CreateTableSql(string schema, DatabaseSyncTable source)
    {
        CheckSchema(schema);
        return source.CreateDefinition is { } definition ? $"CREATE TABLE {Qualified(schema, source.Name)} {definition}" : null;
    }

    public string? AddColumnSql(string schema, string table, DatabaseSyncColumn column)
    {
        CheckSchema(schema);
        return column.CanAdd && column.Definition is { } definition
            ? $"ALTER TABLE {Qualified(schema, table)} ADD COLUMN {MySqlSql.Quote(column.Name)} {definition}" : null;
    }

    public ValueTask DisposeAsync() => session.DisposeAsync();

    private static string Qualified(string schema, string table) => $"{MySqlSql.Quote(schema)}.{MySqlSql.Quote(table)}";

    private MySqlCommand Command(string sql, DbTransaction? transaction) => new(sql, session.SyncConnection, (MySqlTransaction?)transaction);

    private void CheckSchema(string schema)
    {
        if (!string.Equals(schema, session.CurrentDatabase, StringComparison.Ordinal)) throw Text.Exception("MySqlConfigurationInvalid");
    }
}
