using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Persistence.SeedData;
using Xunit;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class OidcManagedApiTests : IDisposable
{
    private const string DeclaredId = "33333333-3333-3333-3333-333333333333";
    private const string DeclaredSecret = "declared-client-secret-0123456789";

    private readonly ReeveApiFactory factory;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public OidcManagedApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        TestAuthHandler.UserId = defaultUserId;
        TestAuthHandler.ExcludedPermissions.Remove(PermissionCodes.IntegrationsManage);
    }

    private static void ManagedHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
    {
        builder.UseSetting("Managed:Oidc:Enabled", "true");
        builder.UseSetting("Managed:Oidc:Providers:0:Id", DeclaredId);
        builder.UseSetting("Managed:Oidc:Providers:0:Name", "Declared");
        builder.UseSetting("Managed:Oidc:Providers:0:Issuer", "https://idp.example/realm");
        builder.UseSetting("Managed:Oidc:Providers:0:AuthorizationEndpoint", "https://idp.example/realm/authorize");
        builder.UseSetting("Managed:Oidc:Providers:0:TokenEndpoint", "https://idp.example/realm/token");
        builder.UseSetting("Managed:Oidc:Providers:0:ClientId", "reeve");
        builder.UseSetting("Managed:Oidc:Providers:0:ClientSecret", DeclaredSecret);
    }

    private static UpdateOidcSettingsRequest Request() => new(true, false,
    [
        new OidcProviderConfigurationRequest(null, "Other", "https://other.example/", null, "https://other.example/authorize",
            "https://other.example/token", "client", "secret", "openid", "/oidc/callback", false, false, null),
    ]);

    [Fact]
    public async Task A_write_to_managed_oidc_answers_409_while_a_caller_without_the_permission_gets_403()
    {
        using var managed = factory.WithWebHostBuilder(ManagedHost);
        TestAuthHandler.UserId = await factory.CreateUserAsync("oidc-admin", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        var client = managed.CreateClient();

        var refused = await client.PutAsJsonAsync("/api/integrations/oidc", Request());

        refused.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var body = await refused.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        body.GetProperty("errorCode").GetString().Should().Be("feature_managed");
        body.GetProperty("feature").GetString().Should().Be("oidc");

        TestAuthHandler.UserId = await factory.CreateUserAsync("oidc-guest", SeedIds.GuestRoleId);
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.IntegrationsManage);
        (await client.PutAsJsonAsync("/api/integrations/oidc", Request())).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task The_declared_provider_is_listed_without_its_secret()
    {
        using var managed = factory.WithWebHostBuilder(ManagedHost);
        TestAuthHandler.UserId = await factory.CreateUserAsync("oidc-reader", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        var client = managed.CreateClient();

        var raw = await (await client.GetAsync("/api/integrations")).Content.ReadAsStringAsync();
        var integrations = System.Text.Json.JsonSerializer.Deserialize<IntegrationsResponse>(raw,
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));

        raw.Should().NotContain(DeclaredSecret);
        integrations!.Oidc.Enabled.Should().BeTrue();
        var provider = integrations.Oidc.Providers.Should().ContainSingle().Which;
        provider.Id.Should().Be(Guid.Parse(DeclaredId));
        provider.HasClientSecret.Should().BeTrue();
        provider.ClientSecretManagedByDeployment.Should().BeTrue();
    }

    [Fact]
    public async Task While_no_administrator_has_a_linked_identity_a_managed_section_that_disables_local_login_keeps_password_sign_in_and_lists_its_provider()
    {
        using var managed = factory.WithWebHostBuilder(builder =>
        {
            ManagedHost(builder);
            builder.UseSetting("Managed:Oidc:DisableLocalLogin", "true");
        });
        TestAuthHandler.UserId = await factory.CreateUserAsync("oidc-lockout", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<Reeve.Infrastructure.Persistence.ReeveDbContext>();
            var row = await db.IntegrationStatuses.SingleAsync(item => item.Kind == Reeve.Domain.Entities.IntegrationKind.Oidc);
            row.Update(Reeve.Domain.Entities.IntegrationHealthStatus.Healthy, DateTimeOffset.UtcNow, null);
            await db.SaveChangesAsync();
        }

        var anonymous = managed.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var options = await anonymous.GetFromJsonAsync<LoginOptionsResponse>("/api/auth/login-options");

        options!.LocalLoginEnabled.Should().BeTrue();
        var listed = options.OidcProviders.Should().ContainSingle().Which;
        listed.Id.Should().Be(Guid.Parse(DeclaredId));
        listed.Name.Should().Be("Declared");

        var start = await anonymous.GetAsync($"/api/auth/oidc/start?providerId={DeclaredId}&client=native&bindingChallenge=qSLRL5Zg0WSzIajIOcXkYc1X2XBu2r5ZeyX8GgyMB3o");
        start.StatusCode.Should().Be(HttpStatusCode.Found);
        start.Headers.Location!.GetLeftPart(UriPartial.Path).Should().Be("https://idp.example/realm/authorize");

        var integrations = await managed.CreateClient().GetFromJsonAsync<IntegrationsResponse>("/api/integrations",
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        integrations!.Oidc.DisableLocalLogin.Should().BeTrue("the panel shows what is declared");
        integrations.Oidc.AdministratorHasLinkedIdentity.Should().BeFalse();
        integrations.Statuses.Single(item => item.Kind == "Oidc").LastSuccessfulCheckAtUtc.Should().BeNull("a managed section has no stored check time");
        integrations.Statuses.Single(item => item.Kind == "Oidc").HealthStatus.Should().Be("ConfiguredNotChecked", "nothing has contacted the provider");
    }
}
