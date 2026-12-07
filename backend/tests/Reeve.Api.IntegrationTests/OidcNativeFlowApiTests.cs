using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc;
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
public sealed class OidcNativeFlowApiTests
{
    private const string Issuer = "https://auth.example.com/application/o/reeve/";

    private const string BindingVerifier = "reeve-native-oidc-golden-verifier";
    private const string BindingChallenge = "qSLRL5Zg0WSzIajIOcXkYc1X2XBu2r5ZeyX8GgyMB3o";

    private const string NativeCallbackUri = "dev.reeve-iot.mobile://auth-callback";

    private readonly ReeveApiFactory factory;

    public OidcNativeFlowApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
    }

    [Fact]
    public async Task Native_sign_in_hands_the_session_to_the_app_and_never_to_the_browser()
    {
        using var fixture = await ArrangeAsync(nameof(Native_sign_in_hands_the_session_to_the_app_and_never_to_the_browser));

        var handoff = await RunBrowserFlowAsync(fixture, BindingChallenge);
        handoff.Should().NotBeNullOrWhiteSpace();

        using var appClient = fixture.Host.CreateClient();
        var exchangeResponse = await appClient.PostAsJsonAsync(
            "/api/auth/oidc/native-exchange",
            new OidcNativeExchangeRequest(handoff!, BindingVerifier));

        exchangeResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await exchangeResponse.Content.ReadFromJsonAsync<LoginClientResponse>();
        payload!.User.Should().NotBeNull();
        payload.User!.Id.Should().Be(fixture.UserId,
            "the exchanged session must belong to the user the IdP authenticated");
        exchangeResponse.Headers.GetValues("Set-Cookie")
            .Should().Contain(c => c.StartsWith($"{SessionCookieDefaults.CookieName}=", StringComparison.Ordinal),
                "the exchange is the ONLY response in the native flow that issues rv_session");
    }

    [Fact]
    public async Task Start_rejects_a_request_that_does_not_declare_itself_native()
    {
        using var fixture = await ArrangeAsync(nameof(Start_rejects_a_request_that_does_not_declare_itself_native));
        using var browser = fixture.Host.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
        });

        var response = await browser.GetAsync(
            $"/api/auth/oidc/start?providerId={fixture.ProviderId:D}&bindingChallenge={Uri.EscapeDataString(BindingChallenge)}");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "/oidc/start exists for the native flow only — the SPA keeps using POST /oidc/challenge, and " +
            "an un-flagged request would produce a state the callback cannot classify");
    }

    [Theory]
    [InlineData("")]
    [InlineData("too-short")]
    [InlineData("has spaces in it and is definitely not base64url at all!!")]
    public async Task Start_rejects_a_malformed_binding_challenge(string bindingChallenge)
    {
        using var fixture = await ArrangeAsync($"malformed-{bindingChallenge.Length}");
        using var browser = fixture.Host.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
        });

        var response = await browser.GetAsync(
            $"/api/auth/oidc/start?providerId={fixture.ProviderId:D}&client=native&bindingChallenge={Uri.EscapeDataString(bindingChallenge)}");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "an bindingChallenge that is not 43 characters of base64url cannot be a SHA-256 digest, so the " +
            "hand-off it would bind could never be redeemed — fail at the door instead");

        (await response.Content.ReadFromJsonAsync<ProblemDetails>())!.Detail
            .Should().Be("A valid bindingChallenge is required.",
                "the request must be turned away by /oidc/start's own shape check, not by an " +
                "ArgumentException raised further in");
    }

    [Fact]
    public async Task Start_rejects_an_unknown_provider()
    {
        using var fixture = await ArrangeAsync(nameof(Start_rejects_an_unknown_provider));
        using var browser = fixture.Host.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
        });

        var response = await browser.GetAsync(
            $"/api/auth/oidc/start?providerId={Guid.NewGuid():D}&client=native&bindingChallenge={Uri.EscapeDataString(BindingChallenge)}");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_native_flow_that_needs_2fa_bounces_with_a_handoff_that_hides_the_challenge()
    {
        using var fixture = await ArrangeAsync(
            nameof(A_native_flow_that_needs_2fa_bounces_with_a_handoff_that_hides_the_challenge),
            enrollTotp: true);

        using var browser = fixture.Host.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
        });

        var startResponse = await browser.GetAsync(
            $"/api/auth/oidc/start?providerId={fixture.ProviderId:D}&client=native&bindingChallenge={Uri.EscapeDataString(BindingChallenge)}");
        var state = ExtractQueryParameter(startResponse.Headers.Location!.ToString(), "state");

        using var callbackRequest = new HttpRequestMessage(
            HttpMethod.Get,
            $"/api/auth/oidc/callback?code=test-authcode&state={Uri.EscapeDataString(state!)}");
        callbackRequest.Headers.Add("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
        var callbackResponse = await browser.SendAsync(callbackRequest);

        callbackResponse.StatusCode.Should().Be(HttpStatusCode.Found);
        var location = RedirectLocation(callbackResponse);
        location.Should().StartWith($"{Normalise(NativeCallbackUri)}?");

        var handoff = ExtractQueryParameter(location, "handoff");
        handoff.Should().NotBeNullOrWhiteSpace(
            "every native path leaves through a hand-off, so the redirect looks identical whether " +
            "or not the account has a second factor");
        ExtractQueryParameter(location, "challengeToken").Should().BeNull(
            "the redirect is an Android intent any installed app may register for — a raw challenge " +
            "token must never appear in it");
        ExtractQueryParameter(location, "methods").Should().BeNull(
            "and neither must the enrolled-methods list: the binding verifier makes a stolen token unredeemable, " +
            "but it does nothing about announcing WHICH factors the victim has");
        location.Should().Be(Normalise($"{NativeCallbackUri}?handoff={Uri.EscapeDataString(handoff!)}"),
            "handoff is the ONLY parameter — a future addition to this URI is a new leak and must " +
            "break this fact deliberately");

        var browserCookies = callbackResponse.Headers.TryGetValues("Set-Cookie", out var browserValues)
            ? browserValues.ToArray()
            : [];
        browserCookies.Should().NotContain(
            c => c.StartsWith($"{SessionCookieDefaults.CookieName}=", StringComparison.Ordinal),
            "the browser must not be signed in on the 2FA native path either — only the app is, and " +
            "only after it has completed the second factor");

        using var appClient = fixture.Host.CreateClient();
        var exchangeResponse = await appClient.PostAsJsonAsync(
            "/api/auth/oidc/native-exchange", new OidcNativeExchangeRequest(handoff!, BindingVerifier));

        exchangeResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var exchanged = await exchangeResponse.Content.ReadFromJsonAsync<LoginClientResponse>();
        exchanged!.Requires2Fa.Should().BeTrue();
        exchanged.User.Should().BeNull("no session may exist while a second factor is owed");
        exchanged.AvailableMethods.Should().BeEquivalentTo(["totp", "backup_code"],
            "the enrolled methods reach the app here instead of in the intent, so it can pick its " +
            "screen without another round trip");
        var challengeToken = exchanged.ChallengeToken;
        challengeToken.Should().NotBeNullOrWhiteSpace();
        exchangeResponse.Headers.TryGetValues("Set-Cookie", out _).Should().BeFalse(
            "the exchange issues no session on this branch");

        var verifyResponse = await appClient.PostAsJsonAsync(
            "/api/auth/2fa/verify",
            new TotpLoginVerifyRequest(challengeToken!, CurrentTotpCode(fixture.TotpSecret!))
            {
                BindingVerifier = BindingVerifier,
            });

        verifyResponse.StatusCode.Should().Be(HttpStatusCode.OK,
            "the app presents the same verifier it committed to at /oidc/start; if this is a 401 the " +
            "callback minted the challenge without state.BindingChallenge");
        verifyResponse.Headers.GetValues("Set-Cookie")
            .Should().Contain(c => c.StartsWith($"{SessionCookieDefaults.CookieName}=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_native_2fa_challenge_cannot_be_redeemed_without_the_binding_verifier()
    {
        using var fixture = await ArrangeAsync(
            nameof(A_native_2fa_challenge_cannot_be_redeemed_without_the_binding_verifier),
            enrollTotp: true);

        using var browser = fixture.Host.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
        });

        var startResponse = await browser.GetAsync(
            $"/api/auth/oidc/start?providerId={fixture.ProviderId:D}&client=native&bindingChallenge={Uri.EscapeDataString(BindingChallenge)}");
        var state = ExtractQueryParameter(startResponse.Headers.Location!.ToString(), "state");
        using var callbackRequest = new HttpRequestMessage(
            HttpMethod.Get,
            $"/api/auth/oidc/callback?code=test-authcode&state={Uri.EscapeDataString(state!)}");
        callbackRequest.Headers.Add("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
        var callbackResponse = await browser.SendAsync(callbackRequest);
        var handoff = ExtractQueryParameter(RedirectLocation(callbackResponse), "handoff");

        using var appClient = fixture.Host.CreateClient();
        var exchanged = await (await appClient.PostAsJsonAsync(
                "/api/auth/oidc/native-exchange", new OidcNativeExchangeRequest(handoff!, BindingVerifier)))
            .Content.ReadFromJsonAsync<LoginClientResponse>();
        var challengeToken = exchanged!.ChallengeToken;

        using var attacker = fixture.Host.CreateClient();
        var withoutVerifier = await attacker.PostAsJsonAsync(
            "/api/auth/2fa/verify",
            new TotpLoginVerifyRequest(challengeToken!, CurrentTotpCode(fixture.TotpSecret!)));

        withoutVerifier.StatusCode.Should().Be(HttpStatusCode.Unauthorized,
            "defence in depth: the challenge token no longer rides in the intent at all, and even " +
            "when it is obtained some other way a correct TOTP code alone must not redeem it");
        (await withoutVerifier.Content.ReadFromJsonAsync<ProblemDetails>())!.Detail
            .Should().Be("challenge_expired",
                "the binding check keeps the wire detail identical for all three causes so a holder of a stolen " +
                "token learns nothing; the real reason is in the audit");
    }

    [Fact]
    public async Task A_native_flow_with_SkipTwoFactor_signs_in_an_enrolled_user_with_no_challenge()
    {
        using var fixture = await ArrangeAsync(
            nameof(A_native_flow_with_SkipTwoFactor_signs_in_an_enrolled_user_with_no_challenge),
            enrollTotp: true,
            skipTwoFactor: true);

        var handoff = await RunBrowserFlowAsync(fixture, BindingChallenge);
        handoff.Should().NotBeNullOrWhiteSpace();

        using var appClient = fixture.Host.CreateClient();
        var exchangeResponse = await appClient.PostAsJsonAsync(
            "/api/auth/oidc/native-exchange", new OidcNativeExchangeRequest(handoff!, BindingVerifier));

        exchangeResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var exchanged = await exchangeResponse.Content.ReadFromJsonAsync<LoginClientResponse>();
        exchanged!.Requires2Fa.Should().BeFalse(
            "SkipTwoFactor short-circuits the one gate, so this enrolled user is never challenged");
        exchanged.ChallengeToken.Should().BeNull();
        exchanged.User!.Id.Should().Be(fixture.UserId);
        exchangeResponse.Headers.GetValues("Set-Cookie")
            .Should().Contain(c => c.StartsWith($"{SessionCookieDefaults.CookieName}=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_handoff_cannot_be_redeemed_twice()
    {
        using var fixture = await ArrangeAsync(nameof(A_handoff_cannot_be_redeemed_twice));
        var handoff = await RunBrowserFlowAsync(fixture, BindingChallenge);

        using var appClient = fixture.Host.CreateClient();
        var first = await appClient.PostAsJsonAsync(
            "/api/auth/oidc/native-exchange", new OidcNativeExchangeRequest(handoff!, BindingVerifier));
        first.StatusCode.Should().Be(HttpStatusCode.OK);

        using var attacker = fixture.Host.CreateClient();
        var replay = await attacker.PostAsJsonAsync(
            "/api/auth/oidc/native-exchange", new OidcNativeExchangeRequest(handoff!, BindingVerifier));

        replay.StatusCode.Should().Be(HttpStatusCode.Unauthorized,
            "the hand-off crossed a browser redirect where it may have been observed; it buys exactly one session");
        var replayCookies = replay.Headers.TryGetValues("Set-Cookie", out var values) ? values.ToArray() : [];
        replayCookies.Should().NotContain(
            c => c.StartsWith($"{SessionCookieDefaults.CookieName}=", StringComparison.Ordinal),
            "a rejected replay must not issue a session");
    }

    [Fact]
    public async Task A_handoff_redeemed_with_the_wrong_verifier_is_rejected()
    {
        using var fixture = await ArrangeAsync(nameof(A_handoff_redeemed_with_the_wrong_verifier_is_rejected));
        var handoff = await RunBrowserFlowAsync(fixture, BindingChallenge);

        using var attacker = fixture.Host.CreateClient();
        var response = await attacker.PostAsJsonAsync(
            "/api/auth/oidc/native-exchange",
            new OidcNativeExchangeRequest(handoff!, "reeve-native-oidc-WRONG-verifier"));

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized,
            "an intercepted hand-off is worthless without the verifier the app kept to itself");
    }

    [Fact]
    public async Task A_handoff_older_than_sixty_seconds_is_rejected()
    {
        using var fixture = await ArrangeAsync(nameof(A_handoff_older_than_sixty_seconds_is_rejected));
        var handoff = await RunBrowserFlowAsync(fixture, BindingChallenge);

        try
        {
            factory.Clock.UtcNow = factory.Clock.UtcNow.AddSeconds(61);

            using var appClient = fixture.Host.CreateClient();
            var response = await appClient.PostAsJsonAsync(
                "/api/auth/oidc/native-exchange", new OidcNativeExchangeRequest(handoff!, BindingVerifier));

            response.StatusCode.Should().Be(HttpStatusCode.Unauthorized,
                "an intent is delivered in well under a second; a minute-old hand-off is one that leaked");
        }
        finally
        {
            factory.Clock.Reset();
        }
    }

    [Fact]
    public async Task A_fabricated_handoff_is_rejected()
    {
        using var fixture = await ArrangeAsync(nameof(A_fabricated_handoff_is_rejected));

        using var attacker = fixture.Host.CreateClient();
        var response = await attacker.PostAsJsonAsync(
            "/api/auth/oidc/native-exchange",
            new OidcNativeExchangeRequest("qSLRL5Zg0WSzIajIOcXkYc1X2XBu2r5ZeyX8GgyMB3o", BindingVerifier));

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_malformed_exchange_body_is_rejected_without_a_500()
    {
        using var fixture = await ArrangeAsync(nameof(A_malformed_exchange_body_is_rejected_without_a_500));

        using var attacker = fixture.Host.CreateClient();
        var response = await attacker.PostAsJsonAsync(
            "/api/auth/oidc/native-exchange", new OidcNativeExchangeRequest(string.Empty, string.Empty));

        ((int)response.StatusCode).Should().BeOneOf([400, 401],
            $"an empty hand-off is a client error, not a server fault. Body: {await response.Content.ReadAsStringAsync()}");
        var cookies = response.Headers.TryGetValues("Set-Cookie", out var values) ? values.ToArray() : [];
        cookies.Should().NotContain(
            c => c.StartsWith($"{SessionCookieDefaults.CookieName}=", StringComparison.Ordinal),
            "a rejected exchange must never issue a session");
    }

    private static async Task<string?> RunBrowserFlowAsync(NativeFlowFixture fixture, string bindingChallenge)
    {
        using var browser = fixture.Host.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
        });

        var startResponse = await browser.GetAsync(
            $"/api/auth/oidc/start?providerId={fixture.ProviderId:D}&client=native&bindingChallenge={Uri.EscapeDataString(bindingChallenge)}");

        startResponse.StatusCode.Should().Be(HttpStatusCode.Found,
            "/oidc/start must bounce the browser at the IdP, not answer with JSON");
        var authorizationUrl = startResponse.Headers.Location!.ToString();
        authorizationUrl.Should().StartWith("https://auth.example.com/application/o/authorize/");
        startResponse.Headers.GetValues("Set-Cookie")
            .Should().Contain(c => c.StartsWith("oidc_state=", StringComparison.Ordinal))
            .And.Contain(c => c.StartsWith("oidc_pkce=", StringComparison.Ordinal),
                "the challenge cookies must land in the BROWSER's jar, which is where the callback reads them");

        var state = ExtractQueryParameter(authorizationUrl, "state");
        using var callbackRequest = new HttpRequestMessage(
            HttpMethod.Get,
            $"/api/auth/oidc/callback?code=test-authcode&state={Uri.EscapeDataString(state!)}");
        callbackRequest.Headers.Add("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
        var callbackResponse = await browser.SendAsync(callbackRequest);

        callbackResponse.StatusCode.Should().Be(HttpStatusCode.Found,
            "a native callback bounces the browser at the app's own URI scheme");
        var location = RedirectLocation(callbackResponse);
        location.Should().StartWith($"{Normalise(NativeCallbackUri)}?",
            "the redirect target is domain-independent — nothing in it may come from " +
            "Authentication:Oidc:CallbackBaseUrl, or one APK stops working against every deployment");

        var setCookies = callbackResponse.Headers.TryGetValues("Set-Cookie", out var values)
            ? values.ToArray()
            : Array.Empty<string>();
        setCookies.Should().NotContain(
            c => c.StartsWith($"{SessionCookieDefaults.CookieName}=", StringComparison.Ordinal),
            "the browser completed the IdP round trip but must NOT be signed in — only the app is");

        return ExtractQueryParameter(location, "handoff");
    }

    private sealed record NativeFlowFixture(
        Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> Host,
        Guid ProviderId,
        Guid UserId,
        string? TotpSecret)
        : IDisposable
    {
        public void Dispose() => Host.Dispose();
    }

    private string CurrentTotpCode(string secret) =>
        new OtpNet.Totp(OtpNet.Base32Encoding.ToBytes(secret), step: 30, OtpNet.OtpHashMode.Sha1, totpSize: 6)
            .ComputeTotp(factory.Clock.UtcNow.UtcDateTime);

    private async Task<NativeFlowFixture> ArrangeAsync(string tag, bool enrollTotp = false, bool skipTwoFactor = false)
    {
        var oidcSubject = $"oidc-native-{tag}-{Guid.NewGuid():N}";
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
                services.RemoveAll<IOidcBackchannelClient>();
                services.AddSingleton<IOidcBackchannelClient>(stub);
            });
        });

        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();

        using var adminClient = host.CreateClient();
        var adminId = await factory.CreateUserAsync(
            $"native-admin-{Guid.NewGuid():N}", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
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
                        CallbackPath: "/api/auth/oidc/callback",
                        AutoProvisionUsers: false,
                        UseIdpRoles: false,
                        RolesClaimName: null)
                    {
                        SkipTwoFactor = skipTwoFactor
                    }
                }));
        putResponse.EnsureSuccessStatusCode();

        var providers = await adminClient.GetFromJsonAsync<IReadOnlyCollection<OidcProviderSummaryResponse>>(
            "/api/auth/oidc/providers");
        var providerId = providers!.Single(p => p.Name == "Authentik").Id;

        var userId = await factory.CreateUserAsync($"native-user-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId);

        string? totpSecret = null;
        if (enrollTotp)
        {
            using var scope = host.Services.CreateScope();
            var totpService = scope.ServiceProvider.GetRequiredService<ITotpService>();
            var enrollment = await totpService.BeginEnrollmentAsync(userId, cancellationToken: CancellationToken.None);
            totpSecret = enrollment.Secret;
            await totpService.ConfirmEnrollmentAsync(userId, CurrentTotpCode(totpSecret), cancellationToken: CancellationToken.None);

            var totpDbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var persisted = await totpDbContext.UserTotpEnrollments.SingleAsync(e => e.UserId == userId);
            persisted.RecordUsedStep(1L, factory.Clock.UtcNow.AddYears(-1));
            await totpDbContext.SaveChangesAsync();
        }

        using (var scope = factory.Services.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var clock = scope.ServiceProvider.GetRequiredService<Reeve.Application.Abstractions.ISystemClock>();
            dbContext.ExternalIdentityLinks.Add(new ExternalIdentityLink(
                Guid.NewGuid(), userId, Issuer, oidcSubject, "Authentik", clock.UtcNow));
            await dbContext.SaveChangesAsync();
        }

        TestAuthHandler.UserId = userId;
        return new NativeFlowFixture(host, providerId, userId, totpSecret);
    }

    private static string RedirectLocation(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Location", out var values)
            ? values.Single()
            : throw new InvalidOperationException("The response carries no Location header.");

    private static string Normalise(string uri) => new Uri(uri).ToString();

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
