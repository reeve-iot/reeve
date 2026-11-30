using System.Net;
using System.Net.Http;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Reeve.Contracts;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Services;

namespace Reeve.Api.IntegrationTests.Authentication;

[Collection("IntegrationTests")]
public sealed class MobileCookieSessionContractTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private WebApplicationFactory<Program>? realAuthFactory;

    public MobileCookieSessionContractTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    private WebApplicationFactory<Program> RealAuthFactory =>
        realAuthFactory ??= factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(EnableRealCookieAuth));

    private string BaseUrl => RealAuthFactory.Server.BaseAddress.ToString().TrimEnd('/');

    [Fact]
    public async Task RealCookieAuth_is_engaged_so_cookieless_me_returns_401()
    {
        using var http = CreateMobileHttpClient(new CookieContainer());

        var response = await http.GetAsync(new Uri(new Uri(BaseUrl), "/api/auth/me"));

        response.StatusCode.Should().Be(
            HttpStatusCode.Unauthorized,
            "the production session-cookie handler must be active and reject an unauthenticated request");
    }

    [Fact]
    public async Task Mobile_login_authenticates_against_real_backend_and_captures_the_session_cookie()
    {
        var (userId, userName, password) = await factory.CreateUserWithPasswordAsync(
            $"mobile-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId, "MobileLogin!123");

        var secure = new InMemorySecureTokenStorage();
        var config = new InMemoryApiConfigurationStore();
        var (session, cookieStore) = CreateSession(secure, config);
        await session.SetBaseUrlAsync(BaseUrl);

        var response = await session.LoginAsync(userName, password);

        response.RequiresPasswordChange.Should().BeFalse();
        response.Requires2Fa.Should().BeFalse();
        response.User.Should().NotBeNull("a full local-login success returns the authenticated user, not a bearer token");

        session.IsAuthenticated.Should().BeTrue();
        session.CurrentUser!.UserName.Should().Be(userName);
        session.CurrentUser.Id.Should().Be(userId);
        session.CurrentUser.Roles.Should().NotBeEmpty();

        cookieStore.Container.GetCookies(new Uri(BaseUrl))
            .Select(c => c.Name)
            .Should().Contain(SessionCookieDefaults.CookieName,
                "the backend must issue Set-Cookie: rv_session and the mobile container must capture it");

        secure.Entries.Values.Should().Contain(value => !string.IsNullOrWhiteSpace(value),
            "the session must be persisted for cold-start survival");
    }

    [Fact]
    public async Task Mobile_cold_start_revalidates_the_persisted_cookie_via_me()
    {
        var (_, userName, password) = await factory.CreateUserWithPasswordAsync(
            $"mobile-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId, "MobileLogin!123");

        var secure = new InMemorySecureTokenStorage();
        var config = new InMemoryApiConfigurationStore();

        var (first, _) = CreateSession(secure, config);
        await first.SetBaseUrlAsync(BaseUrl);
        await first.LoginAsync(userName, password);
        first.IsAuthenticated.Should().BeTrue("precondition: the first launch logged in");

        var (coldStart, _) = CreateSession(secure, config);
        await coldStart.InitializeAsync();

        coldStart.IsAuthenticated.Should().BeTrue(
            "a persisted rv_session cookie must re-authenticate on cold start via GET /api/auth/me");
        coldStart.CurrentUser!.UserName.Should().Be(userName);
    }

    [Fact]
    public async Task Mobile_logout_invalidates_the_server_side_session()
    {
        var (_, userName, password) = await factory.CreateUserWithPasswordAsync(
            $"mobile-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId, "MobileLogin!123");

        var (session, cookieStore) = CreateSession(new InMemorySecureTokenStorage(), new InMemoryApiConfigurationStore());
        await session.SetBaseUrlAsync(BaseUrl);
        await session.LoginAsync(userName, password);
        session.IsAuthenticated.Should().BeTrue();

        var liveCookie = cookieStore.Container.GetCookies(new Uri(BaseUrl))[SessionCookieDefaults.CookieName];
        liveCookie.Should().NotBeNull();
        var liveValue = liveCookie!.Value;

        await session.LogoutAsync();
        session.IsAuthenticated.Should().BeFalse();

        var replayContainer = new CookieContainer();
        replayContainer.Add(new Uri(BaseUrl), new Cookie(SessionCookieDefaults.CookieName, liveValue, "/"));
        using var replay = CreateMobileHttpClient(replayContainer);

        var response = await replay.GetAsync(new Uri(new Uri(BaseUrl), "/api/auth/me"));

        response.StatusCode.Should().Be(
            HttpStatusCode.Unauthorized,
            "POST /api/auth/logout must delete the server-side session so a replayed cookie is useless");
    }

    [Fact]
    public async Task Mobile_login_with_wrong_password_fails_closed_without_a_cookie()
    {
        var (_, userName, _) = await factory.CreateUserWithPasswordAsync(
            $"mobile-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId, "MobileLogin!123");

        var (session, cookieStore) = CreateSession(new InMemorySecureTokenStorage(), new InMemoryApiConfigurationStore());
        await session.SetBaseUrlAsync(BaseUrl);

        var act = async () => await session.LoginAsync(userName, "WrongPassword!999");

        (await act.Should().ThrowAsync<ApiException>())
            .Which.StatusCode.Should().Be((int)HttpStatusCode.Unauthorized);
        session.IsAuthenticated.Should().BeFalse();
        cookieStore.Container.GetCookies(new Uri(BaseUrl))
            .Should().BeEmpty("a rejected login must not issue a session cookie");
    }

    [Fact]
    public async Task Mobile_oidc_providers_route_contract_holds()
    {
        var (session, _) = CreateSession(new InMemorySecureTokenStorage(), new InMemoryApiConfigurationStore());
        await session.SetBaseUrlAsync(BaseUrl);

        var providers = await session.GetOidcProvidersAsync();

        providers.Should().NotBeNull();
    }

    private (SessionService session, CookieSessionStore cookieStore) CreateSession(
        InMemorySecureTokenStorage secure, InMemoryApiConfigurationStore config)
    {
        var cookieStore = new CookieSessionStore(secure);
        var http = CreateMobileHttpClient(cookieStore.Container);
        var authApi = new AuthApiClient(http);
        var session = new SessionService(
            authApi, config, cookieStore, new Reeve.Mobile.Core.Services.ChallengeBinding());
        return (session, cookieStore);
    }

    private HttpClient CreateMobileHttpClient(CookieContainer container)
    {
        var handler = new CookieBridgeHandler(container) { InnerHandler = RealAuthFactory.Server.CreateHandler() };
        return new HttpClient(handler);
    }

    private static void EnableRealCookieAuth(IServiceCollection services)
    {
        services.RemoveAll<IConfigureOptions<AuthenticationOptions>>();
        services.RemoveAll<IPostConfigureOptions<AuthenticationOptions>>();

        services
            .AddAuthentication(options =>
            {
                options.DefaultScheme = SessionCookieDefaults.SchemeName;
                options.DefaultAuthenticateScheme = SessionCookieDefaults.SchemeName;
                options.DefaultChallengeScheme = SessionCookieDefaults.SchemeName;
            })
            .AddScheme<SessionCookieAuthenticationOptions, SessionCookieAuthenticationHandler>(SessionCookieDefaults.SchemeName, _ => { })
            .AddScheme<PatAuthenticationOptions, PatAuthenticationHandler>(PatAuthenticationDefaults.SchemeName, _ => { })
            .AddPolicyScheme(PatAuthenticationDefaults.CookieOrPatSchemeName, PatAuthenticationDefaults.CookieOrPatSchemeName, options =>
            {
                options.ForwardDefaultSelector = context =>
                {
                    var header = context.Request.Headers.Authorization.ToString();
                    if (string.IsNullOrWhiteSpace(header))
                    {
                        return SessionCookieDefaults.SchemeName;
                    }

                    var trimmed = header.AsSpan().TrimStart();
                    const string bearer = "Bearer ";
                    if (trimmed.Length <= bearer.Length)
                    {
                        return SessionCookieDefaults.SchemeName;
                    }

                    if (!trimmed[..bearer.Length].Equals(bearer.AsSpan(), StringComparison.OrdinalIgnoreCase))
                    {
                        return SessionCookieDefaults.SchemeName;
                    }

                    var value = trimmed[bearer.Length..].TrimStart();
                    return value.StartsWith(PatAuthenticationDefaults.TokenPrefix.AsSpan(), StringComparison.Ordinal)
                        ? PatAuthenticationDefaults.SchemeName
                        : SessionCookieDefaults.SchemeName;
                };
            });
    }

    public void Dispose() => realAuthFactory?.Dispose();

    private sealed class CookieBridgeHandler(CookieContainer container) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var cookieHeader = container.GetCookieHeader(uri);
            if (!string.IsNullOrEmpty(cookieHeader))
            {
                request.Headers.Remove("Cookie");
                request.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
            }

            var response = await base.SendAsync(request, cancellationToken);

            if (response.Headers.TryGetValues("Set-Cookie", out var setCookies))
            {
                foreach (var setCookie in setCookies)
                {
                    container.SetCookies(uri, setCookie);
                }
            }

            return response;
        }
    }

    private sealed class InMemorySecureTokenStorage : ISecureTokenStorage
    {
        private readonly Dictionary<string, string> store = new(StringComparer.Ordinal);

        public IReadOnlyDictionary<string, string> Entries => store;

        public Task SetAsync(string key, string value, CancellationToken cancellationToken = default)
        {
            store[key] = value;
            return Task.CompletedTask;
        }

        public Task<string?> GetAsync(string key, CancellationToken cancellationToken = default)
            => Task.FromResult(store.TryGetValue(key, out var value) ? value : null);

        public Task RemoveAsync(string key, CancellationToken cancellationToken = default)
        {
            store.Remove(key);
            return Task.CompletedTask;
        }
    }

    private sealed class InMemoryApiConfigurationStore : IApiConfigurationStore
    {
        private string? baseUrl;

        public Task<string?> GetBaseUrlAsync(CancellationToken cancellationToken = default) => Task.FromResult(baseUrl);

        public Task SetBaseUrlAsync(string value, CancellationToken cancellationToken = default)
        {
            baseUrl = value;
            return Task.CompletedTask;
        }
    }
}
