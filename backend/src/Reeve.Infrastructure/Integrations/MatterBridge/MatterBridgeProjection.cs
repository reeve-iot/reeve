using System.Text.Json;
using Reeve.Contracts;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.MatterBridge.Protocol;

namespace Reeve.Infrastructure.Integrations.MatterBridge;

internal static class MatterBridgeProjection
{
    internal const string NotVisibleReason = "NotVisible";

    public static readonly IReadOnlySet<string> AcceptedStatuses =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Accepted", "Queued", "Completed", "Succeeded" };

    public static bool IsAccepted(string? status) =>
        status is not null && AcceptedStatuses.Contains(status);

    public static bool IsEligibleType(DeviceType type, bool exposeCoordinators) => type switch
    {
        DeviceType.Unknown or DeviceType.EvCharger => false,
        DeviceType.Coordinator => exposeCoordinators,
        _ => true,
    };

    public const string OnOffKindLight = "light";
    public const string OnOffKindPlug = "plug";
    public const string OnOffKindSwitch = "switch";

    public static bool SupportsOnOffKind(DeviceType type) => type is DeviceType.Switch or DeviceType.Outlet;

    public static string? NormalizeOnOffKind(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        OnOffKindLight => OnOffKindLight,
        OnOffKindPlug => OnOffKindPlug,
        OnOffKindSwitch => OnOffKindSwitch,
        _ => null,
    };

    public static string? ReadOnOffKind(JsonDocument? metadata) => ReadKind(metadata, MatterBridgeWellKnownIds.OnOffKindKey);

    public static string? ReadAppliedAutoKind(JsonDocument? metadata) => ReadKind(metadata, MatterBridgeWellKnownIds.AppliedAutoOnOffKindKey);

    private static string? ReadKind(JsonDocument? metadata, string key) =>
        metadata is not null
        && metadata.RootElement.ValueKind == JsonValueKind.Object
        && metadata.RootElement.TryGetProperty(key, out var v)
        && v.ValueKind == JsonValueKind.String
            ? NormalizeOnOffKind(v.GetString())
            : null;

    public const string OnOffKindSourceOverride = "override";
    public const string OnOffKindSourceApplied = "applied";
    public const string OnOffKindSourceType = "type";

    public static string? KindFromShowsAs(DeviceType type, BasicTilePresentation? showsAs) => showsAs switch
    {
        BasicTilePresentation.Light when SupportsOnOffKind(type) => OnOffKindLight,
        BasicTilePresentation.Outlet when type == DeviceType.Switch => OnOffKindPlug,
        _ => null,
    };

    public static (string Kind, string Source)? ResolveOnOffKind(DeviceType type, string? appliedAutoKind, string? overrideKind)
    {
        if (!SupportsOnOffKind(type)) return null;
        if (NormalizeOnOffKind(overrideKind) is { } chosen) return (chosen, OnOffKindSourceOverride);
        if (NormalizeOnOffKind(appliedAutoKind) is { } applied) return (applied, OnOffKindSourceApplied);
        return (type == DeviceType.Outlet ? OnOffKindPlug : OnOffKindSwitch, OnOffKindSourceType);
    }

    public static MatterBridgeExposeDevice ToExposeDevice(DeviceSummary device, string? exportedName = null, string? onOffKind = null, IReadOnlyDictionary<string, string>? areaLabels = null, string? appliedAutoKind = null)
    {
        return new MatterBridgeExposeDevice(
            LogicalDeviceId: device.Id.ToString(),
            FriendlyName: string.IsNullOrWhiteSpace(exportedName) ? device.FriendlyName : exportedName.Trim(),
            DeviceType: ParseDeviceType(device.DeviceType),
            Availability: device.Availability,
            AvailabilityDescriptor: device.AvailabilityDescriptor
                ?? new CapabilityAvailabilityDescriptor(ParseDeviceType(device.DeviceType), []),
            CanonicalState: device.CanonicalState,
            UnmappedProperties: MapUnmapped(device.UnmappedProperties),
            RoomName: device.RoomName,
            OnOffKind: ExposedOnOffKind(ParseDeviceType(device.DeviceType), appliedAutoKind, onOffKind))
        {
            AreaLabels = areaLabels is { Count: > 0 } ? areaLabels : null,
        };
    }

    public static OnOffKindResolution? DescribeOnOffKind(DeviceType type, BasicTilePresentation? showsAs, string? appliedAutoKind, string? overrideKind)
    {
        if (ResolveOnOffKind(type, appliedAutoKind, null) is not { } auto)
        {
            return null;
        }
        var hasOverride = NormalizeOnOffKind(overrideKind) is not null;
        var wanted = KindFromShowsAs(type, showsAs) ?? ResolveOnOffKind(type, null, null)!.Value.Kind;
        return new OnOffKindResolution(auto.Kind, auto.Source == OnOffKindSourceApplied, hasOverride || wanted == auto.Kind ? null : wanted);
    }

    private static string? ExposedOnOffKind(DeviceType type, string? appliedAutoKind, string? overrideKind) =>
        ResolveOnOffKind(type, appliedAutoKind, overrideKind) is { Source: not OnOffKindSourceType } resolved ? resolved.Kind : null;

    public static MatterBridgeExposeDevice ToSceneExposeDevice(Guid sceneId, string sceneName)
    {
        var idString = sceneId.ToString();
        return new MatterBridgeExposeDevice(
            LogicalDeviceId: idString,
            FriendlyName: sceneName,
            DeviceType: DeviceType.Unknown,
            Availability: "Online",
            AvailabilityDescriptor: new CapabilityAvailabilityDescriptor(DeviceType.Unknown, []),
            CanonicalState: null,
            UnmappedProperties:
            [
                new CanonicalUnmappedProperty("reeve.kind", UnmappedPropertyValueType.String, "scene"),
                new CanonicalUnmappedProperty("reeve.sceneId", UnmappedPropertyValueType.String, idString),
            ],
            RoomName: null);
    }

    public static MatterBridgeCommandResponse ToCommandResponse(
        string correlationId, DeviceCommandResult response, double? durationMs)
    {
        var success = IsAccepted(response.Status);
        return new MatterBridgeCommandResponse(
            CorrelationId: correlationId,
            Success: success,
            Status: response.Status,
            ErrorCode: success ? null : "Rejected",
            ErrorMessage: response.FailureReason,
            DurationMs: durationMs);
    }

    public static MatterBridgeCommandResponse ToErrorResponse(
        string correlationId, string errorCode, string? errorMessage, double? durationMs) =>
        new(correlationId, Success: false, Status: null, ErrorCode: errorCode, ErrorMessage: errorMessage, DurationMs: durationMs);

    private static List<CanonicalUnmappedProperty>? MapUnmapped(
        IReadOnlyCollection<DeviceUnmappedProperty>? properties)
    {
        if (properties is null || properties.Count == 0)
        {
            return null;
        }

        return properties
            .Select(p => new CanonicalUnmappedProperty(
                p.Key,
                Enum.TryParse<UnmappedPropertyValueType>(p.ValueType, ignoreCase: true, out var kind)
                    ? kind
                    : UnmappedPropertyValueType.String,
                p.CurrentValue?.ToString(),
                p.DisplayName,
                p.AllowedValues is null ? null : [.. p.AllowedValues],
                Writable: !p.IsReadOnly,
                p.Unit,
                p.Description))
            .ToList();
    }

    private static DeviceType ParseDeviceType(string memberName) =>
        Enum.TryParse<DeviceType>(memberName, ignoreCase: false, out var t) ? t : DeviceType.Unknown;
}

internal sealed record OnOffKindResolution(string Auto, bool AutoFollowsShowsAs, string? PendingAuto);
