using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using Asgard.Hermod.Abstractions.Localization;
using Asgard.Hermod.Abstractions.Models;
using Asgard.Hermod.Redis;
using Asgard.Hermod.Ssh;
using StackExchange.Redis;
using Xunit;
using SafeRedisException = Asgard.Hermod.Redis.RedisException;

namespace Asgard.Hermod.Redis.Tests;

/// <summary>Redis 建连分类使用稳定错误类型，而不显示 SDK、协议响应或凭据。</summary>
public sealed class RedisConnectionDiagnosticTests
{
    [Fact]
    public async Task ServerAuthenticationRejection_IsReportedThroughTheRealProvider()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        Task server = RejectConnectionsAsync(listener, deadline.Token);
        try
        {
            var options = new InstanceConnectionOptions
            {
                TypeId = RedisIds.Type,
                ProviderId = RedisIds.Standalone,
                Parameters = new Dictionary<string, string>
                {
                    ["host"] = "127.0.0.1",
                    ["port"] = ((IPEndPoint)listener.LocalEndpoint).Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["auth"] = "password",
                    ["password"] = "private-password",
                    ["timeout"] = "2"
                }
            };
            var provider = new RedisInstanceProvider(RedisIds.Standalone, new RedisSessionFactory(new NoSsh()));
            var result = await provider.TestConnectionAsync(options, deadline.Token);
            Assert.False(result.IsSuccessful);
            Assert.Contains(result.ErrorCode, new[] { "REDIS_AUTH", "REDIS_AUTH_OR_TLS" });
            Assert.DoesNotContain("private", result.Message);
        }
        finally
        {
            deadline.Cancel();
            await server;
        }
    }

    [Theory]
    [InlineData(SocketError.HostNotFound, "REDIS_DNS")]
    [InlineData(SocketError.ConnectionRefused, "REDIS_REFUSED")]
    [InlineData(SocketError.NetworkUnreachable, "REDIS_UNREACHABLE")]
    [InlineData(SocketError.TimedOut, "REDIS_TIMEOUT")]
    [InlineData(SocketError.ConnectionReset, "REDIS_CONNECTION_CLOSED")]
    public void NetworkFailures_AreClassifiedFromTheExceptionChain(SocketError socket, string code)
    {
        var error = new RedisConnectionException(ConnectionFailureType.SocketFailure, CommandFlags.None, "private-sdk-message", new SocketException((int)socket), CommandStatus.Unknown);
        var failure = RedisConnectionDiagnostic.Create(error, 10);
        Assert.Equal(code, failure.Code);
        Assert.DoesNotContain("private", Text.Error(failure));
    }

    [Theory]
    [InlineData(ConnectionFailureType.AuthenticationFailure, "REDIS_AUTH_OR_TLS", "RedisConnectAuthentication")]
    [InlineData(ConnectionFailureType.ProtocolFailure, "REDIS_PROTOCOL", "RedisConnectProtocol")]
    [InlineData(ConnectionFailureType.Loading, "REDIS_LOADING", "RedisConnectLoading")]
    [InlineData(ConnectionFailureType.SocketClosed, "REDIS_CONNECTION_CLOSED", "DataConnectClosed")]
    [InlineData(ConnectionFailureType.UnableToConnect, "REDIS_CONNECTION", "DataConnectUnexpected")]
    public void DriverFailureTypes_DescribeOnlyWhatIsKnown(ConnectionFailureType type, string code, string resourceKey)
    {
        var failure = RedisConnectionDiagnostic.Create(new RedisConnectionException(type, CommandFlags.None, "private-password", null, CommandStatus.Unknown), 10);
        Assert.Equal(code, failure.Code);
        Assert.Equal(resourceKey, failure.ResourceKey);
        Assert.DoesNotContain("private-password", Text.Error(failure));
    }

    [Fact]
    public void ServerAuthenticationAndTlsFailure_DoNotLeakRawResponses()
    {
        var server = new RedisServerException(default, CommandFlags.None, "WRONGPASS private-password");
        var auth = RedisConnectionDiagnostic.Create(server, 10);
        var tls = RedisConnectionDiagnostic.Create(new RedisConnectionException(ConnectionFailureType.AuthenticationFailure, CommandFlags.None, "private", new AuthenticationException("private"), CommandStatus.Unknown), 10);
        Assert.Equal("REDIS_AUTH", auth.Code);
        Assert.Equal("REDIS_TLS", tls.Code);
        Assert.DoesNotContain("private", Text.Error(auth));
        Assert.DoesNotContain("private", Text.Error(tls));
        Assert.Equal("REDIS_TOPOLOGY", RedisConnectionDiagnostic.Create(new SafeRedisException("RedisTopologyFailed", "REDIS_TOPOLOGY"), 10).Code);
    }

    private static async Task RejectConnectionsAsync(TcpListener listener, CancellationToken token)
    {
        var clients = new List<Task>();
        try
        {
            while (true)
            {
                var client = await listener.AcceptTcpClientAsync(token);
                clients.Add(RejectAsync(client, token));
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally { await Task.WhenAll(clients); }
    }

    private static async Task RejectAsync(TcpClient client, CancellationToken token)
    {
        using (client)
        {
            try
            {
                var stream = client.GetStream();
                using var reader = new StreamReader(stream, leaveOpen: true);
                while (await reader.ReadLineAsync(token) is { } header)
                {
                    if (!header.StartsWith('*') || !int.TryParse(header.AsSpan(1), out int count)) break;
                    string command = "";
                    for (int index = 0; index < count; index++)
                    {
                        string? length = await reader.ReadLineAsync(token);
                        if (length is null || !length.StartsWith('$') || !int.TryParse(length.AsSpan(1), out int size)) return;
                        char[] argument = new char[size + 2];
                        if (await reader.ReadBlockAsync(argument, token) != argument.Length) return;
                        if (index == 0) command = new string(argument, 0, size);
                    }
                    byte[] response = command.Equals("AUTH", StringComparison.OrdinalIgnoreCase) || command.Equals("HELLO", StringComparison.OrdinalIgnoreCase)
                        ? "-WRONGPASS private-server-detail\r\n"u8.ToArray()
                        : "-NOAUTH private-server-detail\r\n"u8.ToArray();
                    await stream.WriteAsync(response, token);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (IOException) { }
        }
    }

    private sealed class NoSsh : ISshTcpStreamFactory
    {
        public Task<Stream> OpenAsync(InstanceConnectionOptions options, string host, int port, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
