using Reeve.Application.Configuration;
using Reeve.Contracts;

namespace Reeve.Application.Administration;

public interface IAdministrationService
{
    Task<IReadOnlyCollection<AdminUserResponse>> GetUsersAsync(Guid actorUserId, CancellationToken cancellationToken = default);

    Task<AdminUserResponse> CreateUserAsync(Guid actorUserId, CreateAdminUserRequest request, CancellationToken cancellationToken = default, CapabilityCaller caller = CapabilityCaller.Actor);

    Task<AdminUserResponse> UpdateUserAsync(Guid actorUserId, Guid userId, UpdateAdminUserRequest request, CancellationToken cancellationToken = default, CapabilityCaller caller = CapabilityCaller.Actor);

    Task<IReadOnlyCollection<AdminRoleResponse>> GetRolesAsync(Guid actorUserId, CancellationToken cancellationToken = default);

    Task<AdminRoleResponse> CreateRoleAsync(Guid actorUserId, CreateAdminRoleRequest request, CancellationToken cancellationToken = default, CapabilityCaller caller = CapabilityCaller.Actor);

    Task<AdminRoleResponse> UpdateRoleAsync(Guid actorUserId, Guid roleId, UpdateAdminRoleRequest request, CancellationToken cancellationToken = default, CapabilityCaller caller = CapabilityCaller.Actor);

    Task<IReadOnlyCollection<PermissionResponse>> GetPermissionsAsync(Guid actorUserId, CancellationToken cancellationToken = default);

    Task DeleteUserAsync(Guid actorUserId, Guid userId, CancellationToken cancellationToken = default, CapabilityCaller caller = CapabilityCaller.Actor);

    Task DeleteRoleAsync(Guid actorUserId, Guid roleId, CancellationToken cancellationToken = default, CapabilityCaller caller = CapabilityCaller.Actor);

    Task<AdminUserResponse> UpdateUserRolesAsync(Guid actorUserId, Guid userId, UpdateUserRolesRequest request, CancellationToken cancellationToken = default, CapabilityCaller caller = CapabilityCaller.Actor);

    Task<IReadOnlyCollection<UserDeviceAccessResponse>> GetUserDeviceAccessAsync(Guid actorUserId, Guid userId, CancellationToken cancellationToken = default);

    Task<UserDeviceAccessResponse> UpdateUserDeviceAccessAsync(Guid actorUserId, Guid userId, Guid deviceId, UpdateUserDeviceAccessRequest request, CancellationToken cancellationToken = default, CapabilityCaller caller = CapabilityCaller.Actor);

    Task<IReadOnlyCollection<DeviceAccessTimeWindowResponse>> GetUserDeviceTimeWindowsAsync(Guid actorUserId, Guid userId, Guid deviceId, CancellationToken cancellationToken = default);

    Task<IReadOnlyCollection<DeviceAccessTimeWindowResponse>> SetUserDeviceTimeWindowsAsync(Guid actorUserId, Guid userId, Guid deviceId, SetDeviceAccessTimeWindowsRequest request, CancellationToken cancellationToken = default, CapabilityCaller caller = CapabilityCaller.Actor);

    Task<IReadOnlyCollection<UserSceneAccessResponse>> GetUserSceneAccessAsync(Guid actorUserId, Guid userId, CancellationToken cancellationToken = default);

    Task<UserSceneAccessResponse> UpdateUserSceneAccessAsync(Guid actorUserId, Guid userId, Guid sceneId, UpdateUserSceneAccessRequest request, CancellationToken cancellationToken = default, CapabilityCaller caller = CapabilityCaller.Actor);

    Task<IReadOnlyCollection<SceneAccessTimeWindowResponse>> GetUserSceneTimeWindowsAsync(Guid actorUserId, Guid userId, Guid sceneId, CancellationToken cancellationToken = default);

    Task<IReadOnlyCollection<SceneAccessTimeWindowResponse>> SetUserSceneTimeWindowsAsync(Guid actorUserId, Guid userId, Guid sceneId, SetSceneAccessTimeWindowsRequest request, CancellationToken cancellationToken = default, CapabilityCaller caller = CapabilityCaller.Actor);

    Task<PaginatedAuditEntriesResponse> GetAuditEntriesAsync(Guid actorUserId, AuditLogFilter filter, PaginationOptions pagination, CancellationToken cancellationToken = default);

    Task<AuditFacetsResponse> GetAuditFacetsAsync(Guid actorUserId, AuditFacetsFilter filter, CancellationToken cancellationToken = default);

    Task ExportAuditEntriesAsCsvAsync(Guid actorUserId, AuditLogFilter filter, Stream outputStream, CancellationToken cancellationToken = default);


    Task<AdminUserResponse> LinkExternalIdentityAsync(Guid actorUserId, Guid userId, LinkExternalIdentityRequest request, CancellationToken cancellationToken = default, CapabilityCaller caller = CapabilityCaller.Actor);

    Task<AdminUserResponse> UnlinkExternalIdentityAsync(Guid actorUserId, Guid userId, Guid linkId, CancellationToken cancellationToken = default, CapabilityCaller caller = CapabilityCaller.Actor);

    Task<AdminSignInMethodsResponse> GetSignInMethodsAsync(Guid actorUserId, Guid userId, CancellationToken cancellationToken = default);
}
