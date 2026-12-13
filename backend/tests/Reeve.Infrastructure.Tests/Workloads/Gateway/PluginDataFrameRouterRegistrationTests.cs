using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Adapters.Protocol;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.Gateway;

public sealed class PluginDataFrameRouterRegistrationTests
{
    private const string PluginTypeId = "acme/adapter";
    private const string WorkloadId = "wl-1";

    private static ServiceCollection BuildServices(
        IPluginInstanceManager? pluginInstanceManager = null,
        IWorkloadDeviceIngestionResolver? resolver = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);

        services.AddSingleton(pluginInstanceManager ?? Substitute.For<IPluginInstanceManager>());

        services.AddSingleton(resolver ?? Substitute.For<IWorkloadDeviceIngestionResolver>());
        services.AddSingleton(Substitute.For<IWorkloadDiscoveryCandidateSink>());

        services.AddSingleton<Func<Reeve.Infrastructure.Plugins.Pools.IPoolHostRefusals>>(() => Substitute.For<Reeve.Infrastructure.Plugins.Pools.IPoolHostRefusals>());
        services.AddSingleton<IPluginDataFrameRouter, PluginDataFrameRouter>();
        services.AddSingleton<DevicePipelineWorkloadSessionSink>();

        return services;
    }

    [Fact]
    public async Task Resolved_sink_routes_a_live_frame_to_the_owning_plugins_ingestor_via_the_registered_router()
    {
        var workloadInstanceId = Guid.NewGuid();
        var pluginInstanceId = Guid.NewGuid();

        var genericPipeline = Substitute.For<IDeviceEventSink>();
        var resolver = Substitute.For<IWorkloadDeviceIngestionResolver>();
        resolver.ResolveTargetAsync(workloadInstanceId, Arg.Any<CancellationToken>())
            .Returns(new ValueTask<WorkloadIngestionTarget?>(
                new WorkloadIngestionTarget(genericPipeline, pluginInstanceId, PluginTypeId, WorkloadId)));

        var plugin = Substitute.For<IReevePlugin, IAdapterTelemetryIngestor>();
        var manager = Substitute.For<IPluginInstanceManager>();
        manager.GetLoadedOrRemotePlugin(pluginInstanceId).Returns(plugin);

        using var provider = BuildServices(manager, resolver).BuildServiceProvider();
        var sink = provider.GetRequiredService<DevicePipelineWorkloadSessionSink>();

        var frame = new DeviceStateMessage("ext-1", new Dictionary<string, object> { ["power"] = "on" });
        await sink.OnDeviceStateAsync(workloadInstanceId, frame);

        await ((IAdapterTelemetryIngestor)plugin).Received(1).IngestDeviceStateAsync(
            Arg.Is<DeviceStateMessage>(m => ReferenceEquals(m, frame)), Arg.Any<CancellationToken>());
        await genericPipeline.DidNotReceiveWithAnyArgs().DeviceStateChangedAsync(default!, default(string)!, default);
    }

    [Fact]
    public void Ingestor_discovery_is_capability_based_with_no_per_plugin_registration()
    {
        var manager = Substitute.For<IPluginInstanceManager>();
        var implementerId = Guid.NewGuid();
        var nonImplementerId = Guid.NewGuid();
        var notLoadedId = Guid.NewGuid();

        var implementer = Substitute.For<IReevePlugin, IAdapterTelemetryIngestor>();
        manager.GetLoadedOrRemotePlugin(implementerId).Returns(implementer);
        manager.GetLoadedOrRemotePlugin(nonImplementerId).Returns(Substitute.For<IReevePlugin>());
        manager.GetLoadedOrRemotePlugin(notLoadedId).Returns((IReevePlugin?)null);

        using var provider = BuildServices(manager).BuildServiceProvider();
        var router = provider.GetRequiredService<IPluginDataFrameRouter>();

        router.ResolveIngestor(implementerId).Should().BeSameAs(implementer,
            "the loaded plugin implements the capability — no per-plugin backend code needed");
        router.ResolveIngestor(nonImplementerId).Should().BeNull("a non-implementer yields null → generic fallback");
        router.ResolveIngestor(notLoadedId).Should().BeNull("an instance not loaded on this replica yields null");
    }
}
