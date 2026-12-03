using Asgard.Hermod.Abstractions.Models;
using Asgard.Hermod.Abstractions.Services;
using Asgard.Hermod.Core;
using Asgard.Hermod.Ssh;
using Xunit;

namespace Asgard.Hermod.PostgreSql.Tests;

/// <summary>验证 PostgreSQL 同步实际目录、DDL 与行事务；真实连接只使用明确指定的回环测试服务器。</summary>
public sealed class PostgreSqlSyncTests
{
    public static bool Enabled => LivePostgreSqlTests.Enabled;
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("nextval('private.seq'::regclass)", false)]
    [InlineData("1; SELECT 1", false)]
    [InlineData("custom.calculate(1)", false)]
    [InlineData("'x'::text || current_user", false)]
    [InlineData("'value with '';semicolon'::text", true)]
    [InlineData("-123.45", true)]
    [InlineData("false", true)]
    public void OnlyCompleteSupportedDefaultsCanBeRecreated(string expression, bool expected) =>
        Assert.Equal(expected, PostgreSqlSession.SafeDefault(expression));

    [Fact(Skip = "Set HERMOD_POSTGRESQL_TEST_PORT for isolated synchronization checks.", SkipUnless = nameof(Enabled))]
    public async Task ReviewedSchemaAndDataConvergeAcrossSchemasAndRejectChangedBaseline()
    {
        string suffix = Guid.NewGuid().ToString("N");
        string source = "from_" + suffix;
        string target = "to_" + suffix;
        var options = Options();
        var provider = new PostgreSqlSyncProvider(new PostgreSqlSessionFactory(new NoSsh()));
        var service = new DatabaseSyncService(new Configurations(options), [provider]);
        DatabaseSyncEndpoint left = new("local", "postgres", source), right = new("local", "postgres", target);
        string name = provider.Quote("order\"lines");
        string leftTable = provider.Quote(source) + "." + name, rightTable = provider.Quote(target) + "." + name;
        await using var admin = await provider.OpenAsync(options, "postgres", Token);
        async Task Execute(string sql)
        {
            await using var command = admin.Connection.CreateCommand();
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync(Token);
        }
        try
        {
            await Execute($"""
                CREATE SCHEMA "{source}";
                CREATE SCHEMA "{target}";
                CREATE TABLE {leftTable} ("sku" integer, "line" integer, day date, note text DEFAULT 'quoted '' value',
                                         bytes bytea, instant timestamptz, local_time timestamp, duration interval,
                                         amount numeric, document jsonb, PRIMARY KEY("line","sku",day));
                CREATE TABLE "{source}".indexed(key integer, value text);
                CREATE INDEX secondary_index ON "{source}".indexed(value);
                INSERT INTO {leftTable} VALUES
                    (1,2,'0001-01-01','source','\x00ff','2025-01-02 03:04:05.123456+03','infinity',
                     '1 month -2 days 04:05:06.123456',123456789012345678901234567890.123400,'[1,1.00]'),
                    (3,4,'-infinity',NULL,'\x','infinity','0444-01-02 BC',NULL,NULL,NULL)
                """);
            Assert.Contains("postgres", await service.ListDatabasesAsync("local", Token));
            Assert.Contains(source, await service.ListSchemasAsync("local", "postgres", Token));
            var tables = await admin.ReadTablesAsync(source, null, Token);
            Assert.Equal(["line", "sku", "day"], Assert.Single(tables, t => t.Name == "order\"lines").PrimaryKey);
            Assert.Null(Assert.Single(tables, t => t.Name == "indexed").CreateDefinition);
            Assert.Empty(await admin.ReadTablesAsync(target, null, Token));
            var structure = await service.CompareAsync(left, right, DatabaseSyncMode.Structure, Token);
            Assert.Single(structure.Differences, item => item.Actionable);
            Assert.Empty(await admin.ReadTablesAsync(target, null, Token));
            await service.ApplyAsync(structure, Token);
            var created = Assert.Single(await admin.ReadTablesAsync(target, null, Token));
            Assert.Equal("order\"lines", created.Name);
            Assert.True(created.CanSyncRows);
            Assert.False((await service.CompareAsync(left, right, DatabaseSyncMode.Structure, Token)).CanApply);

            await Execute($"ALTER TABLE {leftTable} ADD COLUMN \"extra flag\" boolean");
            var append = await service.CompareAsync(left, right, DatabaseSyncMode.Structure, Token);
            Assert.Single(append.Differences, item => item.Actionable);
            await service.ApplyAsync(append, Token);
            await Execute($"INSERT INTO {rightTable}(sku,line,day,note) VALUES(1,2,'0001-01-01','before'), (9,9,'2025-01-01','retain')");
            var stale = await service.CompareAsync(left, right, DatabaseSyncMode.Data, Token);
            Assert.True(stale.CanApply);
            await Execute($"UPDATE {rightTable} SET note='concurrent' WHERE sku=1");
            var staleError = await Assert.ThrowsAsync<InvalidOperationException>(() => service.ApplyAsync(stale, Token));
            Assert.Equal("DbSyncStale", staleError.Data["Hermod.ResourceKey"]);
            var data = await service.CompareAsync(left, right, DatabaseSyncMode.Data, Token);
            await service.ApplyAsync(data, Token);
            Assert.False((await service.CompareAsync(left, right, DatabaseSyncMode.StructureAndData, Token)).CanApply);
            await Execute($"""
                CREATE TABLE "{source}".numeric_keys(id numeric PRIMARY KEY);
                CREATE TABLE "{source}".sequence_keys(id bigint GENERATED ALWAYS AS IDENTITY
                      (SEQUENCE NAME "custom.seq" START WITH 10 INCREMENT BY 2 MINVALUE 2 MAXVALUE 1000 CACHE 3) PRIMARY KEY)
                """);
            var advanced = await admin.ReadTablesAsync(source, null, Token);
            Assert.False(Assert.Single(advanced, t => t.Name == "numeric_keys").CanSyncRows);
            var identity = Assert.Single(advanced, t => t.Name == "sequence_keys");
            Assert.NotNull(identity.CreateDefinition);
            Assert.False(identity.CanSyncRows);
            var allocate = await service.CompareAsync(left, right, DatabaseSyncMode.Structure, Token);
            await service.ApplyAsync(allocate, Token);
            var replica = Assert.Single(await admin.ReadTablesAsync(target, null, Token), t => t.Name == "sequence_keys");
            Assert.Equal(identity.Columns[0].Signature, replica.Columns[0].Signature);
            await Execute($"ALTER TABLE \"{source}\".sequence_keys ALTER COLUMN id SET INCREMENT BY 3");
            var modified = Assert.Single(await admin.ReadTablesAsync(source, null, Token), t => t.Name == "sequence_keys");
            Assert.NotEqual(identity.Columns[0].Signature, modified.Columns[0].Signature);
            await Execute($"""
                CREATE TABLE "{source}".signed_zero(id int PRIMARY KEY, amount double precision);
                CREATE TABLE "{target}".signed_zero(id int PRIMARY KEY, amount double precision);
                INSERT INTO "{source}".signed_zero VALUES(1,'-0'::float8);
                INSERT INTO "{target}".signed_zero VALUES(1,0)
                """);
            var floats = await service.CompareAsync(left, right, DatabaseSyncMode.Data, Token);
            Assert.DoesNotContain(floats.Differences, item => item.Table == "signed_zero");
            await using var verify = admin.Connection.CreateCommand();
            verify.CommandText = $"SELECT note,bytes,day::text,instant::text,local_time::text,amount::text,document::text FROM {rightTable} ORDER BY sku";
            await using var rows = await verify.ExecuteReaderAsync(Token);
            Assert.True(await rows.ReadAsync(Token));
            Assert.Equal("source", rows.GetString(0));
            Assert.Equal(new byte[] { 0, 255 }, rows.GetFieldValue<byte[]>(1));
            Assert.Equal("0001-01-01", rows.GetString(2));
            Assert.Equal("2025-01-02 00:04:05.123456+00", rows.GetString(3));
            Assert.Equal("infinity", rows.GetString(4));
            Assert.Equal("123456789012345678901234567890.123400", rows.GetString(5));
            Assert.Equal("[1, 1.00]", rows.GetString(6));
            Assert.True(await rows.ReadAsync(Token));
            Assert.True(rows.IsDBNull(0));
            Assert.Empty(rows.GetFieldValue<byte[]>(1));
            Assert.Equal("-infinity", rows.GetString(2));
            Assert.Equal("infinity", rows.GetString(3));
            Assert.EndsWith(" BC", rows.GetString(4));
            Assert.True(await rows.ReadAsync(Token));
            Assert.Equal("retain", rows.GetString(0));
        }
        finally
        {
            await using var cleanup = admin.Connection.CreateCommand();
            cleanup.CommandText = $"DROP SCHEMA IF EXISTS \"{source}\" CASCADE; DROP SCHEMA IF EXISTS \"{target}\" CASCADE";
            await cleanup.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }

    [Fact(Skip = "Set HERMOD_POSTGRESQL_TEST_PORT for isolated DDL transaction checks.", SkipUnless = nameof(Enabled))]
    public async Task SchemaBatchRechecksAfterLockAndRollsBackEarlierStatementsOnFailure()
    {
        string schema = "ddl_" + Guid.NewGuid().ToString("N");
        var provider = new PostgreSqlSyncProvider(new PostgreSqlSessionFactory(new NoSsh()));
        await using var admin = await provider.OpenAsync(Options(), "postgres", Token);
        await using var writer = await provider.OpenAsync(Options(), "postgres", Token);
        string existing = $"{provider.Quote(schema)}.existing";
        string occupied = $"{provider.Quote(schema)}.occupied";
        try
        {
            await using var setup = admin.Connection.CreateCommand();
            setup.CommandText = $"CREATE SCHEMA {provider.Quote(schema)}; CREATE TABLE {existing}(id integer PRIMARY KEY); CREATE VIEW {occupied} AS SELECT 1";
            await setup.ExecuteNonQueryAsync(Token);
            var original = Assert.Single(await writer.ReadTablesAsync(schema, null, Token));
            string append = $"ALTER TABLE ONLY {existing} ADD COLUMN planned text";
            await using (var competing = await admin.Connection.BeginTransactionAsync(Token))
            {
                await using var edit = admin.Connection.CreateCommand();
                edit.Transaction = competing;
                edit.CommandText = $"ALTER TABLE {existing} ADD COLUMN concurrent_change boolean";
                await edit.ExecuteNonQueryAsync(Token);
                var apply = writer.ApplySchemaAsync(schema, [new("existing", original, [append])], Token);
                await competing.CommitAsync(Token);
                var stale = await Assert.ThrowsAsync<InvalidOperationException>(() => apply);
                Assert.Equal("DbSyncStale", stale.Data["Hermod.ResourceKey"]);
            }
            var updated = Assert.Single(await writer.ReadTablesAsync(schema, null, Token));
            Assert.Equal(["id", "concurrent_change"], updated.Columns.Select(c => c.Name));
            var conflict = await Assert.ThrowsAsync<InvalidOperationException>(() => writer.ApplySchemaAsync(schema,
                [new("existing", updated, [append]), new("occupied", null, [$"CREATE TABLE {occupied}(id integer)"])], Token));
            Assert.Equal("DbSyncStale", conflict.Data["Hermod.ResourceKey"]);
            var rolledBack = Assert.Single(await admin.ReadTablesAsync(schema, null, Token));
            Assert.DoesNotContain(rolledBack.Columns, c => c.Name == "planned");
        }
        finally
        {
            await using var cleanup = admin.Connection.CreateCommand();
            cleanup.CommandText = $"DROP SCHEMA IF EXISTS {provider.Quote(schema)} CASCADE";
            await cleanup.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }

    [Fact(Skip = "Set HERMOD_POSTGRESQL_TEST_PORT for selected DDL and row synchronization.", SkipUnless = nameof(Enabled))]
    public async Task SelectedColumnsTablesAndRowGroupsApplyIndependently()
    {
        string suffix = Guid.NewGuid().ToString("N");
        string source = "sel_from_" + suffix, target = "sel_to_" + suffix;
        var options = Options();
        var provider = new PostgreSqlSyncProvider(new PostgreSqlSessionFactory(new NoSsh()));
        var service = new DatabaseSyncService(new Configurations(options), [provider]);
        DatabaseSyncEndpoint left = new("local", "postgres", source), right = new("local", "postgres", target);
        Task<DatabaseSyncPlan> Preview() => service.CompareAsync(left, right, DatabaseSyncMode.StructureAndData, Token);
        await using var admin = await provider.OpenAsync(options, "postgres", Token);
        async Task Execute(string sql)
        {
            await using var command = admin.Connection.CreateCommand();
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync(Token);
        }
        async Task<string?> Scalar(string sql)
        {
            await using var command = admin.Connection.CreateCommand();
            command.CommandText = sql;
            return (string?)await command.ExecuteScalarAsync(Token);
        }
        try
        {
            await Execute($"""
                CREATE SCHEMA "{source}";
                CREATE SCHEMA "{target}";
                CREATE TABLE "{source}".fields(id integer PRIMARY KEY, first_value integer, second_value text);
                CREATE TABLE "{target}".fields(id integer PRIMARY KEY);
                INSERT INTO "{source}".fields VALUES (11,17,'later column');
                CREATE TABLE "{source}".new_table(id integer PRIMARY KEY);
                CREATE TABLE "{source}".skipped_table(id integer PRIMARY KEY);
                CREATE TABLE "{source}".delta(id integer PRIMARY KEY, note text);
                CREATE TABLE "{target}".delta(id integer PRIMARY KEY, note text);
                CREATE TABLE "{source}".kept(id integer PRIMARY KEY, note text);
                CREATE TABLE "{target}".kept(id integer PRIMARY KEY, note text);
                INSERT INTO "{source}".delta VALUES (1,'copy me');
                INSERT INTO "{source}".kept VALUES (1,'skip me');
                INSERT INTO "{target}".kept VALUES (1,'target value')
                """);
            var plan = await Preview();
            int[] selected = plan.Differences.Select((difference, index) => (difference, index))
                .Where(pair => pair.difference.Actionable && (pair.difference.Table is "new_table" or "delta"
                    || pair.difference.Table == "fields" && pair.difference.Detail.Contains("\"second_value\"", StringComparison.Ordinal)))
                .Select(pair => pair.index).ToArray();
            Assert.Equal(3, selected.Length);
            await Execute($"UPDATE \"{source}\".kept SET note='unrelated newer value'");
            await service.ApplyAsync(plan, selected, Token);
            var targetTables = await admin.ReadTablesAsync(target, null, Token);
            Assert.Contains(targetTables, table => table.Name == "new_table");
            Assert.DoesNotContain(targetTables, table => table.Name == "skipped_table");
            Assert.Equal(["id", "second_value"], Assert.Single(targetTables, t => t.Name == "fields").Columns.Select(c => c.Name));
            Assert.Equal("copy me", await Scalar($"SELECT note FROM \"{target}\".delta WHERE id=1"));
            Assert.Equal("target value", await Scalar($"SELECT note FROM \"{target}\".kept WHERE id=1"));

            // 上次只选了后一个字段，前一个字段应继续可单独追加。两端列顺序不同仍按列名传送行。
            var missingColumn = await Preview();
            int field = Assert.Single(Enumerable.Range(0, missingColumn.Differences.Count), i =>
                missingColumn.Differences[i].Table == "fields" && missingColumn.Differences[i].Actionable);
            await service.ApplyAsync(missingColumn, [field], Token);
            var rows = await Preview();
            int rowGroup = Assert.Single(Enumerable.Range(0, rows.Differences.Count), i =>
                rows.Differences[i].Table == "fields" && rows.Differences[i].Actionable);
            Assert.Contains(rows.Differences, difference => difference.Table == "fields" && !difference.Actionable);
            await service.ApplyAsync(rows, [rowGroup], Token);
            Assert.Equal("later column", await Scalar($"SELECT second_value FROM \"{target}\".fields WHERE first_value=17 AND id=11"));
            Assert.DoesNotContain((await Preview()).Differences, difference => difference.Table == "fields" && difference.Actionable);
        }
        finally
        {
            await using var cleanup = admin.Connection.CreateCommand();
            cleanup.CommandText = $"DROP SCHEMA IF EXISTS \"{source}\" CASCADE; DROP SCHEMA IF EXISTS \"{target}\" CASCADE";
            await cleanup.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }

    private static InstanceConnectionOptions Options() => new()
    {
        TypeId = PostgreSqlIds.Type,
        ProviderId = PostgreSqlIds.Direct,
        Parameters = new Dictionary<string, string>
        {
            ["host"] = "127.0.0.1",
            ["port"] = Environment.GetEnvironmentVariable("HERMOD_POSTGRESQL_TEST_PORT")!,
            ["user"] = "postgres",
            ["database"] = "postgres",
            ["tls"] = "disabled"
        }
    };

    private sealed class Configurations(InstanceConnectionOptions options) : IInstanceConfigurationService
    {
        public Task<InstanceConnectionOptions?> GetConnectionAsync(string instanceId, CancellationToken cancellationToken = default) =>
            Task.FromResult<InstanceConnectionOptions?>(options);
        public IReadOnlyList<InstanceSummary> GetInstances() => [];
        public Task<InstanceSummary> CreateAsync(InstanceConfigurationDraft draft, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class NoSsh : ISshTcpStreamFactory
    {
        public Task<Stream> OpenAsync(InstanceConnectionOptions options, string host, int port, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
