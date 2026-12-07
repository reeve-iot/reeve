using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Contracts.Validation;

namespace Reeve.Contracts;

/// <summary>One physical device — a single <c>DeviceSource</c>. Distinct from
/// <see cref="TypedDeviceSummaryResponse"/>, which describes the LOGICAL device and projects its active source.</summary>
public sealed record PhysicalDeviceSummaryResponse(
    Guid DeviceSourceId,
    Guid LogicalDeviceId,
    string LogicalDeviceDisplayName,
    string DisplayName,
    string? ReportedName,
    string? FriendlyName,
    string ExternalId,
    string DeviceType,
    string Health,
    string Freshness,
    bool IsActiveSource,
    int Priority,
    Guid? RoomId,
    string? RoomName,
    string? PluginTypeId,
    string? PluginDisplayName,
    DateTimeOffset? CapturedAtUtc,
    DateTimeOffset LastSeenAtUtc,
    DateTimeOffset LastHeardAtUtc,
    EffectiveDeviceAccessResponse EffectiveAccess,
    CapabilityAvailabilityDescriptor? AvailabilityDescriptor,
    IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? CanonicalState);

/// <summary>The full detail of one physical device: the summary plus its raw state, capabilities, unmapped
/// properties and the commands dispatched to THIS source.</summary>
public sealed record PhysicalDeviceDetailResponse(
    Guid DeviceSourceId,
    Guid LogicalDeviceId,
    string LogicalDeviceDisplayName,
    string DisplayName,
    string? ReportedName,
    string? FriendlyName,
    string ExternalId,
    string DeviceType,
    string? FirmwareVersion,
    string Health,
    string Freshness,
    bool IsActiveSource,
    int Priority,
    Guid? RoomId,
    string? RoomName,
    string? PluginTypeId,
    string? PluginDisplayName,
    DateTimeOffset? CapturedAtUtc,
    DateTimeOffset LastSeenAtUtc,
    DateTimeOffset LastHeardAtUtc,
    JsonElement? State,
    EffectiveDeviceAccessResponse EffectiveAccess,
    IReadOnlyCollection<DeviceCapabilityResponse> Capabilities,
    IReadOnlyCollection<UnmappedPropertyResponse> UnmappedProperties,
    IReadOnlyCollection<DeviceCommandLogResponse> RecentCommands,
    CapabilityAvailabilityDescriptor? AvailabilityDescriptor,
    IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? CanonicalState)
{
    /// <summary>How fresh this replica's view of each workload instance of this source's plugin is. Null when the
    /// caller may not see workload diagnostics.</summary>
    public IReadOnlyCollection<WorkloadObservationDiagnosticsResponse>? WorkloadObservation { get; init; }

    /// <summary>Whether this source's plugin runs here and implements re-description; the view offers Rediscover only when true.</summary>
    public bool SupportsRedescribe { get; init; }
}

/// <summary>What this replica holds of one workload instance's observations. <see cref="Availability"/> is
/// Unavailable, Local or Replicated; Unavailable is also what an instance with replication off reports.</summary>
public sealed record WorkloadObservationDiagnosticsResponse(
    Guid WorkloadInstanceId,
    string WorkloadId,
    string Availability,
    bool Complete,
    long? BehindOwnerMs,
    bool OwnerPaused);

/// <summary>Result of removing one physical device. <see cref="RemovedLogicalDeviceId"/> is non-null only when
/// the removed source was the last one — a logical device with zero sources is not representable.</summary>
public sealed record RemovePhysicalDeviceResponse(Guid RemovedSourceId, Guid? RemovedLogicalDeviceId);

/// <summary>Renames one physical device. A null or blank <see cref="FriendlyName"/> clears the override, so the
/// display name falls back to the provider-reported name and then to the external id.</summary>
public sealed record RenamePhysicalDeviceRequest(
    [StringLength(200)][NoControlCharacters] string? FriendlyName);

/// <summary>Names channels of one physical device by canonical key (<c>outlet.channels[2].isOn</c>); a null or
/// blank value restores the driver's label. Separate from the merged device's channel labels.</summary>
public sealed record RenamePhysicalChannelsRequest(
    [Required] IReadOnlyDictionary<string, string?> ChannelFriendlyNames);
