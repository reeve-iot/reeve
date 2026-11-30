using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Reeve.Application.Authentication;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class OidcNativeSpaCallbackApiTests
{
    private const string Issuer = "https://auth.example.com/application/o/reeve/";

    private const string BindingVerifier = "reeve-native-oidc-golden-verifier";
    private const string BindingChallenge = "qSLRL5Zg0WSzIajIOcXkYc1X2XBu2r5ZeyX8GgyMB3o";

    private const string NativeCallbackUri = "dev.reeve-iot.mobile://auth-callback";

    private const string XhrAccept = "application/json, text/plain, */*";

    private readonly ReeveApiFactory factory;

    public OidcNativeSpaCallbackApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
    }

    [Fact]
    public async Task A_provider_saved_without_a_callback_path_sends_the_IdP_at_the_SPA_route()
    {
        using var fixture = await ArrangeAsync(nameof(A_provider_saved_without_a_callback_path_sends_the_IdP_at_the_SPA_route));
        using var browser = fixture.Host.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
        });

        var startResponse = await browser.GetAsync(
            $"/api/auth/oidc/start?providerId={fixture.ProviderId:D}&client=native&bindingChallenge={Uri.EscapeDataString(BindingChallenge)}");

        startResponse.StatusCode.Should().Be(HttpStatusCode.Found);
        var redirectUri = ExtractQueryParameter(startResponse.Headers.Location!.ToString(), "redirect_uri");

        redirectUri.Should().Be("http://localhost:5173/oidc/callback",
            "the stored CallbackPath defaults to the SPA route, so a default install's IdP lands on " +
            "the React page — NOT on /api/auth/oidc/callback, which is the only address the other " +
            "OIDC suites ever configure");

        fixture.StoredCallbackPath.Should().Be("/oidc/callback");
    }

    [Fact]
    public async Task The_spa_xhr_that_completes_a_native_callback_gets_a_navigable_target()
    {
        using var fixture = await ArrangeAsync(nameof(The_spa_xhr_that_completes_a_native_callback_gets_a_navigable_target));
        using var browser = fixture.Host.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
        });

        var state = await StartAsync(browser, fixture);

        var callbackRequest = new HttpRequestMessage(
            HttpMethod.Get,
            $"/api/auth/oidc/callback?code=test-authcode&state={Uri.EscapeDataString(state)}");
        callbackRequest.Headers.Add("Accept", XhrAccept);
        var callbackResponse = await browser.SendAsync(callbackRequest);

        callbackResponse.StatusCode.Should().Be(HttpStatusCode.OK,
            "a 302 to a custom URI scheme is a network error to fetch/XHR — the SPA hop that a " +
            "default install goes through can only act on a body");

        var body = JsonSerializer.Deserialize<JsonElement>(await callbackResponse.Content.ReadAsStringAsync());
        var target = body.GetProperty("nativeRedirectUri").GetString();
        target.Should().StartWith($"{NativeCallbackUri}?",
            "the target is the app's constant scheme — nothing in it may come from " +
            "Authentication:Oidc:CallbackBaseUrl, or one APK stops working against every deployment");

        body.EnumerateObject().Select(property => property.Name)
            .Should().BeEquivalentTo(["nativeRedirectUri"],
                "the browser learns the hand-off target and nothing else — not the user, not whether " +
                "a second factor is owed, not the challenge token");

        var setCookies = callbackResponse.Headers.TryGetValues("Set-Cookie", out var values)
            ? values.ToArray()
            : Array.Empty<string>();
        setCookies.Should().NotContain(
            c => c.StartsWith($"{SessionCookieDefaults.CookieName}=", StringComparison.Ordinal),
            "the browser completed the IdP round trip but must NOT be signed in — only the app is");

        var handoff = ExtractQueryParameter(target!, "handoff");
        using var appClient = fixture.Host.CreateClient();
        var exchangeResponse = await appClient.PostAsJsonAsync(
            "/api/auth/oidc/native-exchange",
            new OidcNativeExchangeRequest(handoff!, BindingVerifier));

        exchangeResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await exchangeResponse.Content.ReadFromJsonAsync<LoginClientResponse>();
        payload!.User!.Id.Should().Be(fixture.UserId);
    }

    [Fact]
    public async Task A_system_browser_landing_on_the_callback_still_gets_the_custom_scheme_redirect()
    {
        using var fixture = await ArrangeAsync(
            nameof(A_system_browser_landing_on_the_callback_still_gets_the_custom_scheme_redirect),
            callbackPath: "/api/auth/oidc/callback");
        using var browser = fixture.Host.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
        });

        var state = await StartAsync(browser, fixture);

        var callbackRequest = new HttpRequestMessage(
            HttpMethod.Get,
            $"/api/auth/oidc/callback?code=test-authcode&state={Uri.EscapeDataString(state)}");
        callbackRequest.Headers.Add("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
        var callbackResponse = await browser.SendAsync(callbackRequest);

        callbackResponse.StatusCode.Should().Be(HttpStatusCode.Found,
            "a top-level browser navigation CAN follow a custom scheme — that is what hands Android the intent");
        callbackResponse.Headers.Location!.ToString()
            .Should().StartWith(new Uri($"{NativeCallbackUri}?handoff=x").GetLeftPart(UriPartial.Path));
    }


    private static async Task<string> StartAsync(HttpClient browser, NativeFlowFixture fixture)
    {
        var startResponse = await browser.GetAsync(
            $"/api/auth/oidc/start?providerId={fixture.ProviderId:D}&client=native&bindingChallenge={Uri.EscapeDataString(BindingChallenge)}");

        startResponse.StatusCode.Should().Be(HttpStatusCode.Found);
        return ExtractQueryParameter(startResponse.Headers.Location!.ToString(), "state")!;
    }

    private sealed record NativeFlowFixture(
        Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> Host,
        Guid ProviderId,
        Guid UserId,
        string StoredCallbackPath)
        : IDisposable
    {
        public void Dispose() => Host.Dispose();
    }

    private async Task<NativeFlowFixture> ArrangeAsync(string tag, string? callbackPath = null)
    {
        var oidcSubject = $"oidc-spa-{tag}-{Guid.NewGuid():N}";
        var stub = new StubBackchannel(new OidcAuthenticatedUser(
            Subject: oidcSubject,
            Email: $"{oidcSubject}@example.com",
            EmailVerified: true,
            DisplayName: "OIDC Native User",
            UserName: null,
            ProviderName: "Authentik",
            IdpRoles: Array.Empty<string>()));

        var host = factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll(typeof(IOidcBackchannelClient));
                services.AddSingleton<IOidcBackchannelClient>(stub);
            });
        });

        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();

        using var adminClient = host.CreateClient();
        var adminId = await factory.CreateUserAsync(
            $"spa-admin-{Guid.NewGuid():N}", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var putResponse = await adminClient.PutAsJsonAsync(
            "/api/integrations/oidc",
            new UpdateOidcSettingsRequest(
                Enabled: true,
                DisableLocalLogin: false,
                Providers: new[]
                {
                    new OidcProviderConfigurationRequest(
                        Id: Guid.NewGuid(),
                        Name: "Authentik",
                        Issuer: Issuer,
                        MetadataAddress: $"{Issuer}.well-known/openid-configuration",
                        AuthorizationEndpoint: "https://auth.example.com/application/o/authorize/",
                        TokenEndpoint: "https://auth.example.com/application/o/token/",
                        ClientId: "reeve-client",
                        ClientSecret: "super-secret",
                        Scope: "openid profile email",
                        CallbackPath: callbackPath,
                        AutoProvisionUsers: false,
                        UseIdpRoles: false,
                        RolesClaimName: null)
                }));
        putResponse.EnsureSuccessStatusCode();

        var storedCallbackPath = (await putResponse.Content.ReadFromJsonAsync<OidcSettingsResponse>())!
            .Providers.Single().CallbackPath;

        var providers = await adminClient.GetFromJsonAsync<IReadOnlyCollection<OidcProviderSummaryResponse>>(
            "/api/auth/oidc/providers");
        var providerId = providers!.Single(p => p.Name == "Authentik").Id;

        var userId = await factory.CreateUserAsync($"spa-user-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId);

        using (var scope = factory.Services.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var clock = scope.ServiceProvider.GetRequiredService<Reeve.Application.Abstractions.ISystemClock>();
            dbContext.ExternalIdentityLinks.Add(new ExternalIdentityLink(
                Guid.NewGuid(), userId, Issuer, oidcSubject, "Authentik", clock.UtcNow));
            await dbContext.SaveChangesAsync();
        }

        TestAuthHandler.UserId = userId;
        return new NativeFlowFixture(host, providerId, userId, storedCallbackPath);
    }

    private static string? ExtractQueryParameter(string url, string parameterName)
    {
        var queryStart = url.IndexOf('?');
        if (queryStart < 0)
        {
            return null;
        }

        foreach (var pair in url[(queryStart + 1)..].Split('&'))
        {
            var eq = pair.IndexOf('=');
            if (eq > 0 && string.Equals(pair[..eq], parameterName, StringComparison.Ordinal))
            {
                return Uri.UnescapeDataString(pair[(eq + 1)..]);
            }
        }

        return null;
    }

    private sealed class StubBackchannel(OidcAuthenticatedUser user) : IOidcBackchannelClient
    {
        public Task<OidcExchangeResult> ExchangeCodeForUserAsync(OidcBackchannelRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new OidcExchangeResult(user, "stub-refresh-token", DateTimeOffset.UtcNow.AddHours(1)));

        public Task<OidcRefreshAnswer> RefreshTokensAsync(OidcRefreshRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new OidcRefreshAnswer("stub-id-token", "stub-refresh-token", 3600));

        public Task<OidcExchangeResult> ValidateRefreshAsync(OidcRefreshRequest request, OidcRefreshAnswer answer, CancellationToken cancellationToken = default) =>
            Task.FromResult(new OidcExchangeResult(user, answer.RefreshToken, DateTimeOffset.UtcNow.AddHours(1)));
    }
}
