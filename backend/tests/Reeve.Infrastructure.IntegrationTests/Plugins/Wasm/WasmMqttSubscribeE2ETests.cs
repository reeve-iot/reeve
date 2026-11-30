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

public sealed class WasmMqttSubscribeE2ETests : IAsyncLifetime
{
    private const string SourceId = "z2m-temp-1";
    private const string StateTopic = "wasm-it/subscribe/sensor1";

    private const string PluginTypeId = "acme.sub";

    private readonly MosquittoBrokerFixture _broker = new();

    public ValueTask InitializeAsync() => _broker.InitializeAsync();

    public ValueTask DisposeAsync() => _broker.DisposeAsync();

    private IReadOnlyDictionary<string, string> Config() => new Dictionary<string, string>
    {
        ["Topics"] = StateTopic,
        ["Host"] = _broker.Host,
        ["Port"] = _broker.Port.ToString(CultureInfo.InvariantCulture),
    };

    [Fact]
    public async Task Inbound_broker_message_drives_on_event_and_emits_canonical_discovery_and_state()
    {
        var sink = Substitute.For<IDeviceEventSink>();
        await using var egress = BrokerEgressGrant.Allowing(_broker, PluginTypeId);
        var host = BrokerEgressGrant.HostHolding(egress);
        host.DeviceEvents.Returns(sink);
        using var capHost = new WasmCapabilityHostFunctions(host, NullLogger.Instance, Config(), Guid.NewGuid(), new Reeve.Infrastructure.Observability.KnownSecretRegistry());

        var runtime = new SimulatedSubscriberRuntime(capHost);
        await using var proxy = new WasmMqttSubscribeProxy(
            runtime, Substitute.For<IWasmModule>(),
            host, PluginTypeId, Config(), NullLogger.Instance);
        await proxy.StartAsync(CancellationToken.None);

        await using var publisher = MqttConnectionTestSupport.CreateConnection(
            _broker, role: "wasm-it-sub-pub", instanceId: Guid.NewGuid());
        await MqttConnectionTestSupport.ConnectAndWaitAsync(publisher);
        await MqttConnectionTestSupport.PublishUntilReceivedAsync(
            publisher, StateTopic, MqttConnectionTestSupport.ReadinessProbePayload, runtime.Ready,
            "The WASM MQTT proxy did not deliver a readiness probe before publishing the test message.");
        await publisher.PublishAsync(
            new MqttOutboundMessage(StateTopic, "{\"temperature\":21.5}", MqttReliability.AtLeastOnce), CancellationToken.None);

        await MqttConnectionTestSupport.PollUntilAsync(
            () => sink.ReceivedCalls().Any(c => c.GetMethodInfo().Name == nameof(IDeviceEventSink.DeviceStateChangedAsync)),
            MqttConnectionTestSupport.DeliveryBudget,
            "the inbound message never reached device_emit_state through the proxy/on_event pipeline");

        await sink.Received(1).DeviceDiscoveredAsync(
            Arg.Is<TypedDiscoveredDevice>(d => d is DiscoveredSensorDevice && d.SourceId == SourceId),
            Arg.Any<CancellationToken>());
        await sink.Received().DeviceStateChangedAsync(
            SourceId, Arg.Is<string>(s => s.Contains("21.5")), Arg.Any<CancellationToken>());
    }

    private sealed class SimulatedSubscriberRuntime(WasmCapabilityHostFunctions capabilities) : IWasmRuntime
    {
        private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Ready => _ready.Task;

        public IWasmModule LoadModule(string wasmFilePath, WasmModuleOptions options) =>
            throw new NotSupportedException("the e2e proxy is constructed with a module substitute");

        public void Evict(IWasmModule module) { }

        public Task<WasmPluginDescriptor> DescribeAsync(IWasmModule module, CancellationToken ct) =>
            throw new NotSupportedException("describe is exercised via CallAsync in this e2e");

        public Task<string> CallAsync(IWasmModule module, string exportName, string inputJson, CancellationToken ct)
        {
            if (exportName == "on_event")
            {
                using var doc = JsonDocument.Parse(inputJson);
                if (doc.RootElement.TryGetProperty("type", out var t) && t.GetString() == "mqtt")
                {
                    var payload = doc.RootElement.GetProperty("payload").GetString() ?? "{}";
                    if (payload == MqttConnectionTestSupport.ReadinessProbePayload)
                    {
                        _ready.TrySetResult();
                        return Task.FromResult("{}");
                    }

                    using var pdoc = JsonDocument.Parse(payload);
                    var temp = pdoc.RootElement.GetProperty("temperature").GetDouble();

                    capabilities.InvokeCapability("device_emit_discovered", JsonSerializer.Serialize(new
                    {
                        deviceKind = "sensor",
                        sourceId = SourceId,
                        friendlyName = "Z2M Temp",
                        sourceTopic = StateTopic,
                        temperature = new { stateKey = "temperature", displayName = "Temperature", isControllable = false, unit = "°C" },
                    }));
                    capabilities.InvokeCapability("device_emit_state", JsonSerializer.Serialize(new
                    {
                        deviceSourceId = SourceId,
                        stateJson = $"{{\"sensor.temperature\":{temp.ToString(CultureInfo.InvariantCulture)}}}",
                    }));
                }
            }

            return Task.FromResult("{}");
        }
    }
}
