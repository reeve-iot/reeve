using System.Text.Json;
using Microsoft.Extensions.Logging;
using Orleans.Runtime;
using Reeve.Application.Abstractions;
using Reeve.Application.Telemetry;
using Reeve.Contracts.Serialization;

namespace Reeve.Infrastructure.BackendCluster.Link;

internal sealed partial class ClusterBus : IClusterBus, IDisposable
{
    internal static readonly JsonSerializerOptions JsonOptions = JsonSerializerOptionsDefaults.CanonicalWire;

    private readonly Lock gate = new();
    private readonly Dictionary<SiloAddress, SerialQueue<Message>> peers = [];
    private readonly HashSet<Subscription> subscriptions = [];
    private readonly BackendReplicas replicas;
    private readonly ReplicaLink link;
    private readonly DomainMetrics metrics;
    private readonly ILogger<ClusterBus> logger;

    public ClusterBus(BackendReplicas replicas, ReplicaLink link, DomainMetrics metrics, ILogger<ClusterBus> logger)
    {
        this.replicas = replicas;
        this.link = link;
        this.metrics = metrics;
        this.logger = logger;
        link.Received += OnReceived;
        replicas.Changed += OnReplicasChanged;
        OnReplicasChanged();
    }

    public Task PublishAsync<T>(string channel, T payload, CancellationToken cancellationToken = default) =>
        PublishCountedAsync(channel, payload, cancellationToken);

    public Task<long> PublishCountedAsync<T>(string channel, T payload, CancellationToken cancellationToken = default) =>
        Task.FromResult(Send(channel, payload));

    public IDisposable Subscribe<T>(
        string channel,
        Func<T, CancellationToken, Task> handler,
        Func<CancellationToken, Task>? onReconcile = null)
    {
        var messages = new SerialQueue<string>(
            (json, ended) =>
            {
                metrics.RecordClusterBusReceived(channel);
                return handler(JsonSerializer.Deserialize<T>(json, JsonOptions)!, ended);
            },
            (_, exception) => LogHandlerFailed(logger, exception, channel));
        var subscription = new Subscription(this, channel, messages, onReconcile);
        lock (gate)
        {
            subscriptions.Add(subscription);
        }

        Reconcile(subscription);
        return subscription;
    }

    public void Dispose()
    {
        replicas.Changed -= OnReplicasChanged;
        link.Received -= OnReceived;
        lock (gate)
        {
            foreach (var peer in peers.Values)
            {
                peer.Dispose();
            }

            foreach (var subscription in subscriptions)
            {
                subscription.Messages.Dispose();
            }

            peers.Clear();
            subscriptions.Clear();
        }
    }

    private long Send<T>(string channel, T payload)
    {
        SerialQueue<Message>[] receivers;
        lock (gate)
        {
            receivers = [.. peers.Values];
        }

        if (receivers.Length == 0)
        {
            return 0;
        }

        try
        {
            var message = new Message(channel, JsonSerializer.Serialize(payload, JsonOptions));
            foreach (var receiver in receivers)
            {
                receiver.Add(message);
            }

            metrics.RecordClusterBusPublished(channel);
            return receivers.Length;
        }
        catch (Exception exception)
        {
            LogPublishFailed(logger, exception, channel);
            return 0;
        }
    }

    private void OnReceived(string channel, string json)
    {
        lock (gate)
        {
            foreach (var subscription in subscriptions.Where(subscription => subscription.Channel == channel))
            {
                subscription.Messages.Add(json);
            }
        }
    }

    private void OnReplicasChanged()
    {
        Subscription[] outdated = [];
        lock (gate)
        {
            var others = replicas.OtherSilos.ToHashSet();
            foreach (var left in peers.Keys.Where(silo => !others.Contains(silo)).ToList())
            {
                peers.Remove(left, out var queue);
                queue!.Dispose();
            }

            foreach (var appeared in others.Where(silo => !peers.ContainsKey(silo)))
            {
                peers.Add(appeared, OpenPeer(appeared));
                outdated = [.. subscriptions];
            }
        }

        foreach (var subscription in outdated)
        {
            Reconcile(subscription);
        }
    }

    private SerialQueue<Message> OpenPeer(SiloAddress silo) => new(
        (message, _) => link.To(silo).Deliver(message.Channel, message.Json),
        (message, exception) => LogSendFailed(logger, exception, message.Channel, silo.ToString()));

    private void Reconcile(Subscription subscription)
    {
        if (subscription.OnReconcile is { } reconcile)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await reconcile(subscription.Messages.Ended).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (subscription.Messages.Ended.IsCancellationRequested)
                {
                }
                catch (Exception exception)
                {
                    LogReconcileFailed(logger, exception, subscription.Channel);
                }
            });
        }
    }

    private void End(Subscription subscription)
    {
        lock (gate)
        {
            subscriptions.Remove(subscription);
        }

        subscription.Messages.Dispose();
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Cluster bus: failed to publish on channel {Channel}.")]
    private static partial void LogPublishFailed(ILogger logger, Exception exception, string channel);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Cluster bus: failed to send a message on channel {Channel} to the replica at {Silo}; it is lost.")]
    private static partial void LogSendFailed(ILogger logger, Exception exception, string channel, string silo);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Cluster bus: handler failed for channel {Channel}.")]
    private static partial void LogHandlerFailed(ILogger logger, Exception exception, string channel);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Cluster bus: reconcile failed for channel {Channel}.")]
    private static partial void LogReconcileFailed(ILogger logger, Exception exception, string channel);

    private sealed record Message(string Channel, string Json);

    private sealed class Subscription(
        ClusterBus bus, string channel, SerialQueue<string> messages, Func<CancellationToken, Task>? onReconcile) : IDisposable
    {
        public string Channel { get; } = channel;

        public SerialQueue<string> Messages { get; } = messages;

        public Func<CancellationToken, Task>? OnReconcile { get; } = onReconcile;

        public void Dispose() => bus.End(this);
    }
}
