using System.Globalization;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.IntegrationTests.Plugins.Mqtt;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Mqtt;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Wasm;

public sealed class WasmDeviceDriverE2ETests : IAsyncLifetime
{
    private const string SourceId = "mqtt-switch-1";
    private const string StateTopic = "wasm-it/driver/switch1";
    private const string CommandTopic = "wasm-it/driver/switch1/set";

    private const string PluginTypeId = "acme.driver";

    private readonly MosquittoBrokerFixture _broker = new();
    private readonly List<BrokerEgressGrant> _grants = [];

    public ValueTask InitializeAsync() => _broker.InitializeAsync();

    public async ValueTask DisposeAsync()
    {
        foreach (var grant in _grants) await grant.DisposeAsync();
        await _broker.DisposeAsync();
    }

    private IReadOnlyDictionary<string, string> DriverConfig() => new Dictionary<string, string>
    {
        ["Topics"] = StateTopic,
        ["Host"] = _broker.Host,
        ["Port"] = _broker.Port.ToString(CultureInfo.InvariantCulture),
    };

    [Fact]
    public async Task Inbound_broker_message_drives_on_event_and_emits_a_canonical_device_and_state()
    {
        var sink = Substitute.For<IDeviceEventSink>();
        var host = NewHost(sink, out var capHost);
        using var _ = capHost;

        var runtime = new SimulatedDriverRuntime(capHost);
        await using var proxy = new WasmDeviceDriverProxy(
            runtime, Substitute.For<IWasmModule>(),
            host, PluginTypeId, DriverConfig(), NullLogger.Instance);
        await proxy.StartAsync(CancellationToken.None);

        await using var publisher = MqttConnectionTestSupport.CreateConnection(
            _broker, role: "wasm-it-pub", instanceId: Guid.NewGuid());
        await MqttConnectionTestSupport.ConnectAndWaitAsync(publisher);
        await MqttConnectionTestSupport.PublishUntilReceivedAsync(
            publisher, StateTopic, MqttConnectionTestSupport.ReadinessProbePayload, runtime.Ready,
            "The WASM device-driver proxy did not deliver a readiness probe before publishing the test message.");
        await publisher.PublishAsync(
            new MqttOutboundMessage(StateTopic, "ON", MqttReliability.AtLeastOnce), CancellationToken.None);

        await MqttConnectionTestSupport.PollUntilAsync(
            () => sink.ReceivedCalls().Any(c => c.GetMethodInfo().Name == nameof(IDeviceEventSink.DeviceStateChangedAsync)),
            MqttConnectionTestSupport.DeliveryBudget,
            "the inbound message never reached device_emit_state through the proxy/on_event pipeline");

        await sink.Received(1).DeviceDiscoveredAsync(
            Arg.Is<TypedDiscoveredDevice>(d => d is DiscoveredSwitchDevice && d.SourceId == SourceId),
            Arg.Any<CancellationToken>());
        await sink.Received().DeviceStateChangedAsync(
            SourceId, Arg.Is<string>(s => s.Contains("switch.isOn") && s.Contains("true")), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_typed_canonical_command_is_translated_and_published_to_the_real_broker()
    {
        var sink = Substitute.For<IDeviceEventSink>();
        var host = NewHost(sink, out var capHost);
        using var _ = capHost;

        await using var subscriber = MqttConnectionTestSupport.CreateConnection(
            _broker, role: "wasm-it-cmd-sub", instanceId: Guid.NewGuid());
        var received = new RecordingHandler();
        await MqttConnectionTestSupport.ConnectAndWaitAsync(subscriber);
        await subscriber.SubscribeAsync(
            new MqttSubscription(CommandTopic, MqttReliability.AtLeastOnce, MqttConsumeMode.Broadcast, received.Handler),
            CancellationToken.None);

        await using var proxy = new WasmDeviceDriverProxy(
            new SimulatedDriverRuntime(capHost), Substitute.For<IWasmModule>(),
            host, PluginTypeId, DriverConfig(), NullLogger.Instance);
        await proxy.StartAsync(CancellationToken.None);

        proxy.SupportsTypedCommands.Should().BeTrue();
        var command = DeviceCommand.Single(DeviceType.Switch, DeviceCommandValue.Toggle("switch.isOn", true));
        await proxy.SendDeviceCommandAsync(SourceId, command, CancellationToken.None);

        await MqttConnectionTestSupport.PollUntilAsync(
            () => received.ContainsPayload("ON"),
            MqttConnectionTestSupport.DeliveryBudget,
            "the canonical command never reached the broker as a vendor-form publish");
        received.Messages.Should().Contain(m => m.Topic == CommandTopic && m.Payload == "ON");
    }

    private IPluginHostServices NewHost(IDeviceEventSink sink, out WasmCapabilityHostFunctions capHost)
    {
        var egress = BrokerEgressGrant.Allowing(_broker, PluginTypeId);
        _grants.Add(egress);
        var host = BrokerEgressGrant.HostHolding(egress);
        host.DeviceEvents.Returns(sink);
        capHost = new WasmCapabilityHostFunctions(host, NullLogger.Instance, DriverConfig(), Guid.NewGuid(), new Reeve.Infrastructure.Observability.KnownSecretRegistry());
        return host;
    }

    private sealed class SimulatedDriverRuntime(WasmCapabilityHostFunctions capabilities) : IWasmRuntime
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
            switch (exportName)
            {
                case "describe":
                    return Task.FromResult("{}");

                case "on_event":
                {
                    using var doc = JsonDocument.Parse(inputJson);
                    var type = doc.RootElement.GetProperty("type").GetString();
                    if (type == "mqtt")
                    {
                        var payload = doc.RootElement.GetProperty("payload").GetString() ?? string.Empty;
                        if (payload == MqttConnectionTestSupport.ReadinessProbePayload)
                        {
                            _ready.TrySetResult();
                            return Task.FromResult("{}");
                        }

                        var isOn = payload.Trim().ToUpperInvariant() is "ON" or "1" or "TRUE";

                        capabilities.InvokeCapability("device_emit_discovered", JsonSerializer.Serialize(new
                        {
                            deviceKind = "switch",
                            sourceId = SourceId,
                            friendlyName = "MQTT Switch 1",
                            sourceTopic = StateTopic,
                            channels = new[] { new { index = 1, name = "Switch", stateKey = "state", isControllable = true } },
                        }));
                        capabilities.InvokeCapability("device_emit_state", JsonSerializer.Serialize(new
                        {
                            deviceSourceId = SourceId,
                            stateJson = $"{{\"switch.isOn\":{(isOn ? "true" : "false")}}}",
                        }));
                    }

                    return Task.FromResult("{}");
                }

                case "execute":
                {
                    using var doc = JsonDocument.Parse(inputJson);
                    foreach (var v in doc.RootElement.GetProperty("values").EnumerateArray())
                    {
                        if (v.GetProperty("key").GetString() == "switch.isOn" && v.GetProperty("kind").GetString() == "Toggle")
                        {
                            var wire = v.GetProperty("boolValue").GetBoolean() ? "ON" : "OFF";
                            var resp = capabilities.InvokeCapability("mqtt_publish", JsonSerializer.Serialize(new
                            {
                                topic = CommandTopic, payload = wire, qos = 1, retain = false,
                            }));
                            using var rdoc = JsonDocument.Parse(resp);
                            if (!rdoc.RootElement.GetProperty("ok").GetBoolean())
                            {
                                throw new InvalidOperationException($"guest mqtt_publish failed: {resp}");
                            }
                        }
                    }

                    return Task.FromResult("{}");
                }

                default:
                    return Task.FromResult("{}");
            }
        }
    }
}
