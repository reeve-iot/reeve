using Reeve.Mobile.Core.Abstractions;

namespace Reeve.Mobile.Infrastructure;

public sealed class MauiLocalNetworkPermission : ILocalNetworkPermission
{
    private const int EnforcedFromApiLevel = 37;

    public async Task<bool> IsGrantedAsync() =>
        !OperatingSystem.IsAndroidVersionAtLeast(EnforcedFromApiLevel)
        || await Permissions.CheckStatusAsync<LocalNetworkPermission>() == PermissionStatus.Granted;

    public async Task<bool> RequestAsync() =>
        !OperatingSystem.IsAndroidVersionAtLeast(EnforcedFromApiLevel)
        || await MainThread.InvokeOnMainThreadAsync(Permissions.RequestAsync<LocalNetworkPermission>) == PermissionStatus.Granted;

    private sealed class LocalNetworkPermission : Permissions.BasePlatformPermission
    {
        public override (string androidPermission, bool isRuntime)[] RequiredPermissions =>
            [("android.permission.ACCESS_LOCAL_NETWORK", true)];
    }
}
