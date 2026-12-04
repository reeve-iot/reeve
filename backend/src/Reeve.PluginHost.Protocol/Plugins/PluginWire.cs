using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Discovery;

namespace Reeve.PluginHost.Protocol.Plugins;

public sealed record DescribeTypeRequest(string AssemblyPath, string PluginTypeId);

public sealed record PluginTypeDescriptor(string PluginTypeId, PluginFactoryDescriptor? Factory, PluginPartsDescriptor Parts);

public sealed record PluginFactoryDescriptor(
    string DisplayName,
    string Description,
    PluginCategory Category,
    IReadOnlyList<PluginConfigField> ConfigurationSchema,
    IReadOnlyList<PluginDiscoveryMatcher> DiscoveryMatchers,
    IReadOnlyList<string> RequestedPermissions,
    IReadOnlyList<string> RequestedDeviceTypes,
    IReadOnlyList<string> RequestedHosts,
    string? DeploymentManifestJson,
    bool IsSystem);

public sealed record ScopeGrant(
    string PluginTypeId,
    string AssemblyPath,
    string AssemblySha256,
    string ReplicaId,
    IReadOnlyList<string> GrantedPermissions,
    bool AllDeviceTypesGranted,
    IReadOnlyList<string> GrantedDeviceTypes,
    int MinimumLogLevel,
    IReadOnlyList<string> Facades,
    PoolEgressSettings? Egress,
    int CacheMaxEntries);

public sealed record CreateInstanceRequest(
    Guid InstanceId,
    Guid BindingId,
    IReadOnlyDictionary<string, string> Config,
    ScopeGrant Grant);

public sealed record InstanceFacts(
    string? DiscoveryProviderType,
    string? OnboardingKind,
    string? OnboardingDisplayName,
    IReadOnlyList<string>? ObservedDataKinds,
    int? ObservedTelemetry,
    string? PluginVersion);

public sealed record InstanceCapabilities(IReadOnlyList<string> Contracts, InstanceFacts Facts);

public sealed record CreateInstanceResponse(InstanceCapabilities Capabilities);

public sealed record StartInstanceResponse(PluginHealthReport Health, InstanceMenu Menu);

public sealed record InstanceRef(Guid InstanceId);

public sealed record ResyncRequest(Guid InstanceId, bool Forwarded);

public sealed record RawCommandRequest(Guid InstanceId, string DeviceSourceId, string CommandName, string PayloadJson, bool Forwarded);

public sealed record TypedCommandRequest(Guid InstanceId, string DeviceSourceId, DeviceCommand Command, bool Forwarded);

public sealed record RedescribeRequest(Guid InstanceId, string SourceId, RedescribeOptions Options);

public sealed record RedescribeAnswer(
    string Kind,
    IReadOnlyList<TypedDiscoveredDevice>? Devices,
    IReadOnlyList<string>? ReplacesSourceIds,
    IReadOnlyList<SourceChannelReplacement>? Replacements,
    string? Reason)
{
    public const string Described = "described";
    public const string NotSupported = "not_supported";
    public const string Unreachable = "unreachable";
    public const string NotOwner = "not_owner";
}

public sealed record NotifyRequest(Guid InstanceId, string Title, string Message, string? Level, Guid? UserId);

public sealed record TestNotifyResponse(IReadOnlyList<NotificationChannelResult> Results);

public sealed record PeerCallRequest(Guid InstanceId, string CallerPluginTypeId, Guid CallerInstanceId, string Payload, int Depth);

public sealed record PeerCallResponse(string Result);
