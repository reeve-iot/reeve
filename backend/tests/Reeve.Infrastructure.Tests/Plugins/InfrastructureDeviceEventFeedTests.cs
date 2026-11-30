using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Contracts;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public class InfrastructureDeviceEventFeedTests
{
    private readonly ILogger<InfrastructureDeviceEventFeed> _logger = Substitute.For<ILogger<InfrastructureDeviceEventFeed>>();
    private readonly InfrastructureDeviceEventFeed _feed;

    public InfrastructureDeviceEventFeedTests()
    {
        _feed = new InfrastructureDeviceEventFeed(_logger);
    }

    private static DeviceEventSnapshot MakeSnapshot(string eventType = DeviceEventTypeTokens.ButtonSingleClick) =>
        new(Guid.NewGuid(), eventType, new DeviceEventPayload(ButtonIndex: 0), DateTimeOffset.UtcNow);

    [Fact]
    public async Task PublishAsync_DeliversToAllSubscribedHandlers()
    {
        var snapshot = MakeSnapshot();
        var received1 = new List<DeviceEventSnapshot>();
        var received2 = new List<DeviceEventSnapshot>();

        Func<DeviceEventSnapshot, CancellationToken, Task> h1 = (s, _) => { received1.Add(s); return Task.CompletedTask; };
        Func<DeviceEventSnapshot, CancellationToken, Task> h2 = (s, _) => { received2.Add(s); return Task.CompletedTask; };

        _feed.Subscribe(h1);
        _feed.Subscribe(h2);

        await _feed.PublishAsync(snapshot, CancellationToken.None);

        received1.Should().ContainSingle().Which.Should().BeSameAs(snapshot);
        received2.Should().ContainSingle().Which.Should().BeSameAs(snapshot);
    }

    [Fact]
    public async Task PublishAsync_AfterUnsubscribe_DoesNotDeliverToRemovedHandler()
    {
        var snapshot = MakeSnapshot();
        var callCount = 0;

        Func<DeviceEventSnapshot, CancellationToken, Task> handler = (_, _) => { callCount++; return Task.CompletedTask; };

        _feed.Subscribe(handler);
        _feed.Unsubscribe(handler);

        await _feed.PublishAsync(snapshot, CancellationToken.None);

        callCount.Should().Be(0, because: "unsubscribed handler must not receive events");
    }

    [Fact]
    public async Task PublishAsync_WhenOneHandlerThrows_ContinuesToCallOtherHandlers()
    {
        var snapshot = MakeSnapshot();
        var secondHandlerCalled = false;

        Func<DeviceEventSnapshot, CancellationToken, Task> throwing = (_, _) => throw new InvalidOperationException("boom");
        Func<DeviceEventSnapshot, CancellationToken, Task> ok = (_, _) => { secondHandlerCalled = true; return Task.CompletedTask; };

        _feed.Subscribe(throwing);
        _feed.Subscribe(ok);

        var act = async () => await _feed.PublishAsync(snapshot, CancellationToken.None);
        await act.Should().NotThrowAsync(because: "handler errors must be swallowed so all subscribers still fire");

        secondHandlerCalled.Should().BeTrue(because: "non-throwing handler must still be called after a sibling throws");
    }

    [Fact]
    public async Task PublishAsync_SubscribeSameHandlerTwice_DeliverOnce()
    {
        var snapshot = MakeSnapshot();
        var callCount = 0;
        Func<DeviceEventSnapshot, CancellationToken, Task> handler = (_, _) => { callCount++; return Task.CompletedTask; };

        _feed.Subscribe(handler);
        _feed.Subscribe(handler);

        await _feed.PublishAsync(snapshot, CancellationToken.None);

        callCount.Should().Be(1, because: "ConcurrentDictionary deduplicates by reference: subscribing the same delegate twice must not double-fire");
    }

    [Fact]
    public async Task PublishAsync_WithNoSubscribers_CompletesWithoutError()
    {
        var snapshot = MakeSnapshot();
        var act = async () => await _feed.PublishAsync(snapshot, CancellationToken.None);
        await act.Should().NotThrowAsync(because: "publishing to an empty feed must be a no-op");
    }
}
