using System.Data.Common;
using System.Text.RegularExpressions;

namespace Asgard.Hermod.PostgreSql;

internal sealed partial class PostgreSqlSession : IDatabaseSyncSession
{
    DbConnection IDatabaseSyncSession.Connection => connection;

    internal async Task InitializeSyncAsync(CancellationToken token)
    {
        using var command = Command("""
            SET search_path = pg_catalog;
            SET standard_conforming_strings = on;
            SET default_tablespace = '';
            SET default_table_access_method = heap;
            SET TIME ZONE 'UTC';
            SET DateStyle = 'ISO,YMD';
            SET IntervalStyle = iso_8601
            """);
        await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }

    public void BindParameter(DbParameter parameter, DatabaseSyncColumn column, object? value)
    {
        parameter.Value = value ?? DBNull.Value;
        if (column.ReadAsText) ((NpgsqlParameter)parameter).NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Unknown;
    }

    public Task LockTableAsync(string schema, string table, DbTransaction transaction, CancellationToken token) =>
        LockRelationAsync(schema, table, (NpgsqlTransaction)transaction, "SHARE ROW EXCLUSIVE", token);

    private async Task LockRelationAsync(string schema, string table, NpgsqlTransaction transaction, string mode, CancellationToken token)
    {
        using var command = Command($"LOCK TABLE ONLY {Qualified(schema, table)} IN {mode} MODE");
        command.Transaction = transaction;
        await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }

    public async Task ApplySchemaAsync(string schema, IReadOnlyList<DatabaseSyncSchemaChange> changes, CancellationToken token)
    {
        if (changes.Count == 0) return;
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, token).ConfigureAwait(false);
        try
        {
            // READ COMMITTED 使目录查询能看到等待锁期间提交的结构变化；持锁到 DDL 整批提交。
            foreach (var change in changes.Where(item => item.ExpectedTarget is not null).OrderBy(item => item.Table, StringComparer.Ordinal))
                await LockRelationAsync(schema, change.Table, transaction, "ACCESS EXCLUSIVE", token).ConfigureAwait(false);

            var current = (await ReadTablesAsync(schema, transaction, token).ConfigureAwait(false)).ToDictionary(t => t.Name, StringComparer.Ordinal);
            foreach (var change in changes)
            {
                current.TryGetValue(change.Table, out var table);
                if (change.ExpectedTarget is null ? table is not null : !change.ExpectedTarget.SameDefinition(table))
                    throw Text.Exception("DbSyncStale");
            }
            foreach (var change in changes)
            {
                foreach (string sql in change.Statements)
                {
                    using var command = Command(sql);
                    command.Transaction = transaction;
                    await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }
            }
            await transaction.CommitAsync(token).ConfigureAwait(false);
        }
        catch (PostgresException error) when (error.SqlState is PostgresErrorCodes.UndefinedTable or PostgresErrorCodes.DuplicateTable)
        {
            // 不存在的表无法加锁。并发建表时由不带 IF NOT EXISTS 的 CREATE 检出名称抢占。
            throw Text.Exception("DbSyncStale");
        }
    }

    public async Task<IReadOnlyList<DatabaseSyncTable>> ReadTablesAsync(string schema, DbTransaction? transaction, CancellationToken token)
    {
        // 预览也要在同一快照读取表与字段，避免把 DDL 并发变更误认为真实结构。
        await using var own = transaction is null
            ? await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, token).ConfigureAwait(false)
            : null;
        var active = own ?? (NpgsqlTransaction)transaction!;
        using var check = SchemaCommand("SELECT EXISTS(SELECT FROM pg_namespace WHERE nspname=$1 AND has_schema_privilege(oid,'USAGE') AND left(nspname,3)<>'pg_' AND nspname<>'information_schema')", schema, active);
        if (await check.ExecuteScalarAsync(token).ConfigureAwait(false) is not true)
            throw Text.Exception("PostgreSqlConfigurationInvalid");

        var tables = new Dictionary<string, SyncRelation>(StringComparer.Ordinal);
        using (var command = SchemaCommand(PostgreSqlSyncCatalog.Tables, schema, active))
        await using (var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                string name = reader.GetString(0);
                bool ordinary = reader.GetBoolean(4);
                tables.Add(name, new(name, reader.GetFieldValue<string[]>(1), reader.GetFieldValue<string[]>(2),
                    reader.GetString(3), ordinary, ordinary && reader.GetBoolean(5), ordinary && reader.GetBoolean(6)));
            }
        }
        using (var command = SchemaCommand(PostgreSqlSyncCatalog.Columns, schema, active))
        await using (var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                var relation = tables[reader.GetString(0)];
                string name = reader.GetString(1);
                string type = reader.GetString(2);
                bool builtin = reader.GetString(3) == "pg_catalog";
                string typeName = reader.GetString(4);
                bool required = reader.GetBoolean(5);
                string? expression = reader.IsDBNull(6) ? null : reader.GetString(6);
                string identity = reader.GetString(7);
                bool computed = reader.GetString(8).Length != 0;
                string? constraintName = reader.IsDBNull(9) ? null : reader.GetString(9);
                string? sequence = reader.IsDBNull(13) ? null : reader.GetString(13);
                string? definition = !computed && builtin && reader.GetBoolean(11) && SchemaType(typeName) && SafeDefault(expression)
                    ? ColumnDefinition(type, expression, required, constraintName, identity, sequence) : null;
                // 只自动附加可空字段。现存记录不需要为 NOT NULL 新列猜测值。
                bool asText = TextWireType(typeName);
                relation.Columns.Add(new(name, reader.GetString(10), definition, relation.Ordinary && definition is not null && !required)
                { ReadAsText = asText });
                bool key = relation.Keys.Contains(name, StringComparer.Ordinal);
                relation.Writable &= !computed && identity.Length == 0 && builtin && SupportsRowType(typeName) && SafeDefault(expression)
                    && (!key || reader.GetBoolean(12) && StableKey(typeName, type));
            }
        }
        if (own is not null) await own.CommitAsync(token).ConfigureAwait(false);
        return tables.Values.Select(table => table.Build()).ToArray();
    }

    public string? CreateTableSql(string schema, DatabaseSyncTable source) => source.CreateDefinition is null
        ? null : $"CREATE TABLE {Qualified(schema, source.Name)} ({source.CreateDefinition})";

    public string? AddColumnSql(string schema, string table, DatabaseSyncColumn column) => column.CanAdd && column.Definition is not null
        ? $"ALTER TABLE ONLY {Qualified(schema, table)} ADD COLUMN {PostgreSqlSql.Quote(column.Name)} {column.Definition}" : null;

    private NpgsqlCommand SchemaCommand(string sql, string schema, NpgsqlTransaction transaction)
    {
        var command = Command(sql);
        command.Transaction = transaction;
        command.Parameters.Add(new NpgsqlParameter { Value = schema, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Name });
        return command;
    }

    private static string Qualified(string schema, string table) => PostgreSqlSql.Quote(schema) + "." + PostgreSqlSql.Quote(table);

    private static string? ColumnDefinition(string type, string? expression, bool required, string? constraintName,
        string identity, string? sequence)
    {
        string definition = type;
        if (identity.Length > 0)
        {
            if (identity is not ("a" or "d") || sequence is null) return null;
            string generation = identity == "a" ? "ALWAYS" : "BY DEFAULT";
            definition += $" GENERATED {generation} AS IDENTITY ({sequence})";
        }
        else if (expression is not null) definition += " DEFAULT " + expression;
        if (constraintName is not null) definition += " CONSTRAINT " + PostgreSqlSql.Quote(constraintName);
        if (required) definition += " NOT NULL";
        return definition;
    }

    private static bool SchemaType(string type) => type is "bool" or "int2" or "int4" or "int8" or "float4" or "float8"
        or "numeric" or "uuid" or "text" or "varchar" or "bpchar" or "bytea" or "json" or "jsonb"
        or "date" or "time" or "timetz" or "timestamp" or "timestamptz" or "interval";

    // 通过服务端类型的文本 I/O 保留 BC 日期、微秒、无穷值、超出 decimal 的精度与 JSON 原文。
    private static bool TextWireType(string type) => type is "date" or "time" or "timetz" or "timestamp" or "timestamptz"
        or "interval" or "numeric" or "json" or "jsonb";

    private static bool SupportsRowType(string type) => TextWireType(type)
        || type is "bool" or "int2" or "int4" or "int8" or "float4" or "float8" or "uuid" or "text" or "varchar" or "bytea";

    // 标识同一行的键必须有规范形式。例如无固定小数位的 1.0 和 1.00 在 PostgreSQL 中相等。
    private static bool StableKey(string type, string displayType) => type switch
    {
        "interval" or "timetz" or "float4" or "float8" or "json" or "jsonb" => false,
        "numeric" => FixedScaleDecimal().IsMatch(displayType),
        _ => true
    };

    // 目录中的任意函数、转换、序列或用户表达式只供比较，不能作为另一个数据库的命令执行。
    internal static bool SafeDefault(string? expression) => expression is null or "true" or "false" or "CURRENT_TIMESTAMP" or "now()" or "gen_random_uuid()"
        || ConstantDefault().IsMatch(expression);

    [GeneratedRegex(@"\A(?:-?[0-9]+(?:\.[0-9]+)?|'(?:[^']|'')*'::(?:text|character varying|character|uuid|jsonb?|smallint|integer|bigint|numeric))\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex ConstantDefault();

    [GeneratedRegex(@"\Anumeric\([0-9]+,-?[0-9]+\)\z", RegexOptions.CultureInvariant)]
    private static partial Regex FixedScaleDecimal();

    private sealed record SyncRelation(string Name, string[] Keys, string[] Constraints, string Signature, bool Ordinary, bool CanCreate, bool CanWrite)
    {
        internal List<DatabaseSyncColumn> Columns { get; } = [];
        internal bool Writable { get; set; } = CanWrite;

        internal DatabaseSyncTable Build()
        {
            string? definition = CanCreate && Columns.Count != 0 && Columns.All(column => column.Definition is not null)
                ? string.Join(", ", Columns.Select(column => PostgreSqlSql.Quote(column.Name) + " " + column.Definition).Concat(Constraints))
                : null;
            return new(Name, Columns, Keys, Signature, Writable && Keys.Length > 0, definition);
        }
    }
}
