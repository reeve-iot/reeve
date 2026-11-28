using System.Net.Http.Json;
using System.Text.Json;
using Reeve.Contracts;
using Reeve.Mobile.Core.Abstractions;

namespace Reeve.Mobile.Core.Services;

public sealed class AuthApiClient(HttpClient httpClient) : IAuthApiClient
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    public Task<LoginClientResponse> LoginAsync(string baseUrl, LoginRequest request, CancellationToken cancellationToken = default)
    {
        return SendAsync<LoginClientResponse>(baseUrl, HttpMethod.Post, "/api/auth/login", request, cancellationToken);
    }

    public Task<CurrentUserResponse> ChangeBootstrapPasswordAsync(string baseUrl, ChangeBootstrapPasswordRequest request, CancellationToken cancellationToken = default)
    {
        return SendAsync<CurrentUserResponse>(baseUrl, HttpMethod.Post, "/api/auth/change-bootstrap-password", request, cancellationToken);
    }

    public Task LogoutAsync(string baseUrl, CancellationToken cancellationToken = default)
    {
        return SendAsync(baseUrl, HttpMethod.Post, "/api/auth/logout", null, cancellationToken);
    }

    public Task<CurrentUserResponse> GetCurrentUserAsync(string baseUrl, CancellationToken cancellationToken = default)
    {
        return SendAsync<CurrentUserResponse>(baseUrl, HttpMethod.Get, "/api/auth/me", null, cancellationToken);
    }

    public Task<LoginOptionsResponse> GetLoginOptionsAsync(string baseUrl, CancellationToken cancellationToken = default)
    {
        return SendAsync<LoginOptionsResponse>(baseUrl, HttpMethod.Get, "/api/auth/login-options", null, cancellationToken);
    }

    public Task<IReadOnlyCollection<OidcProviderSummaryResponse>> GetOidcProvidersAsync(string baseUrl, CancellationToken cancellationToken = default)
    {
        return SendAsync<IReadOnlyCollection<OidcProviderSummaryResponse>>(baseUrl, HttpMethod.Get, "/api/auth/oidc/providers", null, cancellationToken);
    }

    public Task<LoginClientResponse> ExchangeNativeOidcAsync(string baseUrl, OidcNativeExchangeRequest request, CancellationToken cancellationToken = default)
    {
        return SendAsync<LoginClientResponse>(baseUrl, HttpMethod.Post, "/api/auth/oidc/native-exchange", request, cancellationToken);
    }

    public Task<LoginClientResponse> VerifyTwoFactorAsync(string baseUrl, TotpLoginVerifyRequest request, CancellationToken cancellationToken = default)
    {
        return SendAsync<LoginClientResponse>(baseUrl, HttpMethod.Post, "/api/auth/2fa/verify", request, cancellationToken);
    }

    public Task<WebAuthnBeginAssertionResponse> BeginWebAuthnAssertionAsync(string baseUrl, WebAuthnBeginAssertionRequest request, CancellationToken cancellationToken = default)
    {
        return SendAsync<WebAuthnBeginAssertionResponse>(baseUrl, HttpMethod.Post, "/api/auth/2fa/webauthn/begin-assertion", request, cancellationToken);
    }

    public Task<LoginClientResponse> VerifyWebAuthnAssertionAsync(string baseUrl, WebAuthnVerifyAssertionRequest request, CancellationToken cancellationToken = default)
    {
        return SendAsync<LoginClientResponse>(baseUrl, HttpMethod.Post, "/api/auth/2fa/webauthn/verify-assertion", request, cancellationToken);
    }

    public Task<WebAuthnBeginEnrollmentResponse> BeginWebAuthnEnrollmentAsync(string baseUrl, WebAuthnBeginEnrollmentRequest request, CancellationToken cancellationToken = default)
    {
        return SendAsync<WebAuthnBeginEnrollmentResponse>(baseUrl, HttpMethod.Post, "/api/users/me/2fa/webauthn/begin-enrollment", request, cancellationToken);
    }

    public Task<WebAuthnFinishEnrollmentResponse> FinishWebAuthnEnrollmentAsync(string baseUrl, WebAuthnFinishEnrollmentRequest request, CancellationToken cancellationToken = default)
    {
        return SendAsync<WebAuthnFinishEnrollmentResponse>(baseUrl, HttpMethod.Post, "/api/users/me/2fa/webauthn/finish-enrollment", request, cancellationToken);
    }

    public Task<IReadOnlyList<WebAuthnCredentialResponse>> GetWebAuthnCredentialsAsync(string baseUrl, CancellationToken cancellationToken = default)
    {
        return SendAsync<IReadOnlyList<WebAuthnCredentialResponse>>(baseUrl, HttpMethod.Get, "/api/users/me/2fa/webauthn/credentials", null, cancellationToken);
    }

    public Task RevokeWebAuthnCredentialAsync(string baseUrl, Guid credentialId, WebAuthnRevokeCredentialRequest request, CancellationToken cancellationToken = default)
    {
        return SendAsync(baseUrl, HttpMethod.Delete, $"/api/users/me/2fa/webauthn/credentials/{credentialId}", request, cancellationToken);
    }

    public Task<StepUpBeginResponse> BeginStepUpAsync(string baseUrl, StepUpBeginRequest request, CancellationToken cancellationToken = default)
    {
        return SendAsync<StepUpBeginResponse>(baseUrl, HttpMethod.Post, "/api/users/me/step-up/begin", request, cancellationToken);
    }

    public Task<StepUpVerifyResponse> VerifyStepUpAsync(string baseUrl, StepUpVerifyRequest request, CancellationToken cancellationToken = default)
    {
        return SendAsync<StepUpVerifyResponse>(baseUrl, HttpMethod.Post, "/api/users/me/step-up/verify", request, cancellationToken);
    }

    public Task<StepUpVerifyResponse> VerifyStepUpPasswordAsync(string baseUrl, StepUpVerifyRequest request, CancellationToken cancellationToken = default)
    {
        return SendAsync<StepUpVerifyResponse>(baseUrl, HttpMethod.Post, "/api/users/me/step-up/verify-password", request, cancellationToken);
    }

    public Task<WebAuthnBeginAssertionResponse> BeginStepUpWebAuthnAssertionAsync(string baseUrl, WebAuthnBeginAssertionRequest request, CancellationToken cancellationToken = default)
    {
        return SendAsync<WebAuthnBeginAssertionResponse>(baseUrl, HttpMethod.Post, "/api/users/me/step-up/webauthn/begin-assertion", request, cancellationToken);
    }

    public Task<StepUpVerifyResponse> VerifyStepUpWebAuthnAssertionAsync(string baseUrl, WebAuthnVerifyAssertionRequest request, CancellationToken cancellationToken = default)
    {
        return SendAsync<StepUpVerifyResponse>(baseUrl, HttpMethod.Post, "/api/users/me/step-up/webauthn/verify-assertion", request, cancellationToken);
    }

    private async Task SendAsync(string baseUrl, HttpMethod method, string path, object? body, CancellationToken cancellationToken)
    {
        using var request = CreateRequest(baseUrl, method, path, body);
        using var response = await httpClient.SendAsync(request, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    private async Task<T> SendAsync<T>(string baseUrl, HttpMethod method, string path, object? body, CancellationToken cancellationToken)
    {
        using var request = CreateRequest(baseUrl, method, path, body);
        using var response = await httpClient.SendAsync(request, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        var result = await response.Content.ReadFromJsonAsync<T>(SerializerOptions, cancellationToken);
        return result ?? throw new ApiException((int)response.StatusCode, "The server returned an empty response.");
    }

    private static HttpRequestMessage CreateRequest(string baseUrl, HttpMethod method, string path, object? body)
    {
        var request = new HttpRequestMessage(method, new Uri(new Uri(baseUrl), path));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: SerializerOptions);
        }

        return request;
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        throw await ApiProblemDetails.CreateExceptionAsync(response, cancellationToken);
    }

}
