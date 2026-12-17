using Microsoft.Extensions.Logging;
using Orleans.Runtime;

namespace Reeve.PluginHost.Cluster;

internal sealed partial class PoolSiloFatalErrorHandler(TaskCompletionSource ended, ILogger logger) : IFatalErrorHandler
{
    public bool IsUnexpected(Exception exception) => true;

    public void OnFatalException(object? sender, string? context, Exception? exception)
    {
        LogFatal(logger, context ?? "unknown", exception?.Message ?? "no exception");
        ended.TrySetResult();
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The Orleans silo of the pool stopped on a fatal condition ({Context}): {Reason}. The pool starts a new silo.")]
    private static partial void LogFatal(ILogger logger, string context, string reason);
}
