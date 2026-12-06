using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Telemetry;
using Reeve.Contracts.Serialization;
using Reeve.Infrastructure.Cluster;
using StackExchange.Redis;

namespace Reeve.Infrastructure.Cluster;

public sealed class RedisClusterBus : IClusterBus, IDisposable
{
    public const int CurrentSchemaVersion = 1;

    internal static readonly JsonSerializerOptions JsonOptions = JsonSerializerOptionsDefaults.CanonicalWire;

    private readonly IConnectionMultiplexer _redis;
    private readonly ISubscriber _subscriber;
    private readonly IReplicaIdentity _replicaIdentity;
    private readonly DomainMetrics _metrics;
    private readonly ILogger<RedisClusterBus> _logger;

    private readonly ConcurrentDictionary<string, ConcurrentDictionary<Guid, Func<CancellationToken, Task>>> _reconcilers = new();

    private readonly ConcurrentDictionary<string, ChannelHandlers> _channelHandlers = new();

    private readonly object _mutationGate = new();

    internal static readonly TimeSpan RegistrationRetryInterval = TimeSpan.FromSeconds(5);

    internal static readonly TimeSpan RegistrationRetryCeiling = TimeSpan.FromMinutes(5);

    private readonly ITimer _registrationRetry;
    private bool _registrationRetryArmed;
    private int _registrationRetryFailures;
    private long _registrationAttempts;

    private bool _disposed;

    private long _backgroundStarted;
    private long _backgroundFinished;

    public RedisClusterBus(
        IConnectionMultiplexer redis,
        IReplicaIdentity replicaIdentity,
        DomainMetrics metrics,
        ILogger<RedisClusterBus> logger)
        : this(redis, replicaIdentity, metrics, logger, TimeProvider.System)
    {
    }

    internal RedisClusterBus(
        IConnectionMultiplexer redis,
        IReplicaIdentity replicaIdentity,
        DomainMetrics metrics,
        ILogger<RedisClusterBus> logger,
        TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(redis);
        ArgumentNullException.ThrowIfNull(replicaIdentity);
        ArgumentNullException.ThrowIfNull(metrics);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(timeProvider);
        _replicaIdentity = replicaIdentity;
        _metrics = metrics;
        _logger = logger;
        _redis = redis;
        _subscriber = redis.GetSubscriber();
        _redis.ConnectionRestored += OnConnectionRestored;
        _registrationRetry = timeProvider.CreateTimer(
            _ => RetryUnregistered(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public async Task PublishAsync<T>(string channel, T payload, CancellationToken cancellationToken = default)
    {
        _ = await PublishCountedAsync(channel, payload, cancellationToken).ConfigureAwait(false);
    }

    public async Task<long> PublishCountedAsync<T>(string channel, T payload, CancellationToken cancellationToken = default)
    {
        try
        {
            var json = SerializeEnvelope(payload);
            var hasOwnSubscription = HasRegisteredSubscription(channel);
            var receivers = await _subscriber.PublishAsync(RedisChannel.Literal(channel), json).ConfigureAwait(false);
            _metrics.RecordClusterBusPublished(channel);
            if (hasOwnSubscription)
                receivers = Math.Max(0, receivers - 1);
            return receivers;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Cluster bus: failed to publish on channel {Channel}.", channel);
            return 0;
        }
    }

    private bool HasRegisteredSubscription(string channel)
    {
        lock (_mutationGate)
            return _channelHandlers.TryGetValue(channel, out var bucket) && bucket.Registered;
    }

    public IDisposable Subscribe<T>(
        string channel,
        Func<T, CancellationToken, Task> handler,
        Func<CancellationToken, Task>? onReconcile = null)
    {
        var token = Guid.NewGuid();
        Action<RedisChannel, RedisValue> onMessage = (_, value) =>
        {
            var json = (string?)value;
            if (json is null)
                return;

            RunInBackground(async () =>
            {
                try
                {
                    await DispatchEnvelopeJsonAsync(channel, json, handler, CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Cluster bus: handler failed for channel {Channel}.", channel);
                }
            });
        };

        lock (_mutationGate)
        {
            if (onReconcile is not null)
                _reconcilers.GetOrAdd(channel, _ => new()).TryAdd(token, onReconcile);
            if (_channelHandlers.TryGetValue(channel, out var existing))
            {
                existing.Handlers[token] = onMessage;
                if (!existing.Registered && !TryRegister(channel, existing))
                    ArmRegistrationRetry(backOff: false);
            }
            else
            {
                var bucket = new ChannelHandlers();
                bucket.Handlers[token] = onMessage;
                _channelHandlers[channel] = bucket;
                if (!TryRegister(channel, bucket))
                    ArmRegistrationRetry(backOff: false);
            }
        }

        if (onReconcile is not null)
            QueueReconcile(channel, "subscribe", onReconcile);

        return new Subscription(this, channel, token);
    }

    internal async Task DispatchEnvelopeJsonAsync<T>(
        string channel,
        string json,
        Func<T, CancellationToken, Task> handler,
        CancellationToken cancellationToken)
    {
        ClusterEnvelope<T>? envelope;
        try
        {
            envelope = JsonSerializer.Deserialize<ClusterEnvelope<T>>(json, JsonOptions);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Cluster bus: failed to deserialize envelope on channel {Channel}.", channel);
            return;
        }

        if (envelope is null)
            return;

        if (string.Equals(envelope.OriginReplicaId, _replicaIdentity.ReplicaId, StringComparison.Ordinal))
            return;

        _metrics.RecordClusterBusReceived(channel);
        await handler(envelope.Payload, cancellationToken).ConfigureAwait(false);
    }

    internal string SerializeEnvelope<T>(T payload) =>
        SerializeEnvelopeAs(_replicaIdentity.ReplicaId, payload);

    internal static string SerializeEnvelopeAs<T>(string originReplicaId, T payload) =>
        JsonSerializer.Serialize(
            new ClusterEnvelope<T>(CurrentSchemaVersion, originReplicaId, payload), JsonOptions);

    private void OnConnectionRestored(object? sender, ConnectionFailedEventArgs e) =>
        RunInBackground(() =>
        {
            HandleConnectionRestored();
            return Task.CompletedTask;
        });

    internal void HandleConnectionRestored()
    {
        List<(string Channel, ChannelHandlers Bucket)> pending;
        lock (_mutationGate)
        {
            if (_disposed)
                return;
            pending = SnapshotUnregistered();
        }

        foreach (var channel in _reconcilers.Keys)
        {
            if (!pending.Exists(p => p.Channel == channel))
                QueueReconcile(channel, "connection-restored");
        }

        foreach (var (channel, bucket) in pending)
        {
            RetryRegistration(channel, bucket);
            QueueReconcile(channel, "resubscribe");
        }

        lock (_mutationGate)
            ArmRegistrationRetry(backOff: false);
    }

    private void RetryUnregistered()
    {
        var failed = false;
        try
        {
            List<(string Channel, ChannelHandlers Bucket)> pending;
            lock (_mutationGate)
            {
                _registrationRetryArmed = false;
                if (_disposed)
                    return;
                pending = SnapshotUnregistered()
                    .OrderBy(p => p.Bucket.LastRegistrationAttempt)
                    .ToList();
            }

            foreach (var (channel, bucket) in pending)
            {
                var registered = RetryRegistration(channel, bucket);
                if (registered == true)
                    QueueReconcile(channel, "resubscribe");
                else if (registered == false)
                {
                    failed = true;
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Cluster bus: subscription retry failed.");
            failed = true;
        }
        finally
        {
            lock (_mutationGate)
                ArmRegistrationRetry(backOff: failed);
        }
    }

    private List<(string Channel, ChannelHandlers Bucket)> SnapshotUnregistered() =>
        _channelHandlers
            .Where(kv => !kv.Value.Registered)
            .Select(kv => (kv.Key, kv.Value))
            .ToList();

    private bool? RetryRegistration(string channel, ChannelHandlers bucket)
    {
        lock (_mutationGate)
        {
            if (bucket.Registered || !_channelHandlers.TryGetValue(channel, out var current) || current != bucket)
                return null;
            return TryRegister(channel, bucket);
        }
    }

    private void ArmRegistrationRetry(bool backOff)
    {
        if (_disposed)
            return;

        if (_channelHandlers.Values.All(bucket => bucket.Registered))
        {
            _registrationRetryFailures = 0;
            return;
        }

        if (!_redis.IsConnected)
            return;

        if (backOff)
            _registrationRetryFailures = Math.Min(_registrationRetryFailures + 1, 16);
        else if (_registrationRetryArmed)
            return;

        var delay = RegistrationRetryInterval * Math.Pow(2, _registrationRetryFailures);
        _registrationRetryArmed = true;
        _registrationRetry.Change(delay < RegistrationRetryCeiling ? delay : RegistrationRetryCeiling, Timeout.InfiniteTimeSpan);
    }

    private bool TryRegister(string channel, ChannelHandlers bucket)
    {
        if (_disposed)
            return false;

        if (!_redis.IsConnected)
        {
            _logger.LogWarning(
                "Cluster bus: Redis disconnected; subscription to channel {Channel} deferred until reconnect.", channel);
            return false;
        }

        bucket.LastRegistrationAttempt = ++_registrationAttempts;
        try
        {
            _subscriber.Subscribe(RedisChannel.Literal(channel), bucket.FanOut);
            bucket.Registered = true;
            return true;
        }
        catch (Exception ex)
        {
            bucket.Registered = false;
            try { _subscriber.Unsubscribe(RedisChannel.Literal(channel), bucket.FanOut); }
            catch { }
            _logger.LogWarning(ex, "Cluster bus: failed to subscribe to channel {Channel}; retrying.", channel);
            return false;
        }
    }

    private void RunInBackground(Func<Task> work)
    {
        Interlocked.Increment(ref _backgroundStarted);
        _ = Task.Run(async () =>
        {
            try
            {
                await work().ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Increment(ref _backgroundFinished);
            }
        });
    }

    internal long BackgroundStarted => Volatile.Read(ref _backgroundStarted);

    internal bool BackgroundIdle
    {
        get
        {
            var finished = Volatile.Read(ref _backgroundFinished);
            return finished == Volatile.Read(ref _backgroundStarted);
        }
    }

    private void QueueReconcile(string channel, string trigger, Func<CancellationToken, Task>? only = null)
    {
        if (!_reconcilers.TryGetValue(channel, out var registered))
            return;
        var reconcilers = only is null ? registered.Values.ToArray() : [only];

        RunInBackground(async () =>
        {
            try
            {
                await Task.WhenAll(reconcilers.Select(reconcile => reconcile(CancellationToken.None))).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Cluster bus: reconcile ({Trigger}) failed for channel {Channel}.", trigger, channel);
            }
        });
    }

    private void Unsubscribe(string channel, Guid token)
    {
        lock (_mutationGate)
        {
            if (!_channelHandlers.TryGetValue(channel, out var bucket))
                return;

            bucket.Handlers.TryRemove(token, out _);
            if (_reconcilers.TryGetValue(channel, out var reconcilers))
            {
                reconcilers.TryRemove(token, out _);
                if (reconcilers.IsEmpty) _reconcilers.TryRemove(new KeyValuePair<string, ConcurrentDictionary<Guid, Func<CancellationToken, Task>>>(channel, reconcilers));
            }

            if (bucket.Handlers.IsEmpty)
            {
                _channelHandlers.TryRemove(channel, out _);
                bucket.Registered = false;
                try { _subscriber.Unsubscribe(RedisChannel.Literal(channel), bucket.FanOut); }
                catch { }
            }
        }
    }

    public void Dispose()
    {
        lock (_mutationGate)
        {
            _disposed = true;
            foreach (var (channel, bucket) in _channelHandlers)
            {
                bucket.Registered = false;
                try { _subscriber.Unsubscribe(RedisChannel.Literal(channel), bucket.FanOut); }
                catch { }
            }
        }
        _registrationRetry.Dispose();
        try { _redis.ConnectionRestored -= OnConnectionRestored; }
        catch { }
    }

    private sealed class ChannelHandlers
    {
        public readonly ConcurrentDictionary<Guid, Action<RedisChannel, RedisValue>> Handlers = new();

        public bool Registered;

        public long LastRegistrationAttempt;

        public readonly Action<RedisChannel, RedisValue> FanOut;

        public ChannelHandlers()
        {
            FanOut = (rc, rv) =>
            {
                foreach (var h in Handlers.Values)
                {
                    try { h(rc, rv); }
                    catch { }
                }
            };
        }
    }

    private sealed class Subscription : IDisposable
    {
        private readonly RedisClusterBus _bus;
        private readonly string _channel;
        private readonly Guid _token;
        private int _disposed;

        public Subscription(RedisClusterBus bus, string channel, Guid token)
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
