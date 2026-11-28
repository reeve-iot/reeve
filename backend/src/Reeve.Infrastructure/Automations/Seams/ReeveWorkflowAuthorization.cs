using Reeve.Application.Authorization;
using Reeve.Domain.Permissions;
using ReeveWorkflow.Core.Hosting;

namespace Reeve.Infrastructure.Automations.Seams;

public sealed class ReeveWorkflowAuthorization(IAuthorizationService authorizationService) : IWorkflowAuthorization
{
    private static readonly Dictionary<string, string> PermissionCodeByCapability = new(StringComparer.Ordinal)
    {
        [WorkflowCapabilities.Scripting] = PermissionCodes.WorkflowsScripting,
    };

    public async Task<bool> HasCapabilityAsync(Guid principalId, string capability, CancellationToken cancellationToken = default)
    {
        if (!PermissionCodeByCapability.TryGetValue(capability, out var permissionCode))
            return false;

        var codes = await authorizationService.GetPermissionCodesAsync(principalId, cancellationToken);
        return codes.Contains(permissionCode, StringComparer.OrdinalIgnoreCase);
    }
}
