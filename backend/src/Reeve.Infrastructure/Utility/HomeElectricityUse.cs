using Microsoft.EntityFrameworkCore;
using Reeve.Application.Utility;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Utility;

internal static class HomeElectricityUse
{
    private static readonly string[] EnergyKeys = [.. HomeElectricity.NumberKeys("watt_hour")];

    public sealed record Home(
        string Basis,
        IReadOnlyList<UtilityMeter> Counted,
        IReadOnlyList<UtilityMeter> Supplies,
        IReadOnlyCollection<NamedDevice> CountedDevices,
        IReadOnlyCollection<NamedDevice> SilentMeters,
        IReadOnlyCollection<NamedDevice> LoneMeters);

    private sealed record Devices(
        IReadOnlyCollection<HomeElectricity.Device> Shown,
        IReadOnlyCollection<HomeElectricity.Device> Named,
        IReadOnlyDictionary<Guid, Room?> Rooms,
        HashSet<Guid> Visible,
        IReadOnlySet<Guid> Nameable);

    public static async Task<Home> ResolveAsync(
        ReeveDbContext dbContext,
        UtilityDeviceAccessFilter accessFilter,
        Guid userId,
        IReadOnlyCollection<UtilityMeter> viewableMeters,
        MeterReadings readings,
        bool narrowedByToken,
        CancellationToken ct)
    {
        var nodes = await HomeElectricity.LoadMetersAsync(dbContext, ct);
        var devices = await LoadDevicesAsync(dbContext, accessFilter, userId, nodes, narrowedByToken, ct);
        var meters = viewableMeters
            .Where(m => m.UtilityType == Domain.Entities.UtilityType.Electricity && m.IncludeInCalculations
                && devices.Visible.Contains(m.SourceDeviceId))
            .ToDictionary(m => m.Id);
        var tree = HomeElectricity.TreeOf(nodes, devices.Visible);

        var giving = await MeasureSuppliesAsync(tree, meters, readings);
        var supply = HomeElectricity.SupplyOf(tree, meter => giving.Contains(meter.Id));
        var counted = supply.Basis == HomeElectricityBasis.AllDevices
            ? await CountEveryDeviceAsync(tree, devices, meters, readings, giving)
            : supply.Counted.Select(node => meters[node.Id]).ToList();

        var measuredDevices = counted.Where(m => giving.Contains(m.Id)).Select(m => m.SourceDeviceId).ToHashSet();
        var candidates = HomeElectricity.UnmarkedCandidates(nodes);
        candidates.IntersectWith(counted.Select(m => m.SourceDeviceId));

        return new Home(
            supply.Basis,
            counted,
            [.. meters.Values.Where(m => m.MeasuresWholeSupply)],
            HomeElectricity.Named(devices.Named, measuredDevices),
            HomeElectricity.Named(devices.Named, supply.Silent.Select(node => node.SourceDeviceId).ToHashSet()),
            tree.Supplies.Count == 0 ? HomeElectricity.Named(devices.Named, candidates) : []);
    }

    private static async Task<Devices> LoadDevicesAsync(
        ReeveDbContext dbContext,
        UtilityDeviceAccessFilter accessFilter,
        Guid userId,
        IReadOnlyCollection<HomeElectricity.Meter> nodes,
        bool narrowedByToken,
        CancellationToken ct)
    {
        var devices = await dbContext.LogicalDevices
            .AsNoTracking()
            .Select(d => new
            {
                d.Id,
                d.FriendlyName,
                d.Room,
                Keys = d.Capabilities.Where(c => EnergyKeys.Contains(c.CapabilityKey)).Select(c => c.CapabilityKey).ToList(),
            })
            .ToListAsync(ct);
        var visible = await accessFilter.FilterAccessibleDeviceIdsAsync(
            userId, devices.Select(d => d.Id).Union(nodes.Select(node => node.SourceDeviceId)), ct);
        var nameable = await accessFilter.FilterWithinTokenScopeAsync(visible, ct);
        if (narrowedByToken)
        {
            visible.IntersectWith(nameable);
        }

        var shown = devices.Where(d => visible.Contains(d.Id))
            .Select(d => new HomeElectricity.Device(d.Id, d.FriendlyName, d.Keys))
            .ToList();
        return new Devices(
            shown,
            shown.Where(d => nameable.Contains(d.Id)).ToList(),
            devices.ToDictionary(d => d.Id, d => d.Room),
            visible,
            nameable);
    }

    private static async Task MeasureAsync(MeterReadings readings, UtilityMeter meter, HashSet<Guid> giving)
    {
        if ((await readings.MeasureAsync(meter)).Measured)
        {
            giving.Add(meter.Id);
        }
    }

    private static async Task<HashSet<Guid>> MeasureSuppliesAsync(
        HomeElectricity.Tree tree,
        Dictionary<Guid, UtilityMeter> meters,
        MeterReadings readings)
    {
        var giving = new HashSet<Guid>();
        var behind = new Queue<HomeElectricity.Meter>(tree.Supplies);
        while (behind.TryDequeue(out var node))
        {
            await MeasureAsync(readings, meters[node.Id], giving);
            if (!giving.Contains(node.Id))
            {
                foreach (var child in tree.Behind[node.Id])
                {
                    behind.Enqueue(child);
                }
            }
        }

        return giving;
    }

    private static void CountByCounters(
        Devices devices,
        HomeElectricity.Device device,
        List<UtilityMeter> own,
        IEnumerable<string> properties,
        List<UtilityMeter> counted,
        List<UtilityMeter> counters)
    {
        foreach (var property in properties.Order(StringComparer.Ordinal))
        {
            var meter = own.FirstOrDefault(m => m.SourceProperty == property);
            if (meter is null)
            {
                var name = devices.Nameable.Contains(device.Id) ? device.Name : $"Device {device.Id}";
                meter = UtilityMeter.ForDeviceCounter(device.Id, name, property, devices.Rooms[device.Id]);
                counters.Add(meter);
            }

            counted.Add(meter);
        }
    }

    private static async Task<List<UtilityMeter>> CountEveryDeviceAsync(
        HomeElectricity.Tree tree,
        Devices devices,
        Dictionary<Guid, UtilityMeter> meters,
        MeterReadings readings,
        HashSet<Guid> giving)
    {
        var supplyReads = HomeElectricity.ReadBySupplies(tree);
        var unlisted = meters.Values.Select(m => m.SourceDeviceId)
            .Except(devices.Shown.Select(d => d.Id))
            .Select(id => new HomeElectricity.Device(id, string.Empty, []));
        var counted = new List<UtilityMeter>();
        var counters = new List<UtilityMeter>();
        foreach (var device in devices.Shown.Concat(unlisted).OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase).ThenBy(d => d.Id))
        {
            var own = meters.Values
                .Where(m => m.SourceDeviceId == device.Id)
                .OrderBy(m => m.CreatedAtUtc).ThenBy(m => m.Id)
                .ToList();
            var properties = HomeElectricity.Narrowed(device.Properties, supplyReads.GetValueOrDefault(device.Id));
            if (properties.Count == 0)
            {
                var energy = own.Where(m => m.MeasurementKind != Domain.Entities.MeasurementKind.InstantaneousPower).ToList();
                counted.AddRange((energy.Count > 0 ? energy : own).DistinctBy(m => m.SourceProperty));
                continue;
            }

            CountByCounters(devices, device, own, properties, counted, counters);
        }

        await readings.MeasureCountersAsync(counters);
        foreach (var meter in counted)
        {
            await MeasureAsync(readings, meter, giving);
        }

        if (counted.Any(m => giving.Contains(m.Id)))
        {
            var silentCounters = counters.Where(m => !giving.Contains(m.Id)).Select(m => m.Id).ToHashSet();
            counted.RemoveAll(m => silentCounters.Contains(m.Id));
        }

        return counted;
    }
}
