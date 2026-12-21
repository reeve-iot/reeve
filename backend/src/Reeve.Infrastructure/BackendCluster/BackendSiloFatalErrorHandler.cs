using Microsoft.Extensions.Logging;
using Orleans.Runtime;

namespace Reeve.Infrastructure.BackendCluster;

internal sealed partial class BackendSiloFatalErrorHandler(TaskCompletionSource ended, ILogger logger) : IFatalErrorHandler
{
    public bool IsUnexpected(Exception exception) => true;

    public void OnFatalException(object? sender, string? context, Exception? exception)
    {
        LogFatal(logger, context ?? "unknown", exception?.Message ?? "no exception");
        ended.TrySetResult();
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The Orleans silo of the backend cluster stopped on a fatal condition ({Context}): {Reason}. The replica starts a new silo.")]
    private static partial void LogFatal(ILogger logger, string context, string reason);
}
