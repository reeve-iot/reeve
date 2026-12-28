using Reeve.Domain.Permissions;

namespace Reeve.Application.Authorization;

public enum IntegrationAccess
{
    View,
    Manage,
}

public static class IntegrationAuthorization
{
    public static async Task<IntegrationAccess> EnsureMayViewIntegrationsAsync(
        this IAuthorizationService authorizationService, Guid userId, CancellationToken cancellationToken = default)
    {
        var codes = await authorizationService.GetPermissionCodesAsync(userId, cancellationToken);
        if (codes.Contains(PermissionCodes.IntegrationsManage))
        {
            return IntegrationAccess.Manage;
        }

        if (!codes.Contains(PermissionCodes.IntegrationsView))
        {
            await authorizationService.EnsurePermissionAsync(userId, PermissionCodes.IntegrationsView, cancellationToken);
        }

        return IntegrationAccess.View;
    }
}
