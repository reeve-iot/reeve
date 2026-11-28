namespace Reeve.Mobile.Core.Abstractions;

public interface IBiometricAuthenticator
{
    Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default);

    Task<BiometricAuthenticationOutcome> AuthenticateAsync(string reason, CancellationToken cancellationToken = default);
}
