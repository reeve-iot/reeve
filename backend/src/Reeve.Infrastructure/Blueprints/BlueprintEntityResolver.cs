using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Reeve.Application.Blueprints;
using Reeve.Application.Devices.Canonical;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Blueprints;

public sealed class BlueprintEntityResolver(ReeveDbContext db) : IBlueprintEntityResolver
{
    private static readonly IReadOnlyDictionary<string, CapabilityKind> EmptyKinds =
        new Dictionary<string, CapabilityKind>();

    public async Task<IReadOnlyDictionary<Guid, DeviceInfo>> GetDevicesByIdsAsync(
        Guid homeId,
        IReadOnlySet<Guid> deviceIds,
        CancellationToken cancellationToken = default)
    {
        if (deviceIds.Count == 0)
            return new Dictionary<Guid, DeviceInfo>();

        var devices = await db.LogicalDevices
            .AsNoTracking()
            .Where(d => deviceIds.Contains(d.Id))
            .Select(d => new { d.Id, d.DeviceType })
            .ToListAsync(cancellationToken);

        return devices.ToDictionary(
            d => d.Id,
            d => new DeviceInfo(d.Id, d.DeviceType));
    }

    public async Task<IReadOnlyDictionary<Guid, bool>> GetRoomsByIdsAsync(
        Guid homeId,
        IReadOnlySet<Guid> roomIds,
        CancellationToken cancellationToken = default)
    {
        if (roomIds.Count == 0)
            return new Dictionary<Guid, bool>();

        var existingIds = await db.Rooms
            .AsNoTracking()
            .Where(r => roomIds.Contains(r.Id) && r.HomeId == homeId)
            .Select(r => r.Id)
            .ToListAsync(cancellationToken);

        return existingIds.ToDictionary(id => id, _ => true);
    }

    public async Task<IReadOnlyDictionary<Guid, IReadOnlyDictionary<string, CapabilityKind?>>> GetDeviceCapabilitiesAsync(
        Guid homeId,
        IReadOnlySet<Guid> deviceIds,
        CancellationToken cancellationToken = default)
    {
        if (deviceIds.Count == 0)
            return new Dictionary<Guid, IReadOnlyDictionary<string, CapabilityKind?>>();

        var rows = await db.DeviceCapabilities
            .AsNoTracking()
            .Where(c => deviceIds.Contains(c.LogicalDeviceId))
            .Select(c => new { c.LogicalDeviceId, c.CapabilityKey })
            .ToListAsync(cancellationToken);

        var devicesWithSources = await db.LogicalDevices
            .AsNoTracking()
            .Where(d => deviceIds.Contains(d.Id))
            .Include(d => d.Sources)
            .ThenInclude(source => source.CurrentState)
            .ToListAsync(cancellationToken);

        var kindsByDevice = MergeDescriptorKindsByDevice(devicesWithSources);

        return rows
            .GroupBy(c => c.LogicalDeviceId)
            .ToDictionary(
                g => g.Key,
                g =>
                {
                    var deviceKinds = kindsByDevice.TryGetValue(g.Key, out var dk) ? dk : null;
                    var map = new Dictionary<string, CapabilityKind?>(StringComparer.OrdinalIgnoreCase);
                    foreach (var key in g.Select(c => c.CapabilityKey))
                    {
                        map[key] = deviceKinds != null && deviceKinds.TryGetValue(key, out var kind)
                            ? kind
                            : null;
                    }

                    foreach (var (key, kind) in deviceKinds ?? EmptyKinds)
                    {
                        if (ChannelMemberKeys.TryParse(key, out _, out _, out _))
                            map[key] = kind;
                    }

                    return (IReadOnlyDictionary<string, CapabilityKind?>)map;
                });
    }

    private static Dictionary<Guid, IReadOnlyDictionary<string, CapabilityKind>> MergeDescriptorKindsByDevice(List<Reeve.Domain.Entities.LogicalDevice> devicesWithSources)
    {
        var kindsByDevice = new Dictionary<Guid, IReadOnlyDictionary<string, CapabilityKind>>();
        foreach (var device in devicesWithSources)
        {
            Dictionary<string, CapabilityKind>? merged = null;
            foreach (var source in device.Sources)
            {
                var parsed = ParseDescriptorKinds(source.CurrentState?.CapabilityDescriptorJson);
                if (parsed.Count == 0)
                    continue;
                merged ??= new Dictionary<string, CapabilityKind>(StringComparer.OrdinalIgnoreCase);
                foreach (var (key, kind) in parsed)
                    merged[key] = kind;
            }

            if (merged is not null)
                kindsByDevice[device.Id] = merged;
        }

        return kindsByDevice;
    }

    internal static IReadOnlyDictionary<string, CapabilityKind> ParseDescriptorKinds(JsonDocument? descriptorJson)
    {
        if (descriptorJson is null)
            return EmptyKinds;

        var descriptor = Reeve.Infrastructure.Devices.DeviceProjection.DeserializeAvailabilityDescriptor(descriptorJson);

        if (descriptor?.Capabilities is not { Count: > 0 })
            return EmptyKinds;

        var map = new Dictionary<string, CapabilityKind>(StringComparer.OrdinalIgnoreCase);
        foreach (var capability in descriptor.Capabilities)
        {
            map[capability.Key] = capability.Kind;
            foreach (var (memberKey, memberKind) in ChannelMemberDeclarations.DeclaredMemberKeys(capability))
                map[memberKey] = memberKind;
        }

        return map;
    }
}
