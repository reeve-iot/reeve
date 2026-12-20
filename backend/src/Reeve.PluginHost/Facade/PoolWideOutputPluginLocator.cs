using Reeve.PluginAbstractions;
using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Facade;

internal sealed class PoolWideOutputPluginLocator(
    IOutputPluginLocator local,
    string pluginTypeId,
    IPoolObservations observations,
    IInstanceCalls calls) : IOutputPluginLocator
{
    public const string ListTarget = "outputs.list";

    public IReadOnlyCollection<(Guid InstanceId, IOutputPlugin Plugin)> GetOutputPlugins() =>
        Task.Run(() => ListAsync(CancellationToken.None)).GetAwaiter().GetResult();

    private async Task<IReadOnlyCollection<(Guid InstanceId, IOutputPlugin Plugin)>> ListAsync(CancellationToken cancellationToken)
    {
        var found = local.GetOutputPlugins().ToList();
        var observed = await ObserveAsync(cancellationToken).ConfigureAwait(false);
        var own = found.Select(entry => entry.InstanceId).ToHashSet();
        found.AddRange(observed.Instances
            .Where(instance => instance.State is InstanceState.Running running && Offers(running) && !own.Contains(instance.InstanceId))
            .Select(instance => (instance.InstanceId, RemoteOf(instance.InstanceId, (InstanceState.Running)instance.State))));
        return found;
    }

    private async Task<PoolObserved> ObserveAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await observations.ObserveAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (PoolCallException exception)
        {
            throw HostCalls.ToPluginException(exception, ListTarget);
        }
    }

    private bool Offers(InstanceState.Running running) =>
        string.Equals(running.LoadedBuild.PluginTypeId, pluginTypeId, StringComparison.OrdinalIgnoreCase)
        && running.Contracts.Contains(InstanceContracts.Output);

    private IOutputPlugin RemoteOf(Guid instanceId, InstanceState.Running running)
    {
        var health = PoolInstanceHealth.ReportOf(running.Health);
        return running.Contracts.Contains(InstanceContracts.NotificationSink)
            ? new RemoteNotificationSink(instanceId, calls, health)
            : new RemoteOutputPlugin(instanceId, calls, health);
    }
}
