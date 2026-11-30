using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Infrastructure.Cameras.Motion;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cameras.Motion;

public sealed class MotionEdgePublisherTests
{
    private static readonly Guid Camera = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000001");
    private static readonly Guid Stretch = Guid.Parse("cccccccc-0000-0000-0000-000000000001");
    private static readonly DateTimeOffset Instant = new DateTimeOffset(2026, 10, 10, 12, 0, 0, TimeSpan.Zero).AddTicks(1_234_567);

    private readonly List<DeviceEventSnapshot> feed = [];
    private readonly List<DeviceEventOccurredEvent> pushed = [];
    private readonly MotionEdgePublisher publisher;
    private readonly IDeviceRealtimeNotifier notifier = Substitute.For<IDeviceRealtimeNotifier>();

    public MotionEdgePublisherTests()
    {
        notifier.NotifyDeviceEventOccurredAsync(Arg.Do<DeviceEventOccurredEvent>(pushed.Add), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        var services = new ServiceCollection().AddSingleton(notifier).BuildServiceProvider();
        var events = new InfrastructureDeviceEventFeed(NullLogger<InfrastructureDeviceEventFeed>.Instance);
        events.Subscribe((snapshot, _) =>
        {
            feed.Add(snapshot);
            return Task.CompletedTask;
        });
        publisher = new MotionEdgePublisher(
            new DeviceEventEdgePublisher(events, services.GetRequiredService<IServiceScopeFactory>(), NullLogger.Instance, "test"));
    }

    [Fact]
    public async Task A_started_edge_is_published_to_the_feed_and_the_push_at_whole_milliseconds()
    {
        await publisher.PublishStartedAsync(Camera, Stretch, Instant, default);

        var snapshot = feed.Should().ContainSingle().Subject;
        snapshot.EventType.Should().Be(DeviceEventTypeTokens.CameraMotionStarted);
        snapshot.EventId.Should().Be(Stretch.ToString("N"));
        snapshot.ObservedAtUtc.Should().Be(DateTimeOffset.FromUnixTimeMilliseconds(Instant.ToUnixTimeMilliseconds()));
        pushed.Should().ContainSingle().Which.OccurredAtUtc.Should().Be(snapshot.ObservedAtUtc);
    }

    [Fact]
    public async Task A_started_edge_whose_push_fails_after_the_feed_took_it_says_it_was_announced()
    {
        notifier.NotifyDeviceEventOccurredAsync(default!, default).ReturnsForAnyArgs(Task.FromException(new InvalidOperationException("push failed")));

        var publish = () => publisher.PublishStartedAsync(Camera, Stretch, Instant, default);

        await publish.Should().ThrowAsync<MotionStartAnnouncedException>();
        feed.Should().ContainSingle();
    }

    [Fact]
    public async Task An_instant_the_ledger_stored_in_milliseconds_gives_the_same_edge_as_the_original_instant()
    {
        var stored = DateTimeOffset.FromUnixTimeMilliseconds(Instant.ToUnixTimeMilliseconds());

        await publisher.PublishStartedAsync(Camera, Stretch, Instant, default);
        await publisher.PublishStartedAsync(Camera, Stretch, stored, default);
        await publisher.PublishStoppedAsync(Camera, Stretch, Instant, default);
        await publisher.PublishStoppedAsync(Camera, Stretch, stored, default);

        feed.Select(snapshot => (snapshot.EventType, snapshot.EventId, snapshot.ObservedAtUtc)).Should().HaveCount(4);
        feed.Take(2).Select(snapshot => snapshot.ObservedAtUtc).Distinct().Should().ContainSingle();
        feed.Skip(2).Select(snapshot => snapshot.ObservedAtUtc).Distinct().Should().ContainSingle();
    }
}
