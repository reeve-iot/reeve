using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration.Live;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Devices.Reconciling;

internal sealed record DeviceSourceRow(Guid DeviceId, SourceRow Source);

internal sealed record RoomNameRow(Guid Id, string Name);

internal sealed record DeviceGroupRows(
    [property: JsonIgnore] List<DeviceRow> Devices,
    [property: JsonIgnore] List<DeviceSourceRow> Sources,
    [property: JsonIgnore] List<RoomNameRow> Rooms)
{
    public List<DeviceRow> Joined
    {
        get
        {
            var sources = Sources.ToLookup(row => row.DeviceId, row => row.Source);
            var rooms = Rooms.ToDictionary(room => room.Id, room => room.Name);
            return
            [
                .. Devices.Select(device => device with
                {
                    Sources = [.. sources[device.Id]],
                    RoomName = device.RoomId is { } room ? rooms.GetValueOrDefault(room) : null,
                }),
            ];
        }
    }
}

internal static class DeviceStateLoader
{
    internal static ConfigParts<ReeveDbContext, DeviceGroupRows> Parts { get; } = new(
        new DeviceGroupRows([], [], []),
        new([typeof(LogicalDevice)], async (db, rows, ct) => rows with { Devices = await ReadDevicesAsync(db, ct).ConfigureAwait(false) }),
        new([typeof(DeviceSource)], async (db, rows, ct) => rows with { Sources = await ReadSourcesAsync(db, ct).ConfigureAwait(false) }),
        new([typeof(Room)], async (db, rows, ct) => rows with { Rooms = await ReadRoomsAsync(db, ct).ConfigureAwait(false) }));

    internal static async Task<List<DeviceRow>> LoadAsync(ReeveDbContext db, CancellationToken cancellationToken) =>
        (await Parts.ReadAsync(db, null, null, cancellationToken).ConfigureAwait(false)).Joined;

    private static Task<List<DeviceRow>> ReadDevicesAsync(ReeveDbContext db, CancellationToken cancellationToken) =>
        db.LogicalDevices.AsNoTracking()
            .OrderBy(device => device.Id)
            .Select(device => new DeviceRow(
                device.Id,
                device.FriendlyName,
                device.DeviceType,
                device.RetiredAtUtc,
                new List<SourceRow>(),
                device.FailoverPolicy,
                device.CriticalCapabilityKeysJson,
                device.FreshnessTtlSecondsOverride,
                null,
                device.RoomId,
                device.ExcludeFromAverageTemperature,
                device.BasicTilePreferences,
                device.ReplacedByDeviceId))
            .ToListAsync(cancellationToken);

    private static Task<List<DeviceSourceRow>> ReadSourcesAsync(ReeveDbContext db, CancellationToken cancellationToken) =>
        db.DeviceSources.AsNoTracking()
            .Where(source => source.LogicalDeviceId != null)
            .OrderBy(source => source.Id)
            .Select(source => new DeviceSourceRow(
                source.LogicalDeviceId!.Value,
                new SourceRow(source.Id, source.PluginInstanceId, source.ExternalId, source.Priority, source.DeviceType)))
            .ToListAsync(cancellationToken);

    private static Task<List<RoomNameRow>> ReadRoomsAsync(ReeveDbContext db, CancellationToken cancellationToken) =>
        db.Rooms.AsNoTracking()
            .OrderBy(room => room.Id)
            .Select(room => new RoomNameRow(room.Id, room.Name))
            .ToListAsync(cancellationToken);
}
