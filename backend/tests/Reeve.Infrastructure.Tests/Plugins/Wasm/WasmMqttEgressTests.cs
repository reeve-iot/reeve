using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Mqtt;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Wasm;

public sealed class WasmMqttEgressTests
{
    public enum Kind
    {
        DeviceDriver,
        MqttSubscriber,
    }

    private sealed record Wired(IWasmRuntime Runtime, IWasmModule Module, IPluginHostServices Host, IMqttEgress Egress, IMqttConnection Connection);

    private static Wired Wire()
    {
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        var host = Substitute.For<IPluginHostServices>();
        var egress = Substitute.For<IMqttEgress>();
        var connection = Substitute.For<IMqttConnection>();
        host.TryGet<IMqttEgress>().Returns(egress);
        egress.CreateMqttConnection(Arg.Any<MqttConnectionOptions>()).Returns(connection);
        runtime.CallAsync(module, "describe", Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns("{}");
        return new Wired(runtime, module, host, egress, connection);
    }

    private static Func<CancellationToken, Task> Start(Kind kind, Wired wired, Dictionary<string, string> config)
    {
        config["Topics"] = "home/+/state";
        return kind switch
        {
            Kind.DeviceDriver => new WasmDeviceDriverProxy(
                wired.Runtime, wired.Module, wired.Host, "acme.driver", config, NullLogger.Instance).StartAsync,
            _ => new WasmMqttSubscribeProxy(
                wired.Runtime, wired.Module, wired.Host, "acme.mqtt", config, NullLogger.Instance).StartAsync,
        };
    }

    [Theory]
    [InlineData(Kind.DeviceDriver)]
    [InlineData(Kind.MqttSubscriber)]
    public async Task A_proxy_holding_mqtt_outbound_connects_to_the_broker_its_config_names(Kind kind)
    {
        var wired = Wire();

        await Start(kind, wired, new Dictionary<string, string> { ["Host"] = "broker.local", ["Port"] = "1884" })(CancellationToken.None);

        wired.Egress.Received(1).CreateMqttConnection(Arg.Is<MqttConnectionOptions>(o => o.Host == "broker.local" && o.Port == 1884));
        await wired.Connection.Received(1).ConnectAsync(Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(Kind.DeviceDriver)]
    [InlineData(Kind.MqttSubscriber)]
    public async Task A_proxy_holding_mqtt_outbound_without_a_configured_broker_is_refused(Kind kind)
    {
        var wired = Wire();

        var start = () => Start(kind, wired, new Dictionary<string, string>())(CancellationToken.None);

        await start.Should().ThrowAsync<WasmMqttBrokerNotNamedException>();
        wired.Egress.DidNotReceive().CreateMqttConnection(Arg.Any<MqttConnectionOptions>());
    }

    [Fact]
    public void Mqtt_publish_under_mqtt_outbound_publishes_to_the_configured_broker()
    {
        var wired = Wire();
        wired.Connection.IsConnected.Returns(true);
        using var sut = new WasmCapabilityHostFunctions(
            wired.Host, NullLogger.Instance, new Dictionary<string, string> { ["Host"] = "broker.local" }, Guid.NewGuid(),
            new Reeve.Infrastructure.Observability.KnownSecretRegistry());

        var reply = sut.InvokeCapability("mqtt_publish", JsonSerializer.Serialize(new { topic = "home/a", payload = "1" }));

        JsonDocument.Parse(reply).RootElement.GetProperty("ok").GetBoolean().Should().BeTrue();
        wired.Egress.Received(1).CreateMqttConnection(Arg.Is<MqttConnectionOptions>(o => o.Host == "broker.local" && o.Port == 1883));
        wired.Connection.Received(1).PublishAsync(Arg.Is<MqttOutboundMessage>(m => m.Topic == "home/a"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void Mqtt_publish_under_mqtt_outbound_without_a_configured_broker_opens_no_connection()
    {
        var wired = Wire();
        using var sut = new WasmCapabilityHostFunctions(
            wired.Host, NullLogger.Instance, new Dictionary<string, string>(), Guid.NewGuid(),
            new Reeve.Infrastructure.Observability.KnownSecretRegistry());

        var reply = sut.InvokeCapability("mqtt_publish", JsonSerializer.Serialize(new { topic = "home/a", payload = "1" }));

        JsonDocument.Parse(reply).RootElement.GetProperty("error").GetString().Should().Be("invalid_request");
        wired.Egress.DidNotReceive().CreateMqttConnection(Arg.Any<MqttConnectionOptions>());
    }
}
