using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Tests.Integrations.MatterBridge;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cluster;

public sealed class MatterBridgeButtonPressRelayTests
{
    private static MatterBridgeButtonPress Press(int button = 2) =>
        new(Guid.NewGuid(), button, DateTimeOffset.UnixEpoch, "event:key", Guid.NewGuid());

    private static MatterBridgeButtonPressRelay RelayFor(MatterBridgeCrossReplicaTests.FakeClusterBroker broker, string replica) =>
        new(broker.BusFor(replica), NullLogger<MatterBridgeButtonPressRelay>.Instance);

    [Fact]
    public async Task A_press_from_another_replica_reaches_the_subscriber_with_its_fields_and_counts_a_receiver()
    {
        var broker = new MatterBridgeCrossReplicaTests.FakeClusterBroker();
        var holder = RelayFor(broker, "holder");
        var sender = RelayFor(broker, "sender");
        var received = new List<MatterBridgeButtonPress>();
        using var subscription = holder.Subscribe((press, _) => { received.Add(press); return Task.CompletedTask; });
        var press = Press();

        (await sender.TryPublishAsync(press)).Should().BeTrue();

        received.Should().ContainSingle().Which.Should().BeEquivalentTo(press);
    }

    [Fact]
    public async Task A_replicas_own_press_does_not_reach_its_own_subscriber()
    {
        var broker = new MatterBridgeCrossReplicaTests.FakeClusterBroker();
        var relay = RelayFor(broker, "only");
        var received = 0;
        using var subscription = relay.Subscribe((_, _) => { received++; return Task.CompletedTask; });

        (await relay.TryPublishAsync(Press())).Should().BeFalse("nobody else holds a subscription");

        received.Should().Be(0);
    }

    [Fact]
    public async Task Publishing_with_no_subscriber_anywhere_reports_no_receiver()
    {
        var broker = new MatterBridgeCrossReplicaTests.FakeClusterBroker();

        (await RelayFor(broker, "sender").TryPublishAsync(Press())).Should().BeFalse();
    }

    [Fact]
    public async Task Disposing_the_subscription_removes_it_from_the_bus()
    {
        var broker = new MatterBridgeCrossReplicaTests.FakeClusterBroker();
        var holder = RelayFor(broker, "holder");
        var received = 0;
        var subscription = holder.Subscribe((_, _) => { received++; return Task.CompletedTask; });
        broker.SubscriptionCount.Should().Be(1);

        subscription.Dispose();

        broker.SubscriptionCount.Should().Be(0);
        (await RelayFor(broker, "sender").TryPublishAsync(Press())).Should().BeFalse();
        received.Should().Be(0);
    }

    [Fact]
    public async Task A_subscriber_that_throws_does_not_fail_the_publisher()
    {
        var broker = new MatterBridgeCrossReplicaTests.FakeClusterBroker();
        using var subscription = RelayFor(broker, "holder").Subscribe((_, _) => throw new InvalidOperationException("boom"));

        (await RelayFor(broker, "sender").TryPublishAsync(Press())).Should().BeTrue();
    }
}
