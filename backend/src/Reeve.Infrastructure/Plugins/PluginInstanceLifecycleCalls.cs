using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins;

internal sealed class PluginInstanceLifecycleCalls(PluginAbandonedCalls abandonedCalls, TimeProvider timeProvider, ILogger logger)
{
    internal DateTimeOffset Deadline() => timeProvider.GetUtcNow() + PluginInstanceManager.LifecycleCallBudget;

    internal Task CallAsync(
        Guid instanceId, string member, DateTimeOffset deadline, Func<CancellationToken, Task> call, CancellationToken cancellationToken)
    {
        using (PluginOAuthRefreshContexts.EnterOwnerScope(instanceId))
            return PluginLifecycleCall.RunAsync(call, member, deadline - timeProvider.GetUtcNow(), timeProvider,
                logger, $"plugin instance {instanceId}", abandoned => abandonedCalls.Track(instanceId, abandoned), cancellationToken);
    }

    internal void DisposeOnceCallEnds(Task abandoned, IReevePlugin plugin, Guid instanceId, bool stopAfterLateStart)
    {
        using (PluginOAuthRefreshContexts.EnterOwnerScope(instanceId))
            abandonedCalls.Track(instanceId, PluginLifecycleCall.DisposeOnceEnded(abandoned, plugin,
                stopAfterLateStart ? plugin.StopAsync : null, timeProvider, logger, $"plugin instance {instanceId}"));
    }

    internal async Task DisposePluginQuietlyAsync(IReevePlugin? plugin, Guid instanceId, DateTimeOffset deadline)
    {
        if (plugin is null)
            return;
        try
        {
            await CallAsync(instanceId, nameof(IReevePlugin.DisposeAsync), deadline, _ => plugin.DisposeAsync().AsTask(),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Disposing plugin instance {InstanceId} threw.", instanceId);
        }
    }

    internal async Task StopAndDisposeUnpublishedAsync(Guid instanceId, IReevePlugin plugin, CancellationToken cancellationToken)
    {
        var deadline = Deadline();
        try
        {
            await CallAsync(instanceId, nameof(IReevePlugin.StopAsync), deadline, plugin.StopAsync, cancellationToken).ConfigureAwait(false);
        }
        catch (PluginLifecycleOverrunException overrun)
        {
            logger.LogWarning(overrun, "Stopping an unpublished plugin instance {InstanceId} failed.", instanceId);
            DisposeOnceCallEnds(overrun.Abandoned, plugin, instanceId, stopAfterLateStart: false);
            return;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Stopping an unpublished plugin instance {InstanceId} failed.", instanceId);
        }
        await DisposePluginQuietlyAsync(plugin, instanceId, deadline).ConfigureAwait(false);
    }

    internal async Task DisposeQuietlyAsync(IAsyncDisposable? disposable, Guid instanceId)
    {
        if (disposable is null)
            return;

        try
        {
            await disposable.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Disposing {Type} of plugin instance {InstanceId} after a failed start threw.",
                disposable.GetType().Name, instanceId);
        }
    }
}
