using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Asgard.Hermod.Abstractions.Localization;
using Asgard.Hermod.Abstractions.Models;
using Asgard.Hermod.MySql;
using Asgard.Hermod.Ssh;
using Xunit;

namespace Asgard.Hermod.MySql.Tests;

/// <summary>连接阶段的错误与查询取消分开，诊断不暴露服务端原文。</summary>
public sealed class MySqlConnectionDiagnosticTests
{
    [Theory]
    [InlineData("en")]
    [InlineData("zh-Hans")]
    public async Task ServerAuthenticationRejection_IsReportedThroughTheRealProvider(string language)
    {
        var previous = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            Task response = RejectAsync(listener, deadline.Token);
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var options = new InstanceConnectionOptions
            {
                TypeId = MySqlIds.Type,
                ProviderId = MySqlIds.Direct,
                Parameters = new Dictionary<string, string>
                {
                    ["host"] = "127.0.0.1",
                    ["port"] = port.ToString(CultureInfo.InvariantCulture),
                    ["user"] = "test",
                    ["password"] = "private-password"
                }
            };
            var result = await new MySqlInstanceProvider(MySqlIds.Direct, new MySqlSessionFactory(new NoSsh())).TestConnectionAsync(options, deadline.Token);
            await response;
            Assert.False(result.IsSuccessful);
            Assert.Equal("MYSQL_AUTH", result.ErrorCode);
            Assert.Equal(Text.Format("MySqlConnectAuthentication", 1045), result.Message);
            Assert.DoesNotContain("private", result.Message);
        }
        finally { CultureInfo.CurrentUICulture = previous; }
    }

    [Theory]
    [InlineData(SocketError.HostNotFound, "MYSQL_DNS")]
    [InlineData(SocketError.ConnectionRefused, "MYSQL_REFUSED")]
    [InlineData(SocketError.NetworkUnreachable, "MYSQL_UNREACHABLE")]
    [InlineData(SocketError.TimedOut, "MYSQL_TIMEOUT")]
    [InlineData(SocketError.ConnectionReset, "MYSQL_CONNECTION_CLOSED")]
    public void NetworkFailures_KeepTheCauseAndNeverExposeTheException(SocketError socket, string code)
    {
        var failure = MySqlConnectionDiagnostic.Create(new IOException("private host", new SocketException((int)socket)), false, 15);
        Assert.Equal(code, failure.Code);
        Assert.DoesNotContain("private", Text.Error(failure));
    }

    [Fact]
    public void UnknownConnectionFailure_IsNotMisreportedAsQueryCancellation()
    {
        var failure = MySqlConnectionDiagnostic.Create(new IOException("private password"), false, 15);
        Assert.Equal("MYSQL_CONNECTION", failure.Code);
        Assert.DoesNotContain("private", Text.Error(failure));
        Assert.Equal("MYSQL_SSH_TIMEOUT", MySqlConnectionDiagnostic.Timeout(true, 15).Code);
    }

    private static async Task RejectAsync(TcpListener listener, CancellationToken token)
    {
        using var client = await listener.AcceptTcpClientAsync(token);
        byte[] message = Encoding.UTF8.GetBytes("private-server-message");
        byte[] packet = new byte[13 + message.Length];
        int length = packet.Length - 4;
        packet[0] = (byte)length; packet[1] = (byte)(length >> 8); packet[2] = (byte)(length >> 16);
        packet[4] = 0xff; packet[5] = 0x15; packet[6] = 0x04; packet[7] = (byte)'#';
        Encoding.ASCII.GetBytes("28000").CopyTo(packet, 8); message.CopyTo(packet, 13);
        await client.GetStream().WriteAsync(packet, token);
    }

    private sealed class NoSsh : ISshTcpStreamFactory
    {
        public Task<Stream> OpenAsync(InstanceConnectionOptions options, string host, int port, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
