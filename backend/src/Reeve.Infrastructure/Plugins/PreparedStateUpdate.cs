using System.Text.Json;
using Reeve.Application.Devices;
using Reeve.Application.Devices.Canonical;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.Workflows.Waking;

using CanonicalDevice = Reeve.Contracts.Devices.Canonical.CanonicalDevice;
using CanonicalCapabilityStateValue = Reeve.Contracts.Devices.Canonical.CanonicalCapabilityStateValue;
using CapabilityAvailabilityDescriptor = Reeve.Contracts.Devices.Canonical.CapabilityAvailabilityDescriptor;

namespace Reeve.Infrastructure.Plugins;

internal sealed record StorableState(string? RawForDb, JsonElement? StateElement, string? TypedStateJson);

internal sealed record IngestedState(
    DeviceStateUpdate Update,
    PluginDeviceRuntimeResolution Resolution,
    DeviceIngestView Device,
    StorableState Storable,
    CapabilityAvailabilityDescriptor? ActiveDescriptor,
    CapabilityAvailabilityDescriptor? ReportingDescriptor,
    IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? CanonicalStateMap,
    IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? ReportingCanonicalStateMap)
{
    public bool FromActiveSource => Device.ActiveSourceId == Resolution.DeviceSourceId;

    public static IngestedState Of(
        DeviceStateUpdate update, PluginDeviceRuntimeResolution resolution, DeviceIngestView device, StorableState storable)
    {
        var fromActiveSource = device.ActiveSourceId == resolution.DeviceSourceId;
        var activeDescriptor = device.ActiveDescriptor;
        var canonicalStateMap = StateMapOf(update.CanonicalState, activeDescriptor);
        var reportingDescriptor = fromActiveSource ? activeDescriptor : device.DescriptorOf(resolution.DeviceSourceId);
        return new IngestedState(update, resolution, device, storable, activeDescriptor, reportingDescriptor, canonicalStateMap,
            fromActiveSource ? canonicalStateMap : StateMapOf(update.CanonicalState, reportingDescriptor));
    }

    private static IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? StateMapOf(
        CanonicalDevice? state, CapabilityAvailabilityDescriptor? descriptor) =>
        state is null ? null : CanonicalDeviceStateMap.Build(CanonicalDeviceStateReader.From(state), descriptor);
}

internal sealed record PreparedStateUpdate(IngestedState State, bool PredatesOffline, DateTimeOffset? OrderingInstant)
{
    public DeviceReport ToReport() =>
        new(
            State.Resolution.DeviceSourceId,
            State.Storable.RawForDb,
            State.Storable.TypedStateJson,
            State.Update.CapturedAtUtc,
            OrderingInstant,
            State.FromActiveSource && State.CanonicalStateMap is { } map ? PropertyWakes.WakingProperties(map) : [],
            State.Update.SourceObservedAtUtc,
            State.FromActiveSource);
}
