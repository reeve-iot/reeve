using Reeve.Contracts;

namespace Reeve.Mobile.Core.Abstractions;

public interface IAuthApiClient
{
    Task<LoginClientResponse> LoginAsync(string baseUrl, LoginRequest request, CancellationToken cancellationToken = default);

    Task<CurrentUserResponse> ChangeBootstrapPasswordAsync(string baseUrl, ChangeBootstrapPasswordRequest request, CancellationToken cancellationToken = default);

    Task LogoutAsync(string baseUrl, CancellationToken cancellationToken = default);

    Task<CurrentUserResponse> GetCurrentUserAsync(string baseUrl, CancellationToken cancellationToken = default);

    Task<LoginOptionsResponse> GetLoginOptionsAsync(string baseUrl, CancellationToken cancellationToken = default);

    Task<IReadOnlyCollection<OidcProviderSummaryResponse>> GetOidcProvidersAsync(string baseUrl, CancellationToken cancellationToken = default);

    Task<LoginClientResponse> ExchangeNativeOidcAsync(string baseUrl, OidcNativeExchangeRequest request, CancellationToken cancellationToken = default);

    Task<LoginClientResponse> VerifyTwoFactorAsync(string baseUrl, TotpLoginVerifyRequest request, CancellationToken cancellationToken = default);

    Task<WebAuthnBeginAssertionResponse> BeginWebAuthnAssertionAsync(string baseUrl, WebAuthnBeginAssertionRequest request, CancellationToken cancellationToken = default);

    Task<LoginClientResponse> VerifyWebAuthnAssertionAsync(string baseUrl, WebAuthnVerifyAssertionRequest request, CancellationToken cancellationToken = default);

    Task<WebAuthnBeginEnrollmentResponse> BeginWebAuthnEnrollmentAsync(string baseUrl, WebAuthnBeginEnrollmentRequest request, CancellationToken cancellationToken = default);

    Task<WebAuthnFinishEnrollmentResponse> FinishWebAuthnEnrollmentAsync(string baseUrl, WebAuthnFinishEnrollmentRequest request, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<WebAuthnCredentialResponse>> GetWebAuthnCredentialsAsync(string baseUrl, CancellationToken cancellationToken = default);

    Task RevokeWebAuthnCredentialAsync(string baseUrl, Guid credentialId, WebAuthnRevokeCredentialRequest request, CancellationToken cancellationToken = default);

    Task<StepUpBeginResponse> BeginStepUpAsync(string baseUrl, StepUpBeginRequest request, CancellationToken cancellationToken = default);

    Task<StepUpVerifyResponse> VerifyStepUpAsync(string baseUrl, StepUpVerifyRequest request, CancellationToken cancellationToken = default);

    Task<StepUpVerifyResponse> VerifyStepUpPasswordAsync(string baseUrl, StepUpVerifyRequest request, CancellationToken cancellationToken = default);

    Task<WebAuthnBeginAssertionResponse> BeginStepUpWebAuthnAssertionAsync(string baseUrl, WebAuthnBeginAssertionRequest request, CancellationToken cancellationToken = default);

    Task<StepUpVerifyResponse> VerifyStepUpWebAuthnAssertionAsync(string baseUrl, WebAuthnVerifyAssertionRequest request, CancellationToken cancellationToken = default);
}
