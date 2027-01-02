using Reeve.Api.Contracts.Changes;
using Reeve.Domain.Alerts;
using Reeve.Domain.Permissions;

namespace Reeve.Api.Hubs;

public abstract record ChangeAudience
{
    private static readonly IReadOnlyList<string> Devices = [PermissionCodes.DevicesView, PermissionCodes.DevicesControl];
    private static readonly IReadOnlyList<string> Integrations = PermissionCodes.IntegrationViewers;

    private ChangeAudience()
    {
    }

    public sealed record Everyone : ChangeAudience;

    public sealed record EveryoneWithoutIds : ChangeAudience;

    public sealed record Holders(IReadOnlyList<string> Permissions) : ChangeAudience;

    public sealed record SomeOfHolders(IReadOnlyList<string> Permissions) : ChangeAudience;

    public sealed record DeviceViewers(IReadOnlyList<string> Permissions) : ChangeAudience;

    public sealed record Owner(IReadOnlyList<string> OthersPermissions) : ChangeAudience;

    public sealed record SignedInOrHolders(IReadOnlyList<string> Permissions) : ChangeAudience;

    public sealed record Nobody : ChangeAudience;

#pragma warning disable CS8524
    public static ChangeAudience Of(ChangeKind kind) => kind switch
    {
        ChangeKind.Home => new Everyone(),
        ChangeKind.Widget => new EveryoneWithoutIds(),
        ChangeKind.Room => new Holders([PermissionCodes.RoomsView]),
        ChangeKind.Geofence => new Holders([PermissionCodes.GeofencesView]),
        ChangeKind.Meter or ChangeKind.Tariff => new Holders([PermissionCodes.UtilityView]),
        ChangeKind.PluginType or ChangeKind.PluginInstance or ChangeKind.PluginPool or ChangeKind.PluginRepository
            or ChangeKind.TrustedKey or ChangeKind.ResourceIndex or ChangeKind.Workload => new Holders(Integrations),
        ChangeKind.RepositoryCredential => new Holders([PermissionCodes.IntegrationsManage]),
        ChangeKind.Blueprint => new Holders([PermissionCodes.BlueprintsInstall, PermissionCodes.BlueprintsRepositoriesManage]),
        ChangeKind.Egress => new Holders([PermissionCodes.EgressView]),
        ChangeKind.Setting => new SomeOfHolders([.. Integrations, PermissionCodes.HomeManage, PermissionCodes.CamerasMediaView]),
        ChangeKind.ObjectStorage => new Holders([PermissionCodes.HomeManage]),
        ChangeKind.Device => new DeviceViewers(Devices),
        ChangeKind.DeviceSource or ChangeKind.MergeSuggestion => new SomeOfHolders(Devices),
        ChangeKind.DeviceFinding => new SomeOfHolders([PermissionCodes.DevicesView]),
        ChangeKind.MatterExposure => new SomeOfHolders(Integrations),
        ChangeKind.Scene => new SomeOfHolders([PermissionCodes.ScenesManage, PermissionCodes.ScenesControl, .. Integrations]),
        ChangeKind.Helper => new SomeOfHolders(PermissionCodes.HelperReaders),
        ChangeKind.Dashboard => new SomeOfHolders([PermissionCodes.DashboardsView]),
        ChangeKind.Automation or ChangeKind.AutomationFolder or ChangeKind.Workflow =>
            new SomeOfHolders([PermissionCodes.AutomationsManage]),
        ChangeKind.Alert => new SomeOfHolders(AlertViewPermissions),
        ChangeKind.Onboarding => new SomeOfHolders([PermissionCodes.DevicesOnboard]),
        ChangeKind.DiscoveredCandidate => new SomeOfHolders([PermissionCodes.IntegrationsManage]),
        ChangeKind.User or ChangeKind.Token => new Owner([PermissionCodes.UsersManage]),
        ChangeKind.Access => new Owner([PermissionCodes.UsersManage, PermissionCodes.RolesManage]),
        ChangeKind.Preferences or ChangeKind.Notification => new Owner([]),
        ChangeKind.BabyMonitor => new SignedInOrHolders([PermissionCodes.BabyMonitorManage]),
        ChangeKind.LiveDevice or ChangeKind.LiveHelper or ChangeKind.BusinessEvent or ChangeKind.DeviceHealth => new Nobody(),
    };
#pragma warning restore CS8524

    private static IReadOnlyList<string> AlertViewPermissions { get; } =
        AlertKindCatalog.All.Values.Select(kind => kind.ViewPermission).Distinct(StringComparer.Ordinal).ToArray();
}

public static class ChangeGroups
{
    public static string Kind(ChangeKind kind) => $"changes:{kind}";

    public static string Own(ChangeKind kind) => $"changes:{kind}:own";

    public static string OwnedBy(ChangeKind kind, Guid userId) => $"changes:{kind}:{userId}";

    public static IEnumerable<string> For(Guid userId, IReadOnlyCollection<string> codes, DeviceConnectionScope scope) =>
        Enum.GetValues<ChangeKind>().SelectMany(kind => For(kind, userId, codes, scope));

    private static IEnumerable<string> For(ChangeKind kind, Guid userId, IReadOnlyCollection<string> codes, DeviceConnectionScope scope) =>
        ChangeAudience.Of(kind) switch
        {
            ChangeAudience.Everyone or ChangeAudience.EveryoneWithoutIds => [Kind(kind)],
            ChangeAudience.Holders holders => Held(kind, holders.Permissions, codes),
            ChangeAudience.SomeOfHolders holders => Held(kind, holders.Permissions, codes),
            ChangeAudience.DeviceViewers viewers when !scope.StandsInForOwner && viewers.Permissions.Any(codes.Contains) =>
                [Kind(kind), Own(kind)],
            ChangeAudience.DeviceViewers viewers => Held(kind, viewers.Permissions, codes),
            ChangeAudience.Owner owner when owner.OthersPermissions.Any(codes.Contains) => [Kind(kind)],
            ChangeAudience.Owner when scope.StandsInForOwner => [Own(kind), OwnedBy(kind, userId)],
            ChangeAudience.SignedInOrHolders signedIn when !scope.IsToken || signedIn.Permissions.Any(codes.Contains) => [Kind(kind)],
            _ => [],
        };

    private static IEnumerable<string> Held(ChangeKind kind, IReadOnlyList<string> permissions, IReadOnlyCollection<string> codes) =>
        permissions.Any(codes.Contains) ? [Kind(kind)] : [];
}
