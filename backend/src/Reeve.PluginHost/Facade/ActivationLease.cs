using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions.Cluster;

namespace Reeve.PluginHost.Facade;

internal sealed partial class ActivationLease : IPluginConnectionLease
{
    private readonly PoolConnectionOwnership owner;
    private readonly ILogger logger;
    private readonly CancellationTokenSource lostSource = new();
    private int ended;

    public ActivationLease(PoolConnectionOwnership owner, string resourceId, ILogger logger)
    {
        this.owner = owner;
        this.logger = logger;
        ResourceId = resourceId;
        Lost = lostSource.Token;
    }

    public string ResourceId { get; }

    public CancellationToken Lost { get; }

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
            lostSource.Cancel();
        }
        catch (Exception exception)
        {
            LogLostCallbackFailed(logger, exception, ResourceId);
        }
        finally
        {
            lostSource.Dispose();
        }

        return ValueTask.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "A callback registered on the loss of the connection lease for {ResourceId} threw.")]
    private static partial void LogLostCallbackFailed(ILogger logger, Exception exception, string resourceId);
}
