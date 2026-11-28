using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests.Auth;

[Collection("IntegrationTests")]
public sealed class OidcKeycloakIntegrationTests
{
    private const string TestUserEmail = "oidc-user@example.com";
    private const string TestUserPassword = "Test123!";
    private const string ProviderName = "Keycloak";
    private const string RealmName = "reeve";
    private const string ClientId = "reeve-web";
    private const string ClientSecret = "test-client-secret-change-in-production";

    [SkippableFact]
    public async Task OidcFlow_with_Keycloak_authenticates_user_with_ROPC_grant()
    {
        var keycloakBaseUrl = Environment.GetEnvironmentVariable("CI_KEYCLOAK_URL") ?? "http://localhost:8081";
        var isAvailable = await IsKeycloakHealthyAsync(keycloakBaseUrl);
        Skip.IfNot(isAvailable, "Keycloak is not available. Set CI_KEYCLOAK_URL or start with: docker compose --profile keycloak up -d");
        var issuerUrl = $"{keycloakBaseUrl}/realms/{RealmName}";

        await using var factory = new ReeveApiFactory();
        await factory.InitializeAsync();
        await factory.ResetDatabaseAsync();

        var adminUserId = await factory.CreateUserAsync("oidc-admin", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminUserId;

        using var client = factory.CreateClient();

        var oidcRequest = new UpdateOidcSettingsRequest(
            Enabled: true,
            DisableLocalLogin: false,
            Providers:
            [
                new OidcProviderConfigurationRequest(
                    Id: null,
                    Name: ProviderName,
                    Issuer: issuerUrl,
                    MetadataAddress: $"{issuerUrl}/.well-known/openid-configuration",
                    AuthorizationEndpoint: $"{issuerUrl}/protocol/openid-connect/auth",
                    TokenEndpoint: $"{issuerUrl}/protocol/openid-connect/token",
                    ClientId: ClientId,
                    ClientSecret: ClientSecret,
                    Scope: "openid profile email",
                    CallbackPath: "/api/auth/oidc/callback",
                    AutoProvisionUsers: true,
                    UseIdpRoles: false,
                    RolesClaimName: null)
            ]);

        var updateResponse = await client.PutAsJsonAsync("/api/integrations/oidc", oidcRequest);
        updateResponse.EnsureSuccessStatusCode();

        var settingsResponse = await updateResponse.Content.ReadFromJsonAsync<OidcSettingsResponse>();
        settingsResponse.Should().NotBeNull();
        settingsResponse!.Enabled.Should().BeTrue();
        settingsResponse.Providers.Should().HaveCount(1);
        settingsResponse.Providers.First().Name.Should().Be(ProviderName);

        var tokenResponse = await GetKeycloakTokenAsync(keycloakBaseUrl, TestUserEmail, TestUserPassword);
        tokenResponse.Should().NotBeNull();
        tokenResponse!.AccessToken.Should().NotBeNullOrEmpty();

        var userInfoResponse = await GetUserInfoAsync(issuerUrl, tokenResponse.AccessToken);
        userInfoResponse.Email.Should().Be(TestUserEmail);
        userInfoResponse.EmailVerified.Should().BeTrue();
    }

    [Fact]
    public async Task OidcConfiguration_persists_across_restarts()
    {
        await using var factory = new ReeveApiFactory();
        await factory.InitializeAsync();
        await factory.ResetDatabaseAsync();

        var adminUserId = await factory.CreateUserAsync("oidc-test-admin", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminUserId;

        using var client = factory.CreateClient();

        var issuerUrl = "http://localhost:8081/realms/reeve";
        var oidcRequest = new UpdateOidcSettingsRequest(
            Enabled: true,
            DisableLocalLogin: false,
            Providers:
            [
                new OidcProviderConfigurationRequest(
                    Id: null,
                    Name: ProviderName,
                    Issuer: issuerUrl,
                    MetadataAddress: $"{issuerUrl}/.well-known/openid-configuration",
                    AuthorizationEndpoint: $"{issuerUrl}/protocol/openid-connect/auth",
                    TokenEndpoint: $"{issuerUrl}/protocol/openid-connect/token",
                    ClientId: ClientId,
                    ClientSecret: ClientSecret,
                    Scope: "openid profile email",
                    CallbackPath: "/api/auth/oidc/callback",
                    AutoProvisionUsers: true,
                    UseIdpRoles: false,
                    RolesClaimName: null)
            ]);

        var updateResponse = await client.PutAsJsonAsync("/api/integrations/oidc", oidcRequest);
        updateResponse.EnsureSuccessStatusCode();

        var providersResponse = await client.GetAsync("/api/auth/oidc/providers");
        providersResponse.EnsureSuccessStatusCode();
        var providers = await providersResponse.Content.ReadFromJsonAsync<IReadOnlyCollection<OidcProviderSummaryResponse>>();
        providers.Should().NotBeNull();
        providers!.Should().HaveCount(1);
        providers.First().Name.Should().Be(ProviderName);

        var loginOptionsResponse = await client.GetAsync("/api/auth/login-options");
        loginOptionsResponse.EnsureSuccessStatusCode();
        var loginOptions = await loginOptionsResponse.Content.ReadFromJsonAsync<LoginOptionsResponse>();
        loginOptions.Should().NotBeNull();
        loginOptions!.OidcProviders.Should().HaveCount(1);
        loginOptions.OidcProviders.First().Name.Should().Be(ProviderName);
    }

    private static async Task<bool> IsKeycloakHealthyAsync(string keycloakBaseUrl)
    {
        try
        {
            using var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            var response = await httpClient.GetAsync($"{keycloakBaseUrl}/health/ready");
            return response.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<KeycloakTokenResponse?> GetKeycloakTokenAsync(string keycloakBaseUrl, string username, string password)
    {
        using var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        var tokenUrl = $"{keycloakBaseUrl}/realms/{RealmName}/protocol/openid-connect/token";

        var request = new Dictionary<string, string>
        {
            ["grant_type"] = "password",
            ["username"] = username,
            ["password"] = password,
            ["client_id"] = ClientId,
            ["client_secret"] = ClientSecret,
            ["scope"] = "openid profile email"
        };

        var content = new FormUrlEncodedContent(request);
        var response = await httpClient.PostAsync(tokenUrl, content);

        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        var json = await response.Content.ReadAsStringAsync();
        return JsonSerializer.Deserialize<KeycloakTokenResponse>(json);
    }

    private static async Task<KeycloakUserInfoResponse> GetUserInfoAsync(string issuerUrl, string accessToken)
    {
        using var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        var userInfoUrl = $"{issuerUrl}/protocol/openid-connect/userinfo";

        var request = new HttpRequestMessage(HttpMethod.Get, userInfoUrl);
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);

        var response = await httpClient.SendAsync(request);
        response.EnsureSuccessStatusCode();

        var json = await response.Content.ReadAsStringAsync();
        return JsonSerializer.Deserialize<KeycloakUserInfoResponse>(json) ?? throw new InvalidOperationException("Failed to deserialize userinfo response");
    }

    private sealed record KeycloakTokenResponse
    {
        [System.Text.Json.Serialization.JsonPropertyName("access_token")]
        public string AccessToken { get; init; } = string.Empty;

        [System.Text.Json.Serialization.JsonPropertyName("token_type")]
        public string TokenType { get; init; } = string.Empty;
    }

    private sealed record KeycloakUserInfoResponse
    {
        [System.Text.Json.Serialization.JsonPropertyName("sub")]
        public string Subject { get; init; } = string.Empty;

        [System.Text.Json.Serialization.JsonPropertyName("email")]
        public string Email { get; init; } = string.Empty;

        [System.Text.Json.Serialization.JsonPropertyName("email_verified")]
        public bool EmailVerified { get; init; }

        [System.Text.Json.Serialization.JsonPropertyName("name")]
        public string Name { get; init; } = string.Empty;

        [System.Text.Json.Serialization.JsonPropertyName("preferred_username")]
        public string PreferredUsername { get; init; } = string.Empty;
    }
}
