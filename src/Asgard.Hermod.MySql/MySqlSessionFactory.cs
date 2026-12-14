using Asgard.Hermod.Ssh;

namespace Asgard.Hermod.MySql;

/// <summary>无池化、无自动重试，避免会话事务混用和写入重放。</summary>
public sealed class MySqlSessionFactory(ISshTcpStreamFactory ssh) : IMySqlSessionFactory
{
    /// <summary>创建独立连接，不使用池化或自动重试。</summary>
    public async Task<IMySqlSession> OpenAsync(InstanceConnectionOptions options, CancellationToken cancellationToken = default) =>
        await OpenCoreAsync(options, false, cancellationToken).ConfigureAwait(false);

    internal async Task<MySqlSession> OpenCoreAsync(InstanceConnectionOptions options, bool synchronize, CancellationToken cancellationToken)
    {
        var profile = MySqlSessionOptions.Parse(options); var owned = new List<IDisposable>();
        MySqlSshBridge? bridge = null; MySqlConnection? connection = null;
        bool openingSsh = profile.UsesSsh;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(profile.ConnectTimeout));
        try
        {
            if (profile.UsesSsh)
            {
                var parameters = options.Parameters.Where(pair => pair.Key.StartsWith("ssh.", StringComparison.Ordinal)).ToDictionary(pair => pair.Key[4..], pair => pair.Value);
                parameters["timeout"] = profile.ConnectTimeout.ToString(CultureInfo.InvariantCulture);
                var sshOptions = new InstanceConnectionOptions { TypeId = SshIds.Type, ProviderId = SshIds.Direct, Parameters = parameters };
                Task<Stream> Open(CancellationToken token) => ssh.OpenAsync(sshOptions, profile.Host, profile.Port, token);
                var first = await Open(timeout.Token).ConfigureAwait(false); bridge = new(first, Open);
            }
            openingSsh = false;
            var builder = new MySqlConnectionStringBuilder
            {
                Server = bridge is null ? profile.Host : "127.0.0.1",
                Port = (uint)(bridge?.Port ?? profile.Port),
                UserID = profile.User,
                Password = profile.Value("password"),
                Database = profile.Database,
                ConnectionTimeout = (uint)profile.ConnectTimeout,
                DefaultCommandTimeout = (uint)profile.CommandTimeout,
                CancellationTimeout = 5,
                Pooling = false,
                AutoEnlist = false,
                AllowLoadLocalInfile = false,
                AllowPublicKeyRetrieval = false,
                PersistSecurityInfo = false,
                ApplicationName = "Hermod",
                GuidFormat = MySqlGuidFormat.None,
                // 同步需保留 TINYINT(1) 的原始整数，包括布尔值以外的数。
                TreatTinyAsBoolean = !synchronize,
                // Required 防止明文降级；VerifyFull 使用上述逻辑主机和系统/自定义信任回调。
                SslMode = profile.TlsMode == "disabled" ? MySqlSslMode.Disabled : MySqlSslMode.Required,
            };
            connection = new(builder.ConnectionString);
            try { MySqlTls.Configure(connection, profile, owned); }
            catch (Exception error) when (error is System.Security.Cryptography.CryptographicException or IOException or UnauthorizedAccessException or ArgumentException)
            { throw new MySqlFailure("MySqlCertificateInvalid", "MYSQL_CERTIFICATE"); }
            await connection.OpenAsync(timeout.Token).ConfigureAwait(false);
            if (synchronize)
            {
                // 两端使用相同的时间与转义语义，并让截断及非法转换成为错误。
                using var setup = connection.CreateCommand();
                setup.CommandText = "SET SESSION time_zone='+00:00', SESSION sql_mode='STRICT_ALL_TABLES,NO_AUTO_VALUE_ON_ZERO', SESSION sql_quote_show_create=1";
                await setup.ExecuteNonQueryAsync(timeout.Token).ConfigureAwait(false);
            }
            return new MySqlSession(connection, profile, owned, bridge);
        }
        catch (Exception error)
        {
            if (connection is not null) await connection.DisposeAsync().ConfigureAwait(false);
            if (bridge is not null) await bridge.DisposeAsync().ConfigureAwait(false); owned.ForEach(item => item.Dispose());
            cancellationToken.ThrowIfCancellationRequested();
            if (timeout.IsCancellationRequested) throw MySqlConnectionDiagnostic.Timeout(openingSsh, profile.ConnectTimeout);
            throw MySqlConnectionDiagnostic.Create(error, openingSsh, profile.ConnectTimeout);
        }
    }
}
