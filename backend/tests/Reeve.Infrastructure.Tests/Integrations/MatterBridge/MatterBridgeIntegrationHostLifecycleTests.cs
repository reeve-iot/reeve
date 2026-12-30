using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Workloads.Gateway.Sessions;
using Reeve.MatterBridge.Protocol;
using Reeve.PluginAbstractions;
using Xunit;
using Spin = Reeve.Infrastructure.Tests.Plugins.Spin;

namespace Reeve.Infrastructure.Tests.Integrations.MatterBridge;

public sealed class MatterBridgeIntegrationHostLifecycleTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(10);
    private static readonly Guid Identity = Guid.NewGuid();
    private static readonly MatterBridgeOptions Configured =
        new(Enabled: true, InstanceId: "matter-bridge-test", BridgeIdentityId: Identity);

    private readonly BridgeSessions sessions = new();
    private readonly MatterViews views = Serving(Configured);
    private readonly MatterBridgeStateSignal signal = new();
    private readonly FakeTimeProvider time = new();
    private readonly RecordingLogger log = new();

    [Fact]
    public async Task The_link_starts_when_the_bridge_opens_its_session_here_and_stops_when_it_closes()
    {
        await using var host = await StartedAsync();
        host.LinkRunning.Should().BeFalse("the bridge is not connected");

        var session = sessions.Open();
        await SettledAsync(host);
        host.LinkRunning.Should().BeTrue();

        sessions.Close(session);
        await SettledAsync(host);
        host.LinkRunning.Should().BeFalse();
        log.At(LogLevel.Information).Should().Equal(
            "Matter bridge integration started (instance 'matter-bridge-test', identity " + Identity + ").",
            "Matter bridge integration stopped.");
    }

    [Fact]
    public async Task A_late_close_of_the_replaced_session_does_not_stop_the_link_of_the_new_one()
    {
        await using var host = await StartedAsync();
        var older = sessions.Open();
        await SettledAsync(host);

        sessions.Open();
        await SettledAsync(host);
        var link = host.LinkForTest;
        sessions.Close(older);
        await SettledAsync(host);

        host.LinkForTest.Should().NotBeNull().And.BeSameAs(link);
    }

    [Fact]
    public async Task A_new_session_of_the_bridge_gets_a_link_of_its_own()
    {
        await using var host = await StartedAsync();
        sessions.Open();
        await SettledAsync(host);
        var first = host.LinkForTest;

        sessions.Open();
        await SettledAsync(host);

        host.LinkForTest.Should().NotBeNull().And.NotBeSameAs(first);
    }

    [Fact]
    public async Task A_session_of_another_workload_starts_no_link()
    {
        await using var host = await StartedAsync();

        sessions.OpenAnotherWorkload();
        await SettledAsync(host);

        host.LinkRunning.Should().BeFalse();
    }

    [Fact]
    public async Task A_session_that_opened_before_the_host_started_is_picked_up()
    {
        sessions.Open();

        await using var host = await StartedAsync();

        host.LinkRunning.Should().BeTrue();
    }

    [Fact]
    public async Task The_periodic_pass_stops_a_link_whose_bridge_is_connected_to_another_replica()
    {
        await using var host = await StartedAsync();
        sessions.Open();
        await SettledAsync(host);

        sessions.Location = new AdapterSessionLocation.At("reeve-backend-1");
        time.Advance(TimeSpan.FromSeconds(30));

        await Spin.UntilAsync(() => !host.LinkRunning, HangGuard);
    }

    [Fact]
    public async Task The_periodic_pass_keeps_the_link_while_the_location_is_not_known_yet()
    {
        await using var host = await StartedAsync();
        sessions.Open();
        await SettledAsync(host);
        var link = host.LinkForTest;

        sessions.Location = new AdapterSessionLocation.NotKnownYet();
        await TickAsync(host);

        host.LinkForTest.Should().NotBeNull().And.BeSameAs(link);
    }

    [Fact]
    public async Task A_frame_that_arrives_while_the_link_starts_is_handled_once_it_runs()
    {
        var device = Guid.NewGuid();
        var ran = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var control = Substitute.For<IDeviceControlAccess>();
        control.SendCanonicalCommandForUserAsync(Identity, device, Arg.Any<CanonicalDeviceCommandRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                ran.TrySetResult();
                return MatterBridgeFacadeRecords.Accepted(device);
            });
        var starting = new GatedHostServices(MatterHostParts.Services(control));
        await using var host = await StartedAsync(starting.Factory);
        sessions.Open();
        await starting.Entered.Task.WaitAsync(HangGuard);

        var frame = host.IngestDataAsync(CommandFrame(device)).AsTask();
        frame.IsCompleted.Should().BeFalse("the link is still starting");
        starting.Release.SetResult();
        await frame.WaitAsync(HangGuard);

        await ran.Task.WaitAsync(HangGuard);
    }

    [Fact]
    public async Task A_command_the_controller_gave_up_on_while_the_link_started_never_runs()
    {
        var control = Substitute.For<IDeviceControlAccess>();
        var starting = new GatedHostServices(MatterHostParts.Services(control));
        await using var host = await StartedAsync(starting.Factory);
        sessions.Open();
        await starting.Entered.Task.WaitAsync(HangGuard);

        var frame = host.IngestDataAsync(CommandFrame(Guid.NewGuid(), answerWithinMs: 3000)).AsTask();
        time.Advance(TimeSpan.FromSeconds(3));
        starting.Release.SetResult();
        await frame.WaitAsync(HangGuard);
        await host.LinkForTest!.WaitForRequestsIdleForTestAsync().WaitAsync(HangGuard);

        await control.DidNotReceiveWithAnyArgs().SendCanonicalCommandForUserAsync(default, default, default!, default);
    }

    [Fact]
    public async Task A_frame_is_dropped_with_a_warning_when_the_link_is_not_ready_in_five_seconds()
    {
        var starting = new GatedHostServices(MatterHostParts.Services());
        await using var host = await StartedAsync(starting.Factory);
        sessions.Open();
        await starting.Entered.Task.WaitAsync(HangGuard);

        var frame = host.IngestDataAsync(CommandFrame(Guid.NewGuid())).AsTask();
        time.Advance(TimeSpan.FromSeconds(5));
        await frame.WaitAsync(HangGuard);

        log.At(LogLevel.Warning).Should().ContainSingle().Which.Should().Contain("DROPPED an inbound");
        starting.Release.SetResult();
    }

    [Fact]
    public async Task A_frame_is_dropped_at_once_when_no_link_is_starting()
    {
        await using var host = await StartedAsync();

        await host.IngestDataAsync(CommandFrame(Guid.NewGuid())).AsTask().WaitAsync(HangGuard);

        log.At(LogLevel.Warning).Should().ContainSingle().Which.Should().Contain("DROPPED an inbound");
    }

    [Fact]
    public async Task Changed_options_replace_the_running_link_and_unchanged_ones_keep_it()
    {
        await using var host = await StartedAsync();
        sessions.Open();
        await SettledAsync(host);
        var before = host.LinkForTest;
        await TickAsync(host);
        host.LinkForTest.Should().BeSameAs(before);

        Save(Configured with { BridgeIdentityId = Guid.NewGuid() });
        await SettledAsync(host);

        host.LinkForTest.Should().NotBeNull().And.NotBeSameAs(before);
    }

    [Fact]
    public async Task Disabling_stops_the_link_and_enabling_starts_it_again_while_the_bridge_stays_connected()
    {
        await using var host = await StartedAsync();
        sessions.Open();
        await SettledAsync(host);

        Save(Configured with { Enabled = false });
        await SettledAsync(host);
        host.LinkRunning.Should().BeFalse();

        Save(Configured);
        await SettledAsync(host);
        host.LinkRunning.Should().BeTrue();
    }

    [Fact]
    public async Task A_narrowed_grant_replaces_the_link()
    {
        views.Plugins.Publish(grants: MatterViews.GrantedTypes("Light", "Outlet"));
        await using var host = await StartedAsync();
        sessions.Open();
        await SettledAsync(host);
        var before = host.LinkForTest;

        views.Plugins.Publish(grants: MatterViews.GrantedTypes("Light"));
        signal.Raise();
        await SettledAsync(host);

        host.LinkForTest.Should().NotBeNull().And.NotBeSameAs(before);
    }

    [Fact]
    public async Task A_replica_that_does_not_serve_yet_starts_the_link_on_a_later_pass()
    {
        var empty = new MatterViews();
        await using var host = await StartedAsync(store: empty);
        sessions.Open();
        await SettledAsync(host);
        host.LinkRunning.Should().BeFalse();

        empty.Load(MatterViews.BridgeState(Configured), MatterViews.DeviceStateOf());
        time.Advance(TimeSpan.FromSeconds(30));

        await Spin.UntilAsync(() => host.LinkRunning, HangGuard);
    }

    [Fact]
    public async Task A_session_that_opens_after_the_host_stopped_brings_no_link_up()
    {
        var factory = MatterHostParts.Creating(MatterHostParts.Services());
        var host = await StartedAsync(factory);
        await host.StopAsync(CancellationToken.None);

        sessions.Open();
        signal.Raise();
        await host.DisposeAsync();

        host.LinkRunning.Should().BeFalse();
        await factory.DidNotReceiveWithAnyArgs().CreateAsync(default!, default);
    }

    [Fact]
    public async Task Stopping_and_disposing_in_any_order_and_at_once_stops_the_link_once()
    {
        var services = MatterHostParts.Services();
        var host = await StartedAsync(MatterHostParts.Creating(services));
        sessions.Open();
        await SettledAsync(host);

        await Task.WhenAll(
            Task.Run(() => host.StopAsync(CancellationToken.None)),
            Task.Run(async () => await host.DisposeAsync()));
        await host.DisposeAsync();
        await host.StopAsync(CancellationToken.None);

        host.LinkRunning.Should().BeFalse();
        await ((IAsyncDisposable)services).Received(1).DisposeAsync();
    }

    [Fact]
    public async Task A_link_start_the_stop_cancels_disposes_the_created_host_services()
    {
        var services = MatterHostParts.Services();
        var starting = new GatedHostServices(services);
        var host = await StartedAsync(starting.Factory);
        sessions.Open();
        await starting.Entered.Task.WaitAsync(HangGuard);

        var stop = host.StopAsync(CancellationToken.None);
        starting.Release.SetResult();
        await stop.WaitAsync(HangGuard);
        await host.DisposeAsync();

        host.LinkRunning.Should().BeFalse();
        await ((IAsyncDisposable)services).Received(1).DisposeAsync();
    }

    [Fact]
    public async Task The_host_services_of_a_link_start_say_the_bridge_id_is_no_plugin_instance()
    {
        PluginHostServicesContext? captured = null;
        var services = MatterHostParts.Services();
        var factory = Substitute.For<IPluginHostServicesFactory>();
        factory.CreateAsync(Arg.Do<PluginHostServicesContext>(context => captured = context), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(services));
        await using var host = await StartedAsync(factory);

        sessions.Open();
        await SettledAsync(host);

        captured.Should().NotBeNull();
        captured!.InstanceId.Should().Be(MatterBridgeWellKnownIds.MatterBridge);
        captured.PluginTypeId.Should().Be(MatterBridgeWellKnownIds.AdapterType);
        captured.PluginInstanceId.Should().BeNull("the bridge id is a workload id, no row of plugin_instances");
    }

    [Fact]
    public async Task A_link_start_that_fails_after_the_services_exist_disposes_them_once_and_reports_the_failure()
    {
        var services = MatterHostParts.Services();
        await using (var host = await StartedAsync(MatterHostParts.Creating(services), new LoggerFactoryThatThrowsFor("RunningLink")))
        {
            sessions.Open();
            await SettledAsync(host);

            host.LinkRunning.Should().BeFalse();
            log.At(LogLevel.Error).Should().ContainSingle()
                .Which.Should().Contain("Failed to start the Matter bridge integration");
        }

        await ((IAsyncDisposable)services).Received(1).DisposeAsync();
    }

    [Fact]
    public async Task A_failed_start_is_retried_on_the_periodic_pass_only_and_logged_as_an_error_once()
    {
        await using var host = await StartedAsync(loggerFactory: new LoggerFactoryThatThrowsFor("RunningLink"));
        sessions.Open();
        await SettledAsync(host);

        signal.Raise();
        await SettledAsync(host);
        log.At(LogLevel.Debug).Should().BeEmpty("a state signal does not retry a start that just failed");

        await TickAsync(host);
        log.At(LogLevel.Debug).Should().ContainSingle()
            .Which.Should().Contain("remains stopped after the same failure");
        log.At(LogLevel.Error).Should().ContainSingle();
    }

    [Fact]
    public async Task A_start_failure_after_the_bridge_reconnected_is_an_error_again()
    {
        await using var host = await StartedAsync(loggerFactory: new LoggerFactoryThatThrowsFor("RunningLink"));
        var session = sessions.Open();
        await SettledAsync(host);

        sessions.Close(session);
        sessions.Open();
        await SettledAsync(host);

        log.At(LogLevel.Error).Should().HaveCount(2);
    }

    [Theory]
    [InlineData(true, LogLevel.Warning, "has no BridgeIdentityId")]
    [InlineData(false, LogLevel.Information, "is not enabled in saved configuration")]
    public async Task A_configuration_that_starts_nothing_says_why_once(bool enabled, LogLevel level, string reason)
    {
        var factory = MatterHostParts.Creating(MatterHostParts.Services());
        await using var host = await StartedAsync(factory, store: Serving(new MatterBridgeOptions(Enabled: enabled, InstanceId: "matter-bridge-test")));
        sessions.Open();
        await SettledAsync(host);
        await TickAsync(host);

        host.LinkRunning.Should().BeFalse();
        await factory.DidNotReceiveWithAnyArgs().CreateAsync(default!, default);
        log.At(level).Should().ContainSingle().Which.Should().Contain(reason);
    }

    private async Task<MatterBridgeIntegrationHost> StartedAsync(
        IPluginHostServicesFactory? factory = null, ILoggerFactory? loggerFactory = null, MatterViews? store = null)
    {
        var host = new MatterHostParts
        {
            Views = store ?? views,
            Signal = signal,
            HostServices = factory ?? MatterHostParts.Creating(MatterHostParts.Services()),
            LoggerFactory = loggerFactory ?? NullLoggerFactory.Instance,
            Logger = log,
            Time = time,
        }.Build(sessions);
        await host.StartAsync(CancellationToken.None);
        await host.SessionChangesAppliedForTest.WaitAsync(HangGuard);
        return host;
    }

    private async Task SettledAsync(MatterBridgeIntegrationHost host)
    {
        sessions.OpenAnotherWorkload();
        await host.SessionChangesAppliedForTest.WaitAsync(HangGuard);
    }

    private async Task TickAsync(MatterBridgeIntegrationHost host)
    {
        var before = sessions.Locates;
        time.Advance(TimeSpan.FromSeconds(30));
        await Spin.UntilAsync(() => sessions.Locates > before, HangGuard);
        await SettledAsync(host);
    }

    private void Save(MatterBridgeOptions options)
    {
        views.Matter.Publish(MatterViews.BridgeState(options));
    }

    private static Reeve.Adapters.Protocol.Session.SessionEnvelope CommandFrame(Guid device, int? answerWithinMs = null) =>
        MatterBridgeSessionFrames.CreateCanonicalCommandData(new MatterBridgeCanonicalCommand(
            "corr-" + device, device.ToString(), 1,
            new CanonicalDeviceCommandRequest(DeviceType.Light, [new DeviceCommandValue("light.isOn", CapabilityKind.Toggle, BoolValue: true)]), answerWithinMs));

    private static MatterViews Serving(MatterBridgeOptions options) =>
        MatterViews.Of(MatterViews.BridgeState(options), MatterViews.DeviceStateOf());

    private sealed class GatedHostServices
    {
        public GatedHostServices(IPluginHostServices services)
        {
            Factory = Substitute.For<IPluginHostServicesFactory>();
            Factory.CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>()).Returns(async _ =>
            {
                Entered.TrySetResult();
                await Release.Task;
                return services;
            });
        }

        public IPluginHostServicesFactory Factory { get; }

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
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
}
