using Reeve.Application.Configuration;
using Reeve.Contracts;

namespace Reeve.Application.Administration;

public interface IAdministrationService
{
    Task<IReadOnlyCollection<AdminUserResponse>> GetUsersAsync(Guid actorUserId, CancellationToken cancellationToken = default);

    Task<AdminUserResponse> CreateUserAsync(Guid actorUserId, CreateAdminUserRequest request, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default);

    Task<AdminUserResponse> UpdateUserAsync(Guid actorUserId, Guid userId, UpdateAdminUserRequest request, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default);

    Task<IReadOnlyCollection<AdminRoleResponse>> GetRolesAsync(Guid actorUserId, CancellationToken cancellationToken = default);

    Task<AdminRoleResponse> CreateRoleAsync(Guid actorUserId, CreateAdminRoleRequest request, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default);

    Task<AdminRoleResponse> UpdateRoleAsync(Guid actorUserId, Guid roleId, UpdateAdminRoleRequest request, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default);

    Task<IReadOnlyCollection<PermissionResponse>> GetPermissionsAsync(Guid actorUserId, CancellationToken cancellationToken = default);

    Task DeleteUserAsync(Guid actorUserId, Guid userId, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default);

    Task DeleteRoleAsync(Guid actorUserId, Guid roleId, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default);

    Task<AdminUserResponse> UpdateUserRolesAsync(Guid actorUserId, Guid userId, UpdateUserRolesRequest request, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default);

    Task<IReadOnlyCollection<UserDeviceAccessResponse>> GetUserDeviceAccessAsync(Guid actorUserId, Guid userId, CancellationToken cancellationToken = default);

    Task<UserDeviceAccessResponse> UpdateUserDeviceAccessAsync(Guid actorUserId, Guid userId, Guid deviceId, UpdateUserDeviceAccessRequest request, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default);

    Task<IReadOnlyCollection<DeviceAccessTimeWindowResponse>> GetUserDeviceTimeWindowsAsync(Guid actorUserId, Guid userId, Guid deviceId, CancellationToken cancellationToken = default);

    Task<IReadOnlyCollection<DeviceAccessTimeWindowResponse>> SetUserDeviceTimeWindowsAsync(Guid actorUserId, Guid userId, Guid deviceId, SetDeviceAccessTimeWindowsRequest request, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default);

    Task<IReadOnlyCollection<UserSceneAccessResponse>> GetUserSceneAccessAsync(Guid actorUserId, Guid userId, CancellationToken cancellationToken = default);

    Task<UserSceneAccessResponse> UpdateUserSceneAccessAsync(Guid actorUserId, Guid userId, Guid sceneId, UpdateUserSceneAccessRequest request, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default);

    Task<IReadOnlyCollection<SceneAccessTimeWindowResponse>> GetUserSceneTimeWindowsAsync(Guid actorUserId, Guid userId, Guid sceneId, CancellationToken cancellationToken = default);

    Task<IReadOnlyCollection<SceneAccessTimeWindowResponse>> SetUserSceneTimeWindowsAsync(Guid actorUserId, Guid userId, Guid sceneId, SetSceneAccessTimeWindowsRequest request, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default);

    Task<PaginatedAuditEntriesResponse> GetAuditEntriesAsync(Guid actorUserId, AuditLogFilter filter, PaginationOptions pagination, CancellationToken cancellationToken = default);

    Task<AuditFacetsResponse> GetAuditFacetsAsync(Guid actorUserId, AuditFacetsFilter filter, CancellationToken cancellationToken = default);

    Task ExportAuditEntriesAsCsvAsync(Guid actorUserId, AuditLogFilter filter, Stream outputStream, CancellationToken cancellationToken = default);


    Task<AdminUserResponse> LinkExternalIdentityAsync(Guid actorUserId, Guid userId, LinkExternalIdentityRequest request, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default);

    Task<AdminUserResponse> UnlinkExternalIdentityAsync(Guid actorUserId, Guid userId, Guid linkId, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default);

    Task<AdminSignInMethodsResponse> GetSignInMethodsAsync(Guid actorUserId, Guid userId, CancellationToken cancellationToken = default);
}
