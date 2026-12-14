namespace Asgard.Hermod.PostgreSql;

/// <summary>使用专用 PostgreSQL 会话选择数据库与架构，保留现有 TLS 和 SSH 验证方式。</summary>
internal sealed class PostgreSqlSyncProvider(PostgreSqlSessionFactory factory) : IDatabaseSyncProvider
{
    public string TypeId => PostgreSqlIds.Type;
    public string Quote(string identifier) => PostgreSqlSql.Quote(identifier);

    public async Task<IReadOnlyList<string>> ListDatabasesAsync(InstanceConnectionOptions options, CancellationToken token)
    {
        await using var session = await factory.OpenAsync(options, token).ConfigureAwait(false);
        return await ListNamesAsync(session, new(PostgreSqlObjectKind.Root, ""), token).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<string>> ListSchemasAsync(InstanceConnectionOptions options, string database, CancellationToken token)
    {
        await using var session = await factory.OpenAsync(InDatabase(options, database), token).ConfigureAwait(false);
        return await ListNamesAsync(session, new(PostgreSqlObjectKind.Database, database, database), token).ConfigureAwait(false);
    }

    public async Task<IDatabaseSyncSession> OpenAsync(InstanceConnectionOptions options, string database, CancellationToken token)
    {
        var session = await factory.OpenSessionAsync(InDatabase(options, database), token).ConfigureAwait(false);
        try
        {
            await session.InitializeSyncAsync(token).ConfigureAwait(false);
            return session;
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static InstanceConnectionOptions InDatabase(InstanceConnectionOptions options, string database)
    {
        if (string.IsNullOrWhiteSpace(database)) throw Text.Exception("PostgreSqlConfigurationInvalid");
        var parameters = options.Parameters.ToDictionary();
        parameters["database"] = database;
        return new() { TypeId = options.TypeId, ProviderId = options.ProviderId, Parameters = parameters };
    }

    private static async Task<IReadOnlyList<string>> ListNamesAsync(IPostgreSqlSession session, PostgreSqlObject parent, CancellationToken token)
    {
        var names = new List<string>();
        PostgreSqlObjectPage page;
        do
        {
            page = await session.ListAsync(parent, names.Count, token).ConfigureAwait(false);
            names.AddRange(page.Items.Select(item => item.Name));
        } while (page.HasMore);
        return names;
    }
}
