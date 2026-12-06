using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Cluster;
using Reeve.Contracts;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Tests.Cluster.Generations;
using Reeve.MatterBridge.Protocol;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Integrations.MatterBridge;

public sealed class MatterBridgeIntegrationHostLifecycleTests
{
    [Fact]
    public async Task Stopping_the_host_after_disposing_it_does_not_throw()
    {
        var host = NewHost();
        await host.StartAsync(CancellationToken.None);

        await host.DisposeAsync();

        var stop = async () => await host.StopAsync(CancellationToken.None);
        await stop.Should().NotThrowAsync();
    }

    [Fact]
    public async Task Disposing_twice_and_stopping_repeatedly_stay_no_ops()
    {
        var host = NewHost();
        await host.StartAsync(CancellationToken.None);

        var lifecycle = async () =>
        {
            await host.StopAsync(CancellationToken.None);
            await host.DisposeAsync();
            await host.DisposeAsync();
            await host.StopAsync(CancellationToken.None);
        };
        await lifecycle.Should().NotThrowAsync();
    }

    [Fact]
    public async Task A_stop_racing_disposal_does_not_throw()
    {
        var host = NewHost();
        await host.StartAsync(CancellationToken.None);

        var race = async () => await Task.WhenAll(
            Task.Run(async () => await host.StopAsync(CancellationToken.None)),
            Task.Run(async () => await host.DisposeAsync()));
        await race.Should().NotThrowAsync();
    }

    [Fact]
    public async Task The_gate_cannot_bring_a_link_up_after_disposal()
    {
        var gate = new CapturingLinkGate();
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        var host = NewHost(gate, scopeFactory);
        await host.StartAsync(CancellationToken.None);
        await host.DisposeAsync();

        await gate.OnEnter!(CancellationToken.None);

        scopeFactory.DidNotReceive().CreateScope();
    }

    [Fact]
    public async Task A_cancelled_link_start_disposes_created_host_services()
    {
        using var cancellation = new CancellationTokenSource();
        var disposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = Substitute.For<IPluginHostServices, IAsyncDisposable>();
        ((IAsyncDisposable)services).DisposeAsync().Returns(_ =>
        {
            disposed.TrySetResult();
            return ValueTask.CompletedTask;
        });
        var factory = Substitute.For<IPluginHostServicesFactory>();
        factory.CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                cancellation.Cancel();
                return Task.FromResult<IPluginHostServices>(services);
            });
        var gate = new CapturingLinkGate();
        var host = NewHost(gate, EnabledScopeFactory(), hostServicesFactory: factory);
        await host.StartAsync(CancellationToken.None);

        await gate.OnEnter!(cancellation.Token);
        await disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await host.DisposeAsync();
        await ((IAsyncDisposable)services).Received(1).DisposeAsync();
    }

    [Fact]
    public async Task The_host_services_of_a_link_start_say_the_bridge_id_is_no_plugin_instance()
    {
        PluginHostServicesContext? captured = null;
        var factory = Substitute.For<IPluginHostServicesFactory>();
        factory.CreateAsync(Arg.Do<PluginHostServicesContext>(context => captured = context), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Substitute.For<IPluginHostServices>()));
        var gate = new CapturingLinkGate();
        var host = NewHost(gate, EnabledScopeFactory(), hostServicesFactory: factory);
        await host.StartAsync(CancellationToken.None);

        await gate.OnEnter!(CancellationToken.None);

        captured.Should().NotBeNull();
        captured!.InstanceId.Should().Be(MatterBridgeWellKnownIds.MatterBridge);
        captured.PluginTypeId.Should().Be(MatterBridgeWellKnownIds.AdapterType);
        captured.PluginInstanceId.Should().BeNull("the bridge id is a workload id, no row of plugin_instances");
        await host.DisposeAsync();
    }

    [Fact]
    public async Task A_link_start_that_fails_after_the_services_exist_disposes_them_once_and_reports_the_failure()
    {
        var services = Substitute.For<IPluginHostServices, IAsyncDisposable>();
        var factory = Substitute.For<IPluginHostServicesFactory>();
        factory.CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IPluginHostServices>(services));
        var hostLogger = new RecordingLogger();
        var gate = new CapturingLinkGate();
        var host = NewHost(
            gate,
            EnabledScopeFactory(),
            hostServicesFactory: factory,
            loggerFactory: new LoggerFactoryThatThrowsFor("RunningLink"),
            logger: hostLogger);
        await host.StartAsync(CancellationToken.None);

        var enter = async () => await gate.OnEnter!(CancellationToken.None);

        await enter.Should().NotThrowAsync("a failed start is logged and left stopped, never thrown at the gate");
        await ((IAsyncDisposable)services).Received(1).DisposeAsync();
        hostLogger.Errors.Should().ContainSingle()
            .Which.Should().Contain("Failed to start the Matter bridge integration");
        await host.DisposeAsync();
        await ((IAsyncDisposable)services).Received(1).DisposeAsync();
    }

    private sealed class CapturingLinkGate : IMatterBridgeLinkGate
    {
        public Func<CancellationToken, Task>? OnEnter { get; private set; }

        public Func<CancellationToken, Task>? OnExit { get; private set; }

        public bool IsOwner => true;

        public void EnsureOwner()
        {
        }

        public void Bind(Func<CancellationToken, Task> onEnter, Func<CancellationToken, Task> onExit)
        {
            OnEnter = onEnter;
            OnExit = onExit;
        }
    }

    private sealed class LoggerFactoryThatThrowsFor(string categorySuffix) : ILoggerFactory
    {
        public ILogger CreateLogger(string categoryName) =>
            categoryName.EndsWith(categorySuffix, StringComparison.Ordinal)
                ? throw new InvalidOperationException($"No logger for {categoryName}.")
                : NullLogger.Instance;

        public void AddProvider(ILoggerProvider provider) { }

        public void Dispose() { }
    }

    private sealed class RecordingLogger : ILogger<MatterBridgeIntegrationHost>
    {
        public List<string> Errors { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Error)
            {
                lock (Errors) { Errors.Add(formatter(state, exception)); }
            }
        }
    }

    private static IClusterGenerations ServingGenerations()
    {
        var store = new FakeGenerationStore();
        var options = new MatterBridgeOptions(Enabled: true, InstanceId: "matter-bridge-test", BridgeIdentityId: Guid.NewGuid());
        store.Publish(MatterGenerationRig.States(MatterGenerationRig.BridgeState(options), MatterGenerationRig.DeviceStateOf()));
        return store;
    }

    private static IServiceScopeFactory EnabledScopeFactory()
    {
        var provider = Substitute.For<IServiceProvider>();
        provider.GetService(typeof(DeviceIngestViewCache)).Returns(IngestViewCaching.Standalone(Substitute.For<ISystemClock>()));

        var scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(provider);

        var factory = Substitute.For<IServiceScopeFactory>();
        factory.CreateScope().Returns(scope);
        return factory;
    }

    private static MatterBridgeIntegrationHost NewHost(
        IMatterBridgeLinkGate? linkGate = null,
        IServiceScopeFactory? scopeFactory = null,
        IPluginHostServicesFactory? hostServicesFactory = null,
        ILoggerFactory? loggerFactory = null,
        ILogger<MatterBridgeIntegrationHost>? logger = null,
        IClusterGenerations? generations = null)
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(_ => DateTimeOffset.UtcNow);
        return new MatterBridgeIntegrationHost(
            scopeFactory ?? Substitute.For<IServiceScopeFactory>(),
            new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance),
            new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance),
            new InfrastructureDeviceEventFeed(NullLogger<InfrastructureDeviceEventFeed>.Instance),
            Substitute.For<IPluginDeviceOwnershipIndex>(),
            loggerFactory ?? NullLoggerFactory.Instance,
            hostServicesFactory ?? HostServicesFactory(),
            Substitute.For<IPluginSystemUserResolver>(),
            clock,
            linkGate ?? Substitute.For<IMatterBridgeLinkGate>(),
            Substitute.For<IMatterBridgeSessionChannel>(),
            Substitute.For<IMatterBridgeInboundFrameRelay>(),
            new LocalMatterBridgeLiveStateRelay(),
            new LocalMatterBridgeButtonPressRelay(),
            Substitute.For<IMatterBridgeLiveStateReader>(), Substitute.For<Reeve.Infrastructure.Cluster.IOwnershipCoordinationMode>(),
            Substitute.For<Reeve.Application.Devices.IDeviceAccessChangeSource>(),
            generations ?? ServingGenerations(),
            MatterGenerationRig.Scopes(),
            new MatterBridgeStateSignal(),
            new PressMetricsProbe().Metrics,
            logger ?? NullLogger<MatterBridgeIntegrationHost>.Instance);
    }

    private static IPluginHostServicesFactory HostServicesFactory()
    {
        var read = Substitute.For<IDeviceReadAccess>();
        read.TypedStateFeed.Returns(
            new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance));
        read.GetVisibleDevicesForUserAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>([]));
        var metadata = Substitute.For<IPluginDeviceMetadata>();
        metadata.GetAllAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyDictionary<Guid, JsonDocument?>>(new Dictionary<Guid, JsonDocument?>()));
        read.DeviceMetadata.Returns(metadata);

        var services = Substitute.For<IPluginHostServices>();
        services.TryGet<IDeviceReadAccess>().Returns(read);
        services.TryGet<IDeviceControlAccess>().Returns(Substitute.For<IDeviceControlAccess>());
        services.TryGet<ISceneControlAccess>().Returns(Substitute.For<ISceneControlAccess>());

        var factory = Substitute.For<IPluginHostServicesFactory>();
        factory.CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(services));
        return factory;
    }
}
