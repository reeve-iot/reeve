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

    [Fact]
    public async Task An_enabled_config_without_an_identity_warns_once_and_then_stays_stopped_quietly()
    {
        var factory = HostServicesFactory();
        var hostLogger = new RecordingLogger();
        var gate = new CapturingLinkGate();
        var host = NewHost(
            gate,
            EnabledScopeFactory(),
            hostServicesFactory: factory,
            logger: hostLogger,
            generations: ServingGenerations(new MatterBridgeOptions(Enabled: true, InstanceId: "matter-bridge-test")));
        await host.StartAsync(CancellationToken.None);

        await gate.OnEnter!(CancellationToken.None);
        await gate.OnEnter!(CancellationToken.None);

        host.LinkRunning.Should().BeFalse();
        await factory.DidNotReceive().CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>());
        hostLogger.At(LogLevel.Warning).Should().ContainSingle()
            .Which.Should().Contain("has no BridgeIdentityId");
        hostLogger.At(LogLevel.Debug).Should().ContainSingle()
            .Which.Should().Contain("remains stopped because its saved configuration has no BridgeIdentityId");
        await host.DisposeAsync();
    }

    [Fact]
    public async Task A_disabled_config_starts_nothing_and_says_so()
    {
        var factory = HostServicesFactory();
        var hostLogger = new RecordingLogger();
        var gate = new CapturingLinkGate();
        var host = NewHost(
            gate,
            EnabledScopeFactory(),
            hostServicesFactory: factory,
            logger: hostLogger,
            generations: ServingGenerations(new MatterBridgeOptions(Enabled: false, InstanceId: "matter-bridge-test", BridgeIdentityId: Guid.NewGuid())));
        await host.StartAsync(CancellationToken.None);

        await gate.OnEnter!(CancellationToken.None);

        host.LinkRunning.Should().BeFalse();
        await factory.DidNotReceive().CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>());
        hostLogger.At(LogLevel.Information).Should().ContainSingle()
            .Which.Should().Contain("is not enabled in saved configuration");
        await host.DisposeAsync();
    }

    [Fact]
    public async Task The_same_start_failure_is_an_error_once_and_debug_on_every_repeat()
    {
        var factory = Substitute.For<IPluginHostServicesFactory>();
        factory.CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Substitute.For<IPluginHostServices>()));
        var hostLogger = new RecordingLogger();
        var gate = new CapturingLinkGate();
        var host = NewHost(
            gate,
            EnabledScopeFactory(),
            hostServicesFactory: factory,
            loggerFactory: new LoggerFactoryThatThrowsFor("RunningLink"),
            logger: hostLogger);
        await host.StartAsync(CancellationToken.None);

        await gate.OnEnter!(CancellationToken.None);
        await gate.OnEnter!(CancellationToken.None);
        await gate.OnEnter!(CancellationToken.None);

        host.LinkRunning.Should().BeFalse();
        hostLogger.Errors.Should().ContainSingle();
        hostLogger.At(LogLevel.Debug).Should().HaveCount(2)
            .And.AllSatisfy(message => message.Should().Contain("remains stopped after the same failure"));
        await host.DisposeAsync();
    }

    [Fact]
    public async Task A_start_failure_logged_again_after_a_stop_is_an_error_again()
    {
        var factory = Substitute.For<IPluginHostServicesFactory>();
        factory.CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Substitute.For<IPluginHostServices>()));
        var hostLogger = new RecordingLogger();
        var gate = new CapturingLinkGate();
        var host = NewHost(
            gate,
            EnabledScopeFactory(),
            hostServicesFactory: factory,
            loggerFactory: new LoggerFactoryThatThrowsFor("RunningLink"),
            logger: hostLogger);
        await host.StartAsync(CancellationToken.None);

        await gate.OnEnter!(CancellationToken.None);
        await gate.OnExit!(CancellationToken.None);
        await gate.OnEnter!(CancellationToken.None);

        hostLogger.Errors.Should().HaveCount(2, "leaving the link forgets the last failure");
        hostLogger.At(LogLevel.Information).Should().BeEmpty("no link ran, so none is reported stopped");
        await host.DisposeAsync();
    }

    [Fact]
    public async Task A_started_link_is_announced_and_its_exit_reports_the_stop()
    {
        var hostLogger = new RecordingLogger();
        var gate = new CapturingLinkGate();
        var host = NewHost(gate, EnabledScopeFactory(), logger: hostLogger);
        await host.StartAsync(CancellationToken.None);

        await gate.OnEnter!(CancellationToken.None);
        host.LinkRunning.Should().BeTrue();
        await gate.OnEnter!(CancellationToken.None);
        await gate.OnExit!(CancellationToken.None);
        await gate.OnExit!(CancellationToken.None);

        host.LinkRunning.Should().BeFalse();
        hostLogger.At(LogLevel.Information).Should().Equal(
            "Matter bridge integration started (instance 'matter-bridge-test', identity " + LifecycleIdentity + ").",
            "Matter bridge integration stopped.");
        await host.DisposeAsync();
    }

    [Fact]
    public async Task A_reload_on_the_owner_replaces_the_running_link_with_a_new_one()
    {
        var factory = HostServicesFactory();
        var hostLogger = new RecordingLogger();
        var gate = new CapturingLinkGate();
        var host = NewHost(gate, EnabledScopeFactory(), hostServicesFactory: factory, logger: hostLogger);
        await host.StartAsync(CancellationToken.None);
        await gate.OnEnter!(CancellationToken.None);
        var before = host.LinkForTest;

        await host.ReloadAsync(CancellationToken.None);

        host.LinkForTest.Should().NotBeNull().And.NotBeSameAs(before);
        await factory.Received(2).CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>());
        hostLogger.At(LogLevel.Information).Should().HaveCount(3)
            .And.Subject.ElementAt(1).Should().Be("Matter bridge integration stopped.");
        await host.DisposeAsync();
    }

    [Fact]
    public async Task A_reload_on_a_replica_that_lost_the_link_only_stops_it()
    {
        var factory = HostServicesFactory();
        var gate = new CapturingLinkGate();
        var host = NewHost(gate, EnabledScopeFactory(), hostServicesFactory: factory);
        await host.StartAsync(CancellationToken.None);
        await gate.OnEnter!(CancellationToken.None);
        gate.Owner = false;

        await host.ReloadAsync(CancellationToken.None);

        host.LinkRunning.Should().BeFalse();
        await factory.Received(1).CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>());
        await host.DisposeAsync();
    }

    [Fact]
    public async Task A_reload_after_the_host_stopped_brings_no_link_up()
    {
        var factory = HostServicesFactory();
        var gate = new CapturingLinkGate();
        var host = NewHost(gate, EnabledScopeFactory(), hostServicesFactory: factory);
        await host.StartAsync(CancellationToken.None);
        await gate.OnEnter!(CancellationToken.None);
        await host.StopAsync(CancellationToken.None);

        await host.ReloadAsync(CancellationToken.None);

        host.LinkRunning.Should().BeFalse();
        await factory.Received(1).CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>());
        await host.DisposeAsync();
    }

    private static readonly Guid LifecycleIdentity = Guid.NewGuid();

    private sealed class CapturingLinkGate : IMatterBridgeLinkGate
    {
        public Func<CancellationToken, Task>? OnEnter { get; private set; }

        public Func<CancellationToken, Task>? OnExit { get; private set; }

        public bool Owner { get; set; } = true;

        public bool IsOwner => Owner;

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
        private readonly List<(LogLevel Level, string Message)> entries = [];

        public IReadOnlyList<string> Errors => At(LogLevel.Error);

        public IReadOnlyList<string> At(LogLevel level)
        {
            lock (entries) { return entries.Where(entry => entry.Level == level).Select(entry => entry.Message).ToList(); }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (entries) { entries.Add((logLevel, formatter(state, exception))); }
        }
    }

    private static IClusterGenerations ServingGenerations(MatterBridgeOptions? configured = null)
    {
        var store = new FakeGenerationStore();
        var options = configured ?? new MatterBridgeOptions(Enabled: true, InstanceId: "matter-bridge-test", BridgeIdentityId: LifecycleIdentity);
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
            .Returns(Task.FromResult(MatterBridgeFacadeRecords.Of()));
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
