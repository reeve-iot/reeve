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
        _ = Task.Run(CancelLostAsync);
        return ValueTask.CompletedTask;
    }

    private async Task CancelLostAsync()
    {
        try
        {
            await lost.CancelAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogLostCallbackFailed(logger, exception, ResourceId);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "A callback registered on the loss of the connection lease for {ResourceId} threw.")]
    private static partial void LogLostCallbackFailed(ILogger logger, Exception exception, string resourceId);
}
