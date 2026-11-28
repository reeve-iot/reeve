using Microsoft.Extensions.Logging.Abstractions;
using MQTTnet;
using MQTTnet.Packets;
using NSubstitute;
using Reeve.Infrastructure.Plugins.Mqtt;
using Reeve.Infrastructure.Security;
using Reeve.PluginAbstractions.Mqtt;

namespace Reeve.Infrastructure.Tests.Plugins.Mqtt;

internal sealed class LeadingConnection
{

    private LeadingConnection(MqttConnection connection, IMqttClient client, Func<Task> raiseConnected)
    {
        Connection = connection;
        Client = client;
        RaiseConnected = raiseConnected;
    }

    public MqttConnection Connection { get; }

    public IMqttClient Client { get; }

    public Func<Task> RaiseConnected { get; }

    public static async Task<LeadingConnection> StartAsync(MqttConnectionOptions options)
    {
        var client = Substitute.For<IMqttClient>();
        var link = new Link();
        Func<MqttClientConnectedEventArgs, Task>? connected = null;
        client.ConnectedAsync += Arg.Do<Func<MqttClientConnectedEventArgs, Task>>(handler => connected = handler);
        client.IsConnected.Returns(_ => link.Up);
        client.SubscribeAsync(Arg.Any<MqttClientSubscribeOptions>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(new MqttClientSubscribeResult(0, Array.Empty<MqttClientSubscribeResultItem>(), string.Empty, Array.Empty<MqttUserProperty>())));
        client.PublishAsync(Arg.Any<MqttApplicationMessage>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(new MqttClientPublishResult(null, MqttClientPublishReasonCode.Success, string.Empty, Array.Empty<MqttUserProperty>())));
        client.DisconnectAsync(Arg.Any<MqttClientDisconnectOptions>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                link.Up = false;
                return Task.CompletedTask;
            });
        client.ConnectAsync(Arg.Any<MqttClientOptions>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                link.Up = true;
                await connected!(null!);
                link.Connected.TrySetResult();
                return new MqttClientConnectResult();
            });

        var connection = new MqttConnection(
            options with { Host = options.Host ?? "localhost" }, replicaId: "replica-1", instanceId: Guid.NewGuid(), NullLogger.Instance, client, HostTlsTrust.None, SoleLeader.Provider());
        await connection.ConnectAsync(CancellationToken.None);
        await link.Connected.Task.WaitAsync(TimeSpan.FromSeconds(10));
        return new LeadingConnection(connection, client, () => connected!(null!));
    }

    private sealed class Link
    {
        public volatile bool Up;

        public TaskCompletionSource Connected { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
