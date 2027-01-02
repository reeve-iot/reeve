using Microsoft.EntityFrameworkCore;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Devices.ModelFindings;

internal sealed record ModelEventFacts(
    IReadOnlyDictionary<ChannelRenumberKey, int?> Renumbered,
    bool ButtonListDropped,
    IReadOnlyDictionary<ChannelRenumberKey, string>? ChannelLabels)
{
    public static ModelEventFacts None { get; } = new(new Dictionary<ChannelRenumberKey, int?>(), false, null);
}

internal static class ScanInputReader
{
    public static async Task<IReadOnlyDictionary<Guid, DeviceModelScanInput>> ReadAsync(ReeveDbContext db,
        IReadOnlyCollection<Guid> deviceIds, IReadOnlyCollection<DeviceModelFinding> open, ModelEventFacts modelEvent,
        CancellationToken cancellationToken)
    {
        var devices = await db.LogicalDevices.AsNoTracking().Include(item => item.Sources).ThenInclude(source => source.CurrentState)
            .Where(item => deviceIds.Contains(item.Id)).ToListAsync(cancellationToken);
        if (devices.Count == 0) return new Dictionary<Guid, DeviceModelScanInput>();
        var labels = (await db.DeviceChannelLabels.AsNoTracking().Where(item => deviceIds.Contains(item.LogicalDeviceId))
            .ToListAsync(cancellationToken)).ToLookup(item => item.LogicalDeviceId);
        var replacements = await ExistingReplacementsAsync(db, devices, cancellationToken);
        var findings = open.ToLookup(finding => finding.DeviceId);
        return devices.ToDictionary(device => device.Id,
            device => InputOf(device, findings[device.Id].ToArray(), labels[device.Id], replacements, modelEvent));
    }

    private static async Task<IReadOnlySet<Guid>> ExistingReplacementsAsync(ReeveDbContext db, IEnumerable<LogicalDevice> devices,
        CancellationToken cancellationToken)
    {
        var wanted = devices.Where(device => device.IsRetired).Select(device => device.ReplacedByDeviceId).OfType<Guid>().Distinct().ToArray();
        if (wanted.Length == 0) return new HashSet<Guid>();
        return (await db.LogicalDevices.AsNoTracking().Where(item => wanted.Contains(item.Id)).Select(item => item.Id)
            .ToListAsync(cancellationToken)).ToHashSet();
    }

    private static DeviceModelScanInput InputOf(LogicalDevice device, IReadOnlyList<DeviceModelFinding> open,
        IEnumerable<DeviceChannelLabel> labels, IReadOnlySet<Guid> replacements, ModelEventFacts modelEvent)
    {
        var sources = device.Sources.Select(source => DeviceSourceModels.Of(source,
            CapabilityAvailabilityDescriptorDeserializer.DeserializeLenient(source.CurrentState?.CapabilityDescriptorJson))).ToArray();
        var openChannelMissing = open.Where(finding => finding.Code is "device.channel.missing" or "device.channel.renumbered")
            .Select(finding => new DeviceModelReferenceKey(finding.ObjectType, finding.ObjectId, finding.Reference)).ToHashSet();
        var retirement = device.IsRetired
            ? new DeviceRetirement(device.ReplacedByDeviceId is { } replacement && replacements.Contains(replacement))
            : null;
        var openLabels = new Dictionary<DeviceModelReferenceKey, string>();
        foreach (var finding in open.Where(finding => !string.IsNullOrWhiteSpace(finding.ChannelLabel)))
            openLabels.TryAdd(new DeviceModelReferenceKey(finding.ObjectType, finding.ObjectId, finding.Reference), finding.ChannelLabel!);
        var operatorLabels = new Dictionary<ChannelRenumberKey, string>();
        foreach (var label in labels)
            operatorLabels.TryAdd(new ChannelRenumberKey(label.CapabilityKey, label.ChannelIndex), label.FriendlyName);
        return new DeviceModelScanInput(sources, modelEvent.Renumbered, retirement, modelEvent.ButtonListDropped, openChannelMissing,
            device.FriendlyName, modelEvent.ChannelLabels, openLabels, operatorLabels);
    }
}
