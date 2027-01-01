using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Application.Abstractions;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Plugins;

public sealed record DeviceIngestViewInvalidation(Guid[] LogicalDeviceIds, bool All = false);

public sealed class DeviceIngestViewCache : IDisposable
{
    internal const int MaxEntries = 10_000;
    private const int MaxNegativeEntries = 2_048;
    private static readonly TimeSpan NegativeTtl = TimeSpan.FromSeconds(15);

    private readonly Func<IReadOnlyCollection<Guid>, CancellationToken, Task<IReadOnlyList<DeviceIngestView>>> _load;
    private readonly Func<IReadOnlyCollection<Guid>, CancellationToken, Task<ILookup<Guid, DeviceCapabilityResponse>>> _loadCapabilities;
    private readonly ISystemClock _clock;
    private readonly IConfigView<DeviceState> _devices;

    private readonly ConcurrentDictionary<Guid, Entry> _entries = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _unknownSources = new(StringComparer.Ordinal);
    private readonly System.Threading.Lock _sourceLookupGate = new();

    private long _epoch;
    private long _sourceLookupEpoch;

    private readonly record struct Entry(DeviceIngestView View, DeviceRecord? Device);

    public DeviceIngestViewCache(IServiceScopeFactory scopeFactory, ISystemClock clock, IConfigView<DeviceState> devices)
        : this(
            clock,
            devices,
            (ids, ct) => LoadInScopeAsync(scopeFactory, ids, ct),
            (ids, ct) => LoadCapabilitiesInScopeAsync(scopeFactory, ids, ct))
    {
    }

    internal DeviceIngestViewCache(
        Func<Guid, CancellationToken, Task<DeviceIngestView?>> load,
        ISystemClock clock,
        IConfigView<DeviceState> devices,
        Func<IReadOnlyCollection<Guid>, CancellationToken, Task<ILookup<Guid, DeviceCapabilityResponse>>>? loadCapabilities = null)
        : this(
            clock,
            devices,
            (ids, ct) => LoadEachAsync(load, ids, ct),
            loadCapabilities ?? ((_, _) => throw new NotSupportedException("This cache was built without a capability loader.")))
    {
    }

    private DeviceIngestViewCache(
        ISystemClock clock,
        IConfigView<DeviceState> devices,
        Func<IReadOnlyCollection<Guid>, CancellationToken, Task<IReadOnlyList<DeviceIngestView>>> load,
        Func<IReadOnlyCollection<Guid>, CancellationToken, Task<ILookup<Guid, DeviceCapabilityResponse>>> loadCapabilities)
    {
        _load = load;
        _loadCapabilities = loadCapabilities;
        _clock = clock;
        _devices = devices;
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

    internal void EvictLocal(Guid logicalDeviceId) => Evict([logicalDeviceId], []);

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

    internal void Evict(IReadOnlyCollection<Guid> logicalDeviceIds, IReadOnlyCollection<Guid> sourceIds)
    {
        Interlocked.Increment(ref _epoch);
        foreach (var id in logicalDeviceIds)
        {
            _entries.TryRemove(id, out _);
        }

        IReadOnlyCollection<Guid> holders = sourceIds.Count > 0 ? ForgetHoldersOf(sourceIds) : [];
        Invalidated?.Invoke(new DeviceIngestViewInvalidation([.. logicalDeviceIds.Union(holders)]));
    }

    private List<Guid> ForgetHoldersOf(IReadOnlyCollection<Guid> sourceIds)
    {
        var holders = new List<Guid>();
        foreach (var pair in _entries)
        {
            foreach (var source in pair.Value.View.Sources)
            {
                if (sourceIds.Contains(source.Id))
                {
                    _entries.TryRemove(pair);
                    holders.Add(pair.Key);
                    break;
                }
            }
        }

        return holders;
    }

    internal void EvictAll()
    {
        Interlocked.Increment(ref _epoch);
        _entries.Clear();
        ForgetUnknownSources();
        Invalidated?.Invoke(new DeviceIngestViewInvalidation([], All: true));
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
    }
}
