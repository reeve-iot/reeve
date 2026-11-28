using System.Collections.Concurrent;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Plugins;

public sealed record DeviceIngestViewInvalidation(
    [property: JsonPropertyName("logicalDeviceIds")] Guid[] LogicalDeviceIds,
    [property: JsonPropertyName("sourceIds")] Guid[] SourceIds,
    [property: JsonPropertyName("all")] bool All = false);

internal readonly record struct SourceLookupToken(long Epoch, long Build);

public sealed class DeviceIngestViewCache : IDisposable
{
    internal static readonly TimeSpan BackstopTtl = TimeSpan.FromMinutes(2);

    internal const int MaxEntries = 10_000;
    private const int MaxNegativeEntries = 2_048;
    private static readonly TimeSpan NegativeTtl = TimeSpan.FromSeconds(15);

    private readonly Func<Guid, CancellationToken, Task<DeviceIngestView?>> _load;
    private readonly ISystemClock _clock;
    private readonly IClusterBus _clusterBus;
    private readonly DeviceIngestViewPending _pending;
    private readonly InstalledDeviceState _installed;
    private readonly IDisposable _subscription;

    private readonly ConcurrentDictionary<Guid, Entry> _entries = new();
    private readonly ConcurrentDictionary<string, UnknownSource> _unknownSources = new(StringComparer.Ordinal);
    private readonly object _sourceLookupGate = new();

    private long _epoch;
    private long _sourceLookupEpoch;
    private long _nextSweepTicks;

    private readonly record struct Entry(DeviceIngestView View, DateTimeOffset ExpiresAtUtc, long Version);

    private readonly record struct UnknownSource(DateTimeOffset ExpiresAtUtc, long Build);

    public DeviceIngestViewCache(
        IServiceScopeFactory scopeFactory,
        ISystemClock clock,
        IClusterBus clusterBus,
        DeviceIngestViewPending pending,
        InstalledDeviceState installed)
        : this((id, ct) => LoadInScopeAsync(scopeFactory, id, ct), clock, clusterBus, pending, installed)
    {
    }

    internal DeviceIngestViewCache(
        Func<Guid, CancellationToken, Task<DeviceIngestView?>> load,
        ISystemClock clock,
        IClusterBus clusterBus,
        DeviceIngestViewPending pending,
        InstalledDeviceState installed)
    {
        _load = load;
        _clock = clock;
        _clusterBus = clusterBus;
        _pending = pending;
        _installed = installed;

        _subscription = clusterBus.Subscribe<DeviceIngestViewInvalidation>(
            ClusterChannels.DeviceIngestViewChanged,
            (hint, _) =>
            {
                if (hint is { All: true })
                {
                    InvalidateAllLocal();
                }
                else if (hint is not null)
                {
                    if ((hint.LogicalDeviceIds?.Length ?? 0) > 0 || (hint.SourceIds?.Length ?? 0) > 0)
                    {
                        InvalidateLocal(hint.LogicalDeviceIds ?? [], hint.SourceIds ?? []);
                    }
                }

                return Task.CompletedTask;
            },
            _ =>
            {
                InvalidateAll();
                return Task.CompletedTask;
            });
    }

    internal int Count => _entries.Count;

    internal bool IsUnknownSource(Guid instanceId, string externalId)
    {
        var key = SourceLookupKey(instanceId, externalId);
        if (_unknownSources.TryGetValue(key, out var unknown))
        {
            if (unknown.ExpiresAtUtc > _clock.UtcNow && unknown.Build == _installed.Build)
            {
                return true;
            }

            _unknownSources.TryRemove(KeyValuePair.Create(key, unknown));
        }

        return false;
    }

    internal SourceLookupToken LookupToken => new(Interlocked.Read(ref _sourceLookupEpoch), _installed.Build);

    internal void RememberUnknownSource(Guid instanceId, string externalId, SourceLookupToken token)
    {
        lock (_sourceLookupGate)
        {
            if (token.Epoch != Interlocked.Read(ref _sourceLookupEpoch))
            {
                return;
            }

            if (_unknownSources.Count >= MaxNegativeEntries)
            {
                foreach (var pair in _unknownSources)
                {
                    if (pair.Value.ExpiresAtUtc <= _clock.UtcNow)
                    {
                        _unknownSources.TryRemove(pair);
                    }
                }
            }

            if (_unknownSources.Count < MaxNegativeEntries)
            {
                _unknownSources[SourceLookupKey(instanceId, externalId)] = new UnknownSource(_clock.UtcNow + NegativeTtl, token.Build);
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
        if (_entries.TryGetValue(logicalDeviceId, out var entry)
            && entry.ExpiresAtUtc > _clock.UtcNow
            && entry.Version == _installed.VersionOf(logicalDeviceId))
        {
            return new ValueTask<DeviceIngestView?>(entry.View);
        }

        return new ValueTask<DeviceIngestView?>(LoadAsync(logicalDeviceId, cancellationToken));
    }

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

    private async Task<DeviceIngestView?> LoadAsync(Guid logicalDeviceId, CancellationToken cancellationToken)
    {
        var epoch = Interlocked.Read(ref _epoch);
        var version = _installed.VersionOf(logicalDeviceId);
        var view = await _load(logicalDeviceId, cancellationToken).ConfigureAwait(false);
        if (view is null)
        {
            _entries.TryRemove(logicalDeviceId, out _);
            return null;
        }

        var now = _clock.UtcNow;
        SweepExpired(now);
        if (_entries.Count >= MaxEntries && !_entries.ContainsKey(logicalDeviceId))
        {
            return view;
        }

        var entry = new Entry(view, now + BackstopTtl, version);
        _entries[logicalDeviceId] = entry;
        if (Interlocked.Read(ref _epoch) != epoch)
        {
            _entries.TryRemove(KeyValuePair.Create(logicalDeviceId, entry));
        }

        return view;
    }

    private void SweepExpired(DateTimeOffset now)
    {
        var due = Interlocked.Read(ref _nextSweepTicks);
        if (now.UtcTicks < due
            || Interlocked.CompareExchange(ref _nextSweepTicks, (now + BackstopTtl).UtcTicks, due) != due)
        {
            return;
        }

        foreach (var pair in _entries)
        {
            if (pair.Value.ExpiresAtUtc <= now)
            {
                _entries.TryRemove(pair);
            }
        }
    }

    private void InvalidateLocal(IReadOnlyCollection<Guid> logicalDeviceIds, IReadOnlyCollection<Guid> sourceIds)
    {
        Interlocked.Increment(ref _epoch);
        foreach (var id in logicalDeviceIds)
        {
            _entries.TryRemove(id, out _);
        }

        if (sourceIds.Count == 0)
        {
            return;
        }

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
        lock (_sourceLookupGate)
        {
            Interlocked.Increment(ref _sourceLookupEpoch);
            _unknownSources.Clear();
        }
    }

    private static async Task<DeviceIngestView?> LoadInScopeAsync(
        IServiceScopeFactory scopeFactory,
        Guid logicalDeviceId,
        CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await DeviceIngestView.LoadAsync(dbContext, logicalDeviceId, cancellationToken).ConfigureAwait(false);
    }

    public void Dispose() => _subscription.Dispose();
}
