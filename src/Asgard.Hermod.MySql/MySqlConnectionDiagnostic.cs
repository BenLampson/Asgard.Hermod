using System.Security.Authentication;
using Asgard.Hermod.Ssh;

namespace Asgard.Hermod.MySql;

/// <summary>区分 MySQL 建连与查询阶段的失败，不公开服务端或 SDK 原文。</summary>
internal static class MySqlConnectionDiagnostic
{
    internal static MySqlFailure Timeout(bool openingSsh, int seconds) => openingSsh
        ? new("DataConnectSshTimeout", "MYSQL_SSH_TIMEOUT", seconds)
        : new("DataConnectTimeoutDetail", "MYSQL_TIMEOUT", seconds);

    internal static MySqlFailure Create(Exception error, bool openingSsh, int seconds)
    {
        if (error is MySqlFailure safe) return safe;
        if (openingSsh)
        {
            if (error is SshException ssh) return new(ssh.ResourceKey, ssh.Code, ssh.ResourceArguments);
            if (Find<TimeoutException>(error) is not null) return Timeout(true, seconds);
            return new("MySqlSshFailed", "MYSQL_SSH");
        }
        if (Find<AuthenticationException>(error) is not null) return new("DataConnectTlsHandshake", "MYSQL_TLS");
        if (ConnectionNetworkDiagnostic.FromException(error) is { } network)
            return new(network.ResourceKey, "MYSQL_" + network.Code, seconds);
        if (Find<MySqlException>(error) is { } mysql)
        {
            if (mysql.Number == 1040) return new("MySqlConnectTooMany", "MYSQL_CONNECTION_LIMIT", mysql.Number);
            if (mysql.Number == 1045) return new("MySqlConnectAuthentication", "MYSQL_AUTH", mysql.Number);
            if (mysql.Number == 1049) return new("MySqlConnectDatabaseMissing", "MYSQL_DATABASE", mysql.Number);
            if (mysql.Number is 1044 or 1142 or 1143 or 1227) return new("MySqlConnectPermission", "MYSQL_PERMISSION", mysql.Number);
        }
        return new("DataConnectUnexpected", "MYSQL_CONNECTION");
    }

    private static T? Find<T>(Exception error) where T : Exception
    {
        for (Exception? current = error; current is not null; current = current.InnerException)
            if (current is T match) return match;
        return null;
    }
}
