using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Reeve.Application.Abstractions;

namespace Reeve.Infrastructure.Tests.Cluster;

internal sealed class FakeClusterBus : IClusterBus, Reeve.Workloads.Abstractions.IWorkloadClusterBus
{
    public readonly List<(string Channel, object? Payload)> Published = new();

    private readonly Dictionary<string, Dictionary<Guid, Func<object?, CancellationToken, Task>>> _handlers = new();

    private readonly Dictionary<string, Dictionary<Guid, Func<CancellationToken, Task>>> _reconcilers = new();

    public Task PublishAsync<T>(string channel, T payload, CancellationToken cancellationToken = default)
    {
        Published.Add((channel, payload));
        return Task.CompletedTask;
    }

    public Task PublishToAsync<T>(
        IReadOnlyCollection<string> replicaIds, string channel, T payload, CancellationToken cancellationToken = default) =>
        PublishAsync(channel, payload, cancellationToken);

    public IDisposable Subscribe<T>(
        string channel,
        Func<T, CancellationToken, Task> handler,
        Func<CancellationToken, Task>? onReconcile = null,
        Func<CancellationToken, Task>? onMessagesLost = null)
    {
        var token = Guid.NewGuid();
        if (!_handlers.TryGetValue(channel, out var bucket))
        {
            bucket = new Dictionary<Guid, Func<object?, CancellationToken, Task>>();
            _handlers[channel] = bucket;
        }
        bucket[token] = (o, ct) => handler((T)o!, ct);

        if (onReconcile is not null)
        {
            if (!_reconcilers.TryGetValue(channel, out var recBucket))
            {
                recBucket = new Dictionary<Guid, Func<CancellationToken, Task>>();
                _reconcilers[channel] = recBucket;
            }
            recBucket[token] = onReconcile;
        }

        return new Subscription(this, channel, token);
    }

    IDisposable Reeve.Workloads.Abstractions.IWorkloadClusterBus.Subscribe<T>(
        string channel, Func<T, CancellationToken, Task> handler, Func<CancellationToken, Task>? onReconcile) =>
        Subscribe(channel, handler, onReconcile);

    public async Task DeliverAsync(string channel, object? payload)
    {
        if (!_handlers.TryGetValue(channel, out var bucket))
            return;

        var snapshot = new List<Func<object?, CancellationToken, Task>>(bucket.Values);
        foreach (var h in snapshot)
            await h(payload, CancellationToken.None).ConfigureAwait(false);
    }

    public int HandlerCount(string channel)
        => _handlers.TryGetValue(channel, out var bucket) ? bucket.Count : 0;

    public async Task TriggerReconcileAsync(string channel)
    {
        if (!_reconcilers.TryGetValue(channel, out var bucket))
            return;

        var snapshot = new List<Func<CancellationToken, Task>>(bucket.Values);
        foreach (var r in snapshot)
            await r(CancellationToken.None).ConfigureAwait(false);
    }

    private void Unsubscribe(string channel, Guid token)
    {
        if (_handlers.TryGetValue(channel, out var bucket))
        {
            bucket.Remove(token);
            if (bucket.Count == 0)
                _handlers.Remove(channel);
        }

        if (_reconcilers.TryGetValue(channel, out var recBucket))
        {
            recBucket.Remove(token);
            if (recBucket.Count == 0)
                _reconcilers.Remove(channel);
        }
    }

    private sealed class Subscription : IDisposable
    {
        private readonly FakeClusterBus _bus;
        private readonly string _channel;
        private readonly Guid _token;
        private int _disposed;

        public Subscription(FakeClusterBus bus, string channel, Guid token)
        {
            _bus = bus;
            _channel = channel;
            _token = token;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _bus.Unsubscribe(_channel, _token);
        }
    }
}
