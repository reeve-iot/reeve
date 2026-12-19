using Reeve.PluginAbstractions;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginPackaging.Declarations;

namespace Reeve.PluginHost.Lifecycle;

internal interface IInstanceRuntime
{
    Task<InstanceCapabilities> CreateAsync(CreateInstanceRequest spec, CancellationToken cancellationToken);

    Task<PluginTypeDescriptor?> DescribeAsync(InstanceBuild build, CancellationToken cancellationToken);

    Task<PluginHealthReport> StartAsync(Guid instanceId, CancellationToken cancellationToken);

    Task<byte[]?> CaptureDrainAsync(Guid instanceId, CancellationToken cancellationToken);

    Task RestoreDrainAsync(Guid instanceId, byte[] state, CancellationToken cancellationToken);

    Task DisposeAsync(Guid instanceId, CancellationToken cancellationToken);

    Task<PluginHealthReport> HealthAsync(Guid instanceId, CancellationToken cancellationToken);

    DeviceFeeds? FeedsOf(Guid instanceId);

    void Feed(Guid instanceId, FeedDelivery delivery);
}

internal abstract record TypeDescription
{
    private TypeDescription()
    {
    }

    public sealed record Described(PluginTypeDescriptor? Descriptor) : TypeDescription;

    public sealed record NotExported(DescribeRefusal Refusal) : TypeDescription;
}

internal abstract record InstanceSpecResult
{
    private InstanceSpecResult()
    {
    }

    public sealed record Spec(CreateInstanceRequest Create, string HomeReplicaId) : InstanceSpecResult;

    public sealed record Refused(Fault Fault) : InstanceSpecResult;
}

internal interface IInstanceSpecs
{
    Task<InstanceSpecResult> PullAsync(Guid instanceId, InstanceBuild build, long generation, TypeDescription description, CancellationToken cancellationToken);

    Task ReleaseAsync(Guid instanceId, Guid bindingId, CancellationToken cancellationToken);
}

internal interface IDrainStore
{
    byte[]? Held { get; }

    Task KeepAsync(byte[] state);

    Task DiscardAsync();
}
