using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Telemetry;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.Workloads.Abstractions;
using WorkloadInstanceRef = Reeve.PluginAbstractions.WorkloadInstanceRef;

namespace Reeve.Infrastructure.Workloads.Gateway.Observation;

internal sealed class ObservationFollowSet : IAsyncDisposable
{
    private readonly IServiceScopeFactory _scopes;
    private readonly IPluginDataFrameRouter _router;
    private readonly IObservationOptInResolver _optIns;
    private readonly RedisObservationStore _store;
    private readonly ObservationLocalSessions _localSessions;
    private readonly ObservationDispatchGate _gate;
    private readonly ObservationPresence _presence;
    private readonly WorkloadObservationReplicationOptions _options;
    private readonly ObservationProcessBudget _queueBudget;
    private readonly TimeProvider _time;
    private readonly ObservationMetrics _metrics;
    private readonly ILoggerFactory _loggers;
    private readonly ILogger _logger;

    private readonly Lock _lock = new();
    private Dictionary<Guid, Held> _readers = [];
    private IReadOnlyList<Guid> _instances = [];
    private bool _disposed;

    public ObservationFollowSet(
        IServiceScopeFactory scopes,
        IPluginDataFrameRouter router,
        IObservationOptInResolver optIns,
        RedisObservationStore store,
        ObservationLocalSessions localSessions,
        ObservationDispatchGate gate,
        IWorkloadSessionRegistry sessions,
        IOptions<WorkloadObservationReplicationOptions> options,
        TimeProvider time,
        ObservationMetrics metrics,
        ILoggerFactory loggers)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(loggers);
        _scopes = scopes;
        _router = router;
        _optIns = optIns;
        _store = store;
        _localSessions = localSessions;
        _gate = gate;
        _presence = new ObservationPresence(sessions, time);
        _options = options.Value;
        _queueBudget = new ObservationProcessBudget(_options.ReaderQueueProcessBytes);
        _time = time;
        _metrics = metrics;
        _loggers = loggers;
        _logger = loggers.CreateLogger<ObservationFollowSet>();
    }

    public IReadOnlyList<Guid> Instances
    {
        get { lock (_lock) return _instances; }
    }

    public ObservationInstanceReader? Find(Guid instanceId)
    {
        lock (_lock) return _readers.GetValueOrDefault(instanceId)?.Reader;
    }

    public IReadOnlyList<ObservationInstanceReader> Readers()
    {
        lock (_lock) return [.. _readers.Values.Select(held => held.Reader)];
    }

    public async Task RefreshAsync(CancellationToken ct)
    {
        var wanted = await WantedAsync(ct).ConfigureAwait(false);
        Dictionary<Guid, Held> held;
        lock (_lock) held = new Dictionary<Guid, Held>(_readers);

        var added = new Dictionary<Guid, Held>();
        foreach (var (instanceId, followed) in wanted)
        {
            if (await TryBindAsync(followed, ct).ConfigureAwait(false) is not { } binding) continue;
            if (held.TryGetValue(instanceId, out var standing) && standing.Binding.Matches(binding)) continue;
            var reader = Create(followed, binding);
            added[instanceId] = new Held(reader, binding);
        }

        List<Held> departed = [];
        lock (_lock)
        {
            var next = new Dictionary<Guid, Held>();
            foreach (var (instanceId, reader) in _readers)
            {
                if (!_disposed && wanted.ContainsKey(instanceId) && !added.ContainsKey(instanceId)) next[instanceId] = reader;
                else departed.Add(reader);
            }

            foreach (var (instanceId, reader) in added)
            {
                if (!_disposed && wanted.ContainsKey(instanceId) && next.TryAdd(instanceId, reader)) continue;
                departed.Add(reader);
            }

            _readers = next;
            _instances = [.. next.Keys.Order()];
        }

        foreach (var heldReader in departed)
            _ = Task.Run(() => DisposeQuietlyAsync(heldReader.Reader), CancellationToken.None);
    }

    public async ValueTask DisposeAsync()
    {
        List<Held> readers;
        lock (_lock)
        {
            _disposed = true;
            readers = [.. _readers.Values];
            _readers = [];
            _instances = [];
        }

        await Task.WhenAll(readers.Select(held => DisposeQuietlyAsync(held.Reader))).ConfigureAwait(false);
    }

    private async Task<Dictionary<Guid, Followed>> WantedAsync(CancellationToken ct)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<IWorkloadInstanceRepository>();
        var rows = await repository.ListAllAsync(ct).ConfigureAwait(false);
        var wanted = new Dictionary<Guid, Followed>();
        foreach (var row in rows)
        {
            if (!_router.IsInstanceLoaded(row.GroupInstanceId)) continue;
            if (_router.IsSingleCopy(row.GroupInstanceId)) continue;
            if (_router.ResolveObservationConsumer(row.GroupInstanceId) is null) continue;
            wanted[row.Id] = new Followed(new WorkloadInstanceRef(row.Id, row.WorkloadId), row.GroupInstanceId);
        }

        return wanted;
    }

    private async Task<Binding?> TryBindAsync(Followed followed, CancellationToken ct)
    {
        try
        {
            var target = await _optIns.ResolveConsumerAsync(followed.Instance.InstanceId, ct).ConfigureAwait(false);
            if (target is not { } consumer) return null;
            var optIn = await _optIns.ResolveAsync(followed.Instance.InstanceId, ct).ConfigureAwait(false);
            if (optIn.IsOff) return null;
            var loaded = _router.ResolvePluginIncarnation(followed.PluginInstanceId);
            if (loaded is not { } current || current.Number != consumer.Incarnation) return null;
            return new Binding(current.Number, PluginCapabilities.Has<IAdapterObservationCheckpointSource>(current.Plugin), optIn.Opt);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Following the observations of workload instance {InstanceId} could not be started; " +
                                   "the next refresh tries again", followed.Instance.InstanceId);
            return null;
        }
    }

    private ObservationInstanceReader Create(Followed followed, Binding binding) =>
        new(followed.Instance, binding.Opt, followed.PluginInstanceId, binding.Incarnation, binding.HasCheckpoints, _router,
            _store, _localSessions, _gate, _presence, _queueBudget, _options, _time, _metrics,
            _loggers.CreateLogger<ObservationInstanceReader>());

    private async Task DisposeQuietlyAsync(ObservationInstanceReader reader)
    {
        try
        {
            await reader.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Stopping an observation reader failed; the follow set drops it regardless");
        }
    }

    private readonly record struct Followed(WorkloadInstanceRef Instance, Guid PluginInstanceId);

    private readonly record struct Binding(long Incarnation, bool HasCheckpoints, string Opt)
    {
        public bool Matches(Binding other) => Incarnation == other.Incarnation
            && HasCheckpoints == other.HasCheckpoints && Opt == other.Opt;
    }

    private sealed record Held(ObservationInstanceReader Reader, Binding Binding);
}
