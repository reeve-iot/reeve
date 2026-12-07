using System.Net.WebSockets;

namespace Reeve.PluginHost.Protocol;

internal static class PoolConnectionLoss
{
    public static bool IsLost(Exception exception) => exception is IOException or ObjectDisposedException or WebSocketException;

    public static bool IsLostOrAborted(Exception exception, CancellationToken own) =>
        IsLost(exception) || (exception is OperationCanceledException && !own.IsCancellationRequested);
}
