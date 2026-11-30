using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Mqtt;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Tests.Plugins.Wasm;

public sealed class WasmWorkflowBlockPluginTests
{
    private const string BlockTypeId = "acme.greeter";

    private static WorkflowBlockContext MakeContext() => new()
    {
        ExecutionId = Guid.NewGuid(),
        UserId = Guid.NewGuid(),
        Logger = NullLogger.Instance,
        Services = Substitute.For<IServiceProvider>(),
    };

    private static (IWasmRuntime Runtime, IWasmModule Module, WasmWorkflowBlockPlugin Plugin) BuildSut()
    {
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        var plugin = new WasmWorkflowBlockPlugin(runtime, module, BlockTypeId);
        return (runtime, module, plugin);
    }

    [Fact]
    public async Task HappyPath_CallAsync_receives_correct_envelope_and_returns_outputs()
    {
        var (runtime, module, sut) = BuildSut();

        string? capturedInputJson = null;
        runtime
            .CallAsync(module, "execute", Arg.Do<string>(j => capturedInputJson = j), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult("""{"outputs":{"greeting":"Hi"}}"""));

        var inputs = new Dictionary<string, object?> { ["name"] = "World" };
        var result = await sut.ExecuteAsync(inputs, MakeContext(), CancellationToken.None);

        result.Should().ContainKey("greeting");
        var greeting = result["greeting"];
        greeting.Should().BeOfType<JsonElement>();
        ((JsonElement)greeting!).GetString().Should().Be("Hi");

        capturedInputJson.Should().NotBeNull("CallAsync must have been invoked");

        using var doc = JsonDocument.Parse(capturedInputJson!);
        var root = doc.RootElement;

        root.TryGetProperty("blockTypeId", out var btId).Should().BeTrue("envelope must carry blockTypeId");
        btId.GetString().Should().Be(BlockTypeId);

        root.TryGetProperty("inputs", out var inputsEl).Should().BeTrue("envelope must carry inputs object");
        inputsEl.ValueKind.Should().Be(JsonValueKind.Object);
        inputsEl.TryGetProperty("name", out var nameEl).Should().BeTrue("inputs must include the 'name' port");
        nameEl.GetString().Should().Be("World");
    }

    [Fact]
    public async Task OutputParsing_multiple_value_kinds_are_returned_as_JsonElement()
    {
        var (runtime, module, sut) = BuildSut();
        runtime
            .CallAsync(module, "execute", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult("""{"outputs":{"a":1,"b":true,"c":"x"}}"""));

        var result = await sut.ExecuteAsync(new Dictionary<string, object?>(), MakeContext(), CancellationToken.None);

        result.Should().HaveCount(3);

        result["a"].Should().BeOfType<JsonElement>();
        ((JsonElement)result["a"]!).ValueKind.Should().Be(JsonValueKind.Number);
        ((JsonElement)result["a"]!).GetInt32().Should().Be(1);

        result["b"].Should().BeOfType<JsonElement>();
        ((JsonElement)result["b"]!).ValueKind.Should().Be(JsonValueKind.True);

        result["c"].Should().BeOfType<JsonElement>();
        ((JsonElement)result["c"]!).GetString().Should().Be("x");
    }

    [Theory]
    [InlineData("""{"notOutputs":{}}""")]
    [InlineData("""{}""")]
    [InlineData("this-is-not-json")]
    [InlineData("""{"outputs":null}""")]
    public async Task MalformedOutput_throws_WasmMarshalException(string badJson)
    {
        var (runtime, module, sut) = BuildSut();
        runtime
            .CallAsync(module, "execute", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(badJson));

        var act = () => sut.ExecuteAsync(new Dictionary<string, object?>(), MakeContext(), CancellationToken.None);

        await act.Should().ThrowAsync<WasmMarshalException>();
    }

    [Fact]
    public async Task NonSerializableInput_throws_WasmMarshalException_not_JsonException()
    {
        var (runtime, _, sut) = BuildSut();

        var circular = new CircularNode();
        circular.Child = circular;
        var inputs = new Dictionary<string, object?> { ["bad"] = circular };

        var act = () => sut.ExecuteAsync(inputs, MakeContext(), CancellationToken.None);

        await act.Should().ThrowAsync<WasmMarshalException>(
            "a JsonException from serialization must be wrapped as WasmMarshalException, not leaked raw");
    }

    private sealed class CircularNode
    {
        public CircularNode? Child { get; set; }
    }

    [Fact]
    public async Task GuestError_WasmInvocationException_propagates_unchanged()
    {
        var (runtime, module, sut) = BuildSut();
        var original = new WasmInvocationException("guest blew up") { ExportName = "execute" };
        runtime
            .CallAsync(module, "execute", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(original);

        var act = () => sut.ExecuteAsync(new Dictionary<string, object?>(), MakeContext(), CancellationToken.None);

        (await act.Should().ThrowAsync<WasmInvocationException>())
            .Which.Should().BeSameAs(original, "the original exception must propagate reference-equal");
    }

    [Fact]
    public async Task Cancellation_OperationCanceledException_propagates()
    {
        var (runtime, module, sut) = BuildSut();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        runtime
            .CallAsync(module, "execute", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .ThrowsAsync<OperationCanceledException>();

        var act = () => sut.ExecuteAsync(new Dictionary<string, object?>(), MakeContext(), cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("""["outputs"]""")]
    [InlineData("\"text\"")]
    [InlineData("123")]
    [InlineData("true")]
    [InlineData("false")]
    [InlineData("null")]
    public async Task ParseOutputs_non_object_root_throws_marshal_exception(string nonObjectJson)
    {
        var (runtime, module, sut) = BuildSut();
        runtime
            .CallAsync(module, "execute", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(nonObjectJson));

        var act = () => sut.ExecuteAsync(new Dictionary<string, object?>(), MakeContext(), CancellationToken.None);

        (await act.Should().ThrowAsync<WasmMarshalException>(
            "a non-object guest JSON root is a marshal contract violation, not an internal invalid-operation fault"))
            .Which.Should().NotBeOfType<InvalidOperationException>();
    }

    private const string DriverPluginTypeId = "acme.driver";

    private static IReadOnlyDictionary<string, string> DriverConfig() =>
        new Dictionary<string, string>(StringComparer.Ordinal) { ["Topics"] = "home/+/state", ["Host"] = "broker.local" };

    [Fact]
    public async Task StartAsync_partial_failure_rolls_back_resources()
    {
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        var host = Substitute.For<IPluginHostServices>();
        var mqtt = Substitute.For<IMqttEgress>();
        host.TryGet<IMqttEgress>().Returns(mqtt);

        var connection1 = Substitute.For<IMqttConnection>();
        connection1
            .ConnectAsync(Arg.Any<CancellationToken>())
            .Returns<Task>(_ => throw new InvalidOperationException("broker refused connect"));

        mqtt.CreateMqttConnection(Arg.Any<MqttConnectionOptions>()).Returns(connection1);

        var sut = new WasmDeviceDriverProxy(
            runtime, module, host, DriverPluginTypeId, DriverConfig(), NullLogger.Instance);

        var firstStart = () => sut.StartAsync(CancellationToken.None);
        await firstStart.Should().ThrowAsync<InvalidOperationException>();

        await connection1.Received(1).DisposeAsync();

        var connection2 = Substitute.For<IMqttConnection>();
        mqtt.CreateMqttConnection(Arg.Any<MqttConnectionOptions>()).Returns(connection2);

        await sut.StartAsync(CancellationToken.None);

        await connection2.Received(1).ConnectAsync(Arg.Any<CancellationToken>());
        await connection1.Received(1).ConnectAsync(Arg.Any<CancellationToken>());
        mqtt.Received(2).CreateMqttConnection(Arg.Any<MqttConnectionOptions>());

        connection2.IsConnected.Returns(true);
        sut.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);

        await sut.DisposeAsync();
    }

    [Fact]
    public async Task StartAsync_subscribe_failure_rolls_back_the_connection()
    {
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        var host = Substitute.For<IPluginHostServices>();
        var mqtt = Substitute.For<IMqttEgress>();
        host.TryGet<IMqttEgress>().Returns(mqtt);

        var connection1 = Substitute.For<IMqttConnection>();
        connection1
            .SubscribeAsync(Arg.Any<MqttSubscription>(), Arg.Any<CancellationToken>())
            .Returns<Task>(_ => throw new InvalidOperationException("subscribe rejected"));
        mqtt.CreateMqttConnection(Arg.Any<MqttConnectionOptions>()).Returns(connection1);

        var sut = new WasmDeviceDriverProxy(
            runtime, module, host, DriverPluginTypeId, DriverConfig(), NullLogger.Instance);

        var firstStart = () => sut.StartAsync(CancellationToken.None);
        await firstStart.Should().ThrowAsync<InvalidOperationException>();

        await connection1.Received(1).DisposeAsync();
        await connection1.DidNotReceive().ConnectAsync(Arg.Any<CancellationToken>());

        var connection2 = Substitute.For<IMqttConnection>();
        mqtt.CreateMqttConnection(Arg.Any<MqttConnectionOptions>()).Returns(connection2);
        await sut.StartAsync(CancellationToken.None);

        await connection2.Received(1).ConnectAsync(Arg.Any<CancellationToken>());
        mqtt.Received(2).CreateMqttConnection(Arg.Any<MqttConnectionOptions>());

        await sut.DisposeAsync();
    }

    [Fact]
    public async Task StartAsync_partial_failure_does_not_double_dispose_the_connection()
    {
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        var host = Substitute.For<IPluginHostServices>();
        var mqtt = Substitute.For<IMqttEgress>();
        host.TryGet<IMqttEgress>().Returns(mqtt);

        var connection = Substitute.For<IMqttConnection>();
        connection
            .ConnectAsync(Arg.Any<CancellationToken>())
            .Returns<Task>(_ => throw new InvalidOperationException("broker refused connect"));
        mqtt.CreateMqttConnection(Arg.Any<MqttConnectionOptions>()).Returns(connection);

        var sut = new WasmDeviceDriverProxy(
            runtime, module, host, DriverPluginTypeId, DriverConfig(), NullLogger.Instance);

        var start = () => sut.StartAsync(CancellationToken.None);
        await start.Should().ThrowAsync<InvalidOperationException>();

        await connection.Received(1).DisposeAsync();

        await sut.StopAsync(CancellationToken.None);

        await sut.DisposeAsync();

        await connection.Received(1).DisposeAsync();
    }
}
