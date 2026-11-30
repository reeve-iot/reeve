using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Mqtt;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Wasm;

public sealed class WasmDeviceDriverProxyTests
{
    private static WasmDeviceDriverProxy NewProxy(
        IWasmRuntime runtime, IWasmModule module, IPluginHostServices host, IDictionary<string, string> config)
        => new(runtime, module, host, "acme.driver", new Dictionary<string, string>(config) { ["Host"] = "broker.local" }, NullLogger.Instance);

    private static (IWasmRuntime Runtime, IWasmModule Module, IPluginHostServices Host, IMqttConnection Conn) Wire()
    {
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        var host = Substitute.For<IPluginHostServices>();
        var mqtt = Substitute.For<IMqttEgress>();
        var conn = Substitute.For<IMqttConnection>();
        host.TryGet<IMqttEgress>().Returns(mqtt);
        mqtt.CreateMqttConnection(Arg.Any<MqttConnectionOptions>()).Returns(conn);
        runtime.CallAsync(module, "describe", Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns("{}");
        return (runtime, module, host, conn);
    }

    [Fact]
    public void Supports_the_typed_canonical_command_path()
    {
        var (runtime, module, host, _) = Wire();
        NewProxy(runtime, module, host, new Dictionary<string, string>()).SupportsTypedCommands.Should().BeTrue();
    }

    [Fact]
    public async Task An_inbound_message_is_pushed_to_on_event_as_an_mqtt_envelope()
    {
        var (runtime, module, host, conn) = Wire();

        Func<MqttInboundMessage, CancellationToken, Task>? handler = null;
        conn.When(c => c.SubscribeAsync(Arg.Any<MqttSubscription>(), Arg.Any<CancellationToken>()))
            .Do(ci => handler = ((MqttSubscription)ci[0]).Handler);

        var pushed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.CallAsync(module, "on_event", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci => { pushed.TrySetResult((string)ci[2]); return Task.FromResult("{}"); });

        await using var proxy = NewProxy(runtime, module, host, new Dictionary<string, string> { ["Topics"] = "z/dev-1" });
        await proxy.StartAsync(CancellationToken.None);
        await conn.Received(1).ConnectAsync(Arg.Any<CancellationToken>());

        handler.Should().NotBeNull();
        await handler!(new MqttInboundMessage("z/dev-1", "{\"t\":21}"), CancellationToken.None);

        var envelope = await pushed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var doc = JsonDocument.Parse(envelope);
        doc.RootElement.GetProperty("type").GetString().Should().Be("mqtt");
        doc.RootElement.GetProperty("topic").GetString().Should().Be("z/dev-1");
        doc.RootElement.GetProperty("payload").GetString().Should().Be("{\"t\":21}");
    }

    [Fact]
    public async Task StartAsync_without_the_mqtt_grant_fails_fast()
    {
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IMqttEgress>().Returns((IMqttEgress?)null);
        runtime.CallAsync(module, "describe", Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns("{}");

        await using var proxy = NewProxy(runtime, module, host, new Dictionary<string, string> { ["Topics"] = "x" });
        var start = async () => await proxy.StartAsync(CancellationToken.None);

        await start.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task A_typed_command_is_serialised_as_the_canonical_wire_shape_to_the_execute_export()
    {
        var (runtime, module, host, _) = Wire();

        string? executeBody = null;
        runtime.CallAsync(module, "execute", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci => { executeBody = (string)ci[2]; return Task.FromResult("{}"); });

        await using var proxy = NewProxy(runtime, module, host, new Dictionary<string, string>());

        var command = DeviceCommand.Single(DeviceType.Light, DeviceCommandValue.Number("light.brightness", 80));
        await proxy.SendDeviceCommandAsync("dev-9", command, CancellationToken.None);

        executeBody.Should().NotBeNull();
        using var doc = JsonDocument.Parse(executeBody!);
        var root = doc.RootElement;
        root.GetProperty("deviceSourceId").GetString().Should().Be("dev-9");
        root.GetProperty("deviceType").GetString().Should().Be("Light");
        var value = root.GetProperty("values")[0];
        value.GetProperty("key").GetString().Should().Be("light.brightness");
        value.GetProperty("kind").GetString().Should().Be("Number");
        value.GetProperty("numberValue").GetDouble().Should().Be(80);
    }

    [Fact]
    public async Task A_raw_command_is_ignored_and_does_not_call_the_guest()
    {
        var (runtime, module, host, _) = Wire();

        await using var proxy = NewProxy(runtime, module, host, new Dictionary<string, string>());
        await proxy.SendDeviceCommandAsync("dev-1", "set", "{\"on\":true}", CancellationToken.None);

        await runtime.DidNotReceive().CallAsync(module, "execute", Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Dispose_tears_down_the_connection_and_the_module()
    {
        var (runtime, module, host, conn) = Wire();

        var proxy = NewProxy(runtime, module, host, new Dictionary<string, string> { ["Topics"] = "z/#" });
        await proxy.StartAsync(CancellationToken.None);
        await proxy.DisposeAsync();

        await conn.Received().DisposeAsync();
        runtime.Received(1).Evict(module);
    }
}
