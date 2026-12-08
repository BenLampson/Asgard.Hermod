using System.Globalization;
using System.Net.Sockets;
using System.Security.Authentication;

namespace Asgard.Hermod.RabbitMq.Tests;

/// <summary>管理 API 建连诊断只报告受控原因和协议状态，不泄露响应或凭据。</summary>
public sealed class ConnectionDiagnosticTests
{
    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "RABBITMQ_AUTH")]
    [InlineData(HttpStatusCode.Forbidden, "RABBITMQ_PERMISSION")]
    [InlineData(HttpStatusCode.NotFound, "RABBITMQ_ENDPOINT")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "RABBITMQ_HTTP")]
    public async Task InitialHttpFailures_ExposeStableCodesButNotResponse(HttpStatusCode status, string code)
    {
        using var handler = new RecordingHandler((_, _) => Task.FromResult(RecordingHandler.Json("private-server-response", status)));
        var result = await new RabbitMqInstanceProvider(RabbitMqIds.Direct, new InitializingFactory(handler))
            .TestConnectionAsync(RecordingHandler.Connection(), TestContext.Current.CancellationToken);
        Assert.False(result.IsSuccessful);
        Assert.Equal(code, result.ErrorCode);
        Assert.DoesNotContain("private", result.Message);
        Assert.DoesNotContain("test-password", result.Message);
        if (status == HttpStatusCode.ServiceUnavailable) Assert.Contains("503", result.Message);
    }

    [Theory]
    [InlineData("en", "management plugin")]
    [InlineData("zh-Hans", "管理插件")]
    public async Task MissingManagementEndpoint_HasLocalizedAction(string language, string expected)
    {
        var previous = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
        try
        {
            using var handler = new RecordingHandler((_, _) => Task.FromResult(RecordingHandler.Json("private", HttpStatusCode.NotFound)));
            var result = await new RabbitMqInstanceProvider(RabbitMqIds.Direct, new InitializingFactory(handler))
                .TestConnectionAsync(RecordingHandler.Connection(), TestContext.Current.CancellationToken);
            Assert.Contains(expected, result.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally { CultureInfo.CurrentUICulture = previous; }
    }

    [Theory]
    [InlineData(SocketError.HostNotFound, "RABBITMQ_DNS")]
    [InlineData(SocketError.ConnectionRefused, "RABBITMQ_REFUSED")]
    [InlineData(SocketError.NetworkUnreachable, "RABBITMQ_UNREACHABLE")]
    [InlineData(SocketError.TimedOut, "RABBITMQ_TIMEOUT")]
    public async Task InitialNetworkFailures_UseSocketEvidence(SocketError socket, string code)
    {
        using var handler = new RecordingHandler((_, _) => throw new HttpRequestException("private", new SocketException((int)socket)));
        var result = await new RabbitMqInstanceProvider(RabbitMqIds.Direct, new InitializingFactory(handler))
            .TestConnectionAsync(RecordingHandler.Connection(), TestContext.Current.CancellationToken);
        Assert.Equal(code, result.ErrorCode);
        Assert.DoesNotContain("private", result.Message);
    }

    [Fact]
    public async Task InitialTlsFailure_UsesSafeMessage()
    {
        using var handler = new RecordingHandler((_, _) => throw new HttpRequestException("private", new AuthenticationException("private")));
        var result = await new RabbitMqInstanceProvider(RabbitMqIds.Direct, new InitializingFactory(handler))
            .TestConnectionAsync(RecordingHandler.Connection(), TestContext.Current.CancellationToken);
        Assert.Equal("RABBITMQ_TLS", result.ErrorCode);
        Assert.DoesNotContain("private", result.Message);
    }

    private sealed class InitializingFactory(RecordingHandler handler) : IRabbitMqSessionFactory
    {
        public async Task<IRabbitMqSession> OpenAsync(InstanceConnectionOptions options, CancellationToken cancellationToken = default)
        {
            var session = handler.Session();
            try { await session.InitializeAsync(cancellationToken); return session; }
            catch { await session.DisposeAsync(); throw; }
        }
    }
}
