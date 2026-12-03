namespace Asgard.Hermod.MySql;

/// <summary>复用 MySQL 直连及 SSH 路由，仅向同步工具提供独立会话。</summary>
internal sealed class MySqlSyncProvider(MySqlSessionFactory factory) : IDatabaseSyncProvider
{
    public string TypeId => MySqlIds.Type;

    public async Task<IReadOnlyList<string>> ListDatabasesAsync(InstanceConnectionOptions options, CancellationToken token)
    {
        await using var session = await factory.OpenCoreAsync(options, true, token).ConfigureAwait(false);
        await using var command = session.SyncConnection.CreateCommand();
        command.CommandText = """
            SELECT SCHEMA_NAME FROM information_schema.SCHEMATA
            WHERE SCHEMA_NAME NOT IN ('mysql', 'sys', 'information_schema', 'performance_schema')
            ORDER BY BINARY SCHEMA_NAME
            """;
        var databases = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        while (await reader.ReadAsync(token).ConfigureAwait(false)) databases.Add(reader.GetString(0));
        return databases;
    }

    public Task<IReadOnlyList<string>> ListSchemasAsync(InstanceConnectionOptions options, string database, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ValidateDatabase(database);
        return Task.FromResult<IReadOnlyList<string>>([database]);
    }

    public async Task<IDatabaseSyncSession> OpenAsync(InstanceConnectionOptions options, string database, CancellationToken token)
    {
        ValidateDatabase(database);
        var parameters = options.Parameters.ToDictionary();
        parameters["database"] = database;
        var scoped = new InstanceConnectionOptions { TypeId = options.TypeId, ProviderId = options.ProviderId, Parameters = parameters };
        return new MySqlSyncSession(await factory.OpenCoreAsync(scoped, true, token).ConfigureAwait(false));
    }

    public string Quote(string identifier) => MySqlSql.Quote(identifier);

    private static void ValidateDatabase(string database)
    {
        if (string.IsNullOrWhiteSpace(database) || database.ToLowerInvariant() is "mysql" or "sys" or "information_schema" or "performance_schema")
            throw Text.Exception("MySqlConfigurationInvalid");
    }
}
