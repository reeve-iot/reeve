using Reeve.Domain.Permissions;

namespace Reeve.Domain.Authorization;

public static class PatCapabilityCeiling
{
    private static readonly IReadOnlySet<string> AutomationSurface = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        PermissionCodes.DevicesView,
        PermissionCodes.DevicesControl,
        PermissionCodes.RoomsView,
        PermissionCodes.DashboardsView,
        PermissionCodes.UtilityView,
        PermissionCodes.NotificationsSend,
        PermissionCodes.GeofencesView,
        PermissionCodes.GeofencesManage,
    };

    private static readonly IReadOnlySet<string> Unrestricted =
        new HashSet<string>(PermissionCodes.All, StringComparer.OrdinalIgnoreCase);

    public static IReadOnlySet<string> Allowed => Unrestricted;

    public static IReadOnlyCollection<string> Clamp(IEnumerable<string> permissions) =>
        permissions
            .Where(Allowed.Contains)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
}
