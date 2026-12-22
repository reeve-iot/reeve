using System.Collections.Frozen;
using System.Collections.Immutable;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.Devices.Reconciling;

public sealed class DeviceState
{
    private DeviceState(IEnumerable<DeviceRecord> devices)
    {
        Devices = devices.ToFrozenDictionary(record => record.Id);
        Ownership = OwnershipBase.From(Devices.Values);
    }

    public string? NameOf(Guid logicalDeviceId) =>
        Devices.TryGetValue(logicalDeviceId, out var record) ? record.FriendlyName : null;

    public IReadOnlyCollection<Guid> DeviceIds => Devices.Keys;

    internal bool TryGetRecord(Guid logicalDeviceId, out DeviceRecord record) => Devices.TryGetValue(logicalDeviceId, out record!);

    internal FrozenDictionary<Guid, DeviceRecord> Devices { get; }

    internal OwnershipBase Ownership { get; }

    internal bool HasSameDevicesAs(DeviceState other) =>
        Devices.Count == other.Devices.Count && other.Devices.Keys.All(Devices.ContainsKey);

    internal static DeviceState Load(IReadOnlyList<DeviceRow> rows, DeviceState? previous = null) =>
        new(rows.Select(row => ToRecord(row, previous)));

    internal DeviceState WithReloaded(IReadOnlySet<Guid> hinted, IReadOnlyList<DeviceRow> rows) =>
        new(Devices.Values.Where(record => !hinted.Contains(record.Id)).Concat(rows.Select(row => ToRecord(row, this))));

    private static DeviceRecord ToRecord(DeviceRow row, DeviceState? previous)
    {
        var loaded = new DeviceRecord(
            row.Id,
            row.FriendlyName,
            row.DeviceType,
            row.RetiredAtUtc,
            row.FailoverPolicy,
            row.CriticalCapabilityKeysJson,
            row.FreshnessTtlSecondsOverride,
            [.. row.Sources.Select(source => new SourceRecord(source.Id, source.PluginInstanceId, source.ExternalId, source.Priority, source.DeviceType))]);
        return previous is not null && previous.TryGetRecord(row.Id, out var known) && known.HasContentOf(loaded) ? known : loaded;
    }
}

internal sealed record DeviceRecord(
    Guid Id,
    string FriendlyName,
    string DeviceType,
    DateTimeOffset? RetiredAtUtc,
    FailoverPolicy FailoverPolicy,
    string? CriticalCapabilityKeysJson,
    int? FreshnessTtlSecondsOverride,
    ImmutableArray<SourceRecord> Sources)
{
    internal bool HasContentOf(DeviceRecord other) =>
        this with { Sources = other.Sources } == other && Sources.AsSpan().SequenceEqual(other.Sources.AsSpan());
}

internal readonly record struct SourceRecord(Guid Id, Guid PluginInstanceId, string ExternalId, int Priority, string DeviceType);

internal sealed record DeviceRow(
    Guid Id,
    string FriendlyName,
    string DeviceType,
    DateTimeOffset? RetiredAtUtc,
    List<SourceRow> Sources,
    FailoverPolicy FailoverPolicy = default,
    string? CriticalCapabilityKeysJson = null,
    int? FreshnessTtlSecondsOverride = null);

internal sealed record SourceRow(Guid Id, Guid PluginInstanceId, string ExternalId, int Priority, string DeviceType);
