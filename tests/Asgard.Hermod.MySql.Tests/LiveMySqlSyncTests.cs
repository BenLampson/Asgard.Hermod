using Asgard.Hermod.Abstractions.Models;
using Asgard.Hermod.Abstractions.Services;
using Asgard.Hermod.Core;
using Asgard.Hermod.Ssh;
using Xunit;

namespace Asgard.Hermod.MySql.Tests;

/// <summary>在显式指定的本机测试服务器上端到端验证对比、应用、冲突和保留目标独有数据。</summary>
public sealed class LiveMySqlSyncTests
{
    public static bool Enabled => LiveMySqlTests.Enabled;

    [Fact(Skip = "Set HERMOD_MYSQL_TEST_PORT to use a disposable local MySQL server.", SkipUnless = nameof(Enabled))]
    public async Task PreviewApplyAndCompareAgainAcrossDatabases()
    {
        var token = TestContext.Current.CancellationToken;
        var options = new InstanceConnectionOptions
        {
            TypeId = MySqlIds.Type,
            ProviderId = MySqlIds.Direct,
            Parameters = new Dictionary<string, string>
            {
                ["host"] = "127.0.0.1",
                ["port"] = Environment.GetEnvironmentVariable("HERMOD_MYSQL_TEST_PORT")!,
                ["user"] = "root",
                ["tls"] = "required"
            }
        };
        var factory = new MySqlSessionFactory(new NoSsh());
        var provider = new MySqlSyncProvider(factory);
        var service = new DatabaseSyncService(new Configurations(options), [provider]);
        string id = Guid.NewGuid().ToString("N");
        string left = "sync_left_" + id, right = "sync_right_" + id;
        var source = new DatabaseSyncEndpoint("local", left, left);
        var target = new DatabaseSyncEndpoint("local", right, right);
        await using var admin = await factory.OpenAsync(options, token);

        async Task<MySqlExecution> Run(string sql)
        {
            var result = await admin.ExecuteAsync(sql, "", token);
            Assert.Null(result.Failure);
            return result;
        }

        try
        {
            await Run($"CREATE DATABASE {left}; CREATE DATABASE {right}");
            const string columns = "(id INT PRIMARY KEY, enabled TINYINT(1), title VARCHAR(80), payload BLOB)";
            await Run($"""
                CREATE TABLE {left}.items {columns};
                CREATE TABLE {right}.items {columns};
                ALTER TABLE {left}.items ADD COLUMN note VARCHAR(8) DEFAULT NULL, ADD COLUMN memo INT;
                CREATE TABLE {left}.`new``table`(id INT PRIMARY KEY);
                INSERT INTO {left}.items VALUES (1, 2, 'updated', X'00FF', NULL, NULL), (2, 3, '', X'', 'new', NULL);
                INSERT INTO {right}.items VALUES (1, 1, 'old', X'11'), (3, 0, 'retain', NULL);
                """);
            Assert.Contains(left, await service.ListDatabasesAsync("local", token));
            Assert.Equal([right], await service.ListSchemasAsync("local", right, token));

            var structure = await service.CompareAsync(source, target, DatabaseSyncMode.Structure, token);
            Assert.True(structure.CanApply);
            await service.ApplyAsync(structure, token);
            Assert.False((await service.CompareAsync(source, target, DatabaseSyncMode.Structure, token)).CanApply);

            var stale = await service.CompareAsync(source, target, DatabaseSyncMode.Data, token);
            Assert.True(stale.CanApply);
            await Run($"UPDATE {right}.items SET title='another writer' WHERE id=1");
            var conflict = await Assert.ThrowsAsync<InvalidOperationException>(() => service.ApplyAsync(stale, token));
            Assert.Equal("DbSyncStale", conflict.Data["Hermod.ResourceKey"]);
            var before = await Run($"SELECT title FROM {right}.items ORDER BY id");
            Assert.Equal(["another writer", "retain"], before.Results[0].Rows.Select(row => row[0]).ToArray());

            var current = await service.CompareAsync(source, target, DatabaseSyncMode.Data, token);
            await service.ApplyAsync(current, token);
            Assert.False((await service.CompareAsync(source, target, DatabaseSyncMode.StructureAndData, token)).CanApply);
            var after = await Run($"SELECT id, CAST(enabled AS SIGNED), title, HEX(payload), note FROM {right}.items ORDER BY id");
            Assert.Equal(3, after.Results[0].Rows.Count);
            Assert.Equal(2L, after.Results[0].Rows[0][1]);
            Assert.Equal("updated", after.Results[0].Rows[0][2]);
            Assert.Equal("00FF", after.Results[0].Rows[0][3]);
            Assert.Null(after.Results[0].Rows[0][4]);
            Assert.Equal("", after.Results[0].Rows[1][2]);
            Assert.Equal("", after.Results[0].Rows[1][3]);
            Assert.Equal("new", after.Results[0].Rows[1][4]);
            Assert.Equal("retain", after.Results[0].Rows[2][2]);

            await Run($"""
                CREATE TABLE {left}.text_keys (id VARCHAR(8) COLLATE utf8mb4_0900_ai_ci PRIMARY KEY);
                CREATE TABLE {right}.text_keys LIKE {left}.text_keys;
                INSERT INTO {left}.text_keys VALUES ('ABC');
                INSERT INTO {right}.text_keys VALUES ('abc');
                CREATE TABLE {left}.large_rows (id INT PRIMARY KEY, payload LONGBLOB);
                CREATE TABLE {right}.large_rows LIKE {left}.large_rows;
                INSERT INTO {left}.large_rows VALUES (1, X'00'), (2, REPEAT(X'FF', 10485761));
                """);
            var bounded = await service.CompareAsync(source, target, DatabaseSyncMode.Data, token);
            Assert.False(bounded.CanApply);
            Assert.Contains(bounded.Differences, difference => difference.Table == "text_keys" && !difference.Actionable);
            Assert.Contains(bounded.Differences, difference => difference.Table == "large_rows" && !difference.Actionable);
            Assert.Equal(0L, (await Run($"SELECT COUNT(*) FROM {right}.large_rows")).Results[0].Rows[0][0]);

            // 第二张表保留的目标行占用了唯一值；即使首张表已更新，整批也要回滚。
            await Run($"""
                UPDATE {left}.items SET title='would change' WHERE id=1;
                CREATE TABLE {left}.unique_items (id INT PRIMARY KEY, name VARCHAR(8) UNIQUE);
                CREATE TABLE {right}.unique_items LIKE {left}.unique_items;
                INSERT INTO {left}.unique_items VALUES (7, 'reserved');
                INSERT INTO {right}.unique_items VALUES (9, 'reserved');
                """);
            var rejected = await service.CompareAsync(source, target, DatabaseSyncMode.Data, token);
            Assert.Contains(rejected.Differences, difference => difference.Table == "items" && difference.Actionable);
            Assert.Contains(rejected.Differences, difference => difference.Table == "unique_items" && difference.Actionable);
            await Assert.ThrowsAnyAsync<Exception>(() => service.ApplyAsync(rejected, token));
            Assert.Equal("updated", (await Run($"SELECT title FROM {right}.items WHERE id=1")).Results[0].Rows[0][0]);
            Assert.Equal(9, Assert.Single((await Run($"SELECT id FROM {right}.unique_items")).Results[0].Rows)[0]);

            // 另一连接先持锁并改表，已批准的追加必须在获得目标锁后发现漂移。
            await using var guarded = await provider.OpenAsync(options, right, token);
            var expected = Assert.Single(await guarded.ReadTablesAsync(right, null, token), table => table.Name == "items");
            var approvedColumn = new DatabaseSyncColumn("approved", "int DEFAULT NULL", "int DEFAULT NULL", true);
            var change = new DatabaseSyncSchemaChange(expected.Name, expected, [guarded.AddColumnSql(right, expected.Name, approvedColumn)!]);
            await Run($"LOCK TABLES {right}.items WRITE");
            Task pending = guarded.ApplySchemaAsync(right, [change], token);
            try { await Run($"ALTER TABLE {right}.items ADD COLUMN intervening INT"); }
            finally { await Run("UNLOCK TABLES"); }
            var shifted = await Assert.ThrowsAsync<InvalidOperationException>(() => pending);
            Assert.Equal("DbSyncStale", shifted.Data["Hermod.ResourceKey"]);
            var checkedTable = Assert.Single(await guarded.ReadTablesAsync(right, null, token), table => table.Name == "items");
            Assert.Contains(checkedTable.Columns, column => column.Name == "intervening");
            Assert.DoesNotContain(checkedTable.Columns, column => column.Name == "approved");
        }
        finally
        {
            await admin.ExecuteAsync($"DROP DATABASE IF EXISTS {left}; DROP DATABASE IF EXISTS {right}", "", CancellationToken.None);
        }
    }

    private sealed class NoSsh : ISshTcpStreamFactory
    {
        public Task<Stream> OpenAsync(InstanceConnectionOptions options, string host, int port, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class Configurations(InstanceConnectionOptions options) : IInstanceConfigurationService
    {
        public IReadOnlyList<InstanceSummary> GetInstances() =>
            [new("local", "local", "local", "", [], TypeId: MySqlIds.Type, ProviderId: MySqlIds.Direct)];

        public Task<InstanceConnectionOptions?> GetConnectionAsync(string instanceId, CancellationToken cancellationToken = default) =>
            Task.FromResult<InstanceConnectionOptions?>(instanceId == "local" ? options : null);

        public Task<InstanceSummary> CreateAsync(InstanceConfigurationDraft draft, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
