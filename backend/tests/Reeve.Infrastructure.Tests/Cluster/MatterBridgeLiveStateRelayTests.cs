using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Tests.Integrations.MatterBridge;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cluster;

public sealed class MatterBridgeLiveStateRelayTests
{
    [Fact]
    public async Task Publishes_to_other_replica_and_removes_bus_subscription_after_last_handler_leaves()
    {
        var broker = new MatterBridgeCrossReplicaTests.FakeClusterBroker();
        using var a = new MatterBridgeLiveStateRelay(broker.BusFor("a"), NullLogger<MatterBridgeLiveStateRelay>.Instance);
        using var b = new MatterBridgeLiveStateRelay(broker.BusFor("b"), NullLogger<MatterBridgeLiveStateRelay>.Instance);
        MatterBridgeLiveState? receivedA = null;
        MatterBridgeLiveState? receivedB = null;
        var subA = a.Subscribe((state, _) => { receivedA = state; return Task.CompletedTask; });
        var subB = b.Subscribe((state, _) => { receivedB = state; return Task.CompletedTask; });
        broker.SubscriptionCount.Should().Be(2);

        var map = new Dictionary<string, CanonicalCapabilityStateValue?>
        {
            ["light.on"] = new(CapabilityKind.Toggle, Toggle: true),
            ["light.level"] = new(CapabilityKind.Number, Number: 0.42),
            ["light.label"] = new(CapabilityKind.Text, Text: "soft white"),
            ["light.color"] = new(CapabilityKind.Color, Color: new ColorValue(10, 20, 30, White: 4)),
            ["light.modes"] = new(CapabilityKind.TokenSet) { Tokens = ["calm", "reading"] },
            ["light.offline"] = null,
        };
        var sent = new MatterBridgeLiveState(Guid.NewGuid(), Guid.NewGuid(), 1, true, DateTimeOffset.UnixEpoch, map);
        await b.TryPublishAsync(sent);

        receivedA.Should().NotBeNull();
        CanonicalStateEquality.AreSame(map, receivedA!.CanonicalState).Should().BeTrue();
        receivedB.Should().BeNull();

        subA.Dispose();
        broker.SubscriptionCount.Should().Be(1);
        var rejoined = a.Subscribe((state, _) => { receivedA = state; return Task.CompletedTask; });
        broker.SubscriptionCount.Should().Be(2);
        receivedA = null;
        await b.TryPublishAsync(sent);
        receivedA.Should().NotBeNull();
        rejoined.Dispose();
        subB.Dispose();
        broker.SubscriptionCount.Should().Be(0);
    }

    [Fact]
    public async Task Over_cap_message_is_dropped_without_publishing()
    {
        var broker = new MatterBridgeCrossReplicaTests.FakeClusterBroker();
        var logger = new CapturingLogger<MatterBridgeLiveStateRelay>();
        using var relay = new MatterBridgeLiveStateRelay(broker.BusFor("a"), logger);
        var state = new MatterBridgeLiveState(Guid.NewGuid(), Guid.NewGuid(), 1, true, DateTimeOffset.UtcNow,
            new Dictionary<string, CanonicalCapabilityStateValue?>
            {
                ["large"] = new(CapabilityKind.Text, Text: new string('x', 70_000)),
            });

        (await relay.TryPublishAsync(state)).Should().BeFalse();
        broker.PublishCount.Should().Be(0);
        logger.Levels.Should().Contain(LogLevel.Warning);
    }

    private sealed class CapturingLogger<T> : Microsoft.Extensions.Logging.ILogger<T>
    {
        public List<LogLevel> Levels { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Levels.Add(logLevel);
    }
}
