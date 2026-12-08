using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using Asgard.Hermod.Abstractions.Localization;
using Asgard.Hermod.Abstractions.Models;
using Asgard.Hermod.PostgreSql;
using Asgard.Hermod.Ssh;
using Npgsql;
using Xunit;

namespace Asgard.Hermod.PostgreSql.Tests;

/// <summary>建连诊断保留可操作原因，同时禁止泄露服务端原文与凭据。</summary>
public sealed class PostgreSqlConnectionDiagnosticTests
{
    [Theory]
    [InlineData("en", "server did not offer TLS")]
    [InlineData("zh-Hans", "服务器未提供 TLS")]
    public async Task TlsRefusal_IsReportedByActualProviderWithoutRetryingInPlaintext(string language, string expected)
    {
        var previous = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            Task<byte[]> server = RefuseTlsAsync(listener, deadline.Token);
            var options = Options(((IPEndPoint)listener.LocalEndpoint).Port);
            var provider = new PostgreSqlInstanceProvider(PostgreSqlIds.Direct, new PostgreSqlSessionFactory(new NoSsh()));
            var result = await provider.TestConnectionAsync(options, deadline.Token);
            Assert.False(result.IsSuccessful);
            Assert.Equal("POSTGRESQL_TLS_UNAVAILABLE", result.ErrorCode);
            Assert.Contains(expected, result.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("private-password", result.Message);
            Assert.Equal(new byte[] { 0, 0, 0, 8, 4, 210, 22, 47 }, await server);
            Assert.False(listener.Pending());
        }
        finally { CultureInfo.CurrentUICulture = previous; }
    }

    [Theory]
    [InlineData(SocketError.HostNotFound, "POSTGRESQL_DNS", "PostgreSqlConnectDnsFailed")]
    [InlineData(SocketError.ConnectionRefused, "POSTGRESQL_REFUSED", "PostgreSqlConnectRefused")]
    [InlineData(SocketError.NetworkUnreachable, "POSTGRESQL_UNREACHABLE", "PostgreSqlConnectUnreachable")]
    [InlineData(SocketError.TimedOut, "POSTGRESQL_TIMEOUT", "PostgreSqlConnectTimeoutDetail")]
    [InlineData(SocketError.ConnectionReset, "POSTGRESQL_CONNECTION_CLOSED", "PostgreSqlConnectClosed")]
    public void NetworkFailures_AreClassifiedThroughWrappedExceptions(SocketError socketError, string code, string key)
    {
        var error = new NpgsqlException("private connection details", new IOException("private host", new SocketException((int)socketError)));
        var failure = PostgreSqlConnectionDiagnostic.Create(error, false, true, 15);
        Assert.Equal(code, failure.Code);
        Assert.Equal(key, failure.ResourceKey);
        Assert.DoesNotContain("private", Text.Error(failure));
    }

    [Theory]
    [InlineData("28P01", "POSTGRESQL_AUTH", "PostgreSqlConnectBadPassword")]
    [InlineData("28000", "POSTGRESQL_AUTH", "PostgreSqlConnectAuthRejected")]
    [InlineData("3D000", "POSTGRESQL_DATABASE", "PostgreSqlConnectDatabaseMissing")]
    [InlineData("42501", "POSTGRESQL_PERMISSION", "PostgreSqlConnectPermissionDenied")]
    [InlineData("53300", "POSTGRESQL_CONNECTION_LIMIT", "PostgreSqlConnectTooMany")]
    [InlineData("57P03", "POSTGRESQL_SERVER_UNAVAILABLE", "PostgreSqlConnectServerUnavailable")]
    [InlineData("08004", "POSTGRESQL_SERVER_REJECTED", "PostgreSqlConnectServerRejected")]
    public void ServerRejection_ExposesOnlySafeSqlState(string state, string code, string key)
    {
        var server = new PostgresException("private-password server details", "ERROR", "ERROR", state);
        var failure = PostgreSqlConnectionDiagnostic.Create(server, false, true, 15);
        Assert.Equal(code, failure.Code);
        Assert.Equal(key, failure.ResourceKey);
        Assert.Contains(state, Text.Error(failure));
        Assert.DoesNotContain("private-password", Text.Error(failure));
        Assert.DoesNotContain("private-password", failure.ToString());
    }

    [Fact]
    public void InvalidServerCodeAndUnknownSdkMessage_AreNotExposedOrMisclassified()
    {
        var server = new PostgresException("private-password", "ERROR", "ERROR", "secret");
        var badState = PostgreSqlConnectionDiagnostic.Create(server, false, true, 15);
        Assert.Equal("POSTGRESQL_CONNECTION", badState.Code);
        Assert.DoesNotContain("secret", Text.Error(badState));
        var sdk = new NpgsqlException("SSL connection requested. No SSL enabled connection from this host is configured. private-password");
        var unknown = PostgreSqlConnectionDiagnostic.Create(sdk, false, true, 15);
        Assert.Equal("POSTGRESQL_CONNECTION", unknown.Code);
        Assert.DoesNotContain("private-password", Text.Error(unknown));
    }

    [Fact]
    public async Task InvalidCertificateFile_IsReportedWithoutExposingThePath()
    {
        var original = Options(5432);
        var parameters = new Dictionary<string, string>(original.Parameters)
        {
            ["clientCertificate"] = "yes",
            ["certificate"] = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "private-certificate.pfx")
        };
        var options = new InstanceConnectionOptions { TypeId = original.TypeId, ProviderId = original.ProviderId, Parameters = parameters };
        var provider = new PostgreSqlInstanceProvider(PostgreSqlIds.Direct, new PostgreSqlSessionFactory(new NoSsh()));
        var result = await provider.TestConnectionAsync(options, TestContext.Current.CancellationToken);
        Assert.Equal("POSTGRESQL_CERTIFICATE", result.ErrorCode);
        Assert.DoesNotContain("private-certificate", result.Message);
    }

    [Fact]
    public async Task UserCancellationDuringSsh_IsNotMisreportedAsTimeoutOrFailure()
    {
        var original = Options(5432);
        var options = new InstanceConnectionOptions { TypeId = original.TypeId, ProviderId = PostgreSqlIds.Ssh, Parameters = original.Parameters };
        var ssh = new WaitingSsh();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var pending = new PostgreSqlSessionFactory(ssh).OpenAsync(options, cancellation.Token);
        await ssh.Started.Task.WaitAsync(TestContext.Current.CancellationToken);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    }

    [Fact]
    public void TlsAndSshErrors_RetainTheirStageAndSafeCause()
    {
        var tls = PostgreSqlConnectionDiagnostic.Create(new NpgsqlException("private", new AuthenticationException("private")), false, true, 15);
        Assert.Equal("POSTGRESQL_TLS", tls.Code);
        Assert.Equal("PostgreSqlConnectTlsHandshake", tls.ResourceKey);
        var ssh = PostgreSqlConnectionDiagnostic.Create(new SshException("SshHostNotTrusted", "SSH_HOST_NOT_TRUSTED"), true, true, 15);
        Assert.Equal("SSH_HOST_NOT_TRUSTED", ssh.Code);
        Assert.Equal("SshHostNotTrusted", ssh.ResourceKey);
        Assert.Equal("POSTGRESQL_SSH_TIMEOUT", PostgreSqlConnectionDiagnostic.Timeout(true, 15).Code);
        Assert.DoesNotContain("private", Text.Error(tls));
    }

    private static async Task<byte[]> RefuseTlsAsync(TcpListener listener, CancellationToken token)
    {
        using var client = await listener.AcceptTcpClientAsync(token);
        var stream = client.GetStream();
        byte[] request = new byte[8];
        await stream.ReadExactlyAsync(request, token);
        await stream.WriteAsync(new byte[] { (byte)'N' }, token);
        byte[] extra = new byte[1];
        Assert.Equal(0, await stream.ReadAsync(extra, token));
        return request;
    }

    private static InstanceConnectionOptions Options(int port) => new()
    {
        TypeId = PostgreSqlIds.Type,
        ProviderId = PostgreSqlIds.Direct,
        Parameters = new Dictionary<string, string>
        {
            ["host"] = "127.0.0.1",
            ["port"] = port.ToString(CultureInfo.InvariantCulture),
            ["user"] = "test",
            ["password"] = "private-password",
            ["database"] = "postgres",
            ["tls"] = "verify-full"
        }
    };

    private sealed class NoSsh : ISshTcpStreamFactory
    {
        public Task<Stream> OpenAsync(InstanceConnectionOptions options, string host, int port, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class WaitingSsh : ISshTcpStreamFactory
    {
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<Stream> OpenAsync(InstanceConnectionOptions options, string host, int port, CancellationToken cancellationToken = default)
        {
            Started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException();
        }
    }
}
