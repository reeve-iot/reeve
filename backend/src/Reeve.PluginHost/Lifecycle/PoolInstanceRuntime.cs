using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Reload;
using Reeve.PluginHost.Feeds;
using Reeve.PluginHost.Instances;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginPackaging.Declarations;

namespace Reeve.PluginHost.Lifecycle;

internal sealed class PoolInstanceRuntime(PoolInstanceHost instances) : IInstanceRuntime
{
    public async Task<InstanceCapabilities> CreateAsync(CreateInstanceRequest spec, CancellationToken cancellationToken) =>
        (await instances.CreateAsync(spec, cancellationToken).ConfigureAwait(false)).Capabilities;

    public async Task<PluginTypeDescriptor?> DescribeAsync(InstanceBuild build, CancellationToken cancellationToken) =>
        build is { EntryPath: { } entry, FilesDigest: { } digest }
            ? await instances.DescribeAsync(new DescribeTypeRequest(entry, build.PluginTypeId, digest), cancellationToken).ConfigureAwait(false)
            : null;

    public async Task<PluginHealthReport> StartAsync(Guid instanceId, CancellationToken cancellationToken) =>
        (await instances.StartInstanceAsync(instanceId, cancellationToken).ConfigureAwait(false)).Health;

    public async Task<byte[]?> CaptureDrainAsync(Guid instanceId, CancellationToken cancellationToken)
    {
        if (!instances.IsDrainable(instanceId))
        {
            return null;
        }

        var drainable = instances.ContractOf<IPluginDrainable>(instanceId);
        return await instances.InvokePluginAsync(instanceId, token => drainable.CaptureStateAsync(token), cancellationToken).ConfigureAwait(false);
    }

    public Task RestoreDrainAsync(Guid instanceId, byte[] state, CancellationToken cancellationToken)
    {
        var drainable = instances.ContractOf<IPluginDrainable>(instanceId);
        return instances.InvokePluginAsync(instanceId, token => drainable.RestoreStateAsync(state, token), cancellationToken);
    }

    public Task DisposeAsync(Guid instanceId, CancellationToken cancellationToken) =>
        instances.DisposeInstanceAsync(instanceId, cancellationToken);

    public Task<PluginHealthReport> HealthAsync(Guid instanceId, CancellationToken cancellationToken) =>
        instances.HealthOfAsync(instanceId, cancellationToken);

    public DeviceFeeds? FeedsOf(Guid instanceId) =>
        instances.HostServicesOf(instanceId) is { } services && services.Facades.TryGetCreated<PoolStateFeeds>() is { } feeds
            ? feeds.Observe(services.GrantedDeviceTypes)
            : null;

    public void Feed(Guid instanceId, FeedDelivery delivery) =>
        instances.HostServicesOf(instanceId)?.Facades.TryGetCreated<PoolStateFeeds>()?.Deliver(delivery);
}
