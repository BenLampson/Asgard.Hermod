using System.Security.Authentication;
using Asgard.Hermod.Ssh;

namespace Asgard.Hermod.Redis;

/// <summary>结合 SDK 的稳定失败类型和网络异常生成不含连接串的安全诊断。</summary>
internal static class RedisConnectionDiagnostic
{
    internal static RedisException Create(Exception error, int seconds)
    {
        if (error is RedisException safe) return safe;
        if (Find<SshException>(error) is { } ssh) return new(ssh.ResourceKey, ssh.Code, ssh.ResourceArguments);
        if (Find<AuthenticationException>(error) is not null) return new("DataConnectTlsHandshake", "REDIS_TLS");
        if (Find<RedisServerException>(error) is { } server)
        {
            var failure = RedisException.Safe(server);
            // SDK 可能给服务端响应添加前缀；无法识别时继续检查外层的结构化失败类型。
            if (failure.Code != "REDIS_COMMAND") return failure;
        }
        if (Find<RedisTimeoutException>(error) is not null) return new("RedisConnectTimeout", "REDIS_TIMEOUT");
        if (ConnectionNetworkDiagnostic.FromException(error) is { } network)
            return new(network.ResourceKey, "REDIS_" + network.Code, seconds);
        if (Find<RedisConnectionException>(error) is { } connection)
            return connection.FailureType switch
            {
                ConnectionFailureType.AuthenticationFailure => new("RedisConnectAuthentication", "REDIS_AUTH_OR_TLS"),
                ConnectionFailureType.ProtocolFailure => new("RedisConnectProtocol", "REDIS_PROTOCOL"),
                ConnectionFailureType.Loading => new("RedisConnectLoading", "REDIS_LOADING"),
                ConnectionFailureType.SocketClosed => new("DataConnectClosed", "REDIS_CONNECTION_CLOSED"),
                ConnectionFailureType.SocketFailure => new("DataConnectNetworkFailed", "REDIS_NETWORK"),
                _ => new("DataConnectUnexpected", "REDIS_CONNECTION")
            };
        return new("DataConnectUnexpected", "REDIS_CONNECTION");
    }

    private static T? Find<T>(Exception error) where T : Exception
    {
        for (Exception? current = error; current is not null; current = current.InnerException)
            if (current is T match) return match;
        return null;
    }
}
