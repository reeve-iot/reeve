using Reeve.PluginAbstractions;
using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Facade;

internal sealed class PoolWideOutputPluginLocator(
    IOutputPluginLocator local,
    string pluginTypeId,
    IPoolOutputs outputs,
    IInstanceCalls calls) : IOutputPluginLocator
{
    public const string ListTarget = "outputs.list";

    public IReadOnlyCollection<(Guid InstanceId, IOutputPlugin Plugin)> GetOutputPlugins() =>
        Task.Run(() => ListAsync(CancellationToken.None)).GetAwaiter().GetResult();

    private async Task<IReadOnlyCollection<(Guid InstanceId, IOutputPlugin Plugin)>> ListAsync(CancellationToken cancellationToken)
    {
        var found = local.GetOutputPlugins().ToList();
        var pooled = await PooledAsync(cancellationToken).ConfigureAwait(false);
        var own = found.Select(entry => entry.InstanceId).ToHashSet();
        found.AddRange(pooled.Where(output => !own.Contains(output.InstanceId)).Select(output => (output.InstanceId, RemoteOf(output))));
        return found;
    }

    private async Task<IReadOnlyList<PoolOutput>> PooledAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await outputs.ListAsync(pluginTypeId, cancellationToken).ConfigureAwait(false);
        }
        catch (PoolCallException exception)
        {
            throw HostCalls.ToPluginException(exception, ListTarget);
        }
    }

    private IOutputPlugin RemoteOf(PoolOutput output) =>
        output.IsSink
            ? new RemoteNotificationSink(output.InstanceId, calls, output.Health)
            : new RemoteOutputPlugin(output.InstanceId, calls, output.Health);
}
