using AwesomeAssertions;
using MQTTnet;
using MQTTnet.Protocol;
using NSubstitute;
using Reeve.Infrastructure.Plugins.Mqtt;
using Reeve.PluginAbstractions.Mqtt;

namespace Reeve.Infrastructure.Tests.Plugins.Mqtt;

public sealed class MqttConnectionGracefulOfflineTests
{

    private static async Task<(MqttConnection connection, IMqttClient client)> BuildAsync(MqttConnectionOptions options)
    {
        var leading = await LeadingConnection.StartAsync(options);
        return (leading.Connection, leading.Client);
    }

    [Fact]
    public async Task Dispose_publishesRetainedOfflineFromTheWill_thenDisconnects_whenWillSet()
    {
        var (connection, client) = await BuildAsync(new MqttConnectionOptions(
            Role: "ha-mqtt-discovery",
            Will: new MqttWill("homeassistant/status", "offline", MqttReliability.AtLeastOnce, Retain: true)));

        await connection.DisposeAsync();

        await client.Received(1).PublishAsync(
            Arg.Is<MqttApplicationMessage>(m =>
                m.Topic == "homeassistant/status"
                && m.ConvertPayloadToString() == "offline"
                && m.QualityOfServiceLevel == MqttQualityOfServiceLevel.AtLeastOnce
                && m.Retain),
            Arg.Any<CancellationToken>());
        await client.Received(1).DisconnectAsync(Arg.Any<MqttClientDisconnectOptions>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Dispose_publishesNothing_whenNoWillConfigured()
    {
        var (connection, client) = await BuildAsync(new MqttConnectionOptions(Role: "zigbee2mqtt"));

        await connection.DisposeAsync();

        await client.DidNotReceive().PublishAsync(Arg.Any<MqttApplicationMessage>(), Arg.Any<CancellationToken>());
    }
}
