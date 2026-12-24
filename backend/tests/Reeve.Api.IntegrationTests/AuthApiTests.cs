using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Net.Http.Headers;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class AuthApiTests
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;

    public AuthApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    [Fact]
    public async Task GetCurrentUser_returns_current_user_info()
    {
        var adminId = await factory.CreateUserAsync("admin-me", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var response = await client.GetAsync("/api/auth/me");

        response.EnsureSuccessStatusCode();
        var user = await response.Content.ReadFromJsonAsync<CurrentUserResponse>();
        user.Should().NotBeNull();
        user!.Id.Should().Be(adminId);
    }

    [Fact]
    public async Task GetOidcProviders_returns_empty_when_not_configured()
    {
        var response = await client.GetAsync("/api/auth/oidc/providers");

        response.EnsureSuccessStatusCode();
        var providers = await response.Content.ReadFromJsonAsync<IReadOnlyCollection<OidcProviderSummaryResponse>>();
        providers.Should().NotBeNull();
        providers.Should().BeEmpty();
    }

    [Fact]
    public async Task GetLoginOptions_returns_local_login_option()
    {
        var response = await client.GetAsync("/api/auth/login-options");

        response.EnsureSuccessStatusCode();
        var options = await response.Content.ReadFromJsonAsync<LoginOptionsResponse>();
        options.Should().NotBeNull();
        options!.LocalLoginEnabled.Should().BeTrue();
    }

    [Theory]
    [InlineData("https://localhost", true)]
    [InlineData("http://localhost", false)]
    public async Task The_session_cookie_is_secure_only_when_the_sign_in_arrived_over_https(string address, bool secure)
    {
        await factory.CreateUserWithPasswordAsync("cookie-user", SeedIds.HouseholdMemberRoleId, "Correct!Horse9");
        using var browser = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri(address) });

        using var response = await browser.PostAsJsonAsync("/api/auth/login", new LoginRequest("cookie-user", "Correct!Horse9"));

        response.EnsureSuccessStatusCode();
        var cookie = SetCookieHeaderValue.ParseList([.. response.Headers.GetValues("Set-Cookie")])
            .Should().ContainSingle(c => c.Name == SessionCookieDefaults.CookieName).Which;
        cookie.Secure.Should().Be(secure);
    }

    [Fact]
    public async Task PostLogin_returns_requires_password_change_for_bootstrap_admin()
    {
        await factory.SeedBootstrapAdminAsync();

        var request = new LoginRequest("admin", "TestPassword123!");
        var response = await client.PostAsJsonAsync("/api/auth/login", request);

        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<LoginClientResponse>();
        result.Should().NotBeNull();
        result!.RequiresPasswordChange.Should().BeTrue();
    }

    [Fact]
    public async Task ChangeBootstrapPassword_returns_unauthorized_when_no_cookie()
    {
        var request = new ChangeBootstrapPasswordRequest("TestPassword123!", "NewPassword456!");
        var response = await client.PostAsJsonAsync("/api/auth/change-bootstrap-password", request);

        response.StatusCode.Should().Be(System.Net.HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task PostLogin_returns_unauthorized_for_invalid_credentials()
    {
        await factory.SeedBootstrapAdminAsync();

        var request = new LoginRequest("admin", "WrongPassword!");
        var response = await client.PostAsJsonAsync("/api/auth/login", request);

        response.StatusCode.Should().Be(System.Net.HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Logout_returns_no_content()
    {
        await factory.CreateUserAsync("logout-user", SeedIds.HouseholdMemberRoleId);

        var response = await client.PostAsync("/api/auth/logout", null);

        response.StatusCode.Should().Be(System.Net.HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task LogoutAll_returns_no_content()
    {
        await factory.CreateUserAsync("logout-all-user", SeedIds.HouseholdMemberRoleId);

        var response = await client.PostAsync("/api/auth/logout/all", null);

        response.StatusCode.Should().Be(System.Net.HttpStatusCode.NoContent);
    }
}
