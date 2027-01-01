using System.Collections.Frozen;
using System.Collections.Immutable;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.Devices.Reconciling;

public sealed class DeviceState
{
    private readonly FrozenDictionary<Guid, string> removedNames;

    private DeviceState(IEnumerable<DeviceRecord> devices, DeviceState? previous)
    {
        Devices = devices.ToFrozenDictionary(record => record.Id);
        removedNames = (previous?.KnownNames() ?? []).Where(known => !Devices.ContainsKey(known.Key)).ToFrozenDictionary();
        Ownership = OwnershipBase.From(Devices.Values);
    }

    public string? NameOf(Guid logicalDeviceId) =>
        Devices.TryGetValue(logicalDeviceId, out var record) ? record.FriendlyName : null;

    public string? LastNameOf(Guid logicalDeviceId) => NameOf(logicalDeviceId) ?? removedNames.GetValueOrDefault(logicalDeviceId);

    public IReadOnlyCollection<Guid> DeviceIds => Devices.Keys;

    internal bool TryGetRecord(Guid logicalDeviceId, out DeviceRecord record) => Devices.TryGetValue(logicalDeviceId, out record!);

    internal FrozenDictionary<Guid, DeviceRecord> Devices { get; }

    internal OwnershipBase Ownership { get; }

    internal bool HasSameDevicesAs(DeviceState other) =>
        Devices.Count == other.Devices.Count && other.Devices.Keys.All(Devices.ContainsKey);

    internal static DeviceState Load(IReadOnlyList<DeviceRow> rows, DeviceState? previous = null) =>
        new(rows.Select(row => ToRecord(row, previous)), previous);

    private IEnumerable<KeyValuePair<Guid, string>> KnownNames() =>
        removedNames.Concat(Devices.Values.Select(record => KeyValuePair.Create(record.Id, record.FriendlyName)));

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
            [.. row.Sources.Select(source => new SourceRecord(source.Id, source.PluginInstanceId, source.ExternalId, source.Priority, source.DeviceType))],
            row.RoomName,
            row.RoomId,
            row.ExcludeFromAverageTemperature,
            row.BasicTilePreferences,
            row.ReplacedByDeviceId);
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
    ImmutableArray<SourceRecord> Sources,
    string? RoomName = null,
    Guid? RoomId = null,
    bool ExcludeFromAverageTemperature = false,
    BasicTilePreferences? BasicTilePreferences = null,
    Guid? ReplacedByDeviceId = null)
{
    internal bool HasContentOf(DeviceRecord other) =>
        this with { Sources = other.Sources, BasicTilePreferences = other.BasicTilePreferences } == other
        && Sources.AsSpan().SequenceEqual(other.Sources.AsSpan())
        && HaveSameContent(BasicTilePreferences, other.BasicTilePreferences);

    private static bool HaveSameContent(BasicTilePreferences? mine, BasicTilePreferences? theirs) =>
        mine is null || theirs is null
            ? mine is null && theirs is null
            : (mine.QuickAction, mine.Visibility, mine.PresentsAs) == (theirs.QuickAction, theirs.Visibility, theirs.PresentsAs)
              && (mine.StateLine is null || theirs.StateLine is null
                  ? mine.StateLine is null && theirs.StateLine is null
                  : mine.StateLine.SequenceEqual(theirs.StateLine));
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
    int? FreshnessTtlSecondsOverride = null,
    string? RoomName = null,
    Guid? RoomId = null,
    bool ExcludeFromAverageTemperature = false,
    BasicTilePreferences? BasicTilePreferences = null,
    Guid? ReplacedByDeviceId = null);

internal sealed record SourceRow(Guid Id, Guid PluginInstanceId, string ExternalId, int Priority, string DeviceType);
