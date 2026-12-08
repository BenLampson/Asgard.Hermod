using System.Net.Sockets;
using System.Security.Authentication;
using Asgard.Hermod.Ssh;

namespace Asgard.Hermod.PostgreSql;

/// <summary>将建连阶段的协议错误转换为不包含服务端原文或凭据的诊断。</summary>
internal static class PostgreSqlConnectionDiagnostic
{
    // Npgsql 10.0.3 对 SSLRequest 的 N 响应没有结构化错误码；仅识别固定的驱动常量，绝不展示原文。
    private const string TlsNotOffered = "SSL connection requested. No SSL enabled connection from this host is configured.";

    internal static PostgreSqlFailure Timeout(bool openingSsh, int seconds) => openingSsh
        ? new("PostgreSqlConnectSshTimeout", "POSTGRESQL_SSH_TIMEOUT", seconds)
        : new("PostgreSqlConnectTimeoutDetail", "POSTGRESQL_TIMEOUT", seconds);

    internal static PostgreSqlFailure Create(Exception error, bool openingSsh, bool tlsEnabled, int seconds)
    {
        if (error is PostgreSqlFailure safe) return safe;
        if (openingSsh)
        {
            if (error is SshException ssh) return new(ssh.ResourceKey, ssh.Code, ssh.ResourceArguments);
            if (Find<TimeoutException>(error) is not null) return Timeout(true, seconds);
            return new("PostgreSqlSshFailed", "POSTGRESQL_SSH");
        }

        if (Find<PostgresException>(error) is { } server) return ServerError(server.SqlState);
        if (Find<TimeoutException>(error) is not null) return Timeout(false, seconds);
        if (tlsEnabled && Find<NpgsqlException>(error) is { } driver && driver.Message == TlsNotOffered)
            return new("PostgreSqlConnectTlsUnavailable", "POSTGRESQL_TLS_UNAVAILABLE");
        if (tlsEnabled && Find<AuthenticationException>(error) is not null)
            return new("PostgreSqlConnectTlsHandshake", "POSTGRESQL_TLS");
        if (Find<SocketException>(error) is { } socket)
            return socket.SocketErrorCode switch
            {
                SocketError.HostNotFound or SocketError.TryAgain or SocketError.NoData or SocketError.NoRecovery =>
                    new("PostgreSqlConnectDnsFailed", "POSTGRESQL_DNS"),
                SocketError.ConnectionRefused => new("PostgreSqlConnectRefused", "POSTGRESQL_REFUSED"),
                SocketError.NetworkUnreachable or SocketError.HostUnreachable or SocketError.NetworkDown =>
                    new("PostgreSqlConnectUnreachable", "POSTGRESQL_UNREACHABLE"),
                SocketError.TimedOut => Timeout(false, seconds),
                SocketError.ConnectionReset or SocketError.ConnectionAborted or SocketError.Shutdown =>
                    new("PostgreSqlConnectClosed", "POSTGRESQL_CONNECTION_CLOSED"),
                _ => new("PostgreSqlConnectNetworkFailed", "POSTGRESQL_NETWORK")
            };
        if (Find<EndOfStreamException>(error) is not null)
            return new("PostgreSqlConnectClosed", "POSTGRESQL_CONNECTION_CLOSED");
        return new("PostgreSqlConnectUnexpected", "POSTGRESQL_CONNECTION");
    }

    private static PostgreSqlFailure ServerError(string state)
    {
        // SQLSTATE 是五位大写协议码；拒绝把任意服务器字段当作安全诊断输出。
        if (state.Length != 5 || state.Any(character => !char.IsAsciiDigit(character) && character is not (>= 'A' and <= 'Z')))
            return new("PostgreSqlConnectUnexpected", "POSTGRESQL_CONNECTION");
        return state switch
        {
            "28P01" => new("PostgreSqlConnectBadPassword", "POSTGRESQL_AUTH", state),
            var code when code.StartsWith("28", StringComparison.Ordinal) => new("PostgreSqlConnectAuthRejected", "POSTGRESQL_AUTH", state),
            "3D000" => new("PostgreSqlConnectDatabaseMissing", "POSTGRESQL_DATABASE", state),
            "42501" => new("PostgreSqlConnectPermissionDenied", "POSTGRESQL_PERMISSION", state),
            "53300" => new("PostgreSqlConnectTooMany", "POSTGRESQL_CONNECTION_LIMIT", state),
            "57P03" => new("PostgreSqlConnectServerUnavailable", "POSTGRESQL_SERVER_UNAVAILABLE", state),
            _ => new("PostgreSqlConnectServerRejected", "POSTGRESQL_SERVER_REJECTED", state)
        };
    }

    private static T? Find<T>(Exception error) where T : Exception
    {
        for (Exception? current = error; current is not null; current = current.InnerException)
            if (current is T match) return match;
        return null;
    }
}
