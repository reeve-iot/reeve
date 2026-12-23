using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Plugins;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Workflows.Grains;

internal sealed partial class InterruptedRunHold(
    IBackendReplicas replicas, IServiceScopeFactory scopes, TimeProvider runClock, TimeProvider replicaClock,
    ILogger<InterruptedRunHold> logger)
{
    private static readonly TimeSpan AskAgain = TimeSpan.FromSeconds(1);

    [SingleNodeState("Whether this replica's plugins came up; every replica asks for itself.")]
    private volatile bool released;

    private int failureSaid;

    public ValueTask WaitAsync(DateTimeOffset runStartedAt, CancellationToken cancellationToken) =>
        released || runClock.GetUtcNow() - runStartedAt <= ReplicaAge
            ? ValueTask.CompletedTask
            : new ValueTask(HoldAsync(cancellationToken));

    private TimeSpan ReplicaAge => replicaClock.GetUtcNow() - replicas.Self.StartedAt;

    private async Task HoldAsync(CancellationToken cancellationToken)
    {
        while (!released && ReplicaAge < PluginStartWait.Longest && !await ArePluginsReadyAsync(cancellationToken))
        {
            await Task.Delay(AskAgain, replicaClock, cancellationToken);
        }

        released = true;
    }

    private async Task<bool> ArePluginsReadyAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<IEnabledPlugins>()
                .AreReadyAsync(PluginStartWait.IncludesAdapters(replicas, replicaClock.GetUtcNow()), cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            if (Interlocked.Exchange(ref failureSaid, 1) == 0)
            {
                LogNotAsked(logger, exception);
            }

            return false;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Whether the plugins are running could not be asked, so the runs a restart interrupted keep waiting; it is asked again every second, at most until two minutes after this replica started.")]
    private static partial void LogNotAsked(ILogger logger, Exception exception);
}
