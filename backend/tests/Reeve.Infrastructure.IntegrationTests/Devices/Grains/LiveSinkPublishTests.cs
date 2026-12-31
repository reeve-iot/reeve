using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Orleans;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Application.Helpers;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.IntegrationTests.BackendCluster;
using Reeve.Infrastructure.IntegrationTests.Plugins;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Tests.Helpers;
using Reeve.Infrastructure.Tests.Plugins;
using Reeve.Infrastructure.Workflows.Grains;
using Reeve.Infrastructure.Workflows.Waking;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;
using ReeveWorkflow.Core.Hosting;
using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;
using LogicalDeviceActiveSourceChangedEvent = Reeve.Contracts.Devices.LogicalDeviceActiveSourceChangedEvent;

namespace Reeve.Infrastructure.IntegrationTests.Devices.Grains;

[Collection("InfrastructureIntegration")]
public sealed class LiveSinkPublishTests(LiveDeviceWorld world) : IClassFixture<LiveDeviceWorld>
{
    private const string Brightness = "light.brightness";

    [Fact]
    public async Task An_availability_change_publishes_the_state_and_version_only_the_grain_holds()
    {
        var device = await world.SeedAsync(
            TestLamps.Light(brightness: 10), TestLamps.Descriptor(), health: SourceHealth.Offline);
        var version = await world.ReportAsync(device, TestLamps.Light(brightness: 70));
        var published = new List<(double? Brightness, InfrastructureTypedDeviceStateFeed.CanonicalStateStamp Stamp)>();
        var feed = new InfrastructureTypedDeviceStateFeed(Substitute.For<ILogger<InfrastructureTypedDeviceStateFeed>>());
        feed.SubscribeCanonical((_, state, stamp, _) =>
        {
            lock (published) { published.Add((state["light.brightness"]?.Number, stamp)); }
            return Task.CompletedTask;
        });
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        await using var provider = Services(notifier, typedFeed: feed);

        await using (var sink = InfrastructureDeviceEventSinkCanonicalStateTests.CreateSink(
            provider, device.PluginInstanceId, world.Clock, notifier, typedFeed: feed))
        {
            await sink.DeviceAvailabilityChangedAsync(device.ExternalId, true, CancellationToken.None);
            await sink.WaitForSinkFlushAsync();
        }

        var (brightness, stamp) = published.Should().ContainSingle().Subject;
        brightness.Should().Be(70);
        (stamp.SourceId, stamp.Version).Should().Be((device.SourceId, version));
        stamp.WaitingRuns.Should().BeEmpty();
    }

    [Fact]
    public async Task A_descriptor_publish_pushes_the_state_only_the_grain_holds()
    {
        var device = await world.SeedAsync(TestLamps.Light(brightness: 10), TestLamps.Descriptor(), """{"level":10}""");
        await world.ReportAsync(device, TestLamps.Light(brightness: 70), """{"level":70}""");
        var pushed = new List<DeviceStateChangedEvent>();
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        notifier.NotifyDeviceStateChangedAsync(Arg.Do<DeviceStateChangedEvent>(pushed.Add), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        await using var provider = Services(notifier);
        var narrowed = new CapabilityAvailabilityDescriptor(
            DeviceType.Light, [.. TestLamps.Descriptor().Capabilities.Take(2)]);

        await using (var sink = InfrastructureDeviceEventSinkCanonicalStateTests.CreateSink(
            provider, device.PluginInstanceId, world.Clock, notifier))
        {
            await sink.DeviceCapabilitiesChangedAsync(device.ExternalId, narrowed, CancellationToken.None);
            await sink.WaitForSinkFlushAsync();
        }

        var push = pushed.Should().ContainSingle(e => e.DeviceId == device.DeviceId).Subject;
        push.CanonicalState!["light.brightness"]!.Number.Should().Be(70);
        push.State!.Value.GetProperty("level").GetInt32().Should().Be(70);
    }

    [Fact]
    public async Task A_value_repeated_after_idle_activations_are_collected_is_stored_once()
    {
        const string sensor = "idle-sensor";
        await using var database = world.Database();
        var (instanceId, deviceId) = TelemetryIngestHarness.SeedSensor(database, sensor, DeviceRows.Start);
        var clock = new TestClock(DeviceRows.Start);
        await using var provider = TelemetryIngestHarness.CreateProvider(
            database, clock, services => services.AddSingleton<ILiveDeviceStates>(world.States));
        await using var sink = TelemetryIngestHarness.CreateSink(provider, instanceId, clock);
        async Task<int> ReportAsync(DateTimeOffset at, int temperature)
        {
            clock.UtcNow = at;
            await TelemetryIngestHarness.IngestAsync(sink, sensor, $$"""{"temperature":{{temperature}}}""");
            return await database.TelemetrySamples.CountAsync(
                sample => sample.LogicalDeviceId == deviceId && sample.MetricName == "temperature");
        }

        (await ReportAsync(DeviceRows.Start.AddSeconds(1), 21)).Should().Be(1);
        var unprotected = world.Backend.Grains.GetGrain<ILocalProbeGrain>(Guid.NewGuid().ToString("N"));
        var before = await unprotected.WhereAsync();

        await world.Backend.Grains.GetGrain<IManagementGrain>(0).ForceActivationCollection(TimeSpan.Zero);

        (await unprotected.WhereAsync()).Should().NotBe(before, "the collection has to have run");
        (await ReportAsync(DeviceRows.Start.AddMinutes(20), 21)).Should().Be(1);
        (await ReportAsync(DeviceRows.Start.AddMinutes(40), 22)).Should().Be(2);
    }

    [Fact]
    public async Task A_repeated_report_of_a_warm_device_sends_no_statement()
    {
        var device = await world.SeedAsync(TestLamps.Light(brightness: 10), TestLamps.Descriptor());
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        await using var provider = Services(notifier);
        await using var sink = InfrastructureDeviceEventSinkCanonicalStateTests.CreateSink(
            provider, device.PluginInstanceId, world.Clock, notifier);
        async Task ReportAsync()
        {
            await sink.DeviceStateChangedAsync(
                device.ExternalId, TestLamps.Light(brightness: 70), rawVendorPayload: null, CancellationToken.None);
            await sink.WaitForSinkFlushAsync();
        }

        var beforeTheFirstReport = world.SiloCommands.Count;
        await ReportAsync();
        await ReportAsync();
        var sinkStatements = world.Commands.Count;
        var siloStatements = world.SiloCommands.Count;

        await ReportAsync();

        siloStatements.Should().BeGreaterThan(beforeTheFirstReport, "the grain learns its sources through the counted context");
        world.Commands.Count.Should().Be(sinkStatements);
        world.SiloCommands.Count.Should().Be(siloStatements);
    }

    [Fact]
    public async Task A_device_whose_grain_does_not_answer_is_stored_once_it_answers_and_the_rest_of_its_batch_at_once()
    {
        var silent = await world.SeedAsync(TestLamps.Light(brightness: 10), TestLamps.Descriptor());
        var other = await world.SeedAsync(
            TestLamps.Light(brightness: 10), TestLamps.Descriptor(), pluginInstanceId: silent.PluginInstanceId);
        var cluster = Substitute.For<IBackendCluster>();
        cluster.Grains.Returns(_ => throw new InvalidOperationException("no grain answers"));
        var states = new OneSilentDevice(world.States, new GrainDeviceStates(cluster, world.Writer, world.Replicas, world.Lifetime), silent.DeviceId);
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        await using var provider = Services(notifier, states);
        var sinkTime = new WatchedTime();
        await using var sink = new InfrastructureDeviceEventSink(
            silent.PluginInstanceId,
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<DeviceIngestViewCache>(),
            new InfrastructureDeviceStateFeed(Substitute.For<ILogger<InfrastructureDeviceStateFeed>>()),
            new InfrastructureTypedDeviceStateFeed(Substitute.For<ILogger<InfrastructureTypedDeviceStateFeed>>()),
            new InfrastructureDeviceEventFeed(Substitute.For<ILogger<InfrastructureDeviceEventFeed>>()),
            world.Clock,
            Substitute.For<ILogger<InfrastructureDeviceEventSink>>(),
            timeProvider: sinkTime);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sink.BeforeProcessBatchAsync = async cancellationToken =>
        {
            sink.BeforeProcessBatchAsync = null;
            entered.SetResult();
            await release.Task.WaitAsync(cancellationToken);
        };
        Task ReportAsync(string externalId) => sink.DeviceStateChangedAsync(
            externalId, TestLamps.Light(brightness: 70), rawVendorPayload: null, CancellationToken.None);

        await ReportAsync("prime");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await ReportAsync(silent.ExternalId);
        await ReportAsync(other.ExternalId);
        release.SetResult();
        await Spin.UntilAsync(() => sinkTime.Armed, TimeSpan.FromSeconds(30), "the pass with the silent grain ended");
        await world.Writer.FlushAsync(CancellationToken.None);

        (await BrightnessOfRowAsync(other)).Should().Be(70);
        (await BrightnessOfRowAsync(silent)).Should().Be(10);

        states.Silent = false;
        sinkTime.Advance(DeviceIngestQueue.FailedPassRetryDelay);
        await sink.WaitForSinkFlushAsync();
        await world.Writer.FlushAsync(CancellationToken.None);

        (await BrightnessOfRowAsync(silent)).Should().Be(70);
    }

    [Fact]
    public async Task A_report_of_a_warm_device_wakes_its_waiting_run_without_a_statement()
    {
        var device = await world.SeedAsync(TestLamps.Light(brightness: 10), TestLamps.Descriptor());
        var run = new WaitingRun(Guid.NewGuid(), Brightness, 3, await world.SeedMemberAsync(SeedIds.AdministratorRoleId));
        await world.Grain(device.DeviceId).AttachAsync(run);
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        await using var provider = Services(notifier);
        var typedFeed = new InfrastructureTypedDeviceStateFeed(Substitute.For<ILogger<InfrastructureTypedDeviceStateFeed>>());
        await using var waking = await WakingAsync.StartAsync(world, typedFeed);
        await using var sink = InfrastructureDeviceEventSinkCanonicalStateTests.CreateSink(
            provider, device.PluginInstanceId, world.Clock, notifier, typedFeed: typedFeed);
        async Task<WorkflowRunDelivery> ReportAsync()
        {
            await sink.DeviceStateChangedAsync(
                device.ExternalId, TestLamps.Light(brightness: 70), rawVendorPayload: null, CancellationToken.None);
            await sink.WaitForSinkFlushAsync();
            return await waking.DeliveredAsync();
        }

        await ReportAsync();
        await ReportAsync();
        var sinkStatements = world.Commands.Count;
        var siloStatements = world.SiloCommands.Count;

        var delivery = await ReportAsync();

        (delivery.Key, delivery.WaitSequence).Should().Be(($"{device.DeviceId:D}/{Brightness}", 3L));
        delivery.Variables!["value"].Should().Be(70d);
        world.Commands.Count.Should().Be(sinkStatements);
        world.SiloCommands.Count.Should().Be(siloStatements);
    }

    [Fact]
    public async Task An_availability_change_that_moves_the_device_wakes_the_waiting_run_with_the_other_sources_value()
    {
        var device = await world.SeedAsync(TestLamps.Light(brightness: 10), TestLamps.Descriptor());
        await AddSecondSourceAsync(device, brightness: 40);
        var run = new WaitingRun(Guid.NewGuid(), Brightness, 1, await world.SeedMemberAsync(SeedIds.AdministratorRoleId));
        await world.Grain(device.DeviceId).AttachAsync(run);
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        var typedFeed = new InfrastructureTypedDeviceStateFeed(Substitute.For<ILogger<InfrastructureTypedDeviceStateFeed>>());
        await using var provider = Services(notifier, typedFeed: typedFeed);
        await using var waking = await WakingAsync.StartAsync(world, typedFeed);
        await using var sink = InfrastructureDeviceEventSinkCanonicalStateTests.CreateSink(
            provider, device.PluginInstanceId, world.Clock, notifier, typedFeed: typedFeed);

        await sink.DeviceAvailabilityChangedAsync(device.ExternalId, false, CancellationToken.None);
        await sink.WaitForSinkFlushAsync();
        var delivery = await waking.DeliveredAsync();

        delivery.Variables!["value"].Should().Be(40d);
    }

    [Fact]
    public async Task A_switch_by_an_availability_report_asks_a_helper_once_and_starts_nothing_that_waits_for_a_change()
    {
        var device = await world.SeedAsync(TestLamps.Light(brightness: 10), TestLamps.Descriptor());
        await AddSecondSourceAsync(device, brightness: 40);
        await using var follower = await DeviceFollower.StartAsync(this, world.Clock, device);

        await follower.SendAsync(sink => sink.DeviceAvailabilityChangedAsync(device.ExternalId, false, CancellationToken.None));

        follower.HelperRequests.Should().Equal(follower.HelperId);
        follower.HelperRequestsAfterSwitch.Should().Equal(follower.HelperId);
        follower.StateWrites.Should().Be(0);
    }

    [Fact]
    public async Task A_state_report_that_brings_the_first_source_back_asks_a_helper_once()
    {
        var device = await world.SeedAsync(TestLamps.Light(brightness: 10), TestLamps.Descriptor(), health: SourceHealth.Offline);
        await AddSecondSourceAsync(device, brightness: 40);
        await using var follower = await DeviceFollower.StartAsync(this, world.Clock, device);

        await follower.SendAsync(sink => ReportAsync(sink, device, TestLamps.Light(brightness: 70)));

        follower.HelperRequests.Should().Equal(follower.HelperId);
        follower.HelperRequestsAfterSwitch.Should().Equal(follower.HelperId);
        follower.StateWrites.Should().Be(1);
        follower.LateHelperRequests.Should().BeEmpty();
    }

    [Fact]
    public async Task A_replayed_old_state_that_brings_the_first_source_back_asks_a_helper_once()
    {
        var device = await world.SeedAsync(TestLamps.Light(brightness: 10), TestLamps.Descriptor(), health: SourceHealth.Offline);
        await AddSecondSourceAsync(device, brightness: 40);
        await using var follower = await DeviceFollower.StartAsync(this, world.Clock, device);

        var observedAtUtc = world.Clock.UtcNow.AddMinutes(-10);

        await follower.SendAsync(sink => ReportAsync(
            sink, device, TestLamps.Light(brightness: 70) with { LastUpdateUtc = observedAtUtc }));

        follower.LateHelperRequests.Should().Equal((follower.HelperId, observedAtUtc));
        follower.HelperRequests.Should().Equal(follower.HelperId);
        follower.HelperRequestsAfterSwitch.Should().Equal(follower.HelperId);
        follower.TypedStates.Should().ContainSingle();
    }

    [Fact]
    public async Task A_switch_to_a_source_that_reported_long_ago_carries_the_time_of_that_report_to_the_helper()
    {
        var device = await world.SeedAsync(TestLamps.Light(brightness: 10), TestLamps.Descriptor());
        var reportedAtUtc = world.Clock.UtcNow.AddMinutes(-10);
        await AddSecondSourceAsync(device, brightness: 40, reportedAtUtc);
        await using var follower = await DeviceFollower.StartAsync(this, world.Clock, device);

        await follower.SendAsync(sink => sink.DeviceAvailabilityChangedAsync(device.ExternalId, false, CancellationToken.None));

        follower.LateHelperRequests.Should().Equal((follower.HelperId, reportedAtUtc));
    }

    [Fact]
    public async Task A_switch_to_a_source_that_has_just_replayed_an_old_state_carries_the_time_of_that_state_to_the_helper()
    {
        var device = await world.SeedAsync(TestLamps.Light(brightness: 10), TestLamps.Descriptor());
        var second = await AddSecondSourceAsync(device, brightness: 40);
        await using var follower = await DeviceFollower.StartAsync(this, world.Clock, device);
        var observedAtUtc = world.Clock.UtcNow.AddMinutes(-10);

        await follower.SendAsync(sink => ReportAsync(sink, second, TestLamps.Light(brightness: 70) with { LastUpdateUtc = observedAtUtc }));
        await follower.SendAsync(sink => sink.DeviceAvailabilityChangedAsync(device.ExternalId, false, CancellationToken.None));

        follower.LateHelperRequests.Should().Equal((follower.HelperId, observedAtUtc));
    }

    [Fact]
    public async Task A_late_report_without_a_typed_state_carries_its_time_to_the_helper()
    {
        var device = await world.SeedAsync(TestLamps.Light(brightness: 10), TestLamps.Descriptor());
        await using var follower = await DeviceFollower.StartAsync(this, world.Clock, device);
        var observedAtUtc = world.Clock.UtcNow.AddMinutes(-10);

        await follower.SendAsync(sink => sink.DeviceStateChangedAsync(
            device.ExternalId, """{"effect":"rainbow"}""", observedAtUtc, CancellationToken.None));

        follower.LateHelperRequests.Should().Equal((follower.HelperId, observedAtUtc));
    }

    [Fact]
    public async Task Every_report_after_the_first_source_came_back_reaches_the_typed_feed()
    {
        var device = await world.SeedAsync(TestLamps.Light(brightness: 10), TestLamps.Descriptor(), health: SourceHealth.Offline);
        await AddSecondSourceAsync(device, brightness: 40);
        await using var follower = await DeviceFollower.StartAsync(this, world.Clock, device);

        await follower.SendAsync(async sink =>
        {
            await ReportAsync(sink, device, TestLamps.Light(brightness: 70));
            await ReportAsync(sink, device, TestLamps.Light(brightness: 20));
        });

        follower.TypedBrightness.Should().Equal(70, 20);
        follower.HelperRequestsAfterSwitch.Should().Equal(follower.HelperId);
    }

    [Fact]
    public async Task A_switch_that_still_waits_when_the_plugin_stops_is_announced()
    {
        var device = await world.SeedAsync(TestLamps.Light(brightness: 10), TestLamps.Descriptor());
        await AddSecondSourceAsync(device, brightness: 40);
        var other = await world.SeedAsync(TestLamps.Light(brightness: 10), TestLamps.Descriptor(), pluginInstanceId: device.PluginInstanceId);
        var follower = await DeviceFollower.StartAsync(this, world.Clock, device);
        await using (follower)
        {
            var publishing = follower.HoldStateFeed();
            await follower.StartSendingAsync(sink => ReportAsync(sink, other, TestLamps.Light(brightness: 70)));
            await publishing.WaitAsync(TimeSpan.FromSeconds(30));
            await follower.StartSendingAsync(sink => sink.DeviceAvailabilityChangedAsync(device.ExternalId, false, CancellationToken.None));
            follower.HelperRequests.Should().BeEmpty();
        }

        follower.HelperRequestsAfterSwitch.Should().Equal(follower.HelperId);
    }

    [Fact]
    public async Task A_late_state_report_that_brings_the_first_source_back_asks_a_helper_once()
    {
        var device = await world.SeedAsync(TestLamps.Light(brightness: 10), TestLamps.Descriptor());
        await AddSecondSourceAsync(device, brightness: 40);
        var late = TestLamps.Light(brightness: 70);
        await using (var earlier = await DeviceFollower.StartAsync(this, world.Clock, device))
        {
            await earlier.SendAsync(sink => ReportAsync(
                sink, device, TestLamps.Light(brightness: 80) with { LastUpdateUtc = late.LastUpdateUtc!.Value.AddSeconds(1) }));
            await earlier.SendAsync(sink => sink.DeviceAvailabilityChangedAsync(device.ExternalId, false, CancellationToken.None));
        }

        await using var follower = await DeviceFollower.StartAsync(this, world.Clock, device);

        await follower.SendAsync(sink => ReportAsync(sink, device, late));

        follower.HelperRequests.Should().Equal(follower.HelperId);
        follower.HelperRequestsAfterSwitch.Should().Equal(follower.HelperId);
        follower.StateWrites.Should().Be(0);
    }

    [Fact]
    public async Task A_device_that_loses_its_last_working_source_tells_viewers_and_leaves_helpers_alone()
    {
        var device = await world.SeedAsync(TestLamps.Light(brightness: 10), TestLamps.Descriptor());
        await using var follower = await DeviceFollower.StartAsync(this, world.Clock, device);

        await follower.SendAsync(sink => sink.DeviceAvailabilityChangedAsync(device.ExternalId, false, CancellationToken.None));

        await follower.Viewers.Received(1).NotifyActiveSourceChangedAsync(
            new LogicalDeviceActiveSourceChangedEvent(device.DeviceId, null), Arg.Any<CancellationToken>());
        follower.HelperRequests.Should().BeEmpty();
        follower.TypedStates.Should().BeEmpty();
    }

    [Fact]
    public async Task An_attach_takes_the_value_the_active_source_holds()
    {
        var device = await world.SeedAsync(TestLamps.Light(brightness: 10), TestLamps.Descriptor());
        await AddSecondSourceAsync(device, brightness: 40);
        await world.ReportAsync(device, TestLamps.Light(brightness: 70));
        await using var provider = world.Services(world.States);
        using var views = world.IngestViews(provider);
        var waits = new DevicePropertyWaits(world.States, views, TestMatchGate.EveryDeviceVisible, NullLogger<DevicePropertyWaits>.Instance);

        var delivery = await waits.AttachAsync(
            device.DeviceId, new WaitingRun(Guid.NewGuid(), Brightness, 2, Guid.NewGuid()));

        delivery!.Variables!["value"].Should().Be(70d);
    }

    private static Task ReportAsync(InfrastructureDeviceEventSink sink, SeededDevice device, CanonicalDevice state) =>
        sink.DeviceStateChangedAsync(device.ExternalId, state, rawVendorPayload: null, CancellationToken.None);

    private sealed class DeviceFollower : IAsyncDisposable
    {
        private readonly HelperGraphTestState graph = new();
        private readonly RecordingHelperRequests requests = new();
        private readonly ConcurrentQueue<TypedDeviceSnapshot> typedStates = new();
        private readonly ConcurrentQueue<double?> typedBrightness = new();
        private int stateWrites;
        private TaskCompletionSource? held;
        private HelperReevaluationDispatcher dispatcher = null!;
        private ServiceProvider provider = null!;
        private InfrastructureDeviceEventSink sink = null!;

        public Guid HelperId { get; } = Guid.NewGuid();

        public ILogicalDeviceRealtimeNotifier Viewers { get; } = Substitute.For<ILogicalDeviceRealtimeNotifier>();

        public IReadOnlyCollection<Guid> HelperRequests => requests.Requested;

        public IReadOnlyCollection<Guid> HelperRequestsAfterSwitch => requests.RequestedAfterSwitch;

        public IReadOnlyCollection<(Guid HelperId, DateTimeOffset ReportedAtUtc)> LateHelperRequests => requests.Late;

        public IReadOnlyCollection<TypedDeviceSnapshot> TypedStates => typedStates;

        public IReadOnlyCollection<double?> TypedBrightness => typedBrightness;

        public int StateWrites => Volatile.Read(ref stateWrites);

        public static async Task<DeviceFollower> StartAsync(LiveSinkPublishTests tests, TestClock clock, SeededDevice device)
        {
            var follower = new DeviceFollower();
            follower.graph.Name(device.DeviceId, device.Name);
            follower.graph.SetDependencies(follower.HelperId, [$"device:{device.Name}:{Brightness}"]);
            var stateFeed = new InfrastructureDeviceStateFeed(Substitute.For<ILogger<InfrastructureDeviceStateFeed>>());
            stateFeed.Subscribe(async (_, cancellationToken) =>
            {
                Interlocked.Increment(ref follower.stateWrites);
                if (follower.held is { } publishing)
                {
                    publishing.TrySetResult();
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }
            });
            var typedFeed = new InfrastructureTypedDeviceStateFeed(Substitute.For<ILogger<InfrastructureTypedDeviceStateFeed>>());
            typedFeed.SubscribeCanonical((snapshot, state, _, _) =>
            {
                follower.typedStates.Enqueue(snapshot);
                follower.typedBrightness.Enqueue((double?)state[Brightness]?.Number);
                return Task.CompletedTask;
            });
            follower.dispatcher = new HelperReevaluationDispatcher(
                stateFeed, follower.graph.Graphs, follower.requests, TestHelperMetrics.Create(), clock,
                Options.Create(new AutomationFreshnessOptions()), Options.Create(new TelemetryIngestOptions()),
                NullLogger<HelperReevaluationDispatcher>.Instance);
            await follower.dispatcher.StartAsync(CancellationToken.None);
            var notifier = Substitute.For<IDeviceRealtimeNotifier>();
            follower.provider = tests.Services(
                notifier, typedFeed: typedFeed, viewers: follower.Viewers, graphs: follower.graph.Graphs, helpers: follower.requests);
            follower.sink = InfrastructureDeviceEventSinkCanonicalStateTests.CreateSink(
                follower.provider, device.PluginInstanceId, clock, notifier, stateFeed, typedFeed);
            return follower;
        }

        public Task HoldStateFeed()
        {
            held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return held.Task;
        }

        public Task StartSendingAsync(Func<InfrastructureDeviceEventSink, Task> report) => report(sink);

        public async Task SendAsync(Func<InfrastructureDeviceEventSink, Task> report)
        {
            await report(sink);
            await sink.WaitForSinkFlushAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await sink.DisposeAsync();
            await dispatcher.StopAsync(CancellationToken.None);
            await provider.DisposeAsync();
        }
    }

    private async Task<SeededDevice> AddSecondSourceAsync(SeededDevice device, int brightness, DateTimeOffset? reportedAtUtc = null)
    {
        await using var database = world.Database();
        var logical = await database.LogicalDevices.Include(found => found.Sources).SingleAsync(found => found.Id == device.DeviceId);
        var source = new DeviceSource(
            device.PluginInstanceId, Guid.NewGuid().ToString("N"), nameof(DeviceType.Light), "1.0", DeviceRows.Start);
        logical.AttachSource(source, DeviceRows.Start);
        database.DeviceSources.Add(source);
        logical.RecordSourceHealth(source.Id, SourceHealth.Online, DeviceRows.Start);
        database.DeviceCurrentStates.Add(new DeviceCurrentState(
            source.Id,
            null,
            reportedAtUtc ?? DeviceRows.Start,
            reportedAtUtc ?? DeviceRows.Start,
            JsonDocument.Parse(LiveDeviceWorld.Json(TestLamps.Light(brightness: brightness))),
            capabilityDescriptorJson: JsonDocument.Parse(LiveDeviceWorld.Json(TestLamps.Descriptor()))));
        await database.SaveChangesAsync();
        return device with { SourceId = source.Id, ExternalId = source.ExternalId };
    }

    private sealed class WakingAsync : IAsyncDisposable
    {
        private readonly Channel<WorkflowRunDelivery> delivered = Channel.CreateUnbounded<WorkflowRunDelivery>();
        private readonly WorkflowRunCalls calls = new(
            TimeProvider.System, Options.Create(new WorkflowRunGrainOptions()), NullLogger<WorkflowRunCalls>.Instance);
        private ReeveDbContext database = null!;
        private ServiceProvider authorization = null!;
        private WorkflowRunPropertyWakeFeed feed = null!;

        public static async Task<WakingAsync> StartAsync(LiveDeviceWorld world, InfrastructureTypedDeviceStateFeed typedFeed)
        {
            var waking = new WakingAsync();
            var grain = Substitute.For<IWorkflowRunGrain>();
            grain.Deliver(Arg.Any<WorkflowRunDelivery>()).Returns(call =>
            {
                waking.delivered.Writer.TryWrite(call.Arg<WorkflowRunDelivery>());
                return Task.CompletedTask;
            });
            var grains = Substitute.For<IGrainFactory>();
            grains.GetGrain<IWorkflowRunGrain>(Arg.Any<Guid>(), Arg.Any<string?>()).Returns(grain);
            var cluster = Substitute.For<IBackendCluster>();
            cluster.Grains.Returns(grains);
            waking.database = world.Database();
            var services = new ServiceCollection();
            services.AddSingleton<IAuthorizationService>(new AuthorizationService(
                waking.database, AccessViews.Of(AccessViews.Read(waking.database)), HomeConfigs.Default, world.Clock));
            waking.authorization = services.BuildServiceProvider();
            waking.feed = new WorkflowRunPropertyWakeFeed(
                typedFeed,
                new WorkflowRunWaker(
                    Substitute.For<IMachineRunStore>(), cluster, waking.calls, NullLogger<WorkflowRunWaker>.Instance),
                new WorkflowOwnerDeviceView(
                    waking.authorization.GetRequiredService<IServiceScopeFactory>(),
                    NullLogger<WorkflowOwnerDeviceView>.Instance),
                NullLogger<WorkflowRunPropertyWakeFeed>.Instance);
            await waking.feed.StartAsync(CancellationToken.None);
            return waking;
        }

        public Task<WorkflowRunDelivery> DeliveredAsync() =>
            delivered.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));

        public async ValueTask DisposeAsync()
        {
            await feed.StopAsync(CancellationToken.None);
            calls.Dispose();
            await authorization.DisposeAsync();
            await database.DisposeAsync();
        }
    }

    private async Task<double> BrightnessOfRowAsync(SeededDevice device)
    {
        using var typed = JsonDocument.Parse((await world.RowAsync(device.SourceId))!.TypedJson!);
        return typed.RootElement.GetProperty("brightness").GetDouble();
    }

    private sealed class OneSilentDevice(ILiveDeviceStates answering, ILiveDeviceStates unanswering, Guid silentDeviceId)
        : ILiveDeviceStates
    {
        private volatile bool silent = true;

        public bool Silent
        {
            set => silent = value;
        }

        public Task<IReadOnlyDictionary<Guid, DeviceReading>> ReadAsync(
            IReadOnlyCollection<AskedDevice> devices, CancellationToken cancellationToken) =>
            answering.ReadAsync(devices, cancellationToken);

        public Task<IReadOnlyList<DeviceReportAnswer>> ReportAsync(
            Guid logicalDeviceId, IReadOnlyList<DeviceReport> reports, CancellationToken cancellationToken) =>
            (silent && logicalDeviceId == silentDeviceId ? unanswering : answering)
                .ReportAsync(logicalDeviceId, reports, cancellationToken);

        public UnwrittenDeviceStates Unwritten() => answering.Unwritten();

        public Task AcceptedAsync(Guid logicalDeviceId, AcceptedDeviceCommand command) =>
            answering.AcceptedAsync(logicalDeviceId, command);

        public Task FinishedAsync(Guid logicalDeviceId, FinishedDeviceCommand command) =>
            answering.FinishedAsync(logicalDeviceId, command);

        public Task<IReadOnlyList<HeldSourceState>> AttachAsync(Guid logicalDeviceId, WaitingRun run) =>
            answering.AttachAsync(logicalDeviceId, run);

        public Task DetachAsync(Guid logicalDeviceId, Guid executionId, long waitSequence) =>
            answering.DetachAsync(logicalDeviceId, executionId, waitSequence);

        public Task ResetAsync(IReadOnlyCollection<Guid> logicalDeviceIds) => answering.ResetAsync(logicalDeviceIds);
    }

    private ServiceProvider Services(
        IDeviceRealtimeNotifier notifier,
        ILiveDeviceStates? states = null,
        InfrastructureTypedDeviceStateFeed? typedFeed = null,
        ILogicalDeviceRealtimeNotifier? viewers = null,
        HelperGraphs? graphs = null,
        IHelperEvaluationRequests? helpers = null) =>
        world.InvalidatingServices(services =>
        {
            if (states is not null)
            {
                services.AddSingleton(states);
            }

            services.AddSingleton(notifier);
            services.AddSingleton(viewers ?? new NoOpLogicalDeviceRealtimeNotifier());
            services.AddActiveSourceSwitches(typedFeed, graphs, helpers);
            services.AddSingleton(Substitute.For<IDeviceViewerSnapshotProvider>());
            services.AddScoped<IPluginDeviceRuntimeService, PluginDeviceRuntimeService>();
            services.AddSingleton(Substitute.For<IHelperDeviceRenameHandler>());
            services.AddSingleton<TelemetryLastValues>();
        });
}
