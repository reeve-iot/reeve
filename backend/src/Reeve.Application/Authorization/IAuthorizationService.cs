using System.Linq.Expressions;
using System.Security.Claims;
using Reeve.Contracts;
using Reeve.Domain.Entities;

namespace Reeve.Application.Authorization;

public interface IPatScopeFilter
{
    Task<bool> AllowsDeviceAsync(ClaimsPrincipal principal, Guid deviceId, CancellationToken cancellationToken = default);

    Task<IReadOnlySet<Guid>> FilterAllowedDevicesAsync(ClaimsPrincipal principal, IReadOnlyCollection<Guid> deviceIds, CancellationToken cancellationToken = default);
}

public readonly record struct DeviceViewer(Guid UserId, Guid DeviceId);

public interface IAuthorizationService
{
    Task<IReadOnlyCollection<string>> GetPermissionCodesAsync(Guid userId, CancellationToken cancellationToken = default);

    Task<IReadOnlySet<string>?> GetGrantablePermissionCodesAsync(Guid actorUserId, CancellationToken cancellationToken = default);

    Task<EffectiveDeviceAccessResponse> GetEffectiveDeviceAccessAsync(Guid userId, Guid deviceId, CancellationToken cancellationToken = default);

    Task<IReadOnlySet<DeviceViewer>> FilterViewersAsync(IReadOnlyCollection<DeviceViewer> viewers, CancellationToken cancellationToken = default);

    Task<IReadOnlyDictionary<Guid, EffectiveDeviceAccessResponse>> GetPermanentDeviceAccessByUserAsync(
        IReadOnlyCollection<Guid> userIds, Guid deviceId, CancellationToken cancellationToken = default);

    Task EnsurePermissionAsync(Guid userId, string permissionCode, CancellationToken cancellationToken = default);

    Task EnsureCanManageTargetUserAsync(Guid actorUserId, Guid targetUserId, CancellationToken cancellationToken = default);

    Task<Expression<Func<LogicalDevice, bool>>> GetAccessibleDevicesFilterAsync(Guid userId, CancellationToken cancellationToken = default);

    Task<Expression<Func<LogicalDevice, bool>>> GetAccessibleDevicesFilterIgnoringTimeWindowsAsync(Guid userId, CancellationToken cancellationToken = default);

    Task<Expression<Func<Scene, bool>>> GetAccessibleScenesFilterAsync(Guid userId, CancellationToken cancellationToken = default);

    Task<bool> CanAccessSceneAsync(Guid userId, Guid sceneId, CancellationToken cancellationToken = default);

    Task<bool> IsDeviceWithinPatScopeAsync(ClaimsPrincipal principal, Guid deviceId, CancellationToken cancellationToken = default);

    Task<IReadOnlySet<Guid>> FilterDevicesWithinPatScopeAsync(ClaimsPrincipal principal, IReadOnlyCollection<Guid> deviceIds, CancellationToken cancellationToken = default);
}
