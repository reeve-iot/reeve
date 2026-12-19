using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions.Cluster;

namespace Reeve.PluginHost.Facade;

internal sealed partial class ActivationLease(PoolConnectionOwnership owner, string resourceId, ILogger logger) : IPluginConnectionLease
{
    private readonly CancellationTokenSource lost = new();
    private int ended;

    public string ResourceId { get; } = resourceId;

    public CancellationToken Lost => lost.Token;

    public Task<bool> IsStillOwnedAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(Volatile.Read(ref ended) == 0);

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref ended, 1) == 1)
        {
            return ValueTask.CompletedTask;
        }

        owner.Forget(this);
        try
        {
            lost.Cancel();
        }
        catch (Exception exception)
        {
            LogLostCallbackFailed(logger, exception, ResourceId);
        }

        return ValueTask.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "A callback registered on the loss of the connection lease for {ResourceId} threw.")]
    private static partial void LogLostCallbackFailed(ILogger logger, Exception exception, string resourceId);
}
