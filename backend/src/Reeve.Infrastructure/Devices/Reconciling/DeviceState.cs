using System.Collections.Frozen;
using System.Collections.Immutable;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.Devices.Reconciling;

public sealed class DeviceState
{
    private DeviceState(FrozenDictionary<Guid, DeviceRecord> devices, long build, long threshold)
    {
        Devices = devices;
        Build = build;
        OverlayThreshold = threshold;
        Ownership = OwnershipBase.From(devices.Values);
    }

    public string? NameOf(Guid logicalDeviceId) =>
        Devices.TryGetValue(logicalDeviceId, out var record) ? record.FriendlyName : null;

    public IReadOnlyCollection<Guid> DeviceIds => Devices.Keys;

    internal bool TryGetRecord(Guid logicalDeviceId, out DeviceRecord record) => Devices.TryGetValue(logicalDeviceId, out record!);

    internal FrozenDictionary<Guid, DeviceRecord> Devices { get; }

    internal OwnershipBase Ownership { get; }

    internal long Build { get; }

    internal long OverlayThreshold { get; }

    internal long VersionOf(Guid logicalDeviceId) =>
        Devices.TryGetValue(logicalDeviceId, out var record) ? record.Version : 0;

    internal static DeviceState Load(IReadOnlyList<DeviceRow> rows, long build, long threshold) =>
        new(Index(rows.Select(row => ToRecord(row, build))), build, threshold);

    internal DeviceState WithReloaded(IReadOnlySet<Guid> hinted, IReadOnlyList<DeviceRow> rows, long build, long threshold) =>
        new(Index(Devices.Values.Where(record => !hinted.Contains(record.Id)).Concat(rows.Select(row => ToRecord(row, build)))), build, threshold);

    private static DeviceRecord ToRecord(DeviceRow row, long build) => new(
        row.Id,
        row.FriendlyName,
        row.DeviceType,
        row.RetiredAtUtc,
        build,
        [.. row.Sources.Select(source => new SourceRecord(source.PluginInstanceId, source.ExternalId, source.Priority, source.DeviceType))]);

    private static FrozenDictionary<Guid, DeviceRecord> Index(IEnumerable<DeviceRecord> records) =>
        records.ToFrozenDictionary(record => record.Id);
}

internal sealed record DeviceRecord(Guid Id, string FriendlyName, string DeviceType, DateTimeOffset? RetiredAtUtc, long Version, ImmutableArray<SourceRecord> Sources);

internal readonly record struct SourceRecord(Guid PluginInstanceId, string ExternalId, int Priority, string DeviceType);

internal sealed record DeviceRow(Guid Id, string FriendlyName, string DeviceType, DateTimeOffset? RetiredAtUtc, List<SourceRow> Sources);

internal sealed record SourceRow(Guid PluginInstanceId, string ExternalId, int Priority, string DeviceType);
