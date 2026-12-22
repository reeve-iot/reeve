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
    private static readonly DateTimeOffset Instant = new(2026, 10, 10, 12, 0, 0, TimeSpan.Zero);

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

    [Theory]
    [InlineData(true, DeviceEventTypeTokens.CameraMotionStarted)]
    [InlineData(false, DeviceEventTypeTokens.CameraMotionStopped)]
    public async Task An_edge_reaches_the_feed_and_the_push_with_the_stretch_id_as_event_id(bool started, string eventType)
    {
        await publisher.PublishAsync(Camera, new MotionEdge(Stretch, started, Instant), CancellationToken.None);

        var snapshot = feed.Should().ContainSingle().Subject;
        snapshot.LogicalDeviceId.Should().Be(Camera);
        snapshot.EventType.Should().Be(eventType);
        snapshot.EventId.Should().Be(Stretch.ToString("N"));
        snapshot.ObservedAtUtc.Should().Be(Instant);
        pushed.Should().ContainSingle().Which.OccurredAtUtc.Should().Be(Instant);
    }
}
