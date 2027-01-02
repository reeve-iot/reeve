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

    private static readonly TimeSpan NoticeRetry = TimeSpan.FromSeconds(1);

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

    public Task PublishAsync<T>(string channel, T payload, CancellationToken cancellationToken = default)
    {
        Send(channel, payload, Everyone);
        return Task.CompletedTask;
    }

    public Task PublishToAsync<T>(
        IReadOnlyCollection<string> replicaIds, string channel, T payload, CancellationToken cancellationToken = default)
    {
        var named = replicaIds.Select(replicas.AddressOf).ToHashSet();
        Send(channel, payload, named.Contains);
        return Task.CompletedTask;
    }

    public IDisposable Subscribe<T>(
        string channel,
        Func<T, CancellationToken, Task> handler,
        Func<CancellationToken, Task>? onReconcile = null,
        Func<CancellationToken, Task>? onMessagesLost = null)
    {
        var messages = new SerialQueue<string>(
            (json, ended) =>
            {
                metrics.RecordClusterBusReceived(channel);
                return handler(JsonSerializer.Deserialize<T>(json, JsonOptions)!, ended);
            },
            (_, exception) => LogHandlerFailed(logger, exception, channel));
        var subscription = new Subscription(this, channel, messages, onReconcile, onMessagesLost ?? onReconcile);
        lock (gate)
        {
            subscriptions.Add(subscription);
        }

        Run(subscription, subscription.OnReconcile);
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

    private static bool Everyone(SiloAddress silo) => true;

    private void Send<T>(string channel, T payload, Func<SiloAddress, bool> receives)
    {
        SerialQueue<Message>[] receivers;
        lock (gate)
        {
            receivers = [.. peers.Where(peer => receives(peer.Key)).Select(peer => peer.Value)];
        }

        if (receivers.Length == 0)
        {
            return;
        }

        try
        {
            var message = new Message(channel, JsonSerializer.Serialize(payload, JsonOptions));
            foreach (var receiver in receivers)
            {
                receiver.Add(message);
            }

            metrics.RecordClusterBusPublished(channel);
        }
        catch (Exception exception)
        {
            LogPublishFailed(logger, exception, channel);
        }
    }

    private void OnReceived(string channel, string json)
    {
        if (channel == ClusterChannels.MessagesMissed)
        {
            ReconcileAll(lost: true);
            return;
        }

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
        var lost = false;
        lock (gate)
        {
            var others = replicas.OtherSilos.ToHashSet();
            foreach (var left in peers.Keys.Where(silo => !others.Contains(silo)).ToList())
            {
                lost = true;
                peers.Remove(left, out var queue);
                queue!.Dispose();
            }

            foreach (var appeared in others.Where(silo => !peers.ContainsKey(silo)))
            {
                var peer = OpenPeer(appeared);
                peers.Add(appeared, peer);
                peer.Add(new Message(ClusterChannels.MessagesMissed, string.Empty));
            }
        }

        ReconcileAll(lost);
    }

    private SerialQueue<Message> OpenPeer(SiloAddress silo) => new(
        (message, ended) => SendAsync(silo, message, ended),
        (message, exception) => LogSendFailed(logger, exception, message.Channel, silo.ToString()));

    private async Task SendAsync(SiloAddress silo, Message message, CancellationToken ended)
    {
        try
        {
            await link.To(silo).Deliver(message.Channel, message.Json).ConfigureAwait(false);
        }
        catch (Exception exception) when (!ended.IsCancellationRequested)
        {
            LogSendFailed(logger, exception, message.Channel, silo.ToString());
            while (!await TryNotifyOfLossAsync(silo).ConfigureAwait(false))
            {
                await Task.Delay(NoticeRetry, ended).ConfigureAwait(false);
            }
        }
    }

    private async Task<bool> TryNotifyOfLossAsync(SiloAddress silo)
    {
        try
        {
            await link.To(silo).Deliver(ClusterChannels.MessagesMissed, string.Empty).ConfigureAwait(false);
            return true;
        }
        catch (Exception exception)
        {
            LogNoticeFailed(logger, exception, silo.ToString());
            return false;
        }
    }

    private void ReconcileAll(bool lost)
    {
        Subscription[] current;
        lock (gate)
        {
            current = [.. subscriptions];
        }

        foreach (var subscription in current)
        {
            Run(subscription, lost ? subscription.OnMessagesLost : subscription.OnReconcile);
        }
    }

    private void Run(Subscription subscription, Func<CancellationToken, Task>? callback)
    {
        if (callback is { } reconcile)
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

    [LoggerMessage(Level = LogLevel.Warning, Message = "Cluster bus: failed to send a message on channel {Channel} to the replica at {Silo}; it is lost, and the replica is told to read its state again.")]
    private static partial void LogSendFailed(ILogger logger, Exception exception, string channel, string silo);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Cluster bus: the replica at {Silo} could not be told that it missed a message; it is told again.")]
    private static partial void LogNoticeFailed(ILogger logger, Exception exception, string silo);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Cluster bus: handler failed for channel {Channel}.")]
    private static partial void LogHandlerFailed(ILogger logger, Exception exception, string channel);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Cluster bus: reconcile failed for channel {Channel}.")]
    private static partial void LogReconcileFailed(ILogger logger, Exception exception, string channel);

    private sealed record Message(string Channel, string Json);

    private sealed class Subscription(
        ClusterBus bus, string channel, SerialQueue<string> messages, Func<CancellationToken, Task>? onReconcile,
        Func<CancellationToken, Task>? onMessagesLost) : IDisposable
    {
        public string Channel { get; } = channel;

        public SerialQueue<string> Messages { get; } = messages;

        public Func<CancellationToken, Task>? OnReconcile { get; } = onReconcile;

        public Func<CancellationToken, Task>? OnMessagesLost { get; } = onMessagesLost;

        public void Dispose() => bus.End(this);
    }
}
