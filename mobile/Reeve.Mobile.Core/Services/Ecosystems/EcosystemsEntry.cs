using Reeve.Contracts;

namespace Reeve.Mobile.Core.Services.Ecosystems;

public enum EcosystemsEntryState
{
    Available,

    NoPermission,

    NotDeployed,

    Unknown,
}

public static class EcosystemsEntry
{
    public static EcosystemsEntryState Derive(CurrentUserResponse? user)
    {
        if (user?.Permissions is not { } permissions
            || !permissions.Contains(MobilePermissions.IntegrationsManage, StringComparer.Ordinal))
        {
            return EcosystemsEntryState.NoPermission;
        }

        var features = user.Features;
        if (features is null)
        {
            return EcosystemsEntryState.Unknown;
        }

        return features.MatterBridge
            ? EcosystemsEntryState.Available
            : EcosystemsEntryState.NotDeployed;
    }

    public static bool ShowsRow(EcosystemsEntryState state) =>
        state is EcosystemsEntryState.Available or EcosystemsEntryState.Unknown;

    public static bool ShowsRow(CurrentUserResponse? user) => ShowsRow(Derive(user));
}
