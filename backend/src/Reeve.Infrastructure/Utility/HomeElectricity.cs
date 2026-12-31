using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical.Generated;

namespace Reeve.Infrastructure.Utility;

internal static class HomeElectricity
{
    public sealed record Device(Guid Id, string Name, IReadOnlyCollection<string> Properties);

    public static IReadOnlyCollection<string> Narrowed(IReadOnlyCollection<string> properties, string? mainReads)
    {
        var read = mainReads is not null && properties.Contains(mainReads) ? [mainReads] : properties;
        return read.Contains(EvChargerEnergy)
            ? read.Where(property => property != EvChargerSessionEnergy).ToList()
            : read;
    }

    public static List<MainMeters.Main> VisibleMains(IReadOnlyCollection<MainMeters.Node> meters, IReadOnlySet<Guid> visible) =>
        MainMeters.Of(meters)
            .Where(main => visible.Contains(main.DeviceId))
            .Select(main => main with { SubMeterDeviceIds = main.SubMeterDeviceIds.Where(visible.Contains).ToList() })
            .ToList();

    public static HomeElectricityCount Count(
        IReadOnlyCollection<MainMeters.Node> meters,
        IReadOnlyList<Device> devices,
        IReadOnlySet<Guid> reporting)
    {
        var mains = VisibleMains(meters, devices.Select(device => device.Id).ToHashSet());
        var mainReads = mains.ToDictionary(main => main.DeviceId, main => main.SourceProperty);
        var narrowed = devices
            .Select(device => device with { Properties = Narrowed(device.Properties, mainReads.GetValueOrDefault(device.Id)) })
            .Where(device => device.Properties.Count > 0)
            .OrderBy(device => device.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(device => device.Id)
            .ToList();
        var underMains = mains
            .SelectMany(main => reporting.Contains(main.DeviceId) ? [main.DeviceId] : main.SubMeterDeviceIds)
            .ToHashSet();
        var silent = Named(devices, mains.Select(main => main.DeviceId).Where(id => !reporting.Contains(id)).ToHashSet());
        var anyUnderMains = underMains.Overlaps(reporting);
        var counted = anyUnderMains ? narrowed.Where(device => underMains.Contains(device.Id)).ToList() : narrowed;
        var basis = (anyUnderMains, silent.Count) switch
        {
            (false, _) => HomeElectricityBasis.AllDevices,
            (true, 0) => HomeElectricityBasis.MainMeters,
            _ => HomeElectricityBasis.SubMeters,
        };
        var lone = mains.Count == 0 && counted.Count > 1
            ? Named(counted, LoneMeterDevices(meters))
            : [];

        return new HomeElectricityCount(
            basis,
            counted.SelectMany(device => device.Properties.Select(property => new CountedReading(device.Id, device.Name, property))).ToList(),
            silent,
            lone);
    }

    private static HashSet<Guid> LoneMeterDevices(IReadOnlyCollection<MainMeters.Node> meters)
    {
        var parents = meters.Select(m => m.ParentMeterId).OfType<Guid>().ToHashSet();
        return meters
            .Where(m => m.ParentMeterId is null && m.IncludeInCalculations && !parents.Contains(m.Id))
            .Select(m => m.SourceDeviceId)
            .ToHashSet();
    }

    private const string EvChargerEnergy = "evcharger.energy";

    private const string EvChargerSessionEnergy = "evcharger.sessionEnergy";

    private static List<NamedDevice> Named(IReadOnlyCollection<Device> devices, IReadOnlySet<Guid> wanted) =>
        devices
            .Where(device => wanted.Contains(device.Id))
            .OrderBy(device => device.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(device => device.Id)
            .Select(device => new NamedDevice(device.Id, device.Name))
            .ToList();
}
