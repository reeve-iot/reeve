using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Reeve.Application.Authentication;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests.Authentication;

internal static class StepUpProviderCeremonyArrangement
{
    internal static async Task<StepUpProviderCeremony> ArrangeStepUpProviderCeremonyAsync(
        this ReeveApiFactory factory,
        string sessionUser,
        string purpose = "add_factor",
        bool linkAliceToOtherIssuer = true)
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();

        var backchannel = new StubOidcBackchannel();
        var mints = new List<StepUpMint>();

        var host = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<IOidcBackchannelClient>();
            services.AddSingleton<IOidcBackchannelClient>(backchannel);

            var original = services.Last(descriptor => descriptor.ServiceType == typeof(IStepUpTokenStore));
            services.Remove(original);
            services.AddScoped<IStepUpTokenStore>(provider =>
                new RecordingStepUpTokenStore(
                    (IStepUpTokenStore)ActivatorUtilities.CreateInstance(provider, original.ImplementationType!), mints));
        }));

        var aliceUserName = $"{sessionUser}-{Guid.NewGuid():N}";
        var aliceId = await factory.CreateUserAsync(aliceUserName, SeedIds.HouseholdMemberRoleId);
        var malloryId = await factory.CreateUserAsync($"mallory-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId);

        var aliceSubject = $"alice-at-home-{Guid.NewGuid():N}";
        var aliceSubjectElsewhere = $"alice-at-other-{Guid.NewGuid():N}";
        var mallorySubject = $"mallory-at-home-{Guid.NewGuid():N}";

        var homeProviderId = Guid.NewGuid();
        var otherProviderId = Guid.NewGuid();

        using (var scope = host.Services.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            dbContext.ExternalIdentityLinks.AddRange(
                new ExternalIdentityLink(Guid.NewGuid(), aliceId, StepUpProviderCeremony.HomeIssuer, aliceSubject, "Home IdP", DateTimeOffset.UtcNow),
                new ExternalIdentityLink(Guid.NewGuid(), malloryId, StepUpProviderCeremony.HomeIssuer, mallorySubject, "Home IdP", DateTimeOffset.UtcNow));

            if (linkAliceToOtherIssuer)
            {
                dbContext.ExternalIdentityLinks.Add(
                    new ExternalIdentityLink(Guid.NewGuid(), aliceId, StepUpProviderCeremony.OtherIssuer, aliceSubjectElsewhere, "Other IdP", DateTimeOffset.UtcNow));
            }

            await dbContext.SaveChangesAsync();
        }

        var ceremony = new StepUpProviderCeremony(
            factory, host, backchannel, mints,
            aliceId, malloryId, aliceSubject, aliceSubjectElsewhere, mallorySubject,
            homeProviderId, otherProviderId)
        {
            AliceUserName = aliceUserName,
        };

        await ceremony.ConfigureProvidersAsync(usableIssuer: StepUpProviderCeremony.HomeIssuer);

        TestAuthHandler.UserId = aliceId;
        await ceremony.OpenChallengeAsync(purpose);
        return ceremony;
    }
}

internal sealed class StepUpProviderCeremony : IDisposable
{
    internal const string HomeIssuer = "https://home-idp.example";
    internal const string OtherIssuer = "https://other-idp.example";

    private const string BeginRoute = "/api/users/me/step-up/provider/begin";
    private const string CallbackRoute = "/api/users/me/step-up/provider/callback";

    private readonly ReeveApiFactory factory;
    private readonly WebApplicationFactory<Program> host;
    private readonly StubOidcBackchannel backchannel;
    private readonly List<StepUpMint> mints;
    private readonly Guid homeProviderId;
    private readonly Guid otherProviderId;

    internal StepUpProviderCeremony(
        ReeveApiFactory factory,
        WebApplicationFactory<Program> host,
        StubOidcBackchannel backchannel,
        List<StepUpMint> mints,
        Guid aliceUserId,
        Guid malloryUserId,
        string aliceSubject,
        string aliceSubjectElsewhere,
        string mallorySubject,
        Guid homeProviderId,
        Guid otherProviderId)
    {
        this.factory = factory;
        this.host = host;
        this.backchannel = backchannel;
        this.mints = mints;
        this.homeProviderId = homeProviderId;
        this.otherProviderId = otherProviderId;

        AliceUserId = aliceUserId;
        MalloryUserId = malloryUserId;
        AliceSubject = aliceSubject;
        AliceSubjectElsewhere = aliceSubjectElsewhere;
        MallorySubject = mallorySubject;
        Client = host.CreateClient();

        backchannel.AuthenticatedAt = Now;
    }

    public HttpClient Client { get; }

    public Guid AliceUserId { get; }

    public string AliceUserName { get; init; } = string.Empty;

    public Guid MalloryUserId { get; }

    public IServiceProvider Services => host.Services;

    public string AliceSubject { get; }

    public string AliceSubjectElsewhere { get; }

    public string MallorySubject { get; }

    public (Guid Id, string Issuer) Provider => (homeProviderId, HomeIssuer);

    public string BindingVerifier { get; } = StepUpTestHelpers.NewVerifier();

    public DateTimeOffset Now => factory.Clock.UtcNow;

    public string ChallengeToken { get; private set; } = string.Empty;

    public IReadOnlyList<StepUpMint> MintedTokens => mints;

    public IReadOnlyList<string> IssuedSessionCookies { get; private set; } = [];

    public void Dispose()
    {
        Client.Dispose();
        host.Dispose();
    }

    public async Task OpenChallengeAsync(string purpose)
    {
        var response = await Client.PostAsJsonAsync(
            "/api/users/me/step-up/begin",
            new StepUpBeginRequest(purpose) { BindingVerifier = BindingVerifier });

        response.StatusCode.Should().Be(HttpStatusCode.OK,
            "the arrangement is meaningless if the challenge cannot even be opened; body was {0}",
            await response.Content.ReadAsStringAsync());

        var payload = (await response.Content.ReadFromJsonAsync<StepUpBeginResponse>())!;
        payload.AvailableMethods.Should().Contain("provider",
            "an account with no password and no second factor has nothing else to answer with — if the " +
            "chooser does not offer this, the whole ceremony is unreachable in production");

        ChallengeToken = payload.ChallengeToken;
    }

    public void IdpReportsAuthenticationAt(DateTimeOffset authenticatedAt) =>
        backchannel.AuthenticatedAt = authenticatedAt;

    public void IdpReportsNoAuthenticationTime() => backchannel.AuthenticatedAt = null;

    public async Task<HttpResponseMessage> CompleteCallbackAsync(string issuer, string subject)
    {
        var state = await BeginThroughAsync(issuer);
        backchannel.Subject = subject;
        return await PostCallbackAsync(state);
    }

    public async Task<HttpResponseMessage> CompleteCallbackAsAsync(Guid otherSessionUser, string issuer, string subject)
    {
        var state = await BeginThroughAsync(issuer);
        backchannel.Subject = subject;

        TestAuthHandler.UserId = otherSessionUser;
        try
        {
            return await PostCallbackAsync(state);
        }
        finally
        {
            TestAuthHandler.UserId = AliceUserId;
        }
    }

    public async Task<string> MintTokenForAsync(string purpose)
    {
        await OpenChallengeAsync(purpose);
        return await CompleteAndReadTokenAsync();
    }

    public async Task<string> CompleteAndReadTokenAsync()
    {
        var response = await CompleteCallbackAsync(Provider.Issuer, AliceSubject);
        response.StatusCode.Should().Be(HttpStatusCode.OK,
            "body was {0}", await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<StepUpVerifyResponse>())!.StepUpToken;
    }

    public async Task<string> MintOrdinaryLoginStateAsync()
    {
        var response = await Client.PostAsJsonAsync(
            "/api/auth/oidc/challenge",
            new OidcChallengeRequest(homeProviderId) { BindingVerifier = BindingVerifier });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = (await response.Content.ReadFromJsonAsync<OidcChallengeClientResponse>())!;
        return ExtractQueryParameter(payload.AuthorizationUrl, "state");
    }

    public async Task<HttpResponseMessage> CompleteCallbackWithStateAsync(string state)
    {
        await BeginThroughAsync(HomeIssuer);
        backchannel.Subject = AliceSubject;
        return await PostCallbackAsync(state);
    }

    public async Task<HttpResponseMessage> CompleteLoginCallbackWithStepUpStateAsync()
    {
        var stepUpState = await BeginThroughAsync(HomeIssuer);
        backchannel.Subject = AliceSubject;

        using var raw = host.CreateDefaultClient();

        var challenge = await raw.PostAsJsonAsync(
            "/api/auth/oidc/challenge",
            new OidcChallengeRequest(homeProviderId) { BindingVerifier = BindingVerifier });
        challenge.StatusCode.Should().Be(HttpStatusCode.OK);
        var signedPkce = ReadSetCookie(challenge, "oidc_pkce");

        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/api/auth/oidc/callback?code=test-code&state={Uri.EscapeDataString(stepUpState)}");
        request.Headers.Add("Cookie", $"oidc_state={stepUpState}; oidc_pkce={signedPkce}");

        var response = await raw.SendAsync(request);

        IssuedSessionCookies = response.Headers.TryGetValues("Set-Cookie", out var setCookies)
            ? [.. setCookies.Where(cookie =>
                cookie.StartsWith($"{SessionCookieDefaults.CookieName}=", StringComparison.Ordinal))]
            : [];

        return response;
    }

    public Task ConfigureProvidersAsync(string? usableIssuer) =>
        SaveOidcAsync(usableIssuer);

    public Task MakeEveryProviderUnusableAsync() => SaveOidcAsync(usableIssuer: null);

    public Task PinPromptOnEveryProviderEndpointAsync(string promptValue) =>
        SaveOidcAsync(HomeIssuer, endpointQuery: $"?prompt={promptValue}");

    private async Task SaveOidcAsync(string? usableIssuer, string? endpointQuery = null)
    {
        using var scope = host.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IntegrationSettingsStore>();

        OidcProviderConfigurationRequest[] providers = usableIssuer switch
        {
            HomeIssuer => [BuildProvider(homeProviderId, "Home IdP", HomeIssuer, endpointQuery)],
            OtherIssuer => [BuildProvider(otherProviderId, "Other IdP", OtherIssuer, endpointQuery)],
            _ => [],
        };

        await store.SaveOidcAsync(
            new UpdateOidcSettingsRequest(
                Enabled: true,
                DisableLocalLogin: false,
                Providers: providers),
            DateTimeOffset.UtcNow);
    }

    private static OidcProviderConfigurationRequest BuildProvider(
        Guid id, string name, string issuer, string? endpointQuery = null)
    {
        var authorizationEndpoint = $"{issuer}/authorize{endpointQuery}";

        return new OidcProviderConfigurationRequest(
            Id: id,
            Name: name,
            Issuer: issuer,
            MetadataAddress: $"{issuer}/.well-known/openid-configuration",
            AuthorizationEndpoint: authorizationEndpoint,
            TokenEndpoint: $"{issuer}/token",
            ClientId: "reeve",
            ClientSecret: "client-secret",
            Scope: "openid profile email",
            CallbackPath: "/api/auth/oidc/callback",
            AutoProvisionUsers: false,
            UseIdpRoles: false,
            RolesClaimName: null);
    }

    public async Task<bool> RedeemAsync(string token, Guid userId, StepUpPurpose purpose)
    {
        using var scope = host.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IStepUpService>().TryRedeemAsync(token, userId, purpose);
    }

    public async Task<bool> PeekAsync(string token, Guid userId, StepUpPurpose purpose)
    {
        using var scope = host.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IStepUpService>().TryPeekAsync(token, userId, purpose);
    }

    private async Task<string> BeginThroughAsync(string issuer)
    {
        await ConfigureProvidersAsync(usableIssuer: issuer);

        var response = await Client.PostAsJsonAsync(
            BeginRoute,
            new StepUpProviderBeginRequest(ChallengeToken) { BindingVerifier = BindingVerifier });

        response.StatusCode.Should().Be(HttpStatusCode.OK,
            "opening the round trip must succeed before anything can be asserted about completing it; body was {0}",
            await response.Content.ReadAsStringAsync());

        var payload = (await response.Content.ReadFromJsonAsync<StepUpProviderBeginResponse>())!;
        payload.AuthorizationUrl.Should().Contain("prompt=login",
            "a ceremony that does not force a fresh login proves only that a session exists somewhere");
        payload.AuthorizationUrl.Should().Contain("max_age=0",
            "prompt=login is only a request, and the caller navigates the URL — max_age=0 is what makes " +
            "auth_time REQUIRED in the reply (OIDC Core §3.1.2.1) and the forcing therefore PROVABLE");

        return ExtractQueryParameter(payload.AuthorizationUrl, "state");
    }

    private Task<HttpResponseMessage> PostCallbackAsync(string state) =>
        Client.PostAsJsonAsync(
            CallbackRoute,
            new StepUpProviderCallbackRequest(state, "test-authcode") { BindingVerifier = BindingVerifier });

    private static string ExtractQueryParameter(string url, string name)
    {
        var query = System.Web.HttpUtility.ParseQueryString(new Uri(url).Query);
        var value = query[name];
        value.Should().NotBeNullOrWhiteSpace("{0} must carry a {1}", url, name);
        return value!;
    }

    private static string ReadSetCookie(HttpResponseMessage response, string cookieName)
    {
        var header = response.Headers.GetValues("Set-Cookie")
            .Single(cookie => cookie.StartsWith($"{cookieName}=", StringComparison.Ordinal));
        return header[(cookieName.Length + 1)..header.IndexOf(';', StringComparison.Ordinal)];
    }
}

internal sealed record StepUpMint(Guid UserId, StepUpPurpose Purpose, string Token);

internal sealed class RecordingStepUpTokenStore(IStepUpTokenStore inner, List<StepUpMint> mints) : IStepUpTokenStore
{
    public async Task<string> MintAsync(Guid userId, StepUpPurpose purpose, CancellationToken cancellationToken = default)
    {
        var token = await inner.MintAsync(userId, purpose, cancellationToken);
        lock (mints)
        {
            mints.Add(new StepUpMint(userId, purpose, token));
        }

        return token;
    }

    public Task<bool> TryPeekAsync(
        string token, Guid userId, StepUpPurpose purpose, CancellationToken cancellationToken = default) =>
        inner.TryPeekAsync(token, userId, purpose, cancellationToken);

    public Task<bool> TryRedeemAsync(
        string token, Guid userId, StepUpPurpose purpose, CancellationToken cancellationToken = default) =>
        inner.TryRedeemAsync(token, userId, purpose, cancellationToken);
}

internal sealed class StubOidcBackchannel : IOidcBackchannelClient
{
    public string Subject { get; set; } = "unset";

    public DateTimeOffset? AuthenticatedAt { get; set; }

    public Task<OidcExchangeResult> ExchangeCodeForUserAsync(OidcBackchannelRequest request, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.Code))
        {
            throw new InvalidOidcCallbackException("The OIDC callback did not include an authorization code.");
        }

        return Task.FromResult(new OidcExchangeResult(
            new OidcAuthenticatedUser(
                Subject: Subject,
                Email: null,
                EmailVerified: false,
                DisplayName: null,
                UserName: null,
                ProviderName: request.ProviderName,
                IdpRoles: []),
            null,
            null,
            AuthenticatedAt));
    }

    public Task<OidcRefreshAnswer> RefreshTokensAsync(OidcRefreshRequest request, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("The step-up ceremony never refreshes tokens.");

    public Task<OidcExchangeResult> ValidateRefreshAsync(OidcRefreshRequest request, OidcRefreshAnswer answer, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("The step-up ceremony never refreshes tokens.");
}
