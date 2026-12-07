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
public sealed class OidcNativeInterceptionApiTests
{
    private const string Issuer = "https://auth.example.com/application/o/reeve/";
    private const string NativeCallbackUri = "dev.reeve-iot.mobile://auth-callback";

    private const string BindingVerifier = "reeve-native-oidc-golden-verifier";
    private const string BindingChallenge = "qSLRL5Zg0WSzIajIOcXkYc1X2XBu2r5ZeyX8GgyMB3o";

    private readonly ReeveApiFactory factory;

    public OidcNativeInterceptionApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
    }

    [Fact]
    public async Task A_hostile_app_that_receives_the_whole_intent_cannot_redeem_the_handoff()
    {
        using var fixture = await ArrangeAsync(nameof(A_hostile_app_that_receives_the_whole_intent_cannot_redeem_the_handoff));

        var redirect = await RunBrowserFlowAsync(fixture);
        var handoff = ExtractQueryParameter(redirect, "handoff")!;

        redirect.Should().StartWith($"{Normalise(NativeCallbackUri)}?");
        handoff.Should().NotBeNullOrWhiteSpace("the fact is vacuous if the flow produced no hand-off");

        using var hostile = fixture.Host.CreateClient();
        var guessed = await hostile.PostAsJsonAsync(
            "/api/auth/oidc/native-exchange",
            new OidcNativeExchangeRequest(handoff, "the-attacker-has-no-verifier"));

        guessed.StatusCode.Should().Be(HttpStatusCode.Unauthorized,
            "the hand-off is bound to the S256 of a value that never left the real app's memory");

        using var hostileAgain = fixture.Host.CreateClient();
        var replayedCommitment = await hostileAgain.PostAsJsonAsync(
            "/api/auth/oidc/native-exchange",
            new OidcNativeExchangeRequest(handoff, BindingChallenge));

        replayedCommitment.StatusCode.Should().Be(HttpStatusCode.Unauthorized,
            "the commitment is public by construction — it is sent to /oidc/start in a query " +
            "string. Only the PRE-IMAGE redeems.");

        var hostileCookies = replayedCommitment.Headers.TryGetValues("Set-Cookie", out var values)
            ? values.ToArray()
            : [];
        hostileCookies.Should().NotContain(
            c => c.StartsWith($"{SessionCookieDefaults.CookieName}=", StringComparison.Ordinal),
            "no rejected redemption may issue a session");
    }

    [Fact]
    public async Task The_app_that_minted_the_verifier_still_redeems_its_own_handoff()
    {
        using var fixture = await ArrangeAsync(nameof(The_app_that_minted_the_verifier_still_redeems_its_own_handoff));

        var redirect = await RunBrowserFlowAsync(fixture);
        var handoff = ExtractQueryParameter(redirect, "handoff")!;

        using var realApp = fixture.Host.CreateClient();
        var redeemed = await realApp.PostAsJsonAsync(
            "/api/auth/oidc/native-exchange",
            new OidcNativeExchangeRequest(handoff, BindingVerifier));

        redeemed.StatusCode.Should().Be(HttpStatusCode.OK);
        (await redeemed.Content.ReadFromJsonAsync<LoginClientResponse>())!.User!.Id
            .Should().Be(fixture.UserId);
        redeemed.Headers.GetValues("Set-Cookie")
            .Should().Contain(c => c.StartsWith($"{SessionCookieDefaults.CookieName}=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_hostile_app_that_receives_the_challenge_token_cannot_complete_the_second_factor()
    {
        using var fixture = await ArrangeAsync(
            nameof(A_hostile_app_that_receives_the_challenge_token_cannot_complete_the_second_factor),
            enrollTotp: true);

        var redirect = await RunBrowserFlowAsync(fixture);
        var handoff = ExtractQueryParameter(redirect, "handoff")!;

        handoff.Should().NotBeNullOrWhiteSpace("the fact is vacuous if the flow produced no hand-off");
        redirect.Should().Be(Normalise($"{NativeCallbackUri}?handoff={Uri.EscapeDataString(handoff)}"),
            "an account with a second factor must produce the SAME shape of redirect as one " +
            "without — otherwise the intent itself enumerates the victim's enrolled factors");
        ExtractQueryParameter(redirect, "challengeToken").Should().BeNull();
        ExtractQueryParameter(redirect, "methods").Should().BeNull();

        using var honest = fixture.Host.CreateClient();
        var exchanged = await (await honest.PostAsJsonAsync(
                "/api/auth/oidc/native-exchange", new OidcNativeExchangeRequest(handoff, BindingVerifier)))
            .Content.ReadFromJsonAsync<LoginClientResponse>();
        exchanged!.Requires2Fa.Should().BeTrue("the fact is vacuous if no challenge was issued");
        var challengeToken = exchanged.ChallengeToken!;

        var code = CurrentTotpCode(fixture.TotpSecret!);

        using var hostile = fixture.Host.CreateClient();
        var noVerifier = await hostile.PostAsJsonAsync(
            "/api/auth/2fa/verify", new TotpLoginVerifyRequest(challengeToken, code));

        noVerifier.StatusCode.Should().Be(HttpStatusCode.Unauthorized,
            "a valid code plus a stolen challenge token is still not a sign-in");

        using var hostileGuessing = fixture.Host.CreateClient();
        var wrongVerifier = await hostileGuessing.PostAsJsonAsync(
            "/api/auth/2fa/verify",
            new TotpLoginVerifyRequest(challengeToken, code) { BindingVerifier = "not-the-verifier" });

        wrongVerifier.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await wrongVerifier.Content.ReadFromJsonAsync<ProblemDetails>())!.Detail
            .Should().Be("challenge_expired",
                "identical wire detail for every cause; the attacker gets no oracle and the true " +
                "reason (binding_missing / binding_mismatch) is in the audit only");

        using var realApp = fixture.Host.CreateClient();
        var completed = await realApp.PostAsJsonAsync(
            "/api/auth/2fa/verify",
            new TotpLoginVerifyRequest(challengeToken, CurrentTotpCode(fixture.TotpSecret!))
            {
                BindingVerifier = BindingVerifier,
            });

        completed.StatusCode.Should().Be(HttpStatusCode.OK,
            "the attacker's attempts must not have consumed the victim's challenge either — " +
            "the binding is checked on a Peek, BEFORE any attempt is spent");
    }

    [Fact]
    public async Task The_verifier_never_appears_in_the_redirect_the_intent_delivers()
    {
        using var fixture = await ArrangeAsync(nameof(The_verifier_never_appears_in_the_redirect_the_intent_delivers));

        var redirect = await RunBrowserFlowAsync(fixture);

        redirect.Should().NotContain(BindingVerifier,
            "the pre-image must never be echoed back — it is the ONE value the interceptor cannot " +
            "have, and a debugging echo would silently void the whole transport choice");
        redirect.Should().NotContain(SessionCookieDefaults.CookieName,
            "and no session token may travel in the URI either");
    }

    private static async Task<string> RunBrowserFlowAsync(NativeFlowFixture fixture)
    {
        using var browser = fixture.Host.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
        });

        var startResponse = await browser.GetAsync(
            $"/api/auth/oidc/start?providerId={fixture.ProviderId:D}&client=native&bindingChallenge={Uri.EscapeDataString(BindingChallenge)}");
        startResponse.StatusCode.Should().Be(HttpStatusCode.Found);

        var state = ExtractQueryParameter(startResponse.Headers.Location!.ToString(), "state");
        using var callbackRequest = new HttpRequestMessage(
            HttpMethod.Get,
            $"/api/auth/oidc/callback?code=test-authcode&state={Uri.EscapeDataString(state!)}");
        callbackRequest.Headers.Add("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
        var callbackResponse = await browser.SendAsync(callbackRequest);

        callbackResponse.StatusCode.Should().Be(HttpStatusCode.Found);
        return RedirectLocation(callbackResponse);
    }

    private static string RedirectLocation(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Location", out var values)
            ? values.Single()
            : throw new InvalidOperationException("The response carries no Location header.");

    private static string Normalise(string uri) => new Uri(uri).ToString();

    private string CurrentTotpCode(string secret) =>
        new OtpNet.Totp(OtpNet.Base32Encoding.ToBytes(secret), step: 30, OtpNet.OtpHashMode.Sha1, totpSize: 6)
            .ComputeTotp(factory.Clock.UtcNow.UtcDateTime);

    private sealed record NativeFlowFixture(
        Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> Host,
        Guid ProviderId,
        Guid UserId,
        string? TotpSecret)
        : IDisposable
    {
        public void Dispose() => Host.Dispose();
    }

    private async Task<NativeFlowFixture> ArrangeAsync(string tag, bool enrollTotp = false)
    {
        var oidcSubject = $"oidc-intercept-{tag}-{Guid.NewGuid():N}";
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
            $"intercept-admin-{Guid.NewGuid():N}", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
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
                }));
        putResponse.EnsureSuccessStatusCode();

        var providers = await adminClient.GetFromJsonAsync<IReadOnlyCollection<OidcProviderSummaryResponse>>(
            "/api/auth/oidc/providers");
        var providerId = providers!.Single(p => p.Name == "Authentik").Id;

        var userId = await factory.CreateUserAsync($"intercept-user-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId);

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
