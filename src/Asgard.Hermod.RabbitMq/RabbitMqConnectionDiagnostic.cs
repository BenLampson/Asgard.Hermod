using System.Net;
using System.Security.Authentication;
using Asgard.Hermod.Ssh;

namespace Asgard.Hermod.RabbitMq;

/// <summary>仅在 Management API 建连阶段使用结构化错误证据，不暴露 HTTP 响应或凭据。</summary>
internal static class RabbitMqConnectionDiagnostic
{
    internal static RabbitMqFailure Http(HttpStatusCode status, bool connectionLost) => status switch
    {
        HttpStatusCode.Unauthorized => new("RabbitMqAuthenticationFailed", connectionLost: connectionLost, code: "RABBITMQ_AUTH"),
        HttpStatusCode.Forbidden => new("RabbitMqPermissionDenied", code: "RABBITMQ_PERMISSION"),
        HttpStatusCode.NotFound => new("RabbitMqConnectNotFound", code: "RABBITMQ_ENDPOINT"),
        _ => new("RabbitMqConnectHttp", false, connectionLost, "RABBITMQ_HTTP", (int)status)
    };

    internal static RabbitMqFailure Create(Exception error, int seconds)
    {
        for (Exception? current = error; current is not null; current = current.InnerException)
        {
            if (current is SshException ssh) return new(ssh.ResourceKey, false, true, ssh.Code, ssh.ResourceArguments);
            if (current is AuthenticationException) return new("DataConnectTlsHandshake", connectionLost: true, code: "RABBITMQ_TLS");
            if (current is HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError })
                return new("DataConnectTlsHandshake", connectionLost: true, code: "RABBITMQ_TLS");
        }
        if (error is OperationCanceledException) return new("DataConnectTimeoutDetail", false, true, "RABBITMQ_TIMEOUT", seconds);
        if (ConnectionNetworkDiagnostic.FromException(error) is { } network)
            return new(network.ResourceKey, false, true, "RABBITMQ_" + network.Code, seconds);
        if (error is HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError })
            return new("DataConnectDnsFailed", connectionLost: true, code: "RABBITMQ_DNS");
        return new("DataConnectUnexpected", connectionLost: true, code: "RABBITMQ_CONNECTION");
    }
}
