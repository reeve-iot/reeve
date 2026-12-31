using Microsoft.EntityFrameworkCore;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Authorization;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Utility;

internal sealed class HomeElectricityReader(
    ReeveDbContext dbContext,
    ISystemClock clock,
    DeviceAccessContextProvider accessContexts,
    IDeviceService deviceService,
    AutomationFreshnessOptions freshness)
{
    private static readonly IReadOnlySet<string> DrawKeys = HomeElectricity.NumberKeys("watt");

    private static readonly IReadOnlySet<string> EnergyKeys = HomeElectricity.NumberKeys("watt_hour");

    private static readonly string[] CountedKeys = [.. DrawKeys, .. EnergyKeys];

    public async Task<MainMeterDevicesResponse> ReadAsync(Guid userId, CancellationToken ct)
    {
        var meters = await HomeElectricity.LoadMetersAsync(dbContext, ct);
        var devices = await dbContext.LogicalDevices
            .AsNoTracking()
            .Select(d => new
            {
                d.Id,
                d.FriendlyName,
                Keys = d.Capabilities.Where(c => CountedKeys.Contains(c.CapabilityKey)).Select(c => c.CapabilityKey).ToList(),
            })
            .ToListAsync(ct);

        var accessContext = await accessContexts.GetAsync(userId, ct);
        var inTokenScope = await accessContexts.FilterWithinPatScopeAsync(
            devices.Select(d => d.Id).Union(meters.Select(m => m.SourceDeviceId)).ToList(), ct);
        var now = clock.UtcNow;
        var viewableNow = inTokenScope
            .Where(id => DeviceAccessContextProvider.ResolveAccess(accessContext, id, now).CanView)
            .ToHashSet();
        var viewableEver = inTokenScope.Where(id => CanViewAtAnyTime(accessContext, id)).ToHashSet();

        var drawTree = HomeElectricity.TreeOf(meters, viewableNow);
        var drawDevices = devices
            .Where(d => viewableNow.Contains(d.Id))
            .Select(d => new HomeElectricity.Device(d.Id, d.FriendlyName, d.Keys.Where(DrawKeys.Contains).ToList()))
            .ToList();
        var useDevices = devices
            .Where(d => viewableEver.Contains(d.Id))
            .Select(d => new HomeElectricity.Device(d.Id, d.FriendlyName, d.Keys.Where(EnergyKeys.Contains).ToList()))
            .ToList();

        return new MainMeterDevicesResponse(drawTree.Supplies
            .Select(supply => new MainMeterDevice(
                supply.SourceDeviceId,
                supply.SourceProperty,
                drawTree.Behind[supply.Id].Select(meter => meter.SourceDeviceId).Where(id => id != supply.SourceDeviceId).Distinct().ToList()))
            .ToList())
        {
            Draw = await CountDrawAsync(userId, meters, drawTree, drawDevices, ct),
            Use = HomeElectricity.Count(
                meters,
                useDevices,
                useDevices.Where(d => d.Properties.Count > 0).Select(d => d.Id).ToHashSet()),
        };
    }

    private async Task<HomeElectricityCount> CountDrawAsync(
        Guid userId,
        IReadOnlyCollection<HomeElectricity.Meter> meters,
        HomeElectricity.Tree tree,
        List<HomeElectricity.Device> devices,
        CancellationToken ct)
    {
        var underMains = HomeElectricity.DevicesUnderSupplies(tree);
        var live = underMains.Count == 0
            ? []
            : (await deviceService.GetTypedDevicesBulkAsync(userId, underMains, ct))
                .Where(device => !IsUnavailable(device, clock.UtcNow))
                .ToDictionary(device => device.Id, device => device.CanonicalState!);
        var supplyReads = HomeElectricity.ReadBySupplies(tree);
        var reporting = new HashSet<Guid>();

        for (var i = 0; i < devices.Count; i++)
        {
            var device = devices[i];
            if (!live.TryGetValue(device.Id, out var state))
            {
                continue;
            }

            var read = supplyReads.GetValueOrDefault(device.Id);
            if (read is not null && Watts(state, read) is null)
            {
                device = device with { Properties = device.Properties.Where(property => property != read).ToList() };
                devices[i] = device;
            }

            var values = HomeElectricity.Narrowed(device.Properties, read)
                .Select(property => Watts(state, property))
                .OfType<double>()
                .ToList();
            if (values.Count > 0 && values.Sum() >= 0)
            {
                reporting.Add(device.Id);
            }
        }

        return HomeElectricity.Count(meters, devices, reporting);
    }

    private bool IsUnavailable(TypedDeviceDetailResponse device, DateTimeOffset now) =>
        device.CanonicalState is null
        || HomeElectricity.IsGone(
            string.Equals(device.Availability, nameof(DeviceAvailability.Offline), StringComparison.OrdinalIgnoreCase)
                || string.Equals(device.Availability, nameof(DeviceAvailability.Orphaned), StringComparison.OrdinalIgnoreCase),
            device.DeviceType,
            device.FreshnessTtlSecondsOverride,
            device.LastSeenAtUtc,
            now,
            freshness);

    private static double? Watts(IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> state, string property) =>
        state.TryGetValue(property, out var value) && value is { Kind: CapabilityKind.Number, Number: double watts } && double.IsFinite(watts)
            ? watts
            : null;

    private static bool CanViewAtAnyTime(UserAccessContext context, Guid deviceId)
    {
        if (context.Overrides.TryGetValue(deviceId, out var mode))
            return mode != DeviceAccessOverrideMode.Hidden;
        return context.BaseCanView;
    }
}
