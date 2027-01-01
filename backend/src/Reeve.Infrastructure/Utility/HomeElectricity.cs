using Microsoft.EntityFrameworkCore;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Contracts.Devices.Canonical.Generated;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Utility;

internal static class HomeElectricity
{
    public sealed record Meter(
        Guid Id,
        Guid? ParentMeterId,
        bool IncludeInCalculations,
        bool MeasuresWholeSupply,
        Guid SourceDeviceId,
        string SourceProperty,
        DateTimeOffset CreatedAtUtc);

    public sealed record Device(Guid Id, string Name, IReadOnlyCollection<string> Properties);

    public sealed record Tree(IReadOnlyList<Meter> Supplies, ILookup<Guid, Meter> Behind);

    public sealed record Supply(string Basis, IReadOnlyList<Meter> Counted, IReadOnlyList<Meter> Silent);

    public static bool IsGone(
        bool offline,
        string? deviceType,
        int? silenceWindowSeconds,
        DateTimeOffset? lastReportAtUtc,
        DateTimeOffset now,
        AutomationFreshnessOptions freshness) =>
        offline || DeviceFreshnessLabel.IsSilent(deviceType, silenceWindowSeconds, lastReportAtUtc, now, freshness);

    public static Task<List<Meter>> LoadMetersAsync(ReeveDbContext dbContext, CancellationToken ct) =>
        dbContext.UtilityMeters
            .AsNoTracking()
            .Where(m => m.UtilityType == Domain.Entities.UtilityType.Electricity)
            .Select(m => new Meter(
                m.Id, m.ParentMeterId, m.IncludeInCalculations, m.MeasuresWholeSupply, m.SourceDeviceId, m.SourceProperty, m.CreatedAtUtc))
            .ToListAsync(ct);

    public static Tree TreeOf(IReadOnlyCollection<Meter> meters, IReadOnlySet<Guid> visible)
    {
        var parents = meters.ToDictionary(meter => meter.Id, meter => meter.ParentMeterId);
        var present = OldestFirst(meters.Where(meter => meter.IncludeInCalculations && visible.Contains(meter.SourceDeviceId)));
        var presentById = present.ToDictionary(meter => meter.Id);
        var marked = present.Where(meter => meter.MeasuresWholeSupply).ToList();
        var supplyOfDevice = marked.DistinctBy(meter => meter.SourceDeviceId).ToDictionary(meter => meter.SourceDeviceId);
        var behind = present
            .Where(meter => !meter.MeasuresWholeSupply)
            .Select(meter => (Meter: meter, Ancestor: CountedMeters.Ancestors(meter.Id, meter.ParentMeterId, parents).FirstOrDefault(presentById.ContainsKey)))
            .Where(pair => pair.Ancestor != Guid.Empty)
            .ToLookup(
                pair => presentById[pair.Ancestor] is { MeasuresWholeSupply: true } ancestor
                    ? supplyOfDevice[ancestor.SourceDeviceId].Id
                    : pair.Ancestor,
                pair => pair.Meter);

        return new Tree([.. marked.DistinctBy(meter => meter.SourceDeviceId)], behind);
    }

    public static Supply SupplyOf(Tree tree, Func<Meter, bool> gives)
    {
        var replaced = tree.Supplies.SelectMany(meter => Replaced(tree, meter, gives)).DistinctBy(meter => meter.Id).ToList();
        var supplying = replaced.Where(meter => meter.MeasuresWholeSupply).Select(meter => meter.SourceDeviceId).ToHashSet();
        var counted = replaced.Where(meter => meter.MeasuresWholeSupply || !supplying.Contains(meter.SourceDeviceId)).ToList();
        var silent = tree.Supplies.Where(meter => !gives(meter)).ToList();
        return (counted.Any(gives), silent.Count) switch
        {
            (false, _) => new Supply(HomeElectricityBasis.AllDevices, [], silent),
            (true, 0) => new Supply(HomeElectricityBasis.MainMeters, counted, silent),
            _ => new Supply(HomeElectricityBasis.SubMeters, counted, silent),
        };
    }

    private static List<Meter> Replaced(Tree tree, Meter meter, Func<Meter, bool> gives)
    {
        if (gives(meter))
        {
            return [meter];
        }

        var behind = tree.Behind[meter.Id].SelectMany(child => Replaced(tree, child, gives)).ToList();
        return behind.Any(gives) ? behind : [meter];
    }

    public static IReadOnlyCollection<Guid> DevicesUnderSupplies(Tree tree) =>
        tree.Supplies.SelectMany(supply => Below(tree, supply)).Select(meter => meter.SourceDeviceId).Distinct().ToList();

    private static IEnumerable<Meter> Below(Tree tree, Meter meter) =>
        tree.Behind[meter.Id].SelectMany(child => Below(tree, child)).Prepend(meter);

    public static Dictionary<Guid, string> ReadBySupplies(Tree tree) =>
        tree.Supplies.ToDictionary(meter => meter.SourceDeviceId, meter => meter.SourceProperty);

    public static HashSet<Guid> UnmarkedCandidates(IReadOnlyCollection<Meter> meters) =>
        meters
            .Where(meter => meter.ParentMeterId is null && meter.IncludeInCalculations)
            .Select(meter => meter.SourceDeviceId)
            .ToHashSet();

    public static IReadOnlyCollection<string> Narrowed(IReadOnlyCollection<string> properties, string? supplyReads)
    {
        var read = supplyReads is not null && properties.Contains(supplyReads) ? [supplyReads] : properties;
        return read.Contains(EvChargerEnergy)
            ? read.Where(property => property != EvChargerSessionEnergy).ToList()
            : read;
    }

    public static HomeElectricityCount Count(
        IReadOnlyCollection<Meter> meters,
        IReadOnlyList<Device> devices,
        IReadOnlySet<Guid> reporting)
    {
        var tree = TreeOf(meters, devices.Select(device => device.Id).ToHashSet());
        var supplyReads = ReadBySupplies(tree);
        var narrowed = devices
            .Select(device => device with { Properties = Narrowed(device.Properties, supplyReads.GetValueOrDefault(device.Id)) })
            .Where(device => device.Properties.Count > 0)
            .OrderBy(device => device.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(device => device.Id)
            .ToList();
        var supply = SupplyOf(tree, meter => reporting.Contains(meter.SourceDeviceId));
        var countedDevices = supply.Counted.Select(meter => meter.SourceDeviceId).ToHashSet();
        var counted = supply.Basis == HomeElectricityBasis.AllDevices
            ? narrowed
            : narrowed.Where(device => countedDevices.Contains(device.Id)).ToList();
        var candidates = UnmarkedCandidates(meters);

        return new HomeElectricityCount(
            supply.Basis,
            counted.SelectMany(device => device.Properties.Select(property => new CountedReading(device.Id, device.Name, property))).ToList(),
            Named(devices, supply.Silent.Select(meter => meter.SourceDeviceId).ToHashSet()),
            tree.Supplies.Count == 0 ? Named(counted, candidates) : []);
    }

    public static IReadOnlySet<string> NumberKeys(string unit) =>
        CanonicalCapabilityCatalog.All.Values
            .SelectMany(descriptors => descriptors)
            .Where(descriptor => descriptor.Kind == CapabilityKind.Number && descriptor.Unit == unit)
            .Select(descriptor => descriptor.Key)
            .ToHashSet(StringComparer.Ordinal);

    public static List<NamedDevice> Named(IReadOnlyCollection<Device> devices, IReadOnlySet<Guid> wanted) =>
        devices
            .Where(device => wanted.Contains(device.Id))
            .OrderBy(device => device.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(device => device.Id)
            .Select(device => new NamedDevice(device.Id, device.Name))
            .ToList();

    private static IOrderedEnumerable<Meter> OldestFirst(IEnumerable<Meter> meters) =>
        meters.OrderBy(meter => meter.CreatedAtUtc).ThenBy(meter => meter.Id);

    private const string EvChargerEnergy = "evcharger.energy";

    private const string EvChargerSessionEnergy = "evcharger.sessionEnergy";
}
