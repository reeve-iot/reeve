using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Supervision;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginPackaging.Declarations;

namespace Reeve.PluginHost.Lifecycle;

internal sealed class HostInstanceSpecs(IPoolCaller host, BindingHomes homes) : IInstanceSpecs
{
    public async Task<InstanceSpecResult> PullAsync(Guid instanceId, InstanceBuild build, long generation, PluginTypeDescriptor? described, CancellationToken cancellationToken)
    {
        try
        {
            var response = await host.CallAsync(
                HostInstanceTargets.Spec,
                new InstanceSpecRequest(instanceId, build.PluginTypeId, generation, build.AssemblySha256, described),
                PoolPluginJson.Default.InstanceSpecRequest,
                PoolPluginJson.Default.InstanceSpecResponse,
                new PoolCallOptions(PoolDeadlines.Call, Class: PoolCallClass.Urgent),
                cancellationToken).ConfigureAwait(false);
            homes.Remember(response.Create.BindingId, response.HomeReplicaId);
            return new InstanceSpecResult.Spec(response.Create);
        }
        catch (PoolCallException exception) when (exception.Code == PoolCallCodes.RequestTooLarge)
        {
            return new InstanceSpecResult.Refused(new Fault(
                InstanceFaults.NotStartable,
                $"The description of the plugin type '{build.PluginTypeId}' does not fit into one call of {PoolPayloadLimits.MaxEnvelopeBytes} bytes, so the instance cannot start in a pool.",
                new Dictionary<string, string>()));
        }
        catch (PoolCallException exception) when (InstanceFaults.IsRefusal(exception.Code))
        {
            return new InstanceSpecResult.Refused(new Fault(exception.Code, exception.Message, exception.Data));
        }
    }

    public async Task ReleaseAsync(Guid instanceId, Guid bindingId, CancellationToken cancellationToken)
    {
        try
        {
            await host.CallAsync(
                HostInstanceTargets.Release,
                new InstanceReleaseRequest(instanceId, bindingId),
                PoolPluginJson.Default.InstanceReleaseRequest,
                PoolProtocolJson.Default.PoolEmpty,
                new PoolCallOptions(PoolDeadlines.Call, Class: PoolCallClass.Urgent, Route: new PoolRoute.Binding(bindingId)),
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            homes.Forget(bindingId);
        }
    }
}
