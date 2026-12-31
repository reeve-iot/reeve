using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Automations.Matching;
using Reeve.Infrastructure.BabyMonitor;
using Reeve.Infrastructure.Cameras.Motion;
using Reeve.Infrastructure.Tests.Cluster;
using Reeve.Infrastructure.Persistence;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class InfrastructureDeviceEventSinkMotionTests
{
    private static readonly Guid CameraId = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000001");
    private static readonly DateTimeOffset Observed = new(2026, 10, 10, 12, 0, 0, TimeSpan.Zero);

    private sealed class Harness : IAsyncDisposable
    {
        public ICameraMotionGate Gate { get; } = Substitute.For<ICameraMotionGate>();

        public IBabyMonitorListeningIngest Listening { get; } = Substitute.For<IBabyMonitorListeningIngest>();

        public IDeviceRealtimeNotifier Notifier { get; } = Substitute.For<IDeviceRealtimeNotifier>();

        public List<DeviceEventSnapshot> Feed { get; } = [];

        public int HistoryWrites { get; private set; }

        public InfrastructureDeviceEventSink Sink { get; }

        public InfrastructureDeviceEventFeed EventFeed { get; }

        public Harness(string deviceType = DeviceTypes.Camera)
        {
            var runtime = Substitute.For<IPluginDeviceRuntimeService>();
            var sourceId = Guid.NewGuid();
            runtime.FindByExternalIdAsync(Arg.Any<Guid>(), "0xcamera", Arg.Any<CancellationToken>())
                .Returns(new PluginDeviceRuntimeResolution(CameraId, sourceId, "0xcamera", false, false));

            var clock = new TestClock(Observed);
            var source = new DeviceSourceFacts(sourceId, Guid.NewGuid(), "0xcamera", deviceType, SourceHealth.Online, 0, null);
            var ingestViews = new DeviceIngestViewCache(
                (_, _) => Task.FromResult<DeviceIngestView?>(new DeviceIngestView
                {
                    Id = CameraId,
                    DeviceType = deviceType,
                    RetiredAtUtc = null,
                    FreshnessTtlSecondsOverride = null,
                    Sources = [source],
                    ActiveSource = source,
                    OutboundActiveDescriptor = null,
                }),
                clock,
                new FakeClusterBus(),
                new DeviceIngestViewPending(),
                new FakeDeviceView());
            var provider = Substitute.For<IServiceProvider>();
            provider.GetService(typeof(IPluginDeviceRuntimeService)).Returns(runtime);
            provider.GetService(typeof(IDeviceRealtimeNotifier)).Returns(Notifier);
            provider.GetService(typeof(ICameraMotionGate)).Returns(Gate);
            provider.GetService(typeof(IBabyMonitorListeningIngest)).Returns(Listening);
            provider.GetService(typeof(DeviceIngestViewCache)).Returns(ingestViews);
            provider.GetService(typeof(Reeve.Infrastructure.Devices.Grains.ILiveDeviceStates))
                .Returns(new Reeve.Tests.Shared.FakeLiveDeviceStates());
            provider.GetService(typeof(ReeveDbContext)).Returns(_ =>
            {
                HistoryWrites++;
                throw new InvalidOperationException("persistence unavailable");
            });

            var scope = Substitute.For<IServiceScope>();
            scope.ServiceProvider.Returns(provider);
            var scopeFactory = Substitute.For<IServiceScopeFactory>();
            scopeFactory.CreateScope().Returns(scope);

            var feed = EventFeed = new InfrastructureDeviceEventFeed(Substitute.For<ILogger<InfrastructureDeviceEventFeed>>());
            feed.Subscribe((snapshot, _) =>
            {
                Feed.Add(snapshot);
                return Task.CompletedTask;
            });

            Sink = new InfrastructureDeviceEventSink(
                Guid.NewGuid(),
                scopeFactory,
                ingestViews,
                new InfrastructureDeviceStateFeed(Substitute.For<ILogger<InfrastructureDeviceStateFeed>>()),
                new InfrastructureTypedDeviceStateFeed(Substitute.For<ILogger<InfrastructureTypedDeviceStateFeed>>()),
                feed,
                clock,
                Substitute.For<ILogger<InfrastructureDeviceEventSink>>());
        }

        public ValueTask DisposeAsync() => Sink.DisposeAsync();

        public static DeviceEventOccurredEvent Event(string type) =>
            new(Guid.Empty, type, new DeviceEventPayload(), Observed);

        public void ShouldHavePublishedNothing()
        {
            Feed.Should().BeEmpty();
            HistoryWrites.Should().Be(0);
            Notifier.ReceivedCalls().Should().BeEmpty();
        }
    }

    [Fact]
    public async Task An_owners_heartbeat_goes_to_the_gate_and_is_never_published()
    {
        await using var h = new Harness();

        await h.Sink.DeviceEventOccurredAsync(
            "0xcamera", Harness.Event(DeviceEventTypeTokens.CameraMotionDetected), observedAtUtc: Observed.AddSeconds(-1));

        await h.Gate.Received(1).OnHeartbeatAsync(CameraId, DeviceTypes.Camera, Observed.AddSeconds(-1), Arg.Any<CancellationToken>());
        h.ShouldHavePublishedNothing();
    }

    [Fact]
    public async Task A_contributed_heartbeat_goes_to_the_gate_and_is_never_published()
    {
        await using var h = new Harness();

        await ((IContributedDeviceEventSink)h.Sink).ContributeEventOntoDeviceAsync(
            CameraId, Harness.Event(DeviceEventTypeTokens.CameraMotionDetected), Observed, CancellationToken.None);

        await h.Gate.Received(1).OnHeartbeatAsync(CameraId, DeviceTypes.Camera, Observed, Arg.Any<CancellationToken>());
        h.ShouldHavePublishedNothing();
    }

    [Fact]
    public async Task A_sign_that_somebody_listens_goes_to_the_baby_monitor_and_is_never_published()
    {
        await using var h = new Harness();
        var heard = new DeviceEventOccurredEvent(
            Guid.Empty, DeviceEventTypeTokens.CameraListening, new DeviceEventPayload { SoundClass = "crying" }, Observed);

        await ((IContributedDeviceEventSink)h.Sink).ContributeEventOntoDeviceAsync(CameraId, heard, Observed, CancellationToken.None);

        await h.Listening.Received(1).OnListeningAsync(CameraId, "crying", Arg.Any<CancellationToken>());
        h.ShouldHavePublishedNothing();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_any_event_trigger_on_the_camera_never_fires_on_a_heartbeat_but_does_on_each_edge(bool contributed)
    {
        await using var h = new Harness();
        var fires = new List<string?>();
        var trigger = new DeviceEventMatcher(new Dictionary<string, string>());
        h.EventFeed.Subscribe((report, _) =>
        {
            if (trigger.Match(report) is { } match) fires.Add((string?)match.Payload!["eventType"]);
            return Task.CompletedTask;
        });

        for (var beat = 0; beat < 5; beat++)
        {
            if (contributed)
            {
                await ((IContributedDeviceEventSink)h.Sink).ContributeEventOntoDeviceAsync(
                    CameraId, Harness.Event(DeviceEventTypeTokens.CameraMotionDetected), Observed, CancellationToken.None);
            }
            else
            {
                await h.Sink.DeviceEventOccurredAsync(
                    "0xcamera", Harness.Event(DeviceEventTypeTokens.CameraMotionDetected), observedAtUtc: Observed);
            }
        }

        fires.Should().BeEmpty(because: "a heartbeat reaches the gate and never the feed, so no 2 s tick wakes an any-event trigger");

        await h.EventFeed.PublishAsync(
            new DeviceEventSnapshot(CameraId, DeviceEventTypeTokens.CameraMotionStarted, new DeviceEventPayload { EventId = "s" }, Observed),
            CancellationToken.None);
        await h.EventFeed.PublishAsync(
            new DeviceEventSnapshot(CameraId, DeviceEventTypeTokens.CameraMotionStopped, new DeviceEventPayload { EventId = "s" }, Observed),
            CancellationToken.None);

        fires.Should().Equal(DeviceEventTypeTokens.CameraMotionStarted, DeviceEventTypeTokens.CameraMotionStopped);
    }

    [Fact]
    public async Task The_gate_is_told_the_type_of_the_device_the_heartbeat_lands_on()
    {
        await using var h = new Harness(deviceType: DeviceTypes.Switch);

        await h.Sink.DeviceEventOccurredAsync("0xcamera", Harness.Event(DeviceEventTypeTokens.CameraMotionDetected), observedAtUtc: Observed);

        await h.Gate.Received(1).OnHeartbeatAsync(CameraId, DeviceTypes.Switch, Observed, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(DeviceEventTypeTokens.CameraMotionStarted)]
    [InlineData(DeviceEventTypeTokens.CameraMotionStopped)]
    public async Task An_owner_cannot_send_the_edges_the_host_publishes(string edge)
    {
        await using var h = new Harness();

        await h.Sink.DeviceEventOccurredAsync("0xcamera", Harness.Event(edge), observedAtUtc: Observed);

        await h.Gate.DidNotReceiveWithAnyArgs().OnHeartbeatAsync(default, default, default, default);
        h.ShouldHavePublishedNothing();
    }

    [Theory]
    [InlineData(DeviceEventTypeTokens.CameraMotionStarted)]
    [InlineData(DeviceEventTypeTokens.CameraMotionStopped)]
    public async Task A_contributor_cannot_send_the_edges_the_host_publishes(string edge)
    {
        await using var h = new Harness();

        await ((IContributedDeviceEventSink)h.Sink).ContributeEventOntoDeviceAsync(
            CameraId, Harness.Event(edge), Observed, CancellationToken.None);

        h.ShouldHavePublishedNothing();
    }

    [Fact]
    public async Task Any_other_event_still_reaches_the_feed_and_the_push_and_never_the_gate()
    {
        await using var h = new Harness();

        await h.Sink.DeviceEventOccurredAsync("0xcamera", Harness.Event(DeviceEventTypeTokens.CameraObjectDetected));

        h.Feed.Should().ContainSingle();
        await h.Notifier.Received(1).NotifyDeviceEventOccurredAsync(Arg.Any<DeviceEventOccurredEvent>(), Arg.Any<CancellationToken>());
        await h.Gate.DidNotReceiveWithAnyArgs().OnHeartbeatAsync(default, default, default, default);
    }
}
