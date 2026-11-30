using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Mqtt;
using Reeve.PluginAbstractions.Mqtt;
using static Reeve.Infrastructure.IntegrationTests.Plugins.Mqtt.MqttConnectionTestSupport;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Mqtt;

public sealed class MqttConnectionWireTests : IAsyncLifetime
{
    private readonly MosquittoBrokerFixture _broker = new();

    public ValueTask InitializeAsync() => _broker.InitializeAsync();

    public ValueTask DisposeAsync() => _broker.DisposeAsync();

    [Fact]
    public async Task Subscribe_then_publish_delivers_exact_payload_to_handler()
    {
        const string topic = "sh-it/roundtrip/state";
        const string payload = "hello-from-the-wire";

        await using var connection = CreateConnection(_broker, role: "roundtrip", instanceId: Guid.NewGuid());
        var handler = new RecordingHandler();

        await ConnectAndWaitAsync(connection);
        await connection.SubscribeAsync(
            new MqttSubscription(topic, MqttReliability.AtLeastOnce, MqttConsumeMode.Broadcast, handler.Handler),
            CancellationToken.None);

        await connection.PublishAsync(
            new MqttOutboundMessage(topic, payload, MqttReliability.AtLeastOnce),
            CancellationToken.None);

        await PollUntilAsync(() => handler.Count >= 1, DeliveryBudget,
            "handler never received the published message");

        handler.Messages.Should().ContainSingle();
        handler.Messages[0].Topic.Should().Be(topic, "the broker delivers the real topic");
        handler.Messages[0].Payload.Should().Be(payload, "the exact UTF-8 body must round-trip unchanged");
    }

    [Fact]
    public async Task SharedAcrossReplicas_round_robins_each_message_to_exactly_one_replica()
    {
        const string role = "shard";
        const string topic = "sh-it/shard/state";
        const int messageCount = 20;

        await using var replicaA = CreateConnection(_broker, role, instanceId: Guid.NewGuid());
        await using var replicaB = CreateConnection(_broker, role, instanceId: Guid.NewGuid());
        var handlerA = new RecordingHandler();
        var handlerB = new RecordingHandler();

        await ConnectAndWaitAsync(replicaA);
        await ConnectAndWaitAsync(replicaB);

        var shared = new Func<RecordingHandler, MqttSubscription>(h =>
            new MqttSubscription(topic, MqttReliability.AtLeastOnce, MqttConsumeMode.SharedAcrossReplicas, h.Handler));
        await replicaA.SubscribeAsync(shared(handlerA), CancellationToken.None);
        await replicaB.SubscribeAsync(shared(handlerB), CancellationToken.None);

        await using var publisher = await ConnectRawClientAsync(_broker, "shard-publisher");
        for (var i = 0; i < messageCount; i++)
        {
            await PublishRawAsync(publisher.Client, topic, $"msg-{i}", qos: 1);
        }

        await PollUntilAsync(() => handlerA.Count + handlerB.Count >= messageCount, DeliveryBudget,
            $"shared subscribers received {handlerA.Count}+{handlerB.Count} of {messageCount} expected");

        var combined = handlerA.Payloads.Concat(handlerB.Payloads).ToList();
        combined.Should().HaveCount(messageCount, "a shared subscription delivers each message to exactly ONE member");
        combined.Should().OnlyHaveUniqueItems("round-robin must not duplicate a message across the group");

        handlerA.Count.Should().BeGreaterThan(0, "replica A must have received at least one message");
        handlerB.Count.Should().BeGreaterThan(0, "replica B must have received at least one message");
    }

    [Fact]
    public async Task Broadcast_delivers_every_message_to_both_replicas()
    {
        const string role = "bcast";
        const string topic = "sh-it/bcast/state";
        const int messageCount = 20;

        await using var replicaA = CreateConnection(_broker, role, instanceId: Guid.NewGuid());
        await using var replicaB = CreateConnection(_broker, role, instanceId: Guid.NewGuid());
        var handlerA = new RecordingHandler();
        var handlerB = new RecordingHandler();

        await ConnectAndWaitAsync(replicaA);
        await ConnectAndWaitAsync(replicaB);

        var broadcast = new Func<RecordingHandler, MqttSubscription>(h =>
            new MqttSubscription(topic, MqttReliability.AtLeastOnce, MqttConsumeMode.Broadcast, h.Handler));
        await replicaA.SubscribeAsync(broadcast(handlerA), CancellationToken.None);
        await replicaB.SubscribeAsync(broadcast(handlerB), CancellationToken.None);

        await using var publisher = await ConnectRawClientAsync(_broker, "bcast-publisher");
        for (var i = 0; i < messageCount; i++)
        {
            await PublishRawAsync(publisher.Client, topic, $"msg-{i}", qos: 1);
        }

        await PollUntilAsync(() => handlerA.Count >= messageCount && handlerB.Count >= messageCount, DeliveryBudget,
            $"broadcast subscribers received {handlerA.Count} and {handlerB.Count} of {messageCount} expected each");

        handlerA.Count.Should().Be(messageCount, "broadcast delivers every message to replica A");
        handlerB.Count.Should().Be(messageCount, "broadcast delivers every message to replica B");
        (handlerA.Count + handlerB.Count).Should().Be(2 * messageCount,
            "broadcast over two replicas yields 2N total deliveries (vs N for a shared subscription)");
    }

    [Fact]
    public async Task Birth_message_is_auto_published_after_connect()
    {
        const string birthTopic = "sh-it/birth/availability";
        const string birthPayload = "online";

        await using var watcher = CreateConnection(_broker, role: "birth-watcher", instanceId: Guid.NewGuid());
        var watcherHandler = new RecordingHandler();
        await ConnectAndWaitAsync(watcher);
        await watcher.SubscribeAsync(
            new MqttSubscription(birthTopic, MqttReliability.AtLeastOnce, MqttConsumeMode.Broadcast, watcherHandler.Handler),
            CancellationToken.None);

        await using var birthing = CreateConnection(
            _broker,
            role: "birth-publisher",
            instanceId: Guid.NewGuid(),
            birth: new MqttBirth(birthTopic, birthPayload));
        await ConnectAndWaitAsync(birthing);

        await PollUntilAsync(() => watcherHandler.ContainsPayload(birthPayload), DeliveryBudget,
            "the watcher never observed the auto-published birth message");

        watcherHandler.Messages.Should().Contain(m => m.Topic == birthTopic && m.Payload == birthPayload,
            "the framework publishes the declarative birth on the birth topic after (re)connect + resubscribe");
    }
}
