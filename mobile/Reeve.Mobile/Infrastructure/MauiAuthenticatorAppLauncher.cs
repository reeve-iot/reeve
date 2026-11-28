using Reeve.Mobile.Core.Abstractions;

namespace Reeve.Mobile.Infrastructure;

public sealed class MauiAuthenticatorAppLauncher : IAuthenticatorAppLauncher
{
    public Task<bool> TryOpenAsync(string uri) => Launcher.Default.TryOpenAsync(uri);
}
