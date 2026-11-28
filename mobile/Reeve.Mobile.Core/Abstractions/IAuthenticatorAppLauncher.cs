namespace Reeve.Mobile.Core.Abstractions;

public interface IAuthenticatorAppLauncher
{
    Task<bool> TryOpenAsync(string uri);
}
