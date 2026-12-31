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
        var named = shown.Where(d => nameable.Contains(d.Id)).ToList();
        var meters = viewableMeters
            .Where(m => m.UtilityType == Domain.Entities.UtilityType.Electricity && m.IncludeInCalculations
                && visible.Contains(m.SourceDeviceId))
            .ToDictionary(m => m.Id);
        var tree = HomeElectricity.TreeOf(nodes, visible);

        var giving = new HashSet<Guid>();

        async Task MeasureAsync(UtilityMeter meter)
        {
            if ((await readings.MeasureAsync(meter)).Measured)
            {
                giving.Add(meter.Id);
            }
        }

        var behind = new Queue<HomeElectricity.Meter>(tree.Supplies);
        while (behind.TryDequeue(out var node))
        {
            await MeasureAsync(meters[node.Id]);
            if (!giving.Contains(node.Id))
            {
                foreach (var child in tree.Behind[node.Id])
                {
                    behind.Enqueue(child);
                }
            }
        }

        var supply = HomeElectricity.SupplyOf(tree, meter => giving.Contains(meter.Id));
        var counted = supply.Counted.Select(node => meters[node.Id]).ToList();

        if (supply.Basis == HomeElectricityBasis.AllDevices)
        {
            var supplyReads = HomeElectricity.ReadBySupplies(tree);
            var rooms = devices.ToDictionary(d => d.Id, d => d.Room);
            var unlisted = meters.Values.Select(m => m.SourceDeviceId)
                .Except(shown.Select(d => d.Id))
                .Select(id => new HomeElectricity.Device(id, string.Empty, []));
            var counters = new List<UtilityMeter>();
            foreach (var device in shown.Concat(unlisted).OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase).ThenBy(d => d.Id))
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

                foreach (var property in properties.Order(StringComparer.Ordinal))
                {
                    var meter = own.FirstOrDefault(m => m.SourceProperty == property);
                    if (meter is not null)
                    {
                        counted.Add(meter);
                        continue;
                    }

                    var name = nameable.Contains(device.Id) ? device.Name : $"Device {device.Id}";
                    var added = UtilityMeter.ForDeviceCounter(device.Id, name, property, rooms[device.Id]);
                    counters.Add(added);
                    counted.Add(added);
                }
            }

            await readings.MeasureCountersAsync(counters);
            foreach (var meter in counted)
            {
                await MeasureAsync(meter);
            }

            if (counted.Any(m => giving.Contains(m.Id)))
            {
                var silentCounters = counters.Where(m => !giving.Contains(m.Id)).Select(m => m.Id).ToHashSet();
                counted.RemoveAll(m => silentCounters.Contains(m.Id));
            }
        }

        var measuredDevices = counted.Where(m => giving.Contains(m.Id)).Select(m => m.SourceDeviceId).ToHashSet();
        var candidates = HomeElectricity.UnmarkedCandidates(nodes);
        candidates.IntersectWith(counted.Select(m => m.SourceDeviceId));

        return new Home(
            supply.Basis,
            counted,
            [.. meters.Values.Where(m => m.MeasuresWholeSupply)],
            HomeElectricity.Named(named, measuredDevices),
            HomeElectricity.Named(named, supply.Silent.Select(node => node.SourceDeviceId).ToHashSet()),
            tree.Supplies.Count == 0 ? HomeElectricity.Named(named, candidates) : []);
    }
}
