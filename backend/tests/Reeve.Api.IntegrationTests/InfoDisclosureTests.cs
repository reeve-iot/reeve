using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class InfoDisclosureTests
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;

    public InfoDisclosureTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    [Fact(DisplayName = "InfoDisclosure: 403 body must not contain raw permission code")]
    public async Task Forbidden_body_does_not_contain_permission_code()
    {
        var memberId = await factory.CreateUserAsync("disclosure-member-403", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = memberId;

        var response = await client.GetAsync("/api/admin/users");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var body = await response.Content.ReadAsStringAsync();
        body.Should().NotContain(
            "users.manage",
            because: "client-facing 403 body must not expose raw permission codes.");
        body.Should().NotContain(
            "Missing permission",
            because: "the 'Missing permission' phrase from EnsurePermissionAsync must not reach the client response.");
    }

    [Fact(DisplayName = "InfoDisclosure: 403 body uses generic message")]
    public async Task Forbidden_body_contains_generic_message()
    {
        var memberId = await factory.CreateUserAsync("disclosure-member-generic", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = memberId;

        var response = await client.GetAsync("/api/admin/users");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain(
            "You do not have permission to perform this action.",
            because: "403 body must use the stable generic message.");
    }

    [Fact(DisplayName = "InfoDisclosure: login-options response does not contain issuer URL")]
    public async Task LoginOptions_does_not_contain_issuer_url()
    {
        var adminId = await factory.CreateUserAsync("disclosure-admin-oidc", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        const string issuerUrl = "https://keycloak.internal.example.com/realms/reeve";

        await client.PutAsJsonAsync(
            "/api/integrations/oidc",
            new UpdateOidcSettingsRequest(
                Enabled: true,
                DisableLocalLogin: false,
                Providers:
                [
                    new OidcProviderConfigurationRequest(
                        Id: Guid.NewGuid(),
                        Name: "TestKeycloak",
                        Issuer: issuerUrl,
                        MetadataAddress: issuerUrl + "/.well-known/openid-configuration",
                        AuthorizationEndpoint: issuerUrl + "/protocol/openid-connect/auth",
                        TokenEndpoint: issuerUrl + "/protocol/openid-connect/token",
                        ClientId: "reeve-web",
                        ClientSecret: "test-secret",
                        Scope: "openid profile email",
                        CallbackPath: "/api/auth/oidc/callback",
                        AutoProvisionUsers: true,
                        UseIdpRoles: false,
                        RolesClaimName: null)
                ]));

        var response = await client.GetAsync("/api/auth/login-options");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadAsStringAsync();

        body.Should().NotContain(
            issuerUrl,
            because: "login-options must not expose the raw OIDC issuer URL to unauthenticated callers.");

        body.Should().Contain("TestKeycloak");

        var options = await response.Content.ReadFromJsonAsync<LoginOptionsResponse>();
        options.Should().NotBeNull();
        options!.OidcProviders.Should().HaveCount(1);
        options.OidcProviders.First().Name.Should().Be("TestKeycloak");
    }

    [Fact(DisplayName = "InfoDisclosure: oidc/providers endpoint does not contain issuer URL")]
    public async Task OidcProviders_does_not_contain_issuer_url()
    {
        var adminId = await factory.CreateUserAsync("disclosure-admin-oidc2", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        const string issuerUrl = "https://internal-idp.corp.example.net/oidc";

        await client.PutAsJsonAsync(
            "/api/integrations/oidc",
            new UpdateOidcSettingsRequest(
                Enabled: true,
                DisableLocalLogin: false,
                Providers:
                [
                    new OidcProviderConfigurationRequest(
                        Id: Guid.NewGuid(),
                        Name: "CorpIdp",
                        Issuer: issuerUrl,
                        MetadataAddress: issuerUrl + "/.well-known/openid-configuration",
                        AuthorizationEndpoint: issuerUrl + "/authorize",
                        TokenEndpoint: issuerUrl + "/token",
                        ClientId: "corp-client",
                        ClientSecret: "corp-secret",
                        Scope: "openid",
                        CallbackPath: "/api/auth/oidc/callback",
                        AutoProvisionUsers: true,
                        UseIdpRoles: false,
                        RolesClaimName: null)
                ]));

        var response = await client.GetAsync("/api/auth/oidc/providers");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().NotContain(
            issuerUrl,
            because: "oidc/providers endpoint must not expose raw issuer URLs.");

        var providers = await response.Content.ReadFromJsonAsync<IReadOnlyCollection<OidcProviderSummaryResponse>>();
        providers.Should().ContainSingle(p => p.Name == "CorpIdp");
    }

    [Fact(DisplayName = "InfoDisclosure: plugin diagnostics does not contain internal hostname in config")]
    public async Task PluginDiagnostics_does_not_expose_internal_hostname_in_config()
    {
        var adminId = await factory.CreateUserAsync("disclosure-admin-diag", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var instanceId = await factory.CreatePluginInstanceAsync("virtual-devices", "Disclosure Diag Test");
        const string internalUrl = "http://virtual-devices:5179";

        await factory.AddPluginConfigAsync(
            instanceId,
            new Dictionary<string, string>
            {
                ["BaseUrl"] = internalUrl,
            });

        var response = await client.GetAsync($"/api/plugins/instances/{instanceId}/diagnostics");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadAsStringAsync();

        body.Should().NotContain(
            internalUrl,
            because: "plugin diagnostics must not expose internal Docker service URLs to clients.");

        body.Should().NotContain(
            "virtual-devices:5179",
            because: "internal Docker hostname must be redacted.");
    }

    [Fact(DisplayName = "InfoDisclosure: plugin diagnostics does not expose raw filesystem assembly path")]
    public async Task PluginDiagnostics_does_not_expose_raw_assembly_path()
    {
        var adminId = await factory.CreateUserAsync("disclosure-admin-diag2", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var instanceId = await factory.CreatePluginInstanceAsync("unregistered-plugin", "Disclosure Path Test");

        var response = await client.GetAsync($"/api/plugins/instances/{instanceId}/diagnostics");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadAsStringAsync();
        var json = JsonNode.Parse(body);
        json.Should().NotBeNull();

        var assemblyPath = json!["assemblyPath"]?.GetValue<string?>();

        if (assemblyPath is not null)
        {
            assemblyPath.Should().Be(
                "***PATH_REDACTED***",
                because: "assemblyPath must be replaced with the redaction placeholder, not a real FS path.");

            assemblyPath.Should().NotContain(
                "/",
                because: "a real Unix filesystem path must not be returned to clients.");
            assemblyPath.Should().NotContain(
                "\\",
                because: "a real Windows filesystem path must not be returned to clients.");
        }
    }
}
