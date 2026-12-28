using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Devices.Canonical;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Integrations.MatterBridge;

internal interface IMatterBridgeLiveStateReader
{
    Task<IReadOnlyDictionary<Guid, MatterBridgeLiveStateProbe>> ProbeAsync(IReadOnlyCollection<Guid> logicalDeviceIds, CancellationToken ct);
    Task<IReadOnlyDictionary<Guid, MatterBridgeLiveState>> ReadAsync(IReadOnlyCollection<Guid> logicalDeviceIds, CancellationToken ct);

    Task<IReadOnlyDictionary<Guid, MatterBridgeSnapshotContent>> ReadSnapshotContentAsync(IReadOnlyCollection<Guid> logicalDeviceIds, CancellationToken ct);
}

internal sealed record MatterBridgeSnapshotContent(
    string Availability,
    IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? CanonicalState,
    CapabilityAvailabilityDescriptor? Descriptor,
    IReadOnlyCollection<UnmappedPropertyResponse>? UnmappedProperties = null,
    IReadOnlyDictionary<string, string>? AreaLabels = null);

internal sealed record MatterBridgeLiveStateProbe(Guid SourceId, long Version, bool Online);

internal sealed class EfMatterBridgeLiveStateReader(IServiceScopeFactory scopeFactory, ILiveDeviceStates liveStates) : IMatterBridgeLiveStateReader
{
    public async Task<IReadOnlyDictionary<Guid, MatterBridgeLiveStateProbe>> ProbeAsync(
        IReadOnlyCollection<Guid> logicalDeviceIds, CancellationToken ct)
    {
        if (logicalDeviceIds.Count == 0) return new Dictionary<Guid, MatterBridgeLiveStateProbe>();
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var devices = await db.LogicalDevices.AsNoTracking()
            .Where(device => logicalDeviceIds.Contains(device.Id))
            .Include(device => device.Sources)
            .ToListAsync(ct).ConfigureAwait(false);
        var readings = await liveStates.ReadAsync([.. devices.Select(device => device.AsAsked())], ct).ConfigureAwait(false);
        return devices.ToDictionary(device => device.Id, device =>
        {
            var source = device.Sources.FirstOrDefault(candidate => candidate.Id == device.ActiveSourceId);
            return source is null
                ? new MatterBridgeLiveStateProbe(Guid.Empty, 0, false)
                : new MatterBridgeLiveStateProbe(
                    source.Id,
                    readings[device.Id].Sources.FirstOrDefault(state => state.SourceId == source.Id)?.StateVersion ?? 0,
                    Domain.Entities.ActiveSourceSelection.AvailabilityOf(source.Health) == Domain.Entities.DeviceAvailability.Online);
        });
    }

    public async Task<IReadOnlyDictionary<Guid, MatterBridgeSnapshotContent>> ReadSnapshotContentAsync(
        IReadOnlyCollection<Guid> logicalDeviceIds, CancellationToken ct)
    {
        if (logicalDeviceIds.Count == 0) return new Dictionary<Guid, MatterBridgeSnapshotContent>();
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var devices = await db.LogicalDevices.AsNoTracking().Where(device => logicalDeviceIds.Contains(device.Id))
            .Include(device => device.Sources).ThenInclude(source => source.CurrentState)
            .Include(device => device.ChannelLabels)
            .AsSplitQuery()
            .ToListAsync(ct).ConfigureAwait(false);
        await liveStates.ShowLiveAsync(devices, ct).ConfigureAwait(false);
        var labels = (await db.DeviceAreaLabels.AsNoTracking()
                .Where(label => logicalDeviceIds.Contains(label.LogicalDeviceId))
                .ToListAsync(ct).ConfigureAwait(false))
            .GroupBy(label => label.LogicalDeviceId)
            .ToDictionary(group => group.Key, group => (IReadOnlyDictionary<string, string>)group.ToDictionary(label => label.AreaId, label => label.Label, StringComparer.Ordinal));
        var result = new Dictionary<Guid, MatterBridgeSnapshotContent>();
        foreach (var device in devices)
        {
            var active = device.ActiveSourceId is not null;
            var fallback = active ? null : NewestSeenSourceWithDescriptor(device);
            var descriptor = CriticalCapabilityOverrides.Apply(
                ChannelLabelOverrides.Apply(
                    DeviceProjection.DeserializeAvailabilityDescriptor(
                        (active ? device.CurrentState : fallback?.CurrentState)?.CapabilityDescriptorJson),
                    device.ChannelLabels),
                device.CriticalCapabilityKeysJson);
            var state = active ? DeviceProjection.BuildCanonicalState(CanonicalDeviceStateReader.Read(device), descriptor) : null;
            var unmapped = fallback is null
                ? null
                : DeviceProjection.MapUnmappedProperties(CanonicalDeviceStateReader.Read(fallback)?.Device.UnmappedProperties);
            result[device.Id] = new MatterBridgeSnapshotContent(device.Availability.ToString(), state, descriptor, unmapped, labels.GetValueOrDefault(device.Id));
        }
        return result;
    }

    private static Domain.Entities.DeviceSource? NewestSeenSourceWithDescriptor(Domain.Entities.LogicalDevice device) =>
        device.Sources
            .Where(source => source.CurrentState?.CapabilityDescriptorJson is not null)
            .OrderByDescending(source => source.CurrentState!.LastSeenAtUtc)
            .FirstOrDefault();

    public async Task<IReadOnlyDictionary<Guid, MatterBridgeLiveState>> ReadAsync(
        IReadOnlyCollection<Guid> logicalDeviceIds, CancellationToken ct)
    {
        if (logicalDeviceIds.Count == 0) return new Dictionary<Guid, MatterBridgeLiveState>();
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var devices = await db.LogicalDevices.AsNoTracking().Where(device => logicalDeviceIds.Contains(device.Id))
            .Include(device => device.Sources).ThenInclude(source => source.CurrentState)
            .ToListAsync(ct).ConfigureAwait(false);
        await liveStates.ShowLiveAsync(devices, ct).ConfigureAwait(false);
        var result = new Dictionary<Guid, MatterBridgeLiveState>();
        foreach (var device in devices)
        {
            var projection = CanonicalLiveStateProjection.From(device);
            if (projection is not null)
                result[device.Id] = new MatterBridgeLiveState(device.Id, projection.SourceId, projection.Version,
                    projection.Online, device.CurrentState?.CapturedAtUtc ?? DateTimeOffset.UtcNow, projection.State);
        }
        return result;
    }
}

internal sealed record CanonicalLiveStateProjection(
    Guid SourceId,
    long Version,
    bool Online,
    CanonicalDeviceState CanonicalState,
    IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> State)
{
    public static CanonicalLiveStateProjection? From(Domain.Entities.LogicalDevice device)
    {
        var canonical = CanonicalDeviceStateReader.Read(device);
        var sourceId = device.ActiveSourceId;
        if (canonical is null || sourceId is null) return null;
        var availability = DeviceProjection.DeserializeAvailabilityDescriptor(device.CurrentState?.CapabilityDescriptorJson);
        return new CanonicalLiveStateProjection(sourceId.Value, device.CurrentState?.StateVersion ?? 0,
            device.Availability == Domain.Entities.DeviceAvailability.Online,
            canonical,
            CanonicalDeviceStateMap.Build(canonical, availability));
    }
}
