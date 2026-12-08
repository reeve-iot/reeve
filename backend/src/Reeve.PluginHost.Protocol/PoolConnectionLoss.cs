using System.Net.WebSockets;

namespace Reeve.PluginHost.Protocol;

internal static class PoolConnectionLoss
{
    public static bool IsLost(Exception exception) =>
        exception is IOException or ObjectDisposedException or WebSocketException { WebSocketErrorCode: not WebSocketError.Faulted };

    public static bool IsLostWriting(Exception exception, Stream output) =>
        IsLost(exception) || (exception is NotSupportedException && !output.CanWrite);

    public static bool IsLostReading(Exception exception, Stream input) =>
        IsLost(exception) || (exception is NotSupportedException && !input.CanRead);

    public static bool IsLostOrCancelledWriting(Exception exception, Stream output) =>
        exception is OperationCanceledException || IsLostWriting(exception, output);

    public static bool IsLostInHandshake(Exception exception, CancellationToken own) =>
        exception is IOException or ObjectDisposedException or WebSocketException
        || (exception is OperationCanceledException && !own.IsCancellationRequested);

    public static bool IsLostReadingOrAborted(Exception exception, Stream input, CancellationToken own) =>
        IsLostReading(exception, input) || (exception is OperationCanceledException && !own.IsCancellationRequested);
}
