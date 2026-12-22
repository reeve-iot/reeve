using Reeve.Application.Configuration;
using Reeve.Contracts;

namespace Reeve.Application.Authentication;

public sealed record OidcStepUpState(
    Guid ProviderId,
    Guid? StepUpUserId,
    string? StepUpPurpose,
    string? StepUpChallengeToken,
    DateTimeOffset IssuedAtUtc);

public sealed record StepUpProviderAssertion(
    string Issuer,
    string Subject,
    DateTimeOffset? AuthenticatedAtUtc = null);

public interface IAuthService
{
    Task<LoginResponse> LoginAsync(LoginRequest request, System.Net.IPAddress? clientAddress, CancellationToken cancellationToken = default);
    Task<LoginOptionsResponse> GetLoginOptionsAsync(CancellationToken cancellationToken = default);
    Task<AuthSessionResponse> ChangeBootstrapPasswordAsync(string bootstrapToken, string currentPassword, string newPassword, CancellationToken cancellationToken = default);
    Task LogoutAsync(Guid userId, CancellationToken cancellationToken = default);
    Task<IReadOnlyCollection<OidcProviderSummaryResponse>> GetOidcProvidersAsync(CancellationToken cancellationToken = default);
    Task<OidcChallengeResponse> CreateOidcChallengeAsync(OidcChallengeRequest request, CancellationToken cancellationToken = default);

    Task<OidcChallengeResponse> CreateNativeOidcChallengeAsync(OidcChallengeRequest request, string bindingChallenge, CancellationToken cancellationToken = default);
    Task<OidcCallbackResponse> HandleOidcCallbackAsync(OidcCallbackQuery query, string signedPkce, CancellationToken cancellationToken = default);

    Task<bool> CanForceReauthenticationAsync(Guid providerId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Whether a sign-in through this provider stands in for the account's own second factor: the provider is enabled
    /// and its <c>SkipTwoFactor</c> is set, so the operator trusts the provider's own authentication instead.
    /// </summary>
    Task<bool> ProviderStandsInForSecondFactorAsync(Guid providerId, CancellationToken cancellationToken = default);

    Task<OidcChallengeResponse> CreateStepUpOidcChallengeAsync(
        Guid providerId,
        Guid userId,
        StepUpPurpose purpose,
        string stepUpChallengeToken,
        CancellationToken cancellationToken = default);

    OidcStepUpState ValidateStepUpState(string state);

    Task<StepUpProviderAssertion> ExchangeStepUpCodeAsync(
        string signedState,
        string signedPkce,
        string? code,
        CancellationToken cancellationToken = default);
    Task<CurrentUserResponse> GetCurrentUserAsync(Guid userId, CancellationToken cancellationToken = default);
    Task<string> GetCallbackBaseUrlAsync(CancellationToken cancellationToken = default);

    Task ChangePasswordAsync(Guid userId, string currentPassword, string newPassword, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default);

    Task CreatePasswordAsync(Guid userId, string newPassword, Func<CancellationToken, Task<bool>>? commitGate = null, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default);

    Task<string?> IssuePasswordRotationTokenAsync(Guid userId, CancellationToken cancellationToken = default);

    Task<bool> HasLowBackupCodesAsync(Guid userId, CancellationToken cancellationToken = default);
}
