using Reeve.Contracts;

namespace Reeve.Mobile.Core.Abstractions;

public sealed class SessionChangedEventArgs : EventArgs
{
    private SessionChangedEventArgs(bool isAuthoritativeTeardown) =>
        IsAuthoritativeTeardown = isAuthoritativeTeardown;

    public static readonly SessionChangedEventArgs AuthoritativeTeardown = new(isAuthoritativeTeardown: true);

    public static readonly SessionChangedEventArgs NotATeardown = new(isAuthoritativeTeardown: false);

    public bool IsAuthoritativeTeardown { get; }
}

public enum SessionStanding
{
    SignedOut,

    Unconfirmed,

    SignedIn,
}

public interface ISessionService
{
    event EventHandler? SessionChanged;

    string BaseUrl { get; }

    CurrentUserResponse? CurrentUser { get; }

    bool IsAuthenticated { get; }

    SessionStanding Standing { get; }

    Task InitializeAsync(CancellationToken cancellationToken = default);

    Task SetBaseUrlAsync(string baseUrl, CancellationToken cancellationToken = default);

    Task<LoginClientResponse> LoginAsync(string userName, string password, CancellationToken cancellationToken = default);

    Task<LoginClientResponse> VerifyTwoFactorAsync(string challengeToken, string? totp, string? backupCode, CancellationToken cancellationToken = default);

    Task<CurrentUserResponse> ChangeBootstrapPasswordAsync(string currentPassword, string newPassword, CancellationToken cancellationToken = default);

    Task<LoginOptionsResponse> GetLoginOptionsAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyCollection<OidcProviderSummaryResponse>> GetOidcProvidersAsync(CancellationToken cancellationToken = default);

    Task<LoginClientResponse> SignInWithOidcAsync(Guid providerId, CancellationToken cancellationToken = default);

    Task<WebAuthnBeginAssertionResponse> BeginPasskeyAsync(string challengeToken, CancellationToken cancellationToken = default);

    Task<LoginClientResponse> CompletePasskeyAsync(string challengeToken, string assertionResponseJson, CancellationToken cancellationToken = default);

    Task LogoutAsync(CancellationToken cancellationToken = default);
}
