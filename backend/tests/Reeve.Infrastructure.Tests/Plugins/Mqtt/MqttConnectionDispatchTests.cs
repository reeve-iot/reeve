using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using MQTTnet;
using MQTTnet.Packets;
using NSubstitute;
using Reeve.Infrastructure.Plugins.Mqtt;
using Reeve.PluginAbstractions.Mqtt;
using Reeve.Infrastructure.Security;

namespace Reeve.Infrastructure.Tests.Plugins.Mqtt;

public sealed class MqttConnectionDispatchTests
{

    private delegate Task RaiseMessage(string? topic, string payload, bool retain = false);

    private static (MqttConnection connection, RaiseMessage raiseMessage, IMqttClient client) Build(
        MqttConnectionOptions? options = null)
    {
        var client = Substitute.For<IMqttClient>();
        client.IsConnected.Returns(true);

        Func<MqttApplicationMessageReceivedEventArgs, Task>? receivedHandler = null;
        client.ApplicationMessageReceivedAsync += Arg.Do<Func<MqttApplicationMessageReceivedEventArgs, Task>>(h => receivedHandler = h);

        client.SubscribeAsync(Arg.Any<MqttClientSubscribeOptions>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(new MqttClientSubscribeResult(0, Array.Empty<MqttClientSubscribeResultItem>(), string.Empty, Array.Empty<MqttUserProperty>())));

        var connection = new MqttConnection(
            (options ?? new MqttConnectionOptions(Role: "test")) with { Host = "localhost" }, replicaId: "replica-1", instanceId: Guid.NewGuid(),
            NullLogger.Instance, client, HostTlsTrust.None, SoleLeader.Provider());

        receivedHandler.Should().NotBeNull("the connection subscribes to ApplicationMessageReceivedAsync in its constructor");

        RaiseMessage raiseMessage = (topic, payload, retain) =>
        {
            var message = new MqttApplicationMessageBuilder().WithTopic(topic ?? "placeholder").WithPayload(payload).WithRetainFlag(retain).Build();
            if (topic is null)
                message.Topic = null!;
            var args = new MqttApplicationMessageReceivedEventArgs("client1", message, new MqttPublishPacket(), (_, _) => Task.CompletedTask);
            return receivedHandler!(args);
        };
        return (connection, raiseMessage, client);
    }

    private static MqttSubscription Sub(string filter, Func<MqttInboundMessage, CancellationToken, Task> handler) =>
        new(filter, MqttReliability.AtLeastOnce, MqttConsumeMode.Broadcast, handler);

    [Fact]
    public async Task Inbound_message_is_dispatched_to_every_matching_registered_filter_exactly_once()
    {
        var (connection, raiseMessage, _) = Build();

        var broad = new List<string>();
        var exact = new List<string>();
        await connection.SubscribeAsync(Sub("a/+", (m, _) => { broad.Add(m.Topic); return Task.CompletedTask; }), CancellationToken.None);
        await connection.SubscribeAsync(Sub("a/b", (m, _) => { exact.Add(m.Topic); return Task.CompletedTask; }), CancellationToken.None);

        await raiseMessage("a/b", "payload");

        broad.Should().Equal("a/b");
        exact.Should().Equal("a/b");

        await connection.DisposeAsync();
    }

    [Fact]
    public async Task Inbound_message_matching_no_filter_invokes_no_handler()
    {
        var (connection, raiseMessage, _) = Build();

        var hits = new List<string>();
        await connection.SubscribeAsync(Sub("a/+", (m, _) => { hits.Add(m.Topic); return Task.CompletedTask; }), CancellationToken.None);

        await raiseMessage("x/y", "payload");

        hits.Should().BeEmpty();

        await connection.DisposeAsync();
    }

    [Fact]
    public async Task Null_topic_does_not_invoke_a_hash_handler()
    {
        var (connection, raiseMessage, _) = Build();
        var hits = 0;
        await connection.SubscribeAsync(Sub("#", (_, _) => { hits++; return Task.CompletedTask; }), CancellationToken.None);

        await raiseMessage(null, "payload");

        hits.Should().Be(0);
        await connection.DisposeAsync();
    }

    [Fact]
    public async Task Subscribe_with_null_topic_filter_throws_argument_null_exception()
    {
        var (connection, _, _) = Build();
        var subscription = new MqttSubscription(null!, MqttReliability.AtLeastOnce,
            MqttConsumeMode.Broadcast, (_, _) => Task.CompletedTask);

        var act = () => connection.SubscribeAsync(subscription, CancellationToken.None);

        await act.Should().ThrowAsync<ArgumentNullException>();
        await connection.DisposeAsync();
    }

    [Fact]
    public async Task A_throwing_handler_does_not_prevent_the_other_matching_handler_or_escape_the_callback()
    {
        var (connection, raiseMessage, _) = Build();

        var survivor = new List<string>();
        await connection.SubscribeAsync(Sub("a/+", (_, _) => throw new InvalidOperationException("boom")), CancellationToken.None);
        await connection.SubscribeAsync(Sub("a/b", (m, _) => { survivor.Add(m.Topic); return Task.CompletedTask; }), CancellationToken.None);

        Func<Task> raise = () => raiseMessage("a/b", "payload");

        await raise.Should().NotThrowAsync("a throwing handler must never tear down the receive loop");
        survivor.Should().ContainSingle().Which.Should().Be("a/b",
            "the throwing handler must not prevent the other matching handler from running");

        await connection.DisposeAsync();
    }

    [Fact]
    public async Task A_retained_delivery_reaches_the_handler_marked_retained()
    {
        var (connection, raiseMessage, _) = Build();

        var retains = new List<bool>();
        await connection.SubscribeAsync(Sub("a/+", (m, _) => { retains.Add(m.Retain); return Task.CompletedTask; }), CancellationToken.None);

        await raiseMessage("a/b", "payload", retain: true);
        await raiseMessage("a/b", "payload");

        retains.Should().Equal(true, false);

        await connection.DisposeAsync();
    }

    [Fact]
    public async Task Dispatch_uses_insertion_order_and_a_stable_snapshot_when_handlers_change_subscriptions()
    {
        var (connection, raiseMessage, _) = Build();
        var order = new List<string>();
        await connection.SubscribeAsync(Sub("a/#", async (_, _) =>
        {
            order.Add("first");
            await connection.UnsubscribeAsync("a/#", CancellationToken.None);
            await connection.SubscribeAsync(Sub("a/#", (_, _) => { order.Add("replacement"); return Task.CompletedTask; }), CancellationToken.None);
        }), CancellationToken.None);
        await connection.SubscribeAsync(Sub("a/+", (_, _) => { order.Add("second"); return Task.CompletedTask; }), CancellationToken.None);

        await raiseMessage("a/b", "payload");
        order.Should().Equal("first", "second");

        order.Clear();
        await raiseMessage("a/b", "payload");
        order.Should().Equal("second", "replacement");
        await connection.DisposeAsync();
    }

    [Fact]
    public async Task Unsubscribe_sends_the_original_wire_filter_to_the_connected_broker()
    {
        var (connection, _, client) = Build();
        await connection.SubscribeAsync(Sub("a/#", (_, _) => Task.CompletedTask), CancellationToken.None);

        await connection.UnsubscribeAsync("a/#", CancellationToken.None);

        client.Received(1).UnsubscribeAsync(
            Arg.Is<MqttClientUnsubscribeOptions>(options => options.TopicFilters.Contains("a/#")),
            Arg.Any<CancellationToken>());
        await connection.DisposeAsync();
    }

    [Fact]
    public async Task Shared_unsubscribe_sends_the_shared_wire_filter_to_the_connected_broker()
    {
        var (connection, _, client) = Build(new MqttConnectionOptions(Role: "test"));
        var subscription = new MqttSubscription("a/#", MqttReliability.AtLeastOnce,
            MqttConsumeMode.SharedAcrossReplicas, (_, _) => Task.CompletedTask);
        await connection.SubscribeAsync(subscription, CancellationToken.None);

        await connection.UnsubscribeAsync("a/#", CancellationToken.None);

        client.Received(1).UnsubscribeAsync(
            Arg.Is<MqttClientUnsubscribeOptions>(options => options.TopicFilters.Contains("$share/reeve-test/a/#")),
            Arg.Any<CancellationToken>());
        await connection.DisposeAsync();
    }
}
