using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using MQTTnet;
using Reeve.Infrastructure.Plugins.Mqtt;
using Reeve.PluginAbstractions.Mqtt;
using Reeve.Infrastructure.Security;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Mqtt;

internal static class MqttConnectionTestSupport
{
    public static readonly TimeSpan DeliveryBudget = TimeSpan.FromSeconds(15);

    public static readonly TimeSpan ConnectBudget = TimeSpan.FromSeconds(30);

    public const string ReadinessProbePayload = "__readiness_probe__";
    public static MqttConnection CreateConnection(
        MosquittoBrokerFixture broker,
        string role,
        Guid instanceId,
        MqttWill? will = null,
        MqttBirth? birth = null,
        string replicaId = "replica")
    {
        var options = new MqttConnectionOptions(Role: role, Will: will, Birth: birth, Host: broker.Host, Port: broker.Port);
        return new MqttConnection(options, replicaId, instanceId, NullLogger.Instance, HostTlsTrust.None, SoleLeader.Provider());
    }

    public static async Task ConnectAndWaitAsync(MqttConnection connection)
    {
        await connection.ConnectAsync(CancellationToken.None);
        await PollUntilAsync(() => connection.IsConnected, ConnectBudget,
            "MqttConnection did not connect to the broker in time.");
    }

    public static async Task PublishUntilReceivedAsync(
        IMqttConnection publisher,
        string topic,
        string payload,
        Task received,
        string failureMessage)
    {
        var until = Stopwatch.StartNew();
        while (!received.IsCompleted && until.Elapsed < ConnectBudget)
        {
            await publisher.PublishAsync(
                new MqttOutboundMessage(topic, payload, MqttReliability.AtLeastOnce), CancellationToken.None);
            var completed = await Task.WhenAny(received, Task.Delay(100));
            if (completed == received)
            {
                await received;
                return;
            }
        }

        if (!received.IsCompleted)
        {
            throw new TimeoutException($"{failureMessage} (waited {ConnectBudget.TotalSeconds:F0}s)");
        }

        await received;
    }

    public static async Task<RawMqttClient> ConnectRawClientAsync(MosquittoBrokerFixture broker, string clientId)
    {
        var client = new MqttClientFactory().CreateMqttClient();
        var options = new MqttClientOptionsBuilder()
            .WithClientId(clientId)
            .WithTcpServer(broker.Host, broker.Port)
            .WithCleanSession()
            .Build();
        await client.ConnectAsync(options, CancellationToken.None);
        return new RawMqttClient(client);
    }

    public static Task PublishRawAsync(IMqttClient client, string topic, string payload, int qos = 0) =>
        client.PublishAsync(
            new MqttApplicationMessageBuilder()
                .WithTopic(topic)
                .WithPayload(Encoding.UTF8.GetBytes(payload))
                .WithQualityOfServiceLevel((MQTTnet.Protocol.MqttQualityOfServiceLevel)qos)
                .Build(),
            CancellationToken.None);

    public static async Task PollUntilAsync(Func<bool> condition, TimeSpan budget, string failureMessage, int pollMs = 50)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < budget)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(pollMs);
        }

        throw new TimeoutException($"{failureMessage} (waited {budget.TotalSeconds:F0}s)");
    }

    public static async Task PollUntilAsync(Func<Task<bool>> condition, TimeSpan budget, string failureMessage)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < budget)
        {
            if (await condition())
            {
                return;
            }
        }

        throw new TimeoutException($"{failureMessage} (waited {budget.TotalSeconds:F0}s)");
    }
}

internal sealed class RawMqttClient : IAsyncDisposable
{
    public RawMqttClient(IMqttClient client) => Client = client;

    public IMqttClient Client { get; }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (Client.IsConnected)
            {
                await Client.DisconnectAsync();
            }
        }
        catch
        {
        }

        Client.Dispose();
    }
}

internal sealed class RecordingHandler
{
    private readonly ConcurrentQueue<MqttInboundMessage> _messages = new();

    public Func<MqttInboundMessage, CancellationToken, Task> Handler => (message, _) =>
    {
        _messages.Enqueue(message);
        return Task.CompletedTask;
    };

    public int Count => _messages.Count;

    public IReadOnlyList<MqttInboundMessage> Messages => _messages.ToArray();

    public IReadOnlyList<string> Payloads => _messages.Select(m => m.Payload).ToArray();

    public bool ContainsPayload(string payload) => _messages.Any(m => m.Payload == payload);
}
