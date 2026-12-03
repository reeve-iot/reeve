using System.Text;
using System.Text.Json;
using Reeve.Contracts;
using Reeve.PluginAbstractions;

namespace Reeve.PluginHost.Protocol.Plugins;

public sealed record DevicesVisibleRequest(Guid InstanceId, Guid? UserId);

public sealed record DevicesDetailsRequest(Guid InstanceId, Guid UserId, IReadOnlyList<Guid> DeviceIds);

public sealed record DeviceListResponse(JsonElement Devices);

public sealed record DevicesGetRequest(Guid InstanceId, Guid DeviceId);

public sealed record DeviceResponse(JsonElement? Device);

public sealed record DeviceMetadataGetRequest(Guid InstanceId, Guid DeviceId);

public sealed record DeviceMetadataResponse(JsonElement? Metadata);

public sealed record DeviceMetadataSetRequest(Guid InstanceId, Guid DeviceId, JsonElement? Metadata);

public sealed record DeviceMetadataDeleteRequest(Guid InstanceId, Guid DeviceId);

public sealed record DeviceMetadataAllResponse(IReadOnlyDictionary<Guid, JsonElement?> Metadata);

public sealed record DevicesCommandRequest(Guid InstanceId, Guid? UserId, Guid DeviceId, JsonElement Request);

public sealed record DevicesRawPropertiesRequest(Guid InstanceId, Guid DeviceId, IReadOnlyDictionary<string, JsonElement> Properties);

public sealed record DeviceCommandAnswer(JsonElement Response);

public sealed record DevicesContributeEventRequest(
    Guid InstanceId,
    Guid DeviceId,
    DeviceEventOccurredEvent Event,
    DateTimeOffset? ObservedAtUtc);

public sealed record ContributeEventResponse(bool Accepted);

public sealed record SceneListResponse(JsonElement Scenes);

public sealed record ScenesActivateRequest(Guid InstanceId, Guid SceneId);

public sealed record SettingsConfigGetRequest(Guid InstanceId, Guid TargetInstanceId);

public sealed record SettingsConfigDeleteRequest(Guid InstanceId, Guid TargetInstanceId);

public sealed record SettingsConfigResponse(IReadOnlyDictionary<string, string> Config);

public sealed record SettingsConfigSaveRequest(
    Guid InstanceId,
    Guid TargetInstanceId,
    IReadOnlyDictionary<string, string> Config,
    IReadOnlyList<string>? SensitiveFieldNames,
    DateTimeOffset UpdatedAtUtc);

public sealed record SettingsValueGetRequest(Guid InstanceId, string IntegrationKey, string SettingKey);

public sealed record SettingsValueResponse(JsonElement? Value);

public sealed record SettingsValueSaveRequest(
    Guid InstanceId,
    string IntegrationKey,
    string SettingKey,
    JsonElement Value,
    DateTimeOffset UpdatedAtUtc);

public sealed record OAuthTokensGetRequest(Guid InstanceId, Guid PluginInstanceId);

public sealed record OAuthTokensResponse(OAuthClientTokenSet? Tokens)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("Tokens = ").Append(Tokens is null ? "null" : "***");
        return true;
    }
}

public sealed record OAuthRefreshContextSetRequest(Guid InstanceId, OAuthRefreshContext Context)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("InstanceId = ").Append(InstanceId).Append(", Context = ***");
        return true;
    }
}

public sealed record CacheGetRequest(Guid InstanceId, string Key);

public sealed record CacheValueResponse(string? Value);

public sealed record CacheSetRequest(Guid InstanceId, string Key, string Value, long? TtlMs);

public sealed record CacheTrySetResponse(bool Set);

public sealed record CacheRemoveRequest(Guid InstanceId, string Key);

public sealed record PushListRequest(Guid InstanceId, Guid UserId);

public sealed record PushDeviceListResponse(IReadOnlyList<PushDeviceInfo> Devices);

public sealed record PushDeleteRequest(Guid InstanceId, Guid DeviceId);

public sealed record WorkloadsSendRequest(Guid InstanceId, string WorkloadId, JsonElement Command);

public sealed record WorkloadsSendAwaitRequest(Guid InstanceId, string WorkloadId, JsonElement Command, long TimeoutMs);

public sealed record WorkloadAwaitResponse(WorkloadCommandAwaitOutcome Outcome, JsonElement? Response);

public sealed record WorkloadsOwnershipRequest(Guid InstanceId, string WorkloadId);

public sealed record WorkloadsEndpointRequest(Guid InstanceId, string WorkloadId);

public sealed record WorkloadOwnershipResponse(WorkloadSessionOwnership Ownership);

public sealed record WorkloadEndpointResponse(string? Host);

public sealed record ObservationFreshnessRequest(Guid InstanceId, Guid TargetInstanceId);

public sealed record ObservationCheckpointRequest(Guid InstanceId, Guid TargetInstanceId);

public sealed record ObservationCatchUpRequest(Guid InstanceId, Guid TargetInstanceId, long TimeoutMs);

public sealed record PeerListResponse(IReadOnlyList<PeerPluginRef> Peers);

public sealed record PeerInvokeRequest(
    Guid InstanceId,
    string PluginTypeId,
    string Payload,
    Guid? TargetInstanceId,
    int Depth);

public sealed record PeerInvokeResponse(string Result);
