using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Mqtt;
using Reeve.PluginAbstractions.Mqtt;
using static Reeve.Infrastructure.IntegrationTests.Plugins.Mqtt.MqttConnectionTestSupport;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Mqtt;

public sealed class MqttConnectionLifecycleTests
{
    [Fact]
    public async Task Reconnect_after_broker_restart_reapplies_subscriptions_without_a_new_subscribe()
    {
        await using var broker = new MosquittoBrokerFixture();
        await broker.InitializeAsync();

        const string topic = "sh-it/reconnect/state";
        const string beforePayload = "before-restart";
        const string afterPayload = "after-restart";

        await using var connection = CreateConnection(broker, role: "reconnect", instanceId: Guid.NewGuid());
        var handler = new RecordingHandler();

        await ConnectAndWaitAsync(connection);
        await connection.SubscribeAsync(
            new MqttSubscription(topic, MqttReliability.AtLeastOnce, MqttConsumeMode.Broadcast, handler.Handler),
            CancellationToken.None);

        await using (var pre = await ConnectRawClientAsync(broker, "reconnect-pre-publisher"))
        {
            await PublishRawAsync(pre.Client, topic, beforePayload, qos: 1);
        }

        await PollUntilAsync(() => handler.ContainsPayload(beforePayload), DeliveryBudget,
            "handler did not receive the pre-restart message");

        await broker.RestartAsync();

        await PollUntilAsync(() => connection.IsConnected, ConnectBudget,
            "connection did not reconnect after the broker restart");

        await PollUntilAsync(
            async () =>
            {
                await using var post = await ConnectRawClientAsync(broker, $"reconnect-post-{Guid.NewGuid():N}");
                await PublishRawAsync(post.Client, topic, afterPayload, qos: 1);
                await Task.Delay(200);
                return handler.ContainsPayload(afterPayload);
            },
            ConnectBudget,
            "handler never received a post-restart message — the subscription was not auto-reapplied");

        handler.ContainsPayload(afterPayload).Should().BeTrue(
            "the reconnect loop must re-subscribe automatically after a broker bounce (clean session => broker forgot the sub)");
    }

    [Fact]
    public async Task Will_is_published_when_the_session_ends_ungracefully()
    {
        await using var broker = new MosquittoBrokerFixture();
        await broker.InitializeAsync();

        const string willTopic = "sh-it/will/availability";
        const string willPayload = "offline";
        const string replicaId = "will-replica";
        var instanceId = Guid.NewGuid();
        var clientId = MqttTopicHelpers.BuildClientId(replicaId, instanceId, "will-owner");

        await using var watcher = CreateConnection(broker, role: "will-watcher", instanceId: Guid.NewGuid());
        var watcherHandler = new RecordingHandler();
        await ConnectAndWaitAsync(watcher);
        await watcher.SubscribeAsync(
            new MqttSubscription(willTopic, MqttReliability.AtLeastOnce, MqttConsumeMode.Broadcast, watcherHandler.Handler),
            CancellationToken.None);

        var willing = CreateConnection(
            broker,
            role: "will-owner",
            instanceId: instanceId,
            will: new MqttWill(willTopic, willPayload),
            replicaId: replicaId);
        await ConnectAndWaitAsync(willing);

        await using (var takeover = await ConnectRawClientAsync(broker, clientId))
        {
            await PollUntilAsync(() => watcherHandler.ContainsPayload(willPayload), DeliveryBudget,
                "the watcher never observed the Last-Will after the session was evicted by takeover");
        }

        watcherHandler.Messages.Should().Contain(m => m.Topic == willTopic && m.Payload == willPayload,
            "the broker must publish the framework-registered Will when the session ends ungracefully");

        await willing.DisposeAsync();
    }
}
