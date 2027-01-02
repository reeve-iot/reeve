using System.Text.Json;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.BackendCluster.Link;

namespace Reeve.Infrastructure.IntegrationTests.Cluster;

internal sealed class LinkedClusterBuses
{
    private readonly Lock gate = new();
    private readonly List<Bus> buses = [];

    public IClusterBus Add()
    {
        var bus = new Bus(this);
        foreach (var other in Others(bus)) other.Reconcile();
        lock (gate) buses.Add(bus);
        return bus;
    }

    private Bus[] Others(Bus sender)
    {
        lock (gate) return [.. buses.Where(bus => bus != sender)];
    }

    private sealed class Bus(LinkedClusterBuses links) : IClusterBus
    {
        private readonly Lock gate = new();
        private readonly List<Subscription> subscriptions = [];

        public Task PublishAsync<T>(string channel, T payload, CancellationToken cancellationToken = default)
        {
            var json = JsonSerializer.Serialize(payload, ClusterBus.JsonOptions);
            foreach (var other in links.Others(this)) other.Receive(channel, json);
            return Task.CompletedTask;
        }

        public Task PublishToAsync<T>(
            IReadOnlyCollection<string> replicaIds, string channel, T payload, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("The linked buses have no replica ids to publish to.");

        public IDisposable Subscribe<T>(
            string channel, Func<T, CancellationToken, Task> handler, Func<CancellationToken, Task>? onReconcile = null,
            Func<CancellationToken, Task>? onMessagesLost = null)
        {
            var messages = new SerialQueue<string>(
                (json, ended) => handler(JsonSerializer.Deserialize<T>(json, ClusterBus.JsonOptions)!, ended), (_, _) => { });
            var subscription = new Subscription(channel, messages, onReconcile, Remove);
            lock (gate) subscriptions.Add(subscription);
            subscription.Reconcile();
            return subscription;
        }

        public void Reconcile()
        {
            lock (gate)
                foreach (var subscription in subscriptions) subscription.Reconcile();
        }

        private void Receive(string channel, string json)
        {
            lock (gate)
                foreach (var subscription in subscriptions.Where(subscription => subscription.Channel == channel))
                    subscription.Messages.Add(json);
        }

        private void Remove(Subscription subscription)
        {
            lock (gate) subscriptions.Remove(subscription);
        }
    }

    private sealed record Subscription(
        string Channel, SerialQueue<string> Messages, Func<CancellationToken, Task>? OnReconcile, Action<Subscription> Remove) : IDisposable
    {
        public void Reconcile()
        {
            if (OnReconcile is not null) _ = Task.Run(() => OnReconcile(Messages.Ended));
        }

        public void Dispose()
        {
            Remove(this);
            Messages.Dispose();
        }
    }
}
