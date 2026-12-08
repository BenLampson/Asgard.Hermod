using System.Net.Sockets;

namespace Asgard.Hermod.Abstractions.Models;

/// <summary>仅依据异常类型和套接字错误码识别网络故障，不读取异常原文。</summary>
public sealed record ConnectionNetworkDiagnostic(string ResourceKey, string Code)
{
    /// <summary>识别异常链中的网络证据；无法确认时返回空值。</summary>
    public static ConnectionNetworkDiagnostic? FromException(Exception error)
    {
        for (Exception? current = error; current is not null; current = current.InnerException)
        {
            if (current is SocketException socket)
                return socket.SocketErrorCode switch
                {
                    SocketError.HostNotFound or SocketError.TryAgain or SocketError.NoData or SocketError.NoRecovery => new("DataConnectDnsFailed", "DNS"),
                    SocketError.ConnectionRefused => new("DataConnectRefused", "REFUSED"),
                    SocketError.NetworkUnreachable or SocketError.HostUnreachable or SocketError.NetworkDown => new("DataConnectUnreachable", "UNREACHABLE"),
                    SocketError.TimedOut => new("DataConnectTimeoutDetail", "TIMEOUT"),
                    SocketError.ConnectionReset or SocketError.ConnectionAborted or SocketError.Shutdown => new("DataConnectClosed", "CONNECTION_CLOSED"),
                    _ => new("DataConnectNetworkFailed", "NETWORK")
                };
            if (current is TimeoutException) return new("DataConnectTimeoutDetail", "TIMEOUT");
            if (current is EndOfStreamException) return new("DataConnectClosed", "CONNECTION_CLOSED");
        }
        return null;
    }
}
