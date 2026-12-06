namespace Reeve.Contracts;

/// <summary>One permission code with its granted/requested/required state, for the access panel and
/// post-install management toggle list. A required-but-withheld grant BLOCKS: install/update refuses 422, a grant write dropping it refuses 409.</summary>
public sealed record PluginPermissionEntry(
    string Code,
    bool Requested,
    bool Required,
    bool Granted);

/// <summary>GET response for a plugin's effective permissions: <c>InstanceId</c> (route key) plus the
/// stable <c>RepositoryId</c>+<c>PluginTypeId</c> identity. Empty <c>DeviceTypesGranted</c> + true <c>AllDeviceTypesGranted</c> means all types; <c>MissingRequiredCodes</c> = requested ∧ required ∧ ¬granted.</summary>
public sealed record PluginPermissionsResponse(
    Guid RepositoryId,
    string PluginTypeId,
    IReadOnlyList<PluginPermissionEntry> Permissions,
    IReadOnlyList<string> DeviceTypesRequested,
    IReadOnlyList<string> DeviceTypesGranted,
    bool AllDeviceTypesGranted,
    IReadOnlyList<string> MissingRequiredCodes,
    IReadOnlyList<string> HostsRequested,
    IReadOnlyList<string> HostsGranted,
    bool AllHostsGranted);

/// <summary>PUT body for post-install management. <c>GrantedCodes</c>/<c>GrantedDeviceTypes</c> are the
/// exact set wanted — a code/type beyond the manifest's requested set is rejected (400), not silently dropped. An empty device-type set denies all types only when the manifest requested specific ones; see <c>PluginDeviceTypeScope.Clamp</c>.</summary>
public sealed record UpdatePluginPermissionsRequest(
    IReadOnlyList<string> GrantedCodes,
    IReadOnlyList<string> GrantedDeviceTypes,
    IReadOnlyList<string> GrantedHosts);
