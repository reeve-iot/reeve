using Reeve.Domain.Alerts;
using Reeve.Domain.Permissions;

namespace Reeve.Api.Controllers;

internal static class SystemStatusBoxAccess
{
    private static readonly IReadOnlyDictionary<string, string[]> RequiredPermissions =
        new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["cluster"] = [PermissionCodes.HomeManage],
            ["plugins"] = [PermissionCodes.IntegrationsManage],
            ["workloads"] = [PermissionCodes.IntegrationsManage],
            ["gateway"] = [PermissionCodes.IntegrationsManage],
            ["version"] = [PermissionCodes.IntegrationsManage],
            ["security"] = [PermissionCodes.SecretsBind],
            ["secrets"] = [PermissionCodes.SecretsBind],
            ["certificates"] = [PermissionCodes.IntegrationsManage, PermissionCodes.SecretsBind],
            ["automations"] = [PermissionCodes.AutomationsManage],
            ["devices"] = [PermissionCodes.DevicesManage],
            ["egress"] = [PermissionCodes.EgressView],
            ["delivery"] = [PermissionCodes.HomeManage],
        };

    public static IReadOnlyList<string> Filter(IReadOnlySet<string> permissions) =>
        RequiredPermissions.Keys.Where(box => CanSee(box, permissions)).ToArray();

    public static bool CanSee(string box, IReadOnlySet<string> permissions) =>
        (RequiredPermissions.TryGetValue(box, out var required) && required.Any(permissions.Contains))
        || StatusBoxCatalog.KindsOf(box).Any(kind => permissions.Contains(kind.ViewPermission));
}
