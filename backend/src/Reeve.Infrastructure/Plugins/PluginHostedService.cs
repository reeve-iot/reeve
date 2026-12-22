using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Cluster;

namespace Reeve.Infrastructure.Plugins;

internal sealed partial class PluginHostedService(
    IPluginInstanceManager pluginInstanceManager,
    IPluginInstanceRowStore instanceRows,
    PluginStartupState startupState,
    IReplicaPhase replicaPhase,
    ILogger<PluginHostedService> logger) : IHostedService
{
    private readonly CancellationTokenSource _stopping = new();
    private Task _bootCheck = Task.CompletedTask;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _bootCheck = Task.Run(() => CheckInstancesOnceServingAsync(_stopping.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    private async Task CheckInstancesOnceServingAsync(CancellationToken stopping)
    {
        try
        {
            if (replicaPhase.Current != ReplicaPhase.Serving)
                logger.LogInformation("The enabled plugin instances are checked once this replica serves.");

            var seen = replicaPhase.Current;
            while (seen != ReplicaPhase.Serving)
                seen = await replicaPhase.WaitForChangeAsync(seen, stopping).ConfigureAwait(false);

            var enabledInstances = await instanceRows.LoadEnabledAsync(stopping).ConfigureAwait(false);

            LogCheckingEnabledPluginInstances(logger, enabledInstances.Count);

            foreach (var (instanceId, _) in enabledInstances.Where(instance => !pluginInstanceManager.IsSupervised(instance.Id)))
                await RefuseAsync(instanceId, stopping).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            logger.LogInformation("This replica stopped before it had checked its enabled plugin instances.");
            return;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Checking the enabled plugin instances failed; the next change of a plugin instance checks them again.");
        }

        startupState.MarkSettled();
    }

    private async Task RefuseAsync(Guid instanceId, CancellationToken stopping)
    {
        try
        {
            await pluginInstanceManager.StartInstanceAsync(instanceId, stopping).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Plugin instance {InstanceId} cannot run. Continuing.", instanceId);
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _stopping.CancelAsync().ConfigureAwait(false);
        await _bootCheck.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Checking {Count} enabled plugin instances.")]
    private static partial void LogCheckingEnabledPluginInstances(ILogger logger, int count);
}
