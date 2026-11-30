using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Mqtt;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Wasm;

public sealed class WasmMqttSubscribeProxyTests
{
    private static WasmMqttSubscribeProxy NewProxy(
        IWasmRuntime runtime, IWasmModule module, IPluginHostServices host, IDictionary<string, string> config)
        => new(runtime, module, host, "acme.mqtt", new Dictionary<string, string>(config) { ["Host"] = "broker.local" }, NullLogger.Instance);

    [Fact]
    public async Task An_inbound_message_is_pushed_to_on_event_as_a_topic_payload_envelope()
    {
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        var host = Substitute.For<IPluginHostServices>();
        var mqtt = Substitute.For<IMqttEgress>();
        var connection = Substitute.For<IMqttConnection>();

        host.TryGet<IMqttEgress>().Returns(mqtt);
        mqtt.CreateMqttConnection(Arg.Any<MqttConnectionOptions>()).Returns(connection);
        runtime.CallAsync(module, "describe", Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns("{}");

        Func<MqttInboundMessage, CancellationToken, Task>? handler = null;
        connection.When(c => c.SubscribeAsync(Arg.Any<MqttSubscription>(), Arg.Any<CancellationToken>()))
            .Do(ci => handler = ((MqttSubscription)ci[0]).Handler);

        var pushed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.CallAsync(module, "on_event", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci => { pushed.TrySetResult((string)ci[2]); return Task.FromResult("{}"); });

        await using var proxy = NewProxy(runtime, module, host, new Dictionary<string, string> { ["Topics"] = "home/temp" });
        await proxy.StartAsync(CancellationToken.None);

        await connection.Received(1).ConnectAsync(Arg.Any<CancellationToken>());
        handler.Should().NotBeNull();
        await handler!(new MqttInboundMessage("home/temp", "21.5"), CancellationToken.None);

        var envelope = await pushed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        envelope.Should().Contain("\"type\":\"mqtt\"").And.Contain("home/temp").And.Contain("21.5");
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
    public async Task It_subscribes_each_configured_topic()
    {
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        var host = Substitute.For<IPluginHostServices>();
        var mqtt = Substitute.For<IMqttEgress>();
        var connection = Substitute.For<IMqttConnection>();
        host.TryGet<IMqttEgress>().Returns(mqtt);
        mqtt.CreateMqttConnection(Arg.Any<MqttConnectionOptions>()).Returns(connection);
        runtime.CallAsync(module, "describe", Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns("{}");

        await using var proxy = NewProxy(runtime, module, host, new Dictionary<string, string> { ["Topics"] = "a/1, b/2; c/3" });
        await proxy.StartAsync(CancellationToken.None);

        await connection.Received(3).SubscribeAsync(Arg.Any<MqttSubscription>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task DisposeAsync_disposes_the_module_and_blocks_further_use()
    {
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        var host = Substitute.For<IPluginHostServices>();
        var mqtt = Substitute.For<IMqttEgress>();
        var connection = Substitute.For<IMqttConnection>();
        host.TryGet<IMqttEgress>().Returns(mqtt);
        mqtt.CreateMqttConnection(Arg.Any<MqttConnectionOptions>()).Returns(connection);
        runtime.CallAsync(module, "describe", Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns("{}");

        await using var proxy = NewProxy(runtime, module, host, new Dictionary<string, string> { ["Topics"] = "home/temp" });
        await proxy.StartAsync(CancellationToken.None);
        await proxy.DisposeAsync();

        runtime.Received(1).Evict(module);
    }
}

