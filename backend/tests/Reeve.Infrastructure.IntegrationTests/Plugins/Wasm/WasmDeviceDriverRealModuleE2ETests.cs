using System.Collections.Generic;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Mqtt;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Wasm;

public sealed class WasmDeviceDriverRealModuleE2ETests
{
    private static readonly string FixturePath = Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", "wasm", "mqtt-device-driver.wasm"));

    [Fact]
    public void Fixture_is_present()
    {
        File.Exists(FixturePath).Should().BeTrue($"the committed device-driver fixture must exist at {FixturePath}");
    }

    [Fact]
    public async Task Describe_reports_a_device_driver_requesting_mqtt_outbound()
    {
        using var runtime = new ExtismWasmRuntime(NullLoggerFactory.Instance, new Reeve.Tests.Shared.Fakes.TestMeterFactory(), new Reeve.Infrastructure.Observability.KnownSecretRegistry());
        var probe = runtime.LoadModule(FixturePath, new WasmModuleOptions());

        var descriptor = await runtime.DescribeAsync(probe, CancellationToken.None);

        descriptor.Kind.Should().Be(WasmPluginKind.DeviceDriver);
        descriptor.RequestedPermissions.Should().Equal(PluginPermissions.MqttOutbound);
    }

    [Fact]
    public async Task On_event_mqtt_announces_a_typed_switch_and_emits_canonical_state_through_real_libextism()
    {
        var sink = Substitute.For<IDeviceEventSink>();
        TypedDiscoveredDevice? discovered = null;
        sink.When(s => s.DeviceDiscoveredAsync(Arg.Any<TypedDiscoveredDevice>(), Arg.Any<CancellationToken>()))
            .Do(ci => discovered = (TypedDiscoveredDevice)ci[0]);
        CanonicalDevice? state = null;
        sink.When(s => s.DeviceStateChangedAsync(Arg.Any<string>(), Arg.Any<CanonicalDevice>(), Arg.Any<string?>(), Arg.Any<CancellationToken>()))
            .Do(ci => state = (CanonicalDevice)ci[1]);

        var host = Substitute.For<IPluginHostServices>();
        host.DeviceEvents.Returns(sink);

        using var runtime = new ExtismWasmRuntime(NullLoggerFactory.Instance, new Reeve.Tests.Shared.Fakes.TestMeterFactory(), new Reeve.Infrastructure.Observability.KnownSecretRegistry());
        var module = runtime.LoadModule(FixturePath, new WasmModuleOptions { HostServices = host });

        var reply = await runtime.CallAsync(module, "on_event",
            "{\"type\":\"mqtt\",\"topic\":\"home/switch1\",\"payload\":\"ON\"}", CancellationToken.None);
        reply.Should().Be("{}");

        discovered.Should().BeOfType<DiscoveredSwitchDevice>();
        discovered!.SourceId.Should().Be("mqtt-switch-1");
        discovered.FriendlyName.Should().Be("MQTT Switch 1");

        var sw = state.Should().BeOfType<SwitchDevice>().Subject;
        sw.SourceId.Should().Be("mqtt-switch-1");
        sw.Channels.Should().ContainSingle().Which.Should().Be(new SwitchChannel(1, IsOn: true));

        await sink.Received(1).DeviceAvailabilityChangedAsync("mqtt-switch-1", true, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Execute_translates_a_canonical_toggle_to_a_vendor_publish_through_real_libextism()
    {
        var captured = new List<MqttOutboundMessage>();
        var connection = new CapturingMqttConnection(captured);
        var mqtt = Substitute.For<IMqttEgress>();
        mqtt.CreateMqttConnection(Arg.Any<MqttConnectionOptions>()).Returns(connection);

        var host = Substitute.For<IPluginHostServices>();
        host.ReplicaId.Returns("e2e");
        host.TryGet<IMqttEgress>().Returns(mqtt);

        using var runtime = new ExtismWasmRuntime(NullLoggerFactory.Instance, new Reeve.Tests.Shared.Fakes.TestMeterFactory(), new Reeve.Infrastructure.Observability.KnownSecretRegistry());
        var module = runtime.LoadModule(FixturePath, new WasmModuleOptions
        {
            HostServices = host,
            Config = new Dictionary<string, string> { ["Host"] = "localhost", ["Port"] = "1883" },
        });

        var reply = await runtime.CallAsync(module, "execute",
            "{\"deviceSourceId\":\"mqtt-switch-1\",\"deviceType\":\"Switch\"," +
            "\"values\":[{\"key\":\"switch.channels[1].isOn\",\"kind\":\"Toggle\",\"boolValue\":true}]}",
            CancellationToken.None);
        reply.Should().Be("{}");

        captured.Should().ContainSingle();
        captured[0].Topic.Should().Be("home/switch1/set");
        captured[0].Payload.Should().Be("ON", "the guest translates the canonical toggle to the vendor wire form");
    }

    private sealed class CapturingMqttConnection(List<MqttOutboundMessage> captured) : IMqttConnection
    {
        public bool IsConnected => true;
        public Task ConnectAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task PublishAsync(MqttOutboundMessage message, CancellationToken cancellationToken)
        {
            captured.Add(message);
            return Task.CompletedTask;
        }

        public Task SubscribeAsync(MqttSubscription subscription, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task UnsubscribeAsync(string topicFilter, CancellationToken cancellationToken) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
