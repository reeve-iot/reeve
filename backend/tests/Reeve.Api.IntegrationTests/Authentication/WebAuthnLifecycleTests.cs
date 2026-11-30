using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Fido2NetLib;
using AwesomeAssertions;
using AssertionOptions = Fido2NetLib.AssertionOptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Authentication;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using OtpNet;
using static Reeve.Api.IntegrationTests.Authentication.StepUpTestHelpers;

namespace Reeve.Api.IntegrationTests.Authentication;

[Collection("IntegrationTests")]
public sealed class WebAuthnLifecycleTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private const string TestPassword = "WebAuthnTest!88";
    private static readonly Guid DefaultUserId = Guid.Parse("4f2ce8f8-6d42-4f57-a0f5-a0eb326af41e");

    public WebAuthnLifecycleTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        TestAuthHandler.UserId = DefaultUserId;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
        factory.SeedHouseholdMemberAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        TestAuthHandler.UserId = DefaultUserId;
    }

    private static string NewVerifier() =>
        Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32))
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');

    private async Task<(Guid userId, string userName)> ArrangeUserWithSessionAsync(string? userName = null)
    {
        var name = userName ?? $"webauthn-user-{Guid.NewGuid():N}";
        var (userId, _, _) = await factory.CreateUserWithPasswordAsync(name, SeedIds.HouseholdMemberRoleId, TestPassword);
        TestAuthHandler.UserId = userId;
        return (userId, name);
    }

    private async Task<string> MintAddFactorTokenAsync(Guid userId)
    {
        var codes = await factory.MintBackupCodesAsync(userId);
        return await client.MintStepUpTokenAsync("add_factor", codes[0]);
    }

    private async Task<UserWebAuthnCredential> SeedCredentialAsync(Guid userId, string friendlyName = "Test Key")
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        var credentialId = new byte[64];
        new Random(Guid.NewGuid().GetHashCode()).NextBytes(credentialId);
        var publicKey = new byte[77];
        new Random(Guid.NewGuid().GetHashCode()).NextBytes(publicKey);

        var entity = UserWebAuthnCredential.Create(
            id: Guid.NewGuid(),
            userId: userId,
            credentialId: credentialId,
            publicKey: publicKey,
            signCount: 0,
            aaGuid: Guid.NewGuid(),
            transports: new[] { "usb" },
            friendlyName: friendlyName,
            attestationFormat: "none",
            userVerified: false,
            createdAtUtc: DateTimeOffset.UtcNow);

        db.UserWebAuthnCredentials.Add(entity);
        await db.SaveChangesAsync();
        return entity;
    }

    private async Task<string> MintRevokeTokenAsync(Guid userId)
    {
        var previous = TestAuthHandler.UserId;
        TestAuthHandler.UserId = userId;
        try
        {
            var codes = await factory.MintBackupCodesAsync(userId);
            using var stepUpClient = factory.CreateClient();
            return await stepUpClient.MintStepUpTokenAsync("revoke_credential", codes[0]);
        }
        finally
        {
            TestAuthHandler.UserId = previous;
        }
    }

    private async Task<Guid> ArrangeAdminUserAsync()
    {
        var adminId = await factory.CreateUserAsync($"admin-{Guid.NewGuid():N}", SeedIds.AdministratorRoleId);
        TestAuthHandler.UserId = adminId;
        return adminId;
    }

    private async Task EnrollTotpAsync(Guid userId)
    {
        TestAuthHandler.UserId = userId;
        var userClient = factory.CreateClient();

        var stepUpToken = await userClient.MintStepUpTokenWithPasswordAsync("add_factor", TestPassword);

        var enrollResp = await userClient.PostAsJsonAsync("/api/users/me/2fa/enroll", new { stepUpToken });
        enrollResp.EnsureSuccessStatusCode();
        var payload = await enrollResp.Content.ReadFromJsonAsync<TotpEnrollClientResponse>();
        var secretBytes = Base32Encoding.ToBytes(payload!.Secret);
        var code = new Totp(secretBytes, step: 30, OtpHashMode.Sha1, totpSize: 6)
            .ComputeTotp(factory.Clock.UtcNow.UtcDateTime);
        var verifyResp = await userClient.PostAsJsonAsync(
            "/api/users/me/2fa/verify-enrollment",
            new TotpVerifyEnrollmentRequest(code) { StepUpToken = stepUpToken });
        verifyResp.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task BeginEnrollment_returns_200_with_valid_options_json()
    {
        var (userId, _) = await ArrangeUserWithSessionAsync();

        var resp = await client.PostAsJsonAsync(
            "/api/users/me/2fa/webauthn/begin-enrollment",
            new WebAuthnBeginEnrollmentRequest("Test Security Key")
            {
                StepUpToken = await MintAddFactorTokenAsync(userId),
            });

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await resp.Content.ReadFromJsonAsync<WebAuthnBeginEnrollmentResponse>();
        body.Should().NotBeNull();
        body!.ChallengeToken.Should().NotBeNullOrEmpty("challenge token must be present");
        body.OptionsJson.Should().NotBeNullOrEmpty("options JSON must be present");

        var options = CredentialCreateOptions.FromJson(body.OptionsJson);
        options.Rp.Id.Should().Be("localhost", "RP ID must be the configured value");
        options.Rp.Name.Should().Be("Reeve Integration Tests");
        options.Challenge.Should().NotBeNullOrEmpty("challenge must be present");
        options.User.Should().NotBeNull();
        options.PubKeyCredParams.Should().NotBeEmpty("at least one algorithm must be listed");
    }

    [Fact]
    public async Task BeginEnrollment_rpid_equals_configured_not_request_host()
    {
        var (userId, _) = await ArrangeUserWithSessionAsync();

        var request = new HttpRequestMessage(HttpMethod.Post, "/api/users/me/2fa/webauthn/begin-enrollment")
        {
            Content = JsonContent.Create(new WebAuthnBeginEnrollmentRequest("Relying Party Test Key")
            {
                StepUpToken = await MintAddFactorTokenAsync(userId),
            })
        };
        request.Headers.Host = "evil-attacker.example.com";

        var resp = await client.SendAsync(request);
        resp.StatusCode.Should().Be(HttpStatusCode.OK);

        var body = await resp.Content.ReadFromJsonAsync<WebAuthnBeginEnrollmentResponse>();
        var options = CredentialCreateOptions.FromJson(body!.OptionsJson);
        options.Rp.Id.Should().Be("localhost",
            "RP ID must come from WebAuthnOptions.RpId, not from the request Host header");
    }

    [Fact]
    public async Task BeginEnrollment_excludes_existing_active_credentials()
    {
        var (userId, _) = await ArrangeUserWithSessionAsync();
        var cred = await SeedCredentialAsync(userId, "Existing Key");

        var resp = await client.PostAsJsonAsync(
            "/api/users/me/2fa/webauthn/begin-enrollment",
            new WebAuthnBeginEnrollmentRequest("New Key")
            {
                StepUpToken = await MintAddFactorTokenAsync(userId),
            });

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await resp.Content.ReadFromJsonAsync<WebAuthnBeginEnrollmentResponse>();
        var options = CredentialCreateOptions.FromJson(body!.OptionsJson);

        options.ExcludeCredentials.Should().NotBeEmpty(
            "existing active credentials must be excluded to prevent re-registration");
    }

    [Fact]
    public async Task BeginEnrollment_empty_friendly_name_returns_400()
    {
        var (userId, _) = await ArrangeUserWithSessionAsync();

        var resp = await client.PostAsJsonAsync(
            "/api/users/me/2fa/webauthn/begin-enrollment",
            new WebAuthnBeginEnrollmentRequest("")
            {
                StepUpToken = await MintAddFactorTokenAsync(userId),
            });

        resp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task BeginEnrollment_unauthenticated_returns_401()
    {
        TestAuthHandler.UserId = Guid.Empty;
        var anonClient = factory.CreateClient();

        var resp = await anonClient.PostAsJsonAsync(
            "/api/users/me/2fa/webauthn/begin-enrollment",
            new WebAuthnBeginEnrollmentRequest("My Key"));

        resp.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task MultiCredential_list_returns_all_active_credentials()
    {
        var (userId, _) = await ArrangeUserWithSessionAsync();
        var cred1 = await SeedCredentialAsync(userId, "Security Key 1");
        var cred2 = await SeedCredentialAsync(userId, "Security Key 2");
        var cred3 = await SeedCredentialAsync(userId, "Touch ID MacBook");

        var resp = await client.GetAsync("/api/users/me/2fa/webauthn/credentials");

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var credentials = await resp.Content.ReadFromJsonAsync<List<WebAuthnCredentialResponse>>();
        credentials.Should().HaveCount(3, "all three active credentials must be returned");
        credentials!.Select(c => c.FriendlyName).Should().Contain(
            new[] { "Security Key 1", "Security Key 2", "Touch ID MacBook" });
    }

    [Fact]
    public async Task MultiCredential_begin_enrollment_excludes_all_active()
    {
        var (userId, _) = await ArrangeUserWithSessionAsync();
        await SeedCredentialAsync(userId, "Key A");
        await SeedCredentialAsync(userId, "Key B");

        var resp = await client.PostAsJsonAsync(
            "/api/users/me/2fa/webauthn/begin-enrollment",
            new WebAuthnBeginEnrollmentRequest("Key C")
            {
                StepUpToken = await MintAddFactorTokenAsync(userId),
            });

        var body = await resp.Content.ReadFromJsonAsync<WebAuthnBeginEnrollmentResponse>();
        var options = CredentialCreateOptions.FromJson(body!.OptionsJson);
        options.ExcludeCredentials.Should().HaveCount(2,
            "both active credentials must appear in excludeCredentials");
    }

    [Fact]
    public async Task MethodChooser_totp_and_webauthn_gives_all_three_methods()
    {
        var userName = $"mfa-full-{Guid.NewGuid():N}";
        var (userId, name) = await ArrangeUserWithSessionAsync(userName);
        await EnrollTotpAsync(userId);
        await SeedCredentialAsync(userId, "Security Key");

        TestAuthHandler.UserId = userId;

        var loginClient = factory.CreateClient();
        var loginResp = await loginClient.PostAsJsonAsync("/api/auth/login",
            new LoginRequest(name, TestPassword) { BindingVerifier = NewVerifier() });

        loginResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await loginResp.Content.ReadFromJsonAsync<LoginClientResponse>();
        payload.Should().NotBeNull();
        payload!.Requires2Fa.Should().BeTrue("2FA is required (TOTP enrolled + WebAuthn credential)");
        payload.AvailableMethods.Should().NotBeNull();
        payload.AvailableMethods.Should().BeEquivalentTo(
            new[] { "totp", "webauthn", "backup_code" },
            options => options.WithStrictOrdering(),
            "TOTP + WebAuthn → ordered [totp, webauthn, backup_code]");
    }

    [Fact]
    public async Task MethodChooser_webauthn_only_without_codes_gives_webauthn()
    {
        var userName = $"mfa-webauthn-only-{Guid.NewGuid():N}";
        var (userId, name) = await ArrangeUserWithSessionAsync(userName);
        await SeedCredentialAsync(userId, "Solo Key");

        var loginClient = factory.CreateClient();
        var loginResp = await loginClient.PostAsJsonAsync("/api/auth/login",
            new LoginRequest(name, TestPassword) { BindingVerifier = NewVerifier() });

        loginResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await loginResp.Content.ReadFromJsonAsync<LoginClientResponse>();
        payload!.Requires2Fa.Should().BeTrue();
        payload.AvailableMethods.Should().BeEquivalentTo(
            new[] { "webauthn" },
            options => options.WithStrictOrdering(),
            "a passkey holding no redeemable codes gets only ['webauthn']");
    }

    [Fact]
    public async Task MethodChooser_webauthn_only_with_codes_offers_backup_code()
    {
        var userName = $"mfa-webauthn-codes-{Guid.NewGuid():N}";
        var (userId, name) = await ArrangeUserWithSessionAsync(userName);
        await SeedCredentialAsync(userId, "Solo Key");
        await factory.MintBackupCodesAsync(userId);

        var loginClient = factory.CreateClient();
        var loginResp = await loginClient.PostAsJsonAsync("/api/auth/login",
            new LoginRequest(name, TestPassword) { BindingVerifier = NewVerifier() });

        loginResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await loginResp.Content.ReadFromJsonAsync<LoginClientResponse>();
        payload!.Requires2Fa.Should().BeTrue();
        payload.AvailableMethods.Should().BeEquivalentTo(
            new[] { "webauthn", "backup_code" },
            options => options.WithStrictOrdering(),
            "passkey-only WITH codes → ordered [webauthn, backup_code]");
    }

    [Fact]
    public async Task A_passkey_only_user_can_complete_the_2fa_gate_with_a_backup_code()
    {
        var userName = $"mfa-webauthn-redeem-{Guid.NewGuid():N}";
        var (userId, name) = await ArrangeUserWithSessionAsync(userName);
        await SeedCredentialAsync(userId, "Solo Key");
        var codes = await factory.MintBackupCodesAsync(userId);

        var loginClient = factory.CreateClient();
        var verifier = NewVerifier();
        var loginResp = await loginClient.PostAsJsonAsync("/api/auth/login",
            new LoginRequest(name, TestPassword) { BindingVerifier = verifier });
        var payload = await loginResp.Content.ReadFromJsonAsync<LoginClientResponse>();

        var verifyResp = await loginClient.PostAsJsonAsync("/api/auth/2fa/verify",
            new TotpLoginVerifyRequest(payload!.ChallengeToken!, null, codes[0]) { BindingVerifier = verifier });

        verifyResp.StatusCode.Should().Be(HttpStatusCode.OK,
            "a passkey-only account must be able to recover with a backup code");
    }

    [Fact]
    public async Task MethodChooser_totp_only_gives_totp_and_backup_code()
    {
        var userName = $"mfa-totp-only-{Guid.NewGuid():N}";
        var (userId, name) = await ArrangeUserWithSessionAsync(userName);
        await EnrollTotpAsync(userId);

        var loginClient = factory.CreateClient();
        var loginResp = await loginClient.PostAsJsonAsync("/api/auth/login",
            new LoginRequest(name, TestPassword) { BindingVerifier = NewVerifier() });

        loginResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await loginResp.Content.ReadFromJsonAsync<LoginClientResponse>();
        payload!.Requires2Fa.Should().BeTrue();
        payload.AvailableMethods.Should().BeEquivalentTo(
            new[] { "totp", "backup_code" },
            options => options.WithStrictOrdering(),
            "TOTP-only user gets ['totp', 'backup_code']");
    }

    [Fact]
    public async Task MethodChooser_no_2fa_gives_null_available_methods()
    {
        var userName = $"mfa-none-{Guid.NewGuid():N}";
        var (userId, name) = await ArrangeUserWithSessionAsync(userName);

        var loginClient = factory.CreateClient();
        var loginResp = await loginClient.PostAsJsonAsync("/api/auth/login",
            new LoginRequest(name, TestPassword));

        loginResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await loginResp.Content.ReadFromJsonAsync<LoginClientResponse>();
        payload!.Requires2Fa.Should().BeFalse("no 2FA enrolled → no challenge required");
        payload.User.Should().NotBeNull("session should be issued directly");
    }

    [Fact]
    public async Task ListCredentials_excludes_revoked_credential()
    {
        var (userId, _) = await ArrangeUserWithSessionAsync();
        var active = await SeedCredentialAsync(userId, "Active Key");
        var revokedCred = await SeedCredentialAsync(userId, "Old Key");

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var entity = await db.UserWebAuthnCredentials.SingleAsync(c => c.Id == revokedCred.Id);
            entity.Revoke(DateTimeOffset.UtcNow);
            await db.SaveChangesAsync();
        }

        var resp = await client.GetAsync("/api/users/me/2fa/webauthn/credentials");
        resp.StatusCode.Should().Be(HttpStatusCode.OK);

        var credentials = await resp.Content.ReadFromJsonAsync<List<WebAuthnCredentialResponse>>();
        credentials.Should().HaveCount(1, "only active credentials must be listed");
        credentials![0].Id.Should().Be(active.Id);
        credentials[0].FriendlyName.Should().Be("Active Key");
    }

    [Fact]
    public async Task ListCredentials_empty_when_no_credentials()
    {
        var (userId, _) = await ArrangeUserWithSessionAsync();

        var resp = await client.GetAsync("/api/users/me/2fa/webauthn/credentials");
        resp.StatusCode.Should().Be(HttpStatusCode.OK);

        var credentials = await resp.Content.ReadFromJsonAsync<List<WebAuthnCredentialResponse>>();
        credentials.Should().BeEmpty("user has no credentials yet");
    }

    [Fact]
    public async Task ListCredentials_does_not_include_other_users_credentials()
    {
        var (userId1, _) = await ArrangeUserWithSessionAsync();
        await SeedCredentialAsync(userId1, "User1 Key");

        var (userId2, _) = await ArrangeUserWithSessionAsync();
        await SeedCredentialAsync(userId2, "User2 Key");

        TestAuthHandler.UserId = userId2;
        var resp = await client.GetAsync("/api/users/me/2fa/webauthn/credentials");
        var credentials = await resp.Content.ReadFromJsonAsync<List<WebAuthnCredentialResponse>>();

        credentials.Should().HaveCount(1);
        credentials![0].FriendlyName.Should().Be("User2 Key",
            "user must only see their own credentials, not another user's");
    }

    [Fact]
    public async Task RevokeCredential_correct_password_returns_204()
    {
        var (userId, _) = await ArrangeUserWithSessionAsync();
        var cred = await SeedCredentialAsync(userId, "Key to Revoke");

        var stepUpToken = await MintRevokeTokenAsync(userId);

        var resp = await client.SendAsync(new HttpRequestMessage(HttpMethod.Delete,
            $"/api/users/me/2fa/webauthn/credentials/{cred.Id}")
        {
            Content = JsonContent.Create(
                new WebAuthnRevokeCredentialRequest(TestPassword) { StepUpToken = stepUpToken })
        });

        resp.StatusCode.Should().Be(HttpStatusCode.NoContent,
            "correct password → 204, now alongside a step-up token");
    }

    [Fact]
    public async Task RevokeCredential_marks_credential_revoked_in_db()
    {
        var (userId, _) = await ArrangeUserWithSessionAsync();
        var cred = await SeedCredentialAsync(userId, "Key to Revoke");
        var stepUpToken = await MintRevokeTokenAsync(userId);

        await client.SendAsync(new HttpRequestMessage(HttpMethod.Delete,
            $"/api/users/me/2fa/webauthn/credentials/{cred.Id}")
        {
            Content = JsonContent.Create(
                new WebAuthnRevokeCredentialRequest(TestPassword) { StepUpToken = stepUpToken })
        });

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var entity = await db.UserWebAuthnCredentials.SingleAsync(c => c.Id == cred.Id);
        entity.IsRevoked.Should().BeTrue("revoked credential must have RevokedAtUtc set");
        entity.RevokedAtUtc.Should().NotBeNull();
    }

    [Fact]
    public async Task RevokeCredential_emits_revoked_audit_entry()
    {
        var (userId, _) = await ArrangeUserWithSessionAsync();
        var cred = await SeedCredentialAsync(userId, "Audit Key");
        var stepUpToken = await MintRevokeTokenAsync(userId);

        await client.SendAsync(new HttpRequestMessage(HttpMethod.Delete,
            $"/api/users/me/2fa/webauthn/credentials/{cred.Id}")
        {
            Content = JsonContent.Create(
                new WebAuthnRevokeCredentialRequest(TestPassword) { StepUpToken = stepUpToken })
        });

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var auditEntry = await db.AuditEntries
            .AsNoTracking()
            .FirstOrDefaultAsync(e => e.EventType == "auth.webauthn.revoked" && e.UserId == userId);

        auditEntry.Should().NotBeNull("auth.webauthn.revoked audit must be emitted");
    }

    [Fact]
    public async Task RevokeCredential_wrong_password_returns_401()
    {
        var (userId, _) = await ArrangeUserWithSessionAsync();
        var cred = await SeedCredentialAsync(userId, "Key to Try");

        var stepUpToken = await MintRevokeTokenAsync(userId);

        var resp = await client.SendAsync(new HttpRequestMessage(HttpMethod.Delete,
            $"/api/users/me/2fa/webauthn/credentials/{cred.Id}")
        {
            Content = JsonContent.Create(
                new WebAuthnRevokeCredentialRequest("WrongPassword!99") { StepUpToken = stepUpToken })
        });

        resp.StatusCode.Should().Be(HttpStatusCode.Unauthorized, "wrong password → 401");
    }

    [Fact]
    public async Task RevokeCredential_missing_password_returns_400()
    {
        var (userId, _) = await ArrangeUserWithSessionAsync();
        var cred = await SeedCredentialAsync(userId, "Key to Try");

        var stepUpToken = await MintRevokeTokenAsync(userId);

        var resp = await client.SendAsync(new HttpRequestMessage(HttpMethod.Delete,
            $"/api/users/me/2fa/webauthn/credentials/{cred.Id}")
        {
            Content = JsonContent.Create(
                new WebAuthnRevokeCredentialRequest("") { StepUpToken = stepUpToken })
        });

        resp.StatusCode.Should().Be(HttpStatusCode.BadRequest, "missing password → 400");
        (await resp.ReadDetailAsync()).Should().Be("current_password_required",
            "the refusal must be the password gate, not the step-up gate above it");
    }

    [Fact]
    public async Task RevokeCredential_nonexistent_id_returns_404()
    {
        var (userId, _) = await ArrangeUserWithSessionAsync();
        var stepUpToken = await MintRevokeTokenAsync(userId);

        var resp = await client.SendAsync(new HttpRequestMessage(HttpMethod.Delete,
            $"/api/users/me/2fa/webauthn/credentials/{Guid.NewGuid()}")
        {
            Content = JsonContent.Create(
                new WebAuthnRevokeCredentialRequest(TestPassword) { StepUpToken = stepUpToken })
        });

        resp.StatusCode.Should().Be(HttpStatusCode.NotFound, "non-existent credential → 404");
    }

    [Fact]
    public async Task RevokeCredential_cannot_revoke_other_users_credential()
    {
        var (userId1, _) = await ArrangeUserWithSessionAsync();
        var cred1 = await SeedCredentialAsync(userId1, "User1 Key");

        var (userId2, _) = await ArrangeUserWithSessionAsync();

        TestAuthHandler.UserId = userId2;
        var stepUpToken = await MintRevokeTokenAsync(userId2);
        TestAuthHandler.UserId = userId2;
        var resp = await client.SendAsync(new HttpRequestMessage(HttpMethod.Delete,
            $"/api/users/me/2fa/webauthn/credentials/{cred1.Id}")
        {
            Content = JsonContent.Create(
                new WebAuthnRevokeCredentialRequest(TestPassword) { StepUpToken = stepUpToken })
        });

        new[] { HttpStatusCode.NotFound, HttpStatusCode.Unauthorized }
            .Should().Contain(resp.StatusCode, "cross-user credential revocation must be rejected");
    }

    [Fact]
    public async Task BeginAssertion_excludes_revoked_credentials_from_allow_list()
    {
        var userName = $"revoke-assert-{Guid.NewGuid():N}";
        var (userId, name) = await ArrangeUserWithSessionAsync(userName);
        var activeKey = await SeedCredentialAsync(userId, "Active Key");
        var revokedKey = await SeedCredentialAsync(userId, "Old Key");

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var entity = await db.UserWebAuthnCredentials.SingleAsync(c => c.Id == revokedKey.Id);
            entity.Revoke(DateTimeOffset.UtcNow);
            await db.SaveChangesAsync();
        }

        var loginClient = factory.CreateClient();
        var verifier = NewVerifier();
        var loginResp = await loginClient.PostAsJsonAsync(
            "/api/auth/login",
            new LoginRequest(name, TestPassword) { BindingVerifier = verifier });
        loginResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var loginBody = await loginResp.Content.ReadFromJsonAsync<LoginClientResponse>();
        loginBody!.Requires2Fa.Should().BeTrue("user has active WebAuthn credential");
        var challengeToken = loginBody.ChallengeToken!;

        var beginResp = await loginClient.PostAsJsonAsync(
            "/api/auth/2fa/webauthn/begin-assertion",
            new WebAuthnBeginAssertionRequest(challengeToken) { BindingVerifier = verifier });

        beginResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var beginBody = await beginResp.Content.ReadFromJsonAsync<WebAuthnBeginAssertionResponse>();
        beginBody.Should().NotBeNull();
        beginBody!.OptionsJson.Should().NotBeNullOrEmpty();

        var assertionOptions = AssertionOptions.FromJson(beginBody.OptionsJson);
        assertionOptions.AllowCredentials.Should().HaveCount(1,
            "only active (non-revoked) credentials must appear in allowCredentials");
    }

    [Fact]
    public async Task BeginAssertion_missing_challenge_token_returns_400()
    {
        var loginClient = factory.CreateClient();

        var resp = await loginClient.PostAsJsonAsync(
            "/api/auth/2fa/webauthn/begin-assertion",
            new WebAuthnBeginAssertionRequest(""));

        resp.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "missing/empty challenge token must return 400");
    }

    [Fact]
    public async Task BeginAssertion_invalid_challenge_token_returns_401()
    {
        var loginClient = factory.CreateClient();

        var resp = await loginClient.PostAsJsonAsync(
            "/api/auth/2fa/webauthn/begin-assertion",
            new WebAuthnBeginAssertionRequest("invalid-token-xyz"));

        new[] { HttpStatusCode.Unauthorized, HttpStatusCode.BadRequest }
            .Should().Contain(resp.StatusCode, "invalid challenge token must be rejected");
    }

    [Fact]
    public async Task RenameCredential_returns_200_with_updated_name()
    {
        var (userId, _) = await ArrangeUserWithSessionAsync();
        var cred = await SeedCredentialAsync(userId, "Old Name");

        var resp = await client.PatchAsJsonAsync(
            $"/api/users/me/2fa/webauthn/credentials/{cred.Id}",
            new WebAuthnRenameCredentialRequest("New Name"));

        resp.StatusCode.Should().Be(HttpStatusCode.OK, "rename → 200 OK");
        var body = await resp.Content.ReadFromJsonAsync<WebAuthnCredentialResponse>();
        body!.FriendlyName.Should().Be("New Name");
        body.Id.Should().Be(cred.Id);
    }

    [Fact]
    public async Task RenameCredential_persists_to_database()
    {
        var (userId, _) = await ArrangeUserWithSessionAsync();
        var cred = await SeedCredentialAsync(userId, "Original Name");

        await client.PatchAsJsonAsync(
            $"/api/users/me/2fa/webauthn/credentials/{cred.Id}",
            new WebAuthnRenameCredentialRequest("Renamed Key"));

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var entity = await db.UserWebAuthnCredentials.SingleAsync(c => c.Id == cred.Id);
        entity.FriendlyName.Should().Be("Renamed Key", "name change must be persisted");
    }

    [Fact]
    public async Task RenameCredential_empty_name_returns_400()
    {
        var (userId, _) = await ArrangeUserWithSessionAsync();
        var cred = await SeedCredentialAsync(userId, "Valid Name");

        var resp = await client.PatchAsJsonAsync(
            $"/api/users/me/2fa/webauthn/credentials/{cred.Id}",
            new WebAuthnRenameCredentialRequest(""));

        resp.StatusCode.Should().Be(HttpStatusCode.BadRequest, "empty name → 400");
    }

    [Fact]
    public async Task RenameCredential_nonexistent_id_returns_404()
    {
        var (userId, _) = await ArrangeUserWithSessionAsync();

        var resp = await client.PatchAsJsonAsync(
            $"/api/users/me/2fa/webauthn/credentials/{Guid.NewGuid()}",
            new WebAuthnRenameCredentialRequest("New Name"));

        resp.StatusCode.Should().Be(HttpStatusCode.NotFound, "non-existent credential → 404");
    }

    [Fact]
    public async Task AdminClear_removes_all_active_credentials_and_returns_count()
    {
        var (targetUserId, _) = await ArrangeUserWithSessionAsync();
        await SeedCredentialAsync(targetUserId, "Key A");
        await SeedCredentialAsync(targetUserId, "Key B");
        await SeedCredentialAsync(targetUserId, "Key C");

        await ArrangeAdminUserAsync();

        var resp = await client.PostAsync($"/api/admin/users/{targetUserId}/webauthn/clear", null);

        resp.StatusCode.Should().Be(HttpStatusCode.OK, "admin clear → 200 with count");
        var body = await resp.Content.ReadFromJsonAsync<AdminClearWebAuthnResponse>();
        body!.RevokedCount.Should().Be(3, "all 3 active credentials must be revoked");
    }

    [Fact]
    public async Task AdminClear_all_credentials_become_revoked_in_db()
    {
        var (targetUserId, _) = await ArrangeUserWithSessionAsync();
        await SeedCredentialAsync(targetUserId, "Key 1");
        await SeedCredentialAsync(targetUserId, "Key 2");

        await ArrangeAdminUserAsync();
        await client.PostAsync($"/api/admin/users/{targetUserId}/webauthn/clear", null);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var anyActive = await db.UserWebAuthnCredentials
            .AnyAsync(c => c.UserId == targetUserId && c.RevokedAtUtc == null);
        anyActive.Should().BeFalse("all credentials must be revoked after admin clear");
    }

    [Fact]
    public async Task AdminClear_emits_admin_cleared_audit()
    {
        var (targetUserId, _) = await ArrangeUserWithSessionAsync();
        await SeedCredentialAsync(targetUserId, "Key to Clear");

        var adminId = await ArrangeAdminUserAsync();
        await client.PostAsync($"/api/admin/users/{targetUserId}/webauthn/clear", null);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var entry = await db.AuditEntries
            .AsNoTracking()
            .FirstOrDefaultAsync(e => e.EventType == "auth.webauthn.admin-cleared" && e.UserId == adminId);

        entry.Should().NotBeNull("auth.webauthn.admin-cleared audit entry must be emitted");
    }

    [Fact]
    public async Task AdminClear_non_admin_returns_403()
    {
        var (targetUserId, _) = await ArrangeUserWithSessionAsync();
        await SeedCredentialAsync(targetUserId, "Key");

        var nonAdminId = await factory.CreateUserAsync($"nonadmin-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = nonAdminId;

        var resp = await client.PostAsync($"/api/admin/users/{targetUserId}/webauthn/clear", null);

        resp.StatusCode.Should().Be(HttpStatusCode.Forbidden, "non-admin → 403");
    }

    [Fact]
    public async Task AdminClear_unknown_user_returns_404()
    {
        await ArrangeAdminUserAsync();

        var resp = await client.PostAsync($"/api/admin/users/{Guid.NewGuid()}/webauthn/clear", null);

        resp.StatusCode.Should().Be(HttpStatusCode.NotFound, "unknown user → 404");
    }

    [Fact]
    public async Task AdminClear_idempotent_when_no_active_credentials()
    {
        var (targetUserId, _) = await ArrangeUserWithSessionAsync();

        await ArrangeAdminUserAsync();
        var resp = await client.PostAsync($"/api/admin/users/{targetUserId}/webauthn/clear", null);

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await resp.Content.ReadFromJsonAsync<AdminClearWebAuthnResponse>();
        body!.RevokedCount.Should().Be(0, "idempotent with 0 count when no active credentials");
    }

    [Fact]
    public async Task AdminClear_via_generic_route_returns_204()
    {
        var (targetUserId, _) = await ArrangeUserWithSessionAsync();
        await SeedCredentialAsync(targetUserId, "Key for Generic Clear");

        await ArrangeAdminUserAsync();
        var resp = await client.PostAsync($"/api/admin/users/{targetUserId}/credentials/webauthn/clear", null);

        resp.StatusCode.Should().Be(HttpStatusCode.NoContent,
            "the generic credential clear route returns 204 for the webauthn method");
    }

    [Fact]
    public async Task VerifyAssertion_missing_challenge_token_returns_400()
    {
        var loginClient = factory.CreateClient();

        var resp = await loginClient.PostAsJsonAsync(
            "/api/auth/2fa/webauthn/verify-assertion",
            new WebAuthnVerifyAssertionRequest("", "{}"));

        resp.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "missing challenge token → 400 (not 401 or 429)");
    }

    [Fact]
    public async Task VerifyAssertion_missing_assertion_response_returns_400()
    {
        var loginClient = factory.CreateClient();

        var resp = await loginClient.PostAsJsonAsync(
            "/api/auth/2fa/webauthn/verify-assertion",
            new WebAuthnVerifyAssertionRequest("some-token", ""));

        resp.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "missing assertion response → 400");
    }

    [Fact]
    public async Task VerifyAssertion_invalid_token_returns_401()
    {
        var loginClient = factory.CreateClient();

        var resp = await loginClient.PostAsJsonAsync(
            "/api/auth/2fa/webauthn/verify-assertion",
            new WebAuthnVerifyAssertionRequest("invalid-token-12345", "{}"));

        new[] { HttpStatusCode.Unauthorized, HttpStatusCode.BadRequest }
            .Should().Contain(resp.StatusCode, "invalid challenge token must be 401 or 400 (not 500)");
    }

    [Fact]
    public async Task FinishEnrollment_missing_challenge_token_returns_400()
    {
        var (userId, _) = await ArrangeUserWithSessionAsync();

        var resp = await client.PostAsJsonAsync(
            "/api/users/me/2fa/webauthn/finish-enrollment",
            new WebAuthnFinishEnrollmentRequest("", "{}")
            {
                StepUpToken = await MintAddFactorTokenAsync(userId),
            });

        resp.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "missing challenge token → 400");
    }

    [Fact]
    public async Task FinishEnrollment_missing_attestation_response_returns_400()
    {
        var (userId, _) = await ArrangeUserWithSessionAsync();

        var resp = await client.PostAsJsonAsync(
            "/api/users/me/2fa/webauthn/finish-enrollment",
            new WebAuthnFinishEnrollmentRequest("some-token", "")
            {
                StepUpToken = await MintAddFactorTokenAsync(userId),
            });

        resp.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "missing attestation response → 400");
    }

    [Fact]
    public async Task FinishEnrollment_invalid_token_returns_400_or_401()
    {
        var (userId, _) = await ArrangeUserWithSessionAsync();

        var resp = await client.PostAsJsonAsync(
            "/api/users/me/2fa/webauthn/finish-enrollment",
            new WebAuthnFinishEnrollmentRequest("invalid-token", "{}")
            {
                StepUpToken = await MintAddFactorTokenAsync(userId),
            });

        new[] { HttpStatusCode.BadRequest, HttpStatusCode.Unauthorized }
            .Should().Contain(resp.StatusCode, "invalid challenge token must be rejected with 400 or 401 (not 500)");
    }
}
