namespace Reeve.Mobile.Core;

public static class MobilePermissions
{
    public const string UsersManage = "users.manage";

    public const string LocationsView = "locations.view";

    public const string HomeManage = "home.manage";

    public static bool CanSeeHouseholdLocations(IEnumerable<string>? permissions) =>
        permissions is not null && permissions.Any(code => code is LocationsView or HomeManage);

    public const string ScenesControl = "scenes.control";

    public const string ScenesManage = "scenes.manage";

    public static bool MayOfferScenes(Reeve.Contracts.CurrentUserResponse? user) =>
        user is null || user.Permissions.Any(code => code is ScenesControl or ScenesManage);

    public const string DevicesOnboard = "devices.onboard";

    public static bool MayAddDevices(Reeve.Contracts.CurrentUserResponse? user) =>
        user is null || user.Permissions.Contains(DevicesOnboard);

    public const string IntegrationsManage = "integrations.manage";
}
