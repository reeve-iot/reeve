using Reeve.PluginAbstractions;
using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Facade;

internal sealed class PoolWideOutputPluginLocator(
    IOutputPluginLocator local,
    string pluginTypeId,
    IPoolObservations observations,
    IInstanceCalls calls) : IOutputPluginLocator
{
    public IReadOnlyCollection<(Guid InstanceId, IOutputPlugin Plugin)> GetOutputPlugins() =>
        Task.Run(() => ListAsync(CancellationToken.None)).GetAwaiter().GetResult();

    private async Task<IReadOnlyCollection<(Guid InstanceId, IOutputPlugin Plugin)>> ListAsync(CancellationToken cancellationToken)
    {
        var found = local.GetOutputPlugins().ToList();
        var observed = await observations.ObserveAsync(cancellationToken).ConfigureAwait(false);
        var elsewhere = observed.Instances
            .Where(instance => instance.State is InstanceState.Running running && Offers(running) && !found.Exists(entry => entry.InstanceId == instance.InstanceId))
            .ToList();
        var reached = await Task.WhenAll(elsewhere.Select(instance => ReachAsync(instance.InstanceId, (InstanceState.Running)instance.State, cancellationToken))).ConfigureAwait(false);
        found.AddRange(reached.OfType<(Guid InstanceId, IOutputPlugin Plugin)>());
        return found;
    }

    private bool Offers(InstanceState.Running running) =>
        string.Equals(running.LoadedBuild.PluginTypeId, pluginTypeId, StringComparison.OrdinalIgnoreCase)
        && running.Contracts.Contains(InstanceContracts.Output);

    private async Task<(Guid InstanceId, IOutputPlugin Plugin)?> ReachAsync(Guid instanceId, InstanceState.Running running, CancellationToken cancellationToken)
    {
        try
        {
            var health = await calls.CallAsync(
                instanceId,
                LifecycleTargets.Health,
                new InstanceRef(instanceId),
                PoolPluginJson.Default.InstanceRef,
                PoolPluginJson.Default.PluginHealthReport,
                PoolDeadlines.Health,
                cancellationToken).ConfigureAwait(false);
            return (instanceId, running.Contracts.Contains(InstanceContracts.NotificationSink)
                ? new RemoteNotificationSink(instanceId, calls, health)
                : new RemoteOutputPlugin(instanceId, calls, health));
        }
        catch (PoolCallException)
        {
            return null;
        }
    }
}
