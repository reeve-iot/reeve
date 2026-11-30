using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Wasm;

public sealed class WasmDescriptorJsonKindTests
{
    [Theory]
    [InlineData("trigger")]
    [InlineData("Trigger")]
    public void Parse_maps_trigger_kind(string kind)
    {
        var json = $$"""{"schemaVersion":"1.0.0","kind":"{{kind}}","displayName":"T"}""";

        WasmDescriptorJson.Parse(json).Kind.Should().Be(WasmPluginKind.Trigger);
    }

    [Theory]
    [InlineData("mqtt-subscribe", WasmPluginKind.MqttSubscriber)]
    [InlineData("mqttsubscribe", WasmPluginKind.MqttSubscriber)]
    [InlineData("mqttSubscriber", WasmPluginKind.MqttSubscriber)]
    [InlineData("mqtt-subscriber", WasmPluginKind.MqttSubscriber)]
    [InlineData("device-driver", WasmPluginKind.DeviceDriver)]
    [InlineData("device_driver", WasmPluginKind.DeviceDriver)]
    [InlineData("DeviceDriver", WasmPluginKind.DeviceDriver)]
    public void Parse_maps_input_lane_kinds(string kind, WasmPluginKind expected)
    {
        var json = $$"""{"schemaVersion":"1.0.0","kind":"{{kind}}","displayName":"D"}""";

        WasmDescriptorJson.Parse(json).Kind.Should().Be(expected);
    }

    [Fact]
    public void Parse_maps_unknown_kind_to_Unknown_not_Trigger()
    {
        var json = """{"schemaVersion":"1.0.0","kind":"definitely-not-a-real-kind","displayName":"X"}""";

        WasmDescriptorJson.Parse(json).Kind.Should().Be(WasmPluginKind.Unknown);
    }

    [Fact]
    public void Parse_reads_exposesPeerCall_opt_in()
    {
        var json = """{"schemaVersion":"1.0.0","kind":"notificationSink","displayName":"P","exposesPeerCall":true}""";

        WasmDescriptorJson.Parse(json).ExposesPeerCall.Should().BeTrue();
    }

    [Fact]
    public void Parse_defaults_exposesPeerCall_to_false_when_absent()
    {
        var json = """{"schemaVersion":"1.0.0","kind":"notificationSink","displayName":"P"}""";

        WasmDescriptorJson.Parse(json).ExposesPeerCall.Should().BeFalse();
    }
}
