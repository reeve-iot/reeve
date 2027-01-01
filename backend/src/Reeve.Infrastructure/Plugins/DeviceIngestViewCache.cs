using System.Collections.Concurrent;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Application.Abstractions;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Plugins;

public sealed record DeviceIngestViewInvalidation(
    [property: JsonPropertyName("logicalDeviceIds")] Guid[] LogicalDeviceIds,
    [property: JsonPropertyName("sourceIds")] Guid[] SourceIds,
    [property: JsonPropertyName("all")] bool All = false);

public sealed class DeviceIngestViewCache : IDisposable
{
    internal const int MaxEntries = 10_000;
    private const int MaxNegativeEntries = 2_048;
    private static readonly TimeSpan NegativeTtl = TimeSpan.FromSeconds(15);

    private readonly Func<IReadOnlyCollection<Guid>, CancellationToken, Task<IReadOnlyList<DeviceIngestView>>> _load;
    private readonly Func<IReadOnlyCollection<Guid>, CancellationToken, Task<ILookup<Guid, DeviceCapabilityResponse>>> _loadCapabilities;
    private readonly ISystemClock _clock;
    private readonly IClusterBus _clusterBus;
    private readonly DeviceIngestViewPending _pending;
    private readonly IConfigView<DeviceState> _devices;
    private readonly IDisposable _subscription;

    private readonly ConcurrentDictionary<Guid, Entry> _entries = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _unknownSources = new(StringComparer.Ordinal);
    private readonly System.Threading.Lock _sourceLookupGate = new();

    private long _epoch;
    private long _sourceLookupEpoch;

    private readonly record struct Entry(DeviceIngestView View, DeviceRecord? Device);

    public DeviceIngestViewCache(
        IServiceScopeFactory scopeFactory,
        ISystemClock clock,
        IClusterBus clusterBus,
        DeviceIngestViewPending pending,
        IConfigView<DeviceState> devices)
        : this(
            clock,
            clusterBus,
            pending,
            devices,
            (ids, ct) => LoadInScopeAsync(scopeFactory, ids, ct),
            (ids, ct) => LoadCapabilitiesInScopeAsync(scopeFactory, ids, ct))
    {
    }

    internal DeviceIngestViewCache(
        Func<Guid, CancellationToken, Task<DeviceIngestView?>> load,
        ISystemClock clock,
        IClusterBus clusterBus,
        DeviceIngestViewPending pending,
        IConfigView<DeviceState> devices,
        Func<IReadOnlyCollection<Guid>, CancellationToken, Task<ILookup<Guid, DeviceCapabilityResponse>>>? loadCapabilities = null)
        : this(
            clock,
            clusterBus,
            pending,
            devices,
            (ids, ct) => LoadEachAsync(load, ids, ct),
            loadCapabilities ?? ((_, _) => throw new NotSupportedException("This cache was built without a capability loader.")))
    {
    }

    private DeviceIngestViewCache(
        ISystemClock clock,
        IClusterBus clusterBus,
        DeviceIngestViewPending pending,
        IConfigView<DeviceState> devices,
        Func<IReadOnlyCollection<Guid>, CancellationToken, Task<IReadOnlyList<DeviceIngestView>>> load,
        Func<IReadOnlyCollection<Guid>, CancellationToken, Task<ILookup<Guid, DeviceCapabilityResponse>>> loadCapabilities)
    {
        _load = load;
        _loadCapabilities = loadCapabilities;
        _clock = clock;
        _clusterBus = clusterBus;
        _pending = pending;
        _devices = devices;

        _subscription = clusterBus.Subscribe<DeviceIngestViewInvalidation>(
            ClusterChannels.DeviceIngestViewChanged,
            (hint, _) =>
            {
                if (hint is { All: true })
                {
                    InvalidateAllLocal();
                }
                else if (hint is not null
                    && ((hint.LogicalDeviceIds?.Length ?? 0) > 0 || (hint.SourceIds?.Length ?? 0) > 0))
                {
                    InvalidateLocal(hint.LogicalDeviceIds ?? [], hint.SourceIds ?? []);
                }

                return Task.CompletedTask;
            },
            _ =>
            {
                InvalidateAll();
                return Task.CompletedTask;
            });
        devices.Changed += ForgetChangedDevices;
    }

    internal event Action<DeviceIngestViewInvalidation>? Invalidated;

    internal int Count => _entries.Count;

    internal bool IsUnknownSource(Guid instanceId, string externalId)
    {
        var key = SourceLookupKey(instanceId, externalId);
        if (_unknownSources.TryGetValue(key, out var expiresAtUtc))
        {
            if (expiresAtUtc > _clock.UtcNow)
            {
                return true;
            }

            _unknownSources.TryRemove(KeyValuePair.Create(key, expiresAtUtc));
        }

        return false;
    }

    internal long LookupToken => Interlocked.Read(ref _sourceLookupEpoch);

    internal void RememberUnknownSource(Guid instanceId, string externalId, long token)
    {
        lock (_sourceLookupGate)
        {
            if (token != Interlocked.Read(ref _sourceLookupEpoch))
            {
                return;
            }

            if (_unknownSources.Count >= MaxNegativeEntries)
            {
                foreach (var pair in _unknownSources)
                {
                    if (pair.Value <= _clock.UtcNow)
                    {
                        _unknownSources.TryRemove(pair);
                    }
                }
            }

            if (_unknownSources.Count < MaxNegativeEntries)
            {
                _unknownSources[SourceLookupKey(instanceId, externalId)] = _clock.UtcNow + NegativeTtl;
            }
        }
    }

    public void InvalidateSourceLookup(Guid instanceId, string externalId)
    {
        var key = SourceLookupKey(instanceId, externalId);
        lock (_sourceLookupGate)
        {
            Interlocked.Increment(ref _sourceLookupEpoch);
            _unknownSources.TryRemove(key, out _);
        }
    }

    private static string SourceLookupKey(Guid instanceId, string externalId) => $"{instanceId:N}:{externalId.Trim()}";

    internal ValueTask<DeviceIngestView?> GetAsync(Guid logicalDeviceId, CancellationToken cancellationToken)
    {
        return Held(logicalDeviceId) is { } view
            ? new ValueTask<DeviceIngestView?>(view)
            : new ValueTask<DeviceIngestView?>(LoadOneAsync(logicalDeviceId, cancellationToken));
    }

    internal async Task<IReadOnlyDictionary<Guid, DeviceIngestView>> GetAsync(
        IReadOnlyCollection<Guid> logicalDeviceIds, CancellationToken cancellationToken)
    {
        var views = new Dictionary<Guid, DeviceIngestView>(logicalDeviceIds.Count);
        List<Guid>? missing = null;
        foreach (var id in logicalDeviceIds)
        {
            if (Held(id) is { } view)
            {
                views[id] = view;
            }
            else
            {
                (missing ??= []).Add(id);
            }
        }

        if (missing is not null)
        {
            foreach (var view in await LoadAsync(missing, cancellationToken).ConfigureAwait(false))
            {
                views[view.Id] = view;
            }
        }

        return views;
    }

    internal async Task FillCapabilitiesAsync(
        IReadOnlyCollection<DeviceIngestView> views, CancellationToken cancellationToken)
    {
        var empty = views.Where(view => view.Capabilities is null).ToArray();
        if (empty.Length == 0)
        {
            return;
        }

        var read = await _loadCapabilities(empty.Select(view => view.Id).Distinct().ToArray(), cancellationToken).ConfigureAwait(false);
        foreach (var view in empty)
        {
            view.HoldCapabilities([.. read[view.Id].OrderBy(capability => capability.DisplayName)]);
        }
    }

    private DeviceIngestView? Held(Guid logicalDeviceId) =>
        _entries.TryGetValue(logicalDeviceId, out var entry) && ReferenceEquals(entry.Device, KnownDevice(logicalDeviceId))
            ? entry.View
            : null;

    public void Invalidate(IReadOnlyCollection<Guid> logicalDeviceIds, IReadOnlyCollection<Guid>? sourceIds = null)
    {
        sourceIds ??= [];
        if (logicalDeviceIds.Count == 0 && sourceIds.Count == 0)
        {
            return;
        }

        InvalidateLocal(logicalDeviceIds, sourceIds);

        _ = _clusterBus.PublishAsync(
            ClusterChannels.DeviceIngestViewChanged,
            new DeviceIngestViewInvalidation(logicalDeviceIds.ToArray(), sourceIds.ToArray()));
    }

    public void InvalidateAfterCommit(DbContext context, Guid logicalDeviceId)
    {
        if (context.Database.CurrentTransaction is null)
        {
            Invalidate([logicalDeviceId]);
            return;
        }

        _pending.Add(context, logicalDeviceId);
    }

    public void InvalidateAll()
    {
        InvalidateAllLocal();
        _ = _clusterBus.PublishAsync(
            ClusterChannels.DeviceIngestViewChanged,
            new DeviceIngestViewInvalidation([], [], All: true));
    }

    internal void EvictLocal(Guid logicalDeviceId) => InvalidateLocal([logicalDeviceId], []);

    internal void EvictLocal(IReadOnlyCollection<Guid> logicalDeviceIds)
    {
        if (logicalDeviceIds.Count > 0)
        {
            InvalidateLocal(logicalDeviceIds, []);
        }
    }

    private async Task<DeviceIngestView?> LoadOneAsync(Guid logicalDeviceId, CancellationToken cancellationToken) =>
        (await LoadAsync([logicalDeviceId], cancellationToken).ConfigureAwait(false)).SingleOrDefault();

    private async Task<IReadOnlyList<DeviceIngestView>> LoadAsync(
        IReadOnlyCollection<Guid> logicalDeviceIds, CancellationToken cancellationToken)
    {
        var epoch = Interlocked.Read(ref _epoch);
        var known = logicalDeviceIds.ToDictionary(id => id, KnownDevice);
        var views = await _load(logicalDeviceIds, cancellationToken).ConfigureAwait(false);
        foreach (var view in views)
        {
            if (known.Remove(view.Id, out var device))
            {
                Hold(view, device, epoch);
            }
        }

        foreach (var absent in known.Keys)
        {
            _entries.TryRemove(absent, out _);
        }

        return views;
    }

    private void Hold(DeviceIngestView view, DeviceRecord? device, long epoch)
    {
        if (_entries.Count >= MaxEntries && !_entries.ContainsKey(view.Id))
        {
            return;
        }

        var entry = new Entry(view, device);
        _entries[view.Id] = entry;
        if (Interlocked.Read(ref _epoch) != epoch)
        {
            _entries.TryRemove(KeyValuePair.Create(view.Id, entry));
        }
    }

    private void InvalidateLocal(IReadOnlyCollection<Guid> logicalDeviceIds, IReadOnlyCollection<Guid> sourceIds)
    {
        Interlocked.Increment(ref _epoch);
        foreach (var id in logicalDeviceIds)
        {
            _entries.TryRemove(id, out _);
        }

        if (sourceIds.Count > 0)
        {
            ForgetHoldersOf(sourceIds);
        }

        Invalidated?.Invoke(new DeviceIngestViewInvalidation([.. logicalDeviceIds], [.. sourceIds]));
    }

    private void ForgetHoldersOf(IReadOnlyCollection<Guid> sourceIds)
    {
        foreach (var pair in _entries)
        {
            foreach (var source in pair.Value.View.Sources)
            {
                if (sourceIds.Contains(source.Id))
                {
                    _entries.TryRemove(pair);
                    break;
                }
            }
        }
    }

    private void InvalidateAllLocal()
    {
        Interlocked.Increment(ref _epoch);
        _entries.Clear();
        ForgetUnknownSources();
        Invalidated?.Invoke(new DeviceIngestViewInvalidation([], [], All: true));
    }

    private void ForgetChangedDevices()
    {
        foreach (var pair in _entries)
        {
            if (!ReferenceEquals(pair.Value.Device, KnownDevice(pair.Key)))
            {
                _entries.TryRemove(pair);
            }
        }

        ForgetUnknownSources();
    }

    private void ForgetUnknownSources()
    {
        lock (_sourceLookupGate)
        {
            Interlocked.Increment(ref _sourceLookupEpoch);
            _unknownSources.Clear();
        }
    }

    private DeviceRecord? KnownDevice(Guid logicalDeviceId) =>
        _devices.TryGet() is { } state && state.TryGetRecord(logicalDeviceId, out var device) ? device : null;

    private static async Task<IReadOnlyList<DeviceIngestView>> LoadInScopeAsync(
        IServiceScopeFactory scopeFactory,
        IReadOnlyCollection<Guid> logicalDeviceIds,
        CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await DeviceIngestView.LoadAsync(dbContext, logicalDeviceIds, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<ILookup<Guid, DeviceCapabilityResponse>> LoadCapabilitiesInScopeAsync(
        IServiceScopeFactory scopeFactory,
        IReadOnlyCollection<Guid> logicalDeviceIds,
        CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await DeviceCapabilityRows.ReadAsync(dbContext, logicalDeviceIds, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<DeviceIngestView>> LoadEachAsync(
        Func<Guid, CancellationToken, Task<DeviceIngestView?>> load,
        IReadOnlyCollection<Guid> logicalDeviceIds,
        CancellationToken cancellationToken)
    {
        var views = new List<DeviceIngestView>(logicalDeviceIds.Count);
        foreach (var id in logicalDeviceIds)
        {
            if (await load(id, cancellationToken).ConfigureAwait(false) is { } view)
            {
                views.Add(view);
            }
        }

        return views;
    }

    public void Dispose()
    {
        _devices.Changed -= ForgetChangedDevices;
        _subscription.Dispose();
    }
}
