using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Telemetry;
using Reeve.Contracts.Serialization;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Reeve.Infrastructure.Workloads.Gateway.Sessions;
using Reeve.PluginAbstractions;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain.Entities;
using StackExchange.Redis;
using Reeve.Infrastructure.Configuration;
using WorkloadInstanceRef = Reeve.PluginAbstractions.WorkloadInstanceRef;

namespace Reeve.ObservationLoad;

internal sealed class CpuWindow
{
    private readonly TimeSpan _cpu = Process.GetCurrentProcess().TotalProcessorTime;
    private readonly long _started = Stopwatch.GetTimestamp();

    public (double CpuSeconds, double WallSeconds) Read()
    {
        var wall = Stopwatch.GetElapsedTime(_started).TotalSeconds;
        return ((Process.GetCurrentProcess().TotalProcessorTime - _cpu).TotalSeconds, wall);
    }

    public double Percent()
    {
        var (cpu, wall) = Read();
        return wall <= 0 ? 0 : Math.Round(100 * cpu / wall, 2);
    }
}

internal sealed class BenchHost : IAsyncDisposable
{
    private readonly ServiceProvider _services;

    private BenchHost(ServiceProvider services, IConnectionMultiplexer multiplexer)
    {
        _services = services;
        Multiplexer = multiplexer;
        Metrics = new ObservationMetrics(services.GetRequiredService<IMeterFactory>());
        Loggers = services.GetRequiredService<ILoggerFactory>();
        Store = new RedisObservationStore(multiplexer, Metrics, Loggers.CreateLogger<RedisObservationStore>());
        Bus = new BenchBus(multiplexer.GetSubscriber());
    }

    public IConnectionMultiplexer Multiplexer { get; }

    public ObservationMetrics Metrics { get; }

    public ILoggerFactory Loggers { get; }

    public RedisObservationStore Store { get; }

    public IClusterBus Bus { get; }

    public static async Task<BenchHost> ConnectAsync(string redis)
    {
        var services = new ServiceCollection();
        services.AddMetrics();
        services.AddLogging(builder => builder.AddConsole(console => console.LogToStandardErrorThreshold = LogLevel.Trace)
            .SetMinimumLevel(LogLevel.Warning));
        var multiplexer = await ReeveRedisConfiguration.ConnectAsync(redis, configuration =>
        {
            configuration.AbortOnConnectFail = false;
            configuration.ConnectTimeout = 5000;
        });
        return new BenchHost(services.BuildServiceProvider(), multiplexer);
    }

    public async ValueTask DisposeAsync()
    {
        Metrics.Dispose();
        await Multiplexer.DisposeAsync();
        await _services.DisposeAsync();
    }
}

internal sealed class BenchBus(ISubscriber redis) : IClusterBus
{
    public Task PublishAsync<T>(string channel, T payload, CancellationToken cancellationToken = default) =>
        PublishCountedAsync(channel, payload, cancellationToken);

    public Task<long> PublishCountedAsync<T>(string channel, T payload, CancellationToken cancellationToken = default) =>
        redis.PublishAsync(RedisChannel.Literal(channel), JsonSerializer.Serialize(payload, JsonSerializerOptionsDefaults.CanonicalWire));

    public IDisposable Subscribe<T>(
        string channel, Func<T, CancellationToken, Task> handler, Func<CancellationToken, Task>? onReconcile = null)
    {
        var messages = redis.Subscribe(RedisChannel.Literal(channel));
        messages.OnMessage(message => handler(
            JsonSerializer.Deserialize<T>((string)message.Message!, JsonSerializerOptionsDefaults.CanonicalWire)!, CancellationToken.None));
        _ = onReconcile?.Invoke(CancellationToken.None);
        return new Subscription(messages);
    }

    private sealed class Subscription(ChannelMessageQueue messages) : IDisposable
    {
        public void Dispose() => messages.Unsubscribe();
    }
}

internal sealed class RestoreLedger
{
    private readonly Lock _lock = new();
    private readonly Dictionary<Guid, List<long?>> _since = [];
    private long _verified;
    private long _unverified;

    public long Verified => Interlocked.Read(ref _verified);

    public long Unverified => Interlocked.Read(ref _unverified);

    public void Restored(Guid instanceId, long? carriedTo)
    {
        if (carriedTo is null) Interlocked.Increment(ref _unverified);
        else Interlocked.Increment(ref _verified);
        lock (_lock)
        {
            if (!_since.TryGetValue(instanceId, out var made)) _since[instanceId] = made = [];
            made.Add(carriedTo);
        }
    }

    public IReadOnlyList<long?> TakeSince(Guid instanceId)
    {
        lock (_lock) return _since.Remove(instanceId, out var made) ? made : [];
    }
}

internal sealed class CountingConsumer(RestoreLedger restores, int delayMs = 0) : IAdapterObservationConsumer
{
    private const int SamplesKept = 5;

    private readonly Lock _lock = new();
    private readonly Dictionary<string, long> _gaps = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, long> _highest = [];
    private readonly Dictionary<Guid, long> _lowest = [];
    private readonly List<double> _lags = [];
    private readonly List<string> _uncoveredSamples = [];
    private long _observations;
    private long _advances;
    private long _skippedForward;
    private long _skippedCovered;
    private long _skippedUncovered;

    public IReadOnlySet<string> ObservedDataKinds => new HashSet<string>(StringComparer.Ordinal) { BenchFrames.Kind };

    public ObservedTelemetry ObservedTelemetry => ObservedTelemetry.None;

    public long Observations => Interlocked.Read(ref _observations);

    public long Advances => Interlocked.Read(ref _advances);

    public long SkippedBeforeFirst
    {
        get { lock (_lock) return _lowest.Values.Sum(first => first - 1); }
    }

    public long HighestSum
    {
        get { lock (_lock) return _highest.Values.Sum(); }
    }

    public long SkippedForward => Interlocked.Read(ref _skippedForward);

    public long SkippedCovered => Interlocked.Read(ref _skippedCovered);

    public long SkippedUncovered => Interlocked.Read(ref _skippedUncovered);

    public IReadOnlyList<string> UncoveredSamples()
    {
        lock (_lock) return [.. _uncoveredSamples];
    }

    public IReadOnlyDictionary<string, long> Gaps()
    {
        lock (_lock) return new Dictionary<string, long>(_gaps, StringComparer.Ordinal);
    }

    public IReadOnlyList<double> Lags()
    {
        lock (_lock) return [.. _lags];
    }

    public async ValueTask ObserveAsync(AdapterObservation observation, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(observation);
        if (delayMs > 0) await Task.Delay(delayMs, ct).ConfigureAwait(false);
        var lag = (DateTimeOffset.UtcNow - observation.ReceivedAtUtc).TotalMilliseconds;
        Interlocked.Increment(ref _observations);
        lock (_lock)
        {
            var instanceId = observation.Instance.InstanceId;
            if (observation.Sequence < _lowest.GetValueOrDefault(instanceId, long.MaxValue))
                _lowest[instanceId] = observation.Sequence;
            if (observation.Sequence <= _highest.GetValueOrDefault(instanceId)) return;
            var since = restores.TakeSince(instanceId);
            if (_highest.TryGetValue(instanceId, out var was))
            {
                var skipped = observation.Sequence - was - 1;
                _skippedForward += skipped;
                if (skipped > 0) Charge(instanceId, was, observation.Sequence, skipped, since);
            }

            _highest[instanceId] = observation.Sequence;
            _advances++;
            _lags.Add(lag);
        }
    }

    public ValueTask OnObservationGapAsync(AdapterObservationGap gap, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(gap);
        lock (_lock) _gaps[gap.Reason.ToString()] = _gaps.GetValueOrDefault(gap.Reason.ToString()) + 1;
        return ValueTask.CompletedTask;
    }

    private void Charge(Guid instanceId, long was, long next, long skipped, IReadOnlyList<long?> since)
    {
        if (since.Any(carriedTo => carriedTo >= next - 1))
        {
            _skippedCovered += skipped;
            return;
        }

        _skippedUncovered += skipped;
        if (_uncoveredSamples.Count >= SamplesKept) return;
        var reached = since.Count == 0 ? "no restore since the previous entry"
            : $"{since.Count} restore(s) since, reaching {string.Join(", ", since.Select(q => q?.ToString() ?? "unread"))}";
        _uncoveredSamples.Add($"{instanceId:N} {was}->{next} ({reached})");
    }
}

internal sealed class BenchCheckpoints(int checkpointBytes, RestoreLedger? ledger = null,
    Func<Guid, CancellationToken, Task<ObservationCheckpointRecord?>>? readCheckpoint = null)
    : IAdapterObservationCheckpointSource
{
    private const int Framing = 47;

    private long _restores;

    public long Restores => Interlocked.Read(ref _restores);

    public ValueTask<AdapterObservationCheckpoint?> CreateCheckpointAsync(WorkloadInstanceRef instance, CancellationToken ct) =>
        ValueTask.FromResult<AdapterObservationCheckpoint?>(
            checkpointBytes <= 0 ? null : new AdapterObservationCheckpoint(Stamped(), true));

    public async ValueTask RestoreCheckpointAsync(WorkloadInstanceRef instance, string checkpointJson, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(instance);
        Interlocked.Increment(ref _restores);
        if (ledger is null) return;
        var record = readCheckpoint is null ? null : await readCheckpoint(instance.InstanceId, ct).ConfigureAwait(false);
        var same = record is { } held && string.Equals(held.Json, checkpointJson, StringComparison.Ordinal);
        ledger.Restored(instance.InstanceId, same ? record!.Q : null);
    }

    private string Stamped() =>
        $"{{\"n\":\"{Guid.NewGuid():N}\",\"s\":\"{new string('a', Math.Max(checkpointBytes - Framing, 1))}\"}}";
}

internal sealed class BenchRouter(IAdapterObservationConsumer consumer, BenchCheckpoints checkpoints) : IPluginDataFrameRouter
{
    private readonly BenchCheckpoints _checkpoints = checkpoints;
    private readonly BenchPlugin _plugin = new(consumer, checkpoints);

    public BenchCheckpoints Checkpoints => _checkpoints;

    public IAdapterTelemetryIngestor? ResolveIngestor(Guid pluginInstanceId) => null;

    public bool IsInstanceLoaded(Guid pluginInstanceId) => true;

    public IAdapterDataFrameIngestor? ResolveDataFrameIngestor(Guid pluginInstanceId) => null;

    public IAdapterObservationConsumer? ResolveObservationConsumer(Guid pluginInstanceId) => consumer;

    public string? GetPluginVersion(Guid pluginInstanceId) => "1.0.0";

    public PluginIncarnation? ResolvePluginIncarnation(Guid pluginInstanceId) => new(_plugin, 1);
}

internal sealed class BenchPlugin(IAdapterObservationConsumer consumer, IAdapterObservationCheckpointSource checkpoints)
    : IReevePlugin, IAdapterObservationConsumer, IAdapterObservationCheckpointSource
{
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public PluginHealthReport GetHealth() => throw new NotSupportedException();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public IReadOnlySet<string> ObservedDataKinds => consumer.ObservedDataKinds;
    public ObservedTelemetry ObservedTelemetry => consumer.ObservedTelemetry;
    public ValueTask ObserveAsync(AdapterObservation observation, CancellationToken ct) => consumer.ObserveAsync(observation, ct);
    public ValueTask OnObservationGapAsync(AdapterObservationGap gap, CancellationToken ct) =>
        consumer.OnObservationGapAsync(gap, ct);
    public ValueTask<AdapterObservationCheckpoint?> CreateCheckpointAsync(WorkloadInstanceRef instance, CancellationToken ct) =>
        checkpoints.CreateCheckpointAsync(instance, ct);
    public ValueTask RestoreCheckpointAsync(WorkloadInstanceRef instance, string checkpointJson, CancellationToken ct) =>
        checkpoints.RestoreCheckpointAsync(instance, checkpointJson, ct);
}

internal sealed class BenchOptInResolver(string workloadId, IAdapterObservationConsumer consumer,
    IAdapterObservationCheckpointSource checkpoints) : IObservationOptInResolver
{
    public ValueTask<ObservationOptIn> ResolveAsync(Guid instanceId, CancellationToken ct) =>
        ValueTask.FromResult(BenchFrames.OptIn);

    public ValueTask<ObservationCheckpointTarget?> ResolveCheckpointsAsync(Guid instanceId, CancellationToken ct) =>
        ValueTask.FromResult<ObservationCheckpointTarget?>(
            new ObservationCheckpointTarget(new WorkloadInstanceRef(instanceId, workloadId), instanceId, 1, checkpoints));

    public ValueTask<ObservationConsumerTarget?> ResolveConsumerAsync(Guid instanceId, CancellationToken ct) =>
        ValueTask.FromResult<ObservationConsumerTarget?>(
            new ObservationConsumerTarget(new WorkloadInstanceRef(instanceId, workloadId), instanceId, 1, consumer));

    public ValueTask<string?> ResolveWorkloadIdAsync(Guid instanceId, CancellationToken ct) =>
        ValueTask.FromResult<string?>(workloadId);
}

internal sealed class BenchRepository(IReadOnlyList<WorkloadInstance> rows) : IWorkloadInstanceRepository
{
    public Task<IReadOnlyList<WorkloadInstance>> ListAllAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(rows);

    public Task<WorkloadInstance?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        Task.FromResult(rows.FirstOrDefault(row => row.Id == id));

    public Task<WorkloadInstance?> GetByWorkloadAsync(Guid pluginInstanceId, string workloadId,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public Task<IReadOnlyList<WorkloadInstance>> ListByPluginInstanceAsync(Guid pluginInstanceId,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public Task<IReadOnlyList<WorkloadInstance>> ListByStateAsync(WorkloadInstanceState state,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public Task<IReadOnlyDictionary<WorkloadInstanceState, int>> CountByStateAsync(CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task AddAsync(WorkloadInstance instance, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task UpdateAsync(WorkloadInstance instance, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<bool> TrySetRestoreBindingUnresolvedAsync(Guid workloadInstanceId, DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public Task DeleteAsync(WorkloadInstance instance, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();
}

internal sealed class BenchSessionRegistry : IWorkloadSessionRegistry
{
    public event Action<WorkloadSessionInfo>? LocalSessionOpened { add { } remove { } }

    public event Action<WorkloadSessionInfo>? LocalSessionClosed { add { } remove { } }

    public ValueTask<AdapterSessionLocation> LocateAsync(Guid instanceId, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<AdapterSessionLocation>(new AdapterSessionLocation.Nowhere());

    public ValueTask<bool> IsOnlineAsync(Guid instanceId, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(false);

    public ValueTask<WorkloadSessionInfo?> GetSessionAsync(Guid instanceId, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<WorkloadSessionInfo?>(null);

    public ValueTask<IReadOnlyList<WorkloadSessionInfo>> GetAllAsync(CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<IReadOnlyList<WorkloadSessionInfo>>([]);

    public ValueTask<WorkloadSessionInfo> RegisterAsync(IWorkloadSessionHandle handle,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public ValueTask TouchAsync(Guid instanceId, Guid sessionId, DateTimeOffset activityUtc,
        CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

    public ValueTask<bool> RemoveAsync(Guid instanceId, Guid sessionId, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(false);

    public ValueTask<Reeve.Infrastructure.Workloads.Gateway.WorkloadCommandDispatch> SendCommandAsync(Guid instanceId,
        Reeve.Adapters.Protocol.AdapterCommand command, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public ValueTask<Reeve.Infrastructure.Workloads.Gateway.WorkloadCommandAwaitOutcome> SendCommandAndAwaitAsync(
        Guid instanceId, Reeve.Adapters.Protocol.AdapterCommand command, TimeSpan timeout,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public ValueTask<bool> SendFrameAsync(Guid instanceId, Reeve.Adapters.Protocol.Session.SessionEnvelope envelope,
        CancellationToken cancellationToken = default) => ValueTask.FromResult(false);

    public ValueTask<WorkloadSessionLocality> GetLocalityAsync(Guid instanceId, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(WorkloadSessionLocality.Remote);
}

internal static class BenchFrames
{
    public const string Kind = "k";
    public const string ModuleId = "acme/bench-adapter";

    public static readonly ObservationOptIn OptIn =
        ObservationOptIn.From(new HashSet<string>(StringComparer.Ordinal) { Kind }, ObservedTelemetry.None, ModuleId, "1.0.0");

    public static byte[] Payload(int size)
    {
        var filler = new string('a', Math.Max(size - 8, 1));
        return System.Text.Encoding.UTF8.GetBytes($"{{\"k\":\"{filler}\"}}");
    }
}
