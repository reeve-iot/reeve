using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OtpNet;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class TwoFactorChallengeBindingApiTests(ReeveApiFactory factory)
    : IClassFixture<ReeveApiFactory>
{
    private const string TestPassword = "BindingTestPass!123";

    [Fact]
    public async Task An_attacker_challenge_replayed_from_another_browser_cannot_mint_a_session()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();

        var (_, attackerUserName, attackerSecret) = await CreateUserWithConfirmedTotpAsync(
            $"binding-attacker-{Guid.NewGuid():N}");

        using var attackerClient = factory.CreateClient();
        using var victimClient = factory.CreateClient();

        var attackerVerifier = NewVerifier();
        var loginResponse = await attackerClient.PostAsJsonAsync(
            "/api/auth/login",
            new LoginRequest(attackerUserName, TestPassword) { BindingVerifier = attackerVerifier });
        loginResponse.EnsureSuccessStatusCode();
        var challenge = await loginResponse.Content.ReadFromJsonAsync<LoginClientResponse>();
        challenge!.Requires2Fa.Should().BeTrue();
        challenge.ChallengeToken.Should().NotBeNullOrWhiteSpace();

        var attackerCode = ComputeTotp(attackerSecret);
        var verifyResponse = await victimClient.PostAsJsonAsync(
            "/api/auth/2fa/verify",
            new TotpLoginVerifyRequest(challenge.ChallengeToken!, attackerCode));

        verifyResponse.StatusCode.Should().Be(HttpStatusCode.Unauthorized,
            "a challenge may be redeemed only by the client that caused it to be minted; " +
            $"got {verifyResponse.StatusCode} with body {await verifyResponse.Content.ReadAsStringAsync()}");

        var setCookies = verifyResponse.Headers.TryGetValues("Set-Cookie", out var values)
            ? values.ToArray()
            : Array.Empty<string>();
        setCookies.Should().NotContain(
            c => c.StartsWith($"{SessionCookieDefaults.CookieName}=", StringComparison.Ordinal),
            "no session may be issued for the attacker's user id in the victim's browser");
    }

    [Fact]
    public async Task A_rejected_replay_leaves_the_real_browser_five_attempts_and_a_live_challenge()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        var (_, userName, secret) = await CreateUserWithConfirmedTotpAsync($"binding-dos-{Guid.NewGuid():N}");

        using var ownerClient = factory.CreateClient();
        using var attackerClient = factory.CreateClient();
        var verifier = NewVerifier();

        var login = await ownerClient.PostAsJsonAsync(
            "/api/auth/login",
            new LoginRequest(userName, TestPassword) { BindingVerifier = verifier });
        login.EnsureSuccessStatusCode();
        var token = (await login.Content.ReadFromJsonAsync<LoginClientResponse>())!.ChallengeToken!;

        for (var i = 0; i < 10; i++)
        {
            var refused = await attackerClient.PostAsJsonAsync(
                "/api/auth/2fa/verify",
                new TotpLoginVerifyRequest(token, "000000"));
            refused.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        var ok = await ownerClient.PostAsJsonAsync(
            "/api/auth/2fa/verify",
            new TotpLoginVerifyRequest(token, ComputeTotp(secret)) { BindingVerifier = verifier });
        ok.StatusCode.Should().Be(HttpStatusCode.OK,
            "a wrong binding is not a wrong code and must never spend the code budget");
    }

    [Fact]
    public async Task A_verify_that_omits_the_binding_verifier_entirely_is_refused()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        var (_, userName, secret) = await CreateUserWithConfirmedTotpAsync($"binding-strip-{Guid.NewGuid():N}");

        using var client = factory.CreateClient();
        var login = await client.PostAsJsonAsync(
            "/api/auth/login",
            new LoginRequest(userName, TestPassword) { BindingVerifier = NewVerifier() });
        login.EnsureSuccessStatusCode();
        var token = (await login.Content.ReadFromJsonAsync<LoginClientResponse>())!.ChallengeToken!;

        var stripped = await client.PostAsJsonAsync(
            "/api/auth/2fa/verify",
            new TotpLoginVerifyRequest(token, ComputeTotp(secret)));

        stripped.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Begin_assertion_from_another_browser_neither_starts_an_assertion_nor_leaks_the_credential_list()
    {
        var (token, _) = await ArrangeChallengeForWebAuthnUserAsync();
        using var otherBrowser = factory.CreateClient();

        var response = await otherBrowser.PostAsJsonAsync(
            "/api/auth/2fa/webauthn/begin-assertion",
            new WebAuthnBeginAssertionRequest(token));

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized,
            "begin-assertion converts a challenge token into user-specific data and must prove " +
            $"possession of the verifier; got {response.StatusCode}");
        (await response.Content.ReadAsStringAsync()).Should().NotContain("allowCredentials");
    }

    [Fact]
    public async Task Verify_assertion_from_another_browser_is_refused_before_the_single_shot_consume()
    {
        var (token, ownerVerifier) = await ArrangeChallengeForWebAuthnUserAsync();
        using var owner = factory.CreateClient();
        using var otherBrowser = factory.CreateClient();

        var begun = await owner.PostAsJsonAsync(
            "/api/auth/2fa/webauthn/begin-assertion",
            new WebAuthnBeginAssertionRequest(token) { BindingVerifier = ownerVerifier });
        begun.StatusCode.Should().Be(HttpStatusCode.OK);

        var replay = await otherBrowser.PostAsJsonAsync(
            "/api/auth/2fa/webauthn/verify-assertion",
            new WebAuthnVerifyAssertionRequest(token, WellFormedButUnknownAssertion));
        replay.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        var ownerSubmits = await owner.PostAsJsonAsync(
            "/api/auth/2fa/webauthn/verify-assertion",
            new WebAuthnVerifyAssertionRequest(token, WellFormedButUnknownAssertion) { BindingVerifier = ownerVerifier });
        (await ownerSubmits.Content.ReadAsStringAsync()).Should().NotContain("expired_challenge",
            "an unbound replay must not consume the owner's single-shot assertion challenge");
    }

    private const string WellFormedButUnknownAssertion =
        """{"id":"QUJDRA","rawId":"QUJDRA","type":"public-key","response":{"authenticatorData":"QQ","clientDataJSON":"QQ","signature":"QQ"}}""";

    private async Task<(string Token, string Verifier)> ArrangeChallengeForWebAuthnUserAsync()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();

        var userName = $"binding-webauthn-{Guid.NewGuid():N}";
        var (userId, _, _) = await factory.CreateUserWithPasswordAsync(
            userName, SeedIds.HouseholdMemberRoleId, TestPassword);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var credentialId = System.Security.Cryptography.RandomNumberGenerator.GetBytes(64);
            var publicKey = System.Security.Cryptography.RandomNumberGenerator.GetBytes(77);
            db.UserWebAuthnCredentials.Add(Reeve.Domain.Entities.UserWebAuthnCredential.Create(
                id: Guid.NewGuid(),
                userId: userId,
                credentialId: credentialId,
                publicKey: publicKey,
                signCount: 0,
                aaGuid: Guid.NewGuid(),
                transports: ["usb"],
                friendlyName: "Binding Test Key",
                attestationFormat: "none",
                userVerified: false,
                createdAtUtc: DateTimeOffset.UtcNow));
            await db.SaveChangesAsync();
        }

        using var minting = factory.CreateClient();
        var verifier = NewVerifier();
        var login = await minting.PostAsJsonAsync(
            "/api/auth/login",
            new LoginRequest(userName, TestPassword) { BindingVerifier = verifier });
        login.EnsureSuccessStatusCode();
        var body = await login.Content.ReadFromJsonAsync<LoginClientResponse>();
        body!.Requires2Fa.Should().BeTrue("an active WebAuthn credential is a second factor");
        return (body.ChallengeToken!, verifier);
    }

    private static string NewVerifier() =>
        Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32))
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');

    private string ComputeTotp(string base32Secret)
    {
        var secretBytes = Base32Encoding.ToBytes(base32Secret);
        return new Totp(secretBytes, step: 30, OtpHashMode.Sha1, totpSize: 6)
            .ComputeTotp(factory.Clock.UtcNow.UtcDateTime);
    }

    private async Task<(Guid UserId, string UserName, string Secret)> CreateUserWithConfirmedTotpAsync(string userName)
    {
        var (userId, _, _) = await factory.CreateUserWithPasswordAsync(userName, SeedIds.HouseholdMemberRoleId, TestPassword);

        using var scope = factory.Services.CreateScope();
        var totpService = scope.ServiceProvider.GetRequiredService<Reeve.Application.Authentication.ITotpService>();

        var enrollment = await totpService.BeginEnrollmentAsync(userId, cancellationToken: CancellationToken.None);
        var secretBytes = Base32Encoding.ToBytes(enrollment.Secret);
        var code = new Totp(secretBytes, step: 30, OtpHashMode.Sha1, totpSize: 6)
            .ComputeTotp(factory.Clock.UtcNow.UtcDateTime);
        await totpService.ConfirmEnrollmentAsync(userId, code, cancellationToken: CancellationToken.None);

        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var persisted = await dbContext.UserTotpEnrollments.SingleAsync(e => e.UserId == userId);
        persisted.RecordUsedStep(1L, DateTimeOffset.UtcNow.AddYears(-1));
        await dbContext.SaveChangesAsync();

        return (userId, userName, enrollment.Secret);
    }
}
