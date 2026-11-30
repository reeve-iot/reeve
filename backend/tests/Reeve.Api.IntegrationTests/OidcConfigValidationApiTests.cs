using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class OidcConfigValidationApiTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly string defaultUserName = TestAuthHandler.UserName;

    public OidcConfigValidationApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        TestAuthHandler.UserId = defaultUserId;
        TestAuthHandler.UserName = defaultUserName;
        factory.Clock.Reset();
    }


    private async Task SetupAdminAsync()
    {
        var adminId = await factory.CreateUserAsync(
            $"oidc-config-oidc-admin-{Guid.NewGuid():N}",
            SeedIds.AdministratorRoleId,
            isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;
    }

    private const string DefaultClientSecret = "super-secret";

    private const string? OverrideClientSecretToNull = null;

    private static OidcProviderConfigurationRequest ValidProvider(
        string? issuer = null,
        string? clientSecret = DefaultClientSecret)
    {
        return new OidcProviderConfigurationRequest(
            Id: Guid.NewGuid(),
            Name: "TestIdP",
            Issuer: issuer ?? "https://idp.example.com/",
            MetadataAddress: "https://idp.example.com/.well-known/openid-configuration",
            AuthorizationEndpoint: "https://idp.example.com/authorize",
            TokenEndpoint: "https://idp.example.com/token",
            ClientId: "my-client",
            ClientSecret: clientSecret,
            Scope: "openid profile email",
            CallbackPath: "/api/auth/oidc/callback",
            AutoProvisionUsers: false,
            UseIdpRoles: false,
            RolesClaimName: null);
    }


    [Theory]
    [InlineData("not-a-url")]
    [InlineData("relative/path")]
    [InlineData("ftp://nothttp.example.com")]
    [InlineData("file:///etc/passwd")]
    public async Task UpdateOidcSettings_rejects_invalid_issuer_with_400(string badIssuer)
    {
        await SetupAdminAsync();

        var request = new UpdateOidcSettingsRequest(
            Enabled: true,
            DisableLocalLogin: false,
            Providers: [ValidProvider(issuer: badIssuer)]);

        var response = await client.PutAsJsonAsync("/api/integrations/oidc", request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            $"issuer '{badIssuer}' is not a valid absolute http(s) URL — must be rejected");
    }


    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task UpdateOidcSettings_rejects_null_or_empty_client_secret_with_400(string? badSecret)
    {
        await SetupAdminAsync();

        var request = new UpdateOidcSettingsRequest(
            Enabled: true,
            DisableLocalLogin: false,
            Providers: [ValidProvider(clientSecret: badSecret)]);

        var response = await client.PutAsJsonAsync("/api/integrations/oidc", request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            $"null/empty ClientSecret must be rejected");
    }


    [Fact]
    public async Task UpdateOidcSettings_valid_config_returns_200()
    {
        await SetupAdminAsync();

        var request = new UpdateOidcSettingsRequest(
            Enabled: true,
            DisableLocalLogin: false,
            Providers: [ValidProvider()]);

        var response = await client.PutAsJsonAsync("/api/integrations/oidc", request);

        response.StatusCode.Should().Be(HttpStatusCode.OK,
            "a well-formed OIDC provider config (absolute https issuer + non-empty secret) must succeed");
        var result = await response.Content.ReadFromJsonAsync<OidcSettingsResponse>();
        result.Should().NotBeNull();
        result!.Enabled.Should().BeTrue();
        result.Providers.Should().HaveCount(1);
    }

    [Fact]
    public async Task UpdateOidcSettings_disabled_oidc_with_no_providers_returns_200()
    {
        await SetupAdminAsync();

        var request = new UpdateOidcSettingsRequest(
            Enabled: false,
            DisableLocalLogin: false,
            Providers: []);

        var response = await client.PutAsJsonAsync("/api/integrations/oidc", request);

        response.StatusCode.Should().Be(HttpStatusCode.OK,
            "disabling OIDC with no providers must succeed (no providers to validate)");
    }
}
