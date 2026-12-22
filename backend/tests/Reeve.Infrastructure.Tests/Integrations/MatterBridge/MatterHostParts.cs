using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices;
using Reeve.Cluster;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Tests.Cluster;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Tests.Integrations.MatterBridge;

internal sealed class MatterHostParts
{
    public required IClusterGenerations Generations { get; init; }

    public IDeviceAccessChangeSource Access { get; init; } = Substitute.For<IDeviceAccessChangeSource>();

    public MatterBridgeStateSignal Signal { get; init; } = new();

    public IPluginHostServicesFactory HostServices { get; init; } = Creating(Services());

    public ILoggerFactory LoggerFactory { get; init; } = NullLoggerFactory.Instance;

    public ILogger<MatterBridgeIntegrationHost> Logger { get; init; } = NullLogger<MatterBridgeIntegrationHost>.Instance;

    public TimeProvider Time { get; init; } = TimeProvider.System;

    public MatterBridgeIntegrationHost Build(BridgeSessions sessions)
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(_ => DateTimeOffset.UtcNow);
        var views = MatterGenerationRig.Views(Generations);
        return new MatterBridgeIntegrationHost(
            ScopeFactory(clock),
            new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance),
            new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance),
            new InfrastructureDeviceEventFeed(NullLogger<InfrastructureDeviceEventFeed>.Instance),
            Substitute.For<IPluginDeviceOwnershipIndex>(),
            LoggerFactory,
            HostServices,
            Substitute.For<IPluginSystemUserResolver>(),
            clock,
            sessions.Registry,
            sessions.Workloads,
            Substitute.For<IMatterBridgeSessionChannel>(),
            new FakeClusterBus(),
            Substitute.For<IMatterBridgeLiveStateReader>(),
            Access,
            views.Bridge,
            views.Devices,
            views.Access,
            views.Plugins,
            Signal,
            new PressMetricsProbe().Metrics,
            Logger,
            timeProvider: Time);
    }

    public static IPluginHostServicesFactory Creating(IPluginHostServices services)
    {
        var factory = Substitute.For<IPluginHostServicesFactory>();
        factory.CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(services));
        return factory;
    }

    public static IPluginHostServices Services(
        IDeviceControlAccess? control = null, params Reeve.Contracts.TypedDeviceSummaryResponse[] visible)
    {
        var read = Substitute.For<IDeviceReadAccess>();
        read.TypedStateFeed.Returns(
            new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance));
        read.GetVisibleDevicesForUserAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(MatterBridgeFacadeRecords.Of(visible)));
        var metadata = Substitute.For<IPluginDeviceMetadata>();
        metadata.GetAllAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyDictionary<Guid, JsonDocument?>>(new Dictionary<Guid, JsonDocument?>()));
        read.DeviceMetadata.Returns(metadata);

        var services = Substitute.For<IPluginHostServices, IAsyncDisposable>();
        services.TryGet<IDeviceReadAccess>().Returns(read);
        services.TryGet<IDeviceControlAccess>().Returns(control ?? Substitute.For<IDeviceControlAccess>());
        services.TryGet<ISceneControlAccess>().Returns(Substitute.For<ISceneControlAccess>());
        return services;
    }

    private static IServiceScopeFactory ScopeFactory(ISystemClock clock)
    {
        var provider = Substitute.For<IServiceProvider>();
        provider.GetService(typeof(DeviceIngestViewCache)).Returns(IngestViewCaching.Standalone(clock));
        var scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(provider);
        var factory = Substitute.For<IServiceScopeFactory>();
        factory.CreateScope().Returns(scope);
        return factory;
    }
}
