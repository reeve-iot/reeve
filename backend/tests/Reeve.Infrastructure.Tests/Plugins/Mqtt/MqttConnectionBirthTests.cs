using AwesomeAssertions;
using MQTTnet;
using MQTTnet.Protocol;
using NSubstitute;
using Reeve.Infrastructure.Plugins.Mqtt;
using Reeve.PluginAbstractions.Mqtt;

namespace Reeve.Infrastructure.Tests.Plugins.Mqtt;

public sealed class MqttConnectionBirthTests
{
    private const string Role = "ha-mqtt-discovery";

    private static async Task<(MqttConnection connection, IMqttClient client, Func<Task> raiseConnected)> BuildAsync(MqttConnectionOptions options)
    {
        var leading = await LeadingConnection.StartAsync(options);
        return (leading.Connection, leading.Client, leading.RaiseConnected);
    }

    private static MqttConnectionOptions OptionsWithBirth() =>
        new(Role: Role, Birth: new MqttBirth($"homeassistant/status", "online", MqttReliability.AtLeastOnce, Retain: true));

    [Fact]
    public async Task OnConnect_appliesRegisteredSubscriptions_andPublishesBirth_whenBirthSet()
    {
        var (connection, client, raiseConnected) = await BuildAsync(OptionsWithBirth());

        await connection.SubscribeAsync(
            new MqttSubscription("homeassistant/+/+/config", MqttReliability.AtLeastOnce, MqttConsumeMode.Broadcast,
                (_, _) => Task.CompletedTask),
            CancellationToken.None);

        client.ClearReceivedCalls();

        await raiseConnected();

        await client.Received(1).SubscribeAsync(
            Arg.Is<MqttClientSubscribeOptions>(o => o.TopicFilters.Any(f =>
                f.Topic == "homeassistant/+/+/config" && f.QualityOfServiceLevel == MqttQualityOfServiceLevel.AtLeastOnce)),
            Arg.Any<CancellationToken>());

        await client.Received(1).PublishAsync(
            Arg.Is<MqttApplicationMessage>(m =>
                m.Topic == "homeassistant/status"
                && m.ConvertPayloadToString() == "online"
                && m.QualityOfServiceLevel == MqttQualityOfServiceLevel.AtLeastOnce
                && m.Retain),
            Arg.Any<CancellationToken>());

        await connection.DisposeAsync();
    }

    [Fact]
    public async Task OnConnect_publishesBirthAfterResubscribe_soOrderingIsSubscribeThenBirth()
    {
        var (connection, client, raiseConnected) = await BuildAsync(OptionsWithBirth());

        await connection.SubscribeAsync(
            new MqttSubscription("homeassistant/+/+/config", MqttReliability.AtLeastOnce, MqttConsumeMode.Broadcast,
                (_, _) => Task.CompletedTask),
            CancellationToken.None);
        client.ClearReceivedCalls();

        var order = new List<string>();
        client.When(c => c.SubscribeAsync(Arg.Any<MqttClientSubscribeOptions>(), Arg.Any<CancellationToken>()))
            .Do(_ => order.Add("subscribe"));
        client.When(c => c.PublishAsync(Arg.Any<MqttApplicationMessage>(), Arg.Any<CancellationToken>()))
            .Do(_ => order.Add("publish"));

        await raiseConnected();

        order.Should().ContainInOrder("subscribe", "publish");
        order.IndexOf("subscribe").Should().BeLessThan(order.IndexOf("publish"),
            "birth must publish only AFTER resubscribe so the re-broadcasts it triggers land on (re)subscribed topics");

        await connection.DisposeAsync();
    }

    [Fact]
    public async Task OnSecondConnect_republishesBirth_soReconnectReAnnounces()
    {
        var (connection, client, raiseConnected) = await BuildAsync(OptionsWithBirth());
        client.ClearReceivedCalls();

        await raiseConnected();
        await raiseConnected();

        await client.Received(2).PublishAsync(
            Arg.Is<MqttApplicationMessage>(m => m.Topic == "homeassistant/status" && m.Retain),
            Arg.Any<CancellationToken>());

        await connection.DisposeAsync();
    }

    [Fact]
    public async Task OnConnect_doesNotPublish_whenBirthIsNull()
    {
        var (connection, client, raiseConnected) = await BuildAsync(new MqttConnectionOptions(Role: "zigbee2mqtt"));

        await connection.SubscribeAsync(
            new MqttSubscription("zigbee2mqtt/+", MqttReliability.AtLeastOnce, MqttConsumeMode.Broadcast,
                (_, _) => Task.CompletedTask),
            CancellationToken.None);
        client.ClearReceivedCalls();

        await raiseConnected();

        await client.Received(1).SubscribeAsync(Arg.Any<MqttClientSubscribeOptions>(), Arg.Any<CancellationToken>());
        await client.DidNotReceive().PublishAsync(Arg.Any<MqttApplicationMessage>(), Arg.Any<CancellationToken>());

        await connection.DisposeAsync();
    }
}
