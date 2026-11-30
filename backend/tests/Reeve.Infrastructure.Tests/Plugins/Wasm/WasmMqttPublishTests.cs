using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Mqtt;

namespace Reeve.Infrastructure.Tests.Plugins.Wasm;

public sealed class WasmMqttPublishTests
{
    private static readonly IReadOnlyDictionary<string, string> BrokerConfig = new Dictionary<string, string>
    {
        ["Host"] = "broker.local",
        ["Port"] = "1883",
        ["Username"] = "u",
        ["Password"] = "p",
    };

    private static WasmCapabilityHostFunctions Sut(IPluginHostServices host, IReadOnlyDictionary<string, string>? config) =>
        new(host, NullLogger.Instance, config, Guid.NewGuid(), new Reeve.Infrastructure.Observability.KnownSecretRegistry());

    private static (bool Ok, string? Error, string? Code, JsonElement Value) ParseEnvelope(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var ok = root.GetProperty("ok").GetBoolean();
        var error = root.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
        var code = root.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
        var value = root.TryGetProperty("value", out var v) ? v.Clone() : default;
        return (ok, error, code, value);
    }

    [Fact]
    public void Mqtt_publish_denied_when_capability_not_granted()
    {
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IMqttEgress>().Returns((IMqttEgress?)null);

        var env = ParseEnvelope(Sut(host, BrokerConfig).InvokeCapability(
            "mqtt_publish", JsonSerializer.Serialize(new { topic = "t", payload = "x" })));

        env.Ok.Should().BeFalse();
        env.Error.Should().Be("permission_denied");
        env.Code.Should().Be(PluginPermissions.MqttOutbound);
    }

    [Fact]
    public void Mqtt_publish_connects_once_then_publishes()
    {
        var mqtt = new RecordingMqttEgress();
        var host = Substitute.For<IPluginHostServices>();
        host.ReplicaId.Returns("replica-1");
        host.TryGet<IMqttEgress>().Returns(mqtt);
        var sut = Sut(host, BrokerConfig);

        var first = ParseEnvelope(sut.InvokeCapability(
            "mqtt_publish", JsonSerializer.Serialize(new { topic = "home/a", payload = "1", qos = 1, retain = true })));
        var second = ParseEnvelope(sut.InvokeCapability(
            "mqtt_publish", JsonSerializer.Serialize(new { topic = "home/b", payload = "2" })));

        first.Ok.Should().BeTrue();
        first.Value.GetProperty("value").GetBoolean().Should().BeTrue();
        second.Ok.Should().BeTrue();

        mqtt.CreateCalls.Should().Be(1);
        mqtt.Connection.ConnectCalls.Should().Be(1);
        mqtt.Connection.Published.Should().HaveCount(2);
        mqtt.Connection.Published[0].Topic.Should().Be("home/a");
        mqtt.Connection.Published[0].Payload.Should().Be("1");
        mqtt.Connection.Published[0].Reliability.Should().Be(MqttReliability.AtLeastOnce);
        mqtt.Connection.Published[0].Retain.Should().BeTrue();
        mqtt.Connection.Published[1].Topic.Should().Be("home/b");
        mqtt.Connection.Published[1].Reliability.Should().Be(MqttReliability.AtMostOnce);

        mqtt.LastOptions!.Host.Should().Be("broker.local");
        mqtt.LastOptions!.Port.Should().Be(1883);
        mqtt.LastOptions!.Username.Should().Be("u");
        mqtt.LastOptions!.Password.Should().Be("p");
    }

    [Fact]
    public void Share_group_role_is_the_plugin_instance_not_the_host_replica()
    {
        var instanceId = Guid.NewGuid();
        var roles = new List<string>();
        foreach (var replicaId in new[] { "reeve-backend-0", "reeve-backend-1" })
        {
            var mqtt = new RecordingMqttEgress();
            var host = Substitute.For<IPluginHostServices>();
            host.ReplicaId.Returns(replicaId);
            host.TryGet<IMqttEgress>().Returns(mqtt);
            using var sut = new WasmCapabilityHostFunctions(host, NullLogger.Instance, BrokerConfig, instanceId, new Reeve.Infrastructure.Observability.KnownSecretRegistry());
            sut.InvokeCapability("mqtt_publish", JsonSerializer.Serialize(new { topic = "home/a", payload = "1" }));
            roles.Add(mqtt.LastOptions!.Role);
        }

        roles.Distinct().Should().ContainSingle("the shared-subscription group cannot vary by replica");
        roles[0].Should().Be($"wasm-{instanceId:N}", "the group is named after the plugin instance");
    }

    [Fact]
    public async Task Disposing_the_host_abandons_a_disconnect_the_broker_never_answers()
    {
        var mqtt = new RecordingMqttEgress { Connection = new RecordingMqttConnection { DisposeGate = new TaskCompletionSource() } };
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IMqttEgress>().Returns(mqtt);
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var sut = new WasmCapabilityHostFunctions(
            host, NullLogger.Instance, BrokerConfig, Guid.NewGuid(),
            new Reeve.Infrastructure.Observability.KnownSecretRegistry(), timeProvider: time);
        sut.InvokeCapability("mqtt_publish", JsonSerializer.Serialize(new { topic = "t", payload = "x" }));

        var dispose = Task.Run(sut.Dispose);
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!dispose.IsCompleted)
        {
            guard.Token.ThrowIfCancellationRequested();
            time.Advance(WasmCapabilityHostFunctions.MqttDisconnectBudget);
            await Task.Yield();
        }

        await dispose;
        mqtt.Connection.DisposeCalls.Should().Be(1);
    }

    [Fact]
    public void Mqtt_publish_errors_when_no_broker_configured()
    {
        var mqtt = new RecordingMqttEgress();
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IMqttEgress>().Returns(mqtt);

        var env = ParseEnvelope(Sut(host, config: null).InvokeCapability(
            "mqtt_publish", JsonSerializer.Serialize(new { topic = "t", payload = "x" })));

        env.Ok.Should().BeFalse();
        env.Error.Should().Be("invalid_request");
        mqtt.CreateCalls.Should().Be(0);
    }

    [Fact]
    public void Mqtt_publish_requires_a_topic()
    {
        var mqtt = new RecordingMqttEgress();
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IMqttEgress>().Returns(mqtt);

        var env = ParseEnvelope(Sut(host, BrokerConfig).InvokeCapability(
            "mqtt_publish", JsonSerializer.Serialize(new { payload = "x" })));

        env.Ok.Should().BeFalse();
        env.Error.Should().Be("invalid_request");
        mqtt.CreateCalls.Should().Be(0);
    }

    private sealed class RecordingMqttEgress : IMqttEgress
    {
        public int CreateCalls { get; private set; }
        public MqttConnectionOptions? LastOptions { get; private set; }
        public RecordingMqttConnection Connection { get; init; } = new();

        public IMqttConnection CreateMqttConnection(MqttConnectionOptions options)
        {
            CreateCalls++;
            LastOptions = options;
            return Connection;
        }
    }

    private sealed class RecordingMqttConnection : IMqttConnection
    {
        public int ConnectCalls { get; private set; }
        public List<MqttOutboundMessage> Published { get; } = new();
        public bool IsConnected => ConnectCalls > 0;

        public Task ConnectAsync(CancellationToken cancellationToken)
        {
            ConnectCalls++;
            return Task.CompletedTask;
        }

        public Task PublishAsync(MqttOutboundMessage message, CancellationToken cancellationToken)
        {
            Published.Add(message);
            return Task.CompletedTask;
        }

        public Task SubscribeAsync(MqttSubscription subscription, CancellationToken cancellationToken)
            => throw new NotSupportedException("publish-only lane");

        public Task UnsubscribeAsync(string topicFilter, CancellationToken cancellationToken)
            => throw new NotSupportedException("publish-only lane");

        public TaskCompletionSource? DisposeGate { get; init; }
        public int DisposeCalls { get; private set; }

        public ValueTask DisposeAsync()
        {
            DisposeCalls++;
            return DisposeGate is null ? ValueTask.CompletedTask : new ValueTask(DisposeGate.Task);
        }
    }
}
