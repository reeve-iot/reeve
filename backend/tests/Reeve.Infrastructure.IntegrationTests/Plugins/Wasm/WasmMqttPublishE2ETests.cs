using System.Globalization;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.IntegrationTests.Plugins.Mqtt;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Mqtt;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Wasm;

public sealed class WasmMqttPublishE2ETests : IAsyncLifetime
{
    private const string PluginTypeId = "acme.mqtt-publisher";

    private readonly MosquittoBrokerFixture _broker = new();

    public ValueTask InitializeAsync() => _broker.InitializeAsync();

    public ValueTask DisposeAsync() => _broker.DisposeAsync();

    private IReadOnlyDictionary<string, string> BrokerConfig() => new Dictionary<string, string>
    {
        ["Host"] = _broker.Host,
        ["Port"] = _broker.Port.ToString(CultureInfo.InvariantCulture),
    };

    private static (bool Ok, string? Error, string? Code) ParseEnvelope(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var ok = root.GetProperty("ok").GetBoolean();
        var error = root.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
        var code = root.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
        return (ok, error, code);
    }

    [Fact]
    public async Task Granted_mqtt_publish_reaches_the_real_broker()
    {
        const string topic = "wasm-it/mqtt-publish/state";
        const string payload = "hello-from-the-wasm-host";

        await using var subscriber = MqttConnectionTestSupport.CreateConnection(
            _broker, role: "wasm-mqtt-sub", instanceId: Guid.NewGuid());
        var received = new RecordingHandler();
        await MqttConnectionTestSupport.ConnectAndWaitAsync(subscriber);
        await subscriber.SubscribeAsync(
            new MqttSubscription(topic, MqttReliability.AtLeastOnce, MqttConsumeMode.Broadcast, received.Handler),
            CancellationToken.None);

        await using var mqtt = BrokerEgressGrant.Allowing(_broker, PluginTypeId);
        var host = BrokerEgressGrant.HostHolding(mqtt);

        var sut = new WasmCapabilityHostFunctions(host, NullLogger.Instance, BrokerConfig(), Guid.NewGuid(), new Reeve.Infrastructure.Observability.KnownSecretRegistry());
        try
        {
            var first = ParseEnvelope(sut.InvokeCapability(
                "mqtt_publish", JsonSerializer.Serialize(new { topic, payload, qos = 1, retain = false })));
            var second = ParseEnvelope(sut.InvokeCapability(
                "mqtt_publish", JsonSerializer.Serialize(new { topic, payload = payload + "-2", qos = 1, retain = false })));

            first.Ok.Should().BeTrue("a granted publish to a configured broker should succeed");
            second.Ok.Should().BeTrue();
            mqtt.CreateCount.Should().Be(1, "the mqtt.outbound connection is lazily created once and pooled per instance");

            await MqttConnectionTestSupport.PollUntilAsync(
                () => received.ContainsPayload(payload) && received.ContainsPayload(payload + "-2"),
                MqttConnectionTestSupport.DeliveryBudget,
                "the WASM-published messages never arrived at the independent subscriber");

            received.Messages.Should().Contain(m => m.Topic == topic && m.Payload == payload);
        }
        finally
        {
            sut.Dispose();
        }
    }

    [Fact]
    public void Ungranted_mqtt_publish_is_denied_at_the_boundary()
    {
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IMqttEgress>().Returns((IMqttEgress?)null);

        using var sut = new WasmCapabilityHostFunctions(host, NullLogger.Instance, BrokerConfig(), Guid.NewGuid(), new Reeve.Infrastructure.Observability.KnownSecretRegistry());
        var env = ParseEnvelope(sut.InvokeCapability(
            "mqtt_publish", JsonSerializer.Serialize(new { topic = "wasm-it/denied", payload = "x", qos = 0, retain = false })));

        env.Ok.Should().BeFalse();
        env.Error.Should().Be("permission_denied");
        env.Code.Should().Be(PluginPermissions.MqttOutbound);
    }

    [Fact]
    public async Task Mqtt_publish_to_a_broker_off_the_hosts_allowlist_is_refused_before_connecting()
    {
        await using var mqtt = BrokerEgressGrant.Allowing("broker.example.invalid", PluginTypeId);
        using var sut = new WasmCapabilityHostFunctions(
            BrokerEgressGrant.HostHolding(mqtt), NullLogger.Instance, BrokerConfig(), Guid.NewGuid(),
            new Reeve.Infrastructure.Observability.KnownSecretRegistry());

        var env = ParseEnvelope(sut.InvokeCapability(
            "mqtt_publish", JsonSerializer.Serialize(new { topic = "wasm-it/off-allowlist", payload = "x", qos = 1, retain = false })));

        env.Ok.Should().BeFalse("the configured broker is not on the plugin's granted hosts allowlist");
        env.Error.Should().Be(WasmAbi.ErrorHostError);
        mqtt.CreateCount.Should().Be(0, "the broker scope refuses the session before a connection exists");
    }
}
