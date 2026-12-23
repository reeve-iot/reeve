using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OtpNet;
using Reeve.Application.Authentication;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using AssertionOptions = Fido2NetLib.AssertionOptions;
using static Reeve.Api.IntegrationTests.Authentication.StepUpTestHelpers;

namespace Reeve.Api.IntegrationTests.Authentication;

[Collection("IntegrationTests")]
public sealed class StepUpApiTests : IDisposable
{
    private static readonly Guid DefaultUserId = Guid.Parse("4f2ce8f8-6d42-4f57-a0f5-a0eb326af41e");

    private readonly ReeveApiFactory factory;

    public StepUpApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        TestAuthHandler.UserId = DefaultUserId;
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
        factory.SeedHouseholdMemberAsync().GetAwaiter().GetResult();
    }

    public void Dispose() => TestAuthHandler.UserId = DefaultUserId;

    [Fact]
    public async Task Begin_requires_a_session_cookie_and_refuses_a_PAT()
    {
        using var client = await ArrangePatAuthenticatedClientAsync();

        var response = await client.PostAsJsonAsync(
            "/api/users/me/step-up/begin",
            new StepUpBeginRequest("disable_2fa") { BindingVerifier = NewVerifier() });

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Verify_requires_a_session_cookie_and_refuses_a_PAT()
    {
        using var client = await ArrangePatAuthenticatedClientAsync();

        var response = await client.PostAsJsonAsync(
            "/api/users/me/step-up/verify",
            new StepUpVerifyRequest("irrelevant", BackupCode: "irrelevant") { BindingVerifier = NewVerifier() });

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_backup_code_mints_a_token_that_the_disable_door_accepts()
    {
        var arrangement = await factory.ArrangeUserWithTotpAndCodesAsync();
        using var client = arrangement.Client;
        var verifier = NewVerifier();

        var begin = await client.PostJsonAsync<StepUpBeginResponse>("/api/users/me/step-up/begin",
            new StepUpBeginRequest("disable_2fa") { BindingVerifier = verifier });
        begin.AvailableMethods.Should().Contain("backup_code");

        var verify = await client.PostJsonAsync<StepUpVerifyResponse>("/api/users/me/step-up/verify",
            new StepUpVerifyRequest(begin.ChallengeToken, BackupCode: arrangement.BackupCodes[0])
            {
                BindingVerifier = verifier
            });

        verify.StepUpToken.Should().NotBeNullOrEmpty();
        verify.ExpiresAt.Should().Be(factory.Clock.UtcNow.Add(StepUpTokenLifetime.Value));

        (await factory.RedeemAsync(verify.StepUpToken, arrangement.UserId, StepUpPurpose.DisableTwoFactor))
            .Should().BeTrue();
    }

    [Fact]
    public async Task A_totp_code_mints_a_token()
    {
        var arrangement = await factory.ArrangeUserWithTotpAndCodesAsync();
        using var client = arrangement.Client;
        var verifier = NewVerifier();

        var begin = await client.PostJsonAsync<StepUpBeginResponse>("/api/users/me/step-up/begin",
            new StepUpBeginRequest("regenerate_backup_codes") { BindingVerifier = verifier });
        begin.AvailableMethods.Should().Contain("totp");

        var verify = await client.PostJsonAsync<StepUpVerifyResponse>("/api/users/me/step-up/verify",
            new StepUpVerifyRequest(begin.ChallengeToken, Totp: factory.ComputeTotp(arrangement.Secret))
            {
                BindingVerifier = verifier
            });

        verify.StepUpToken.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task A_passkey_answers_a_step_up_challenge()
    {
        var arrangement = await factory.ArrangeUserWithPasskeyAsync();
        using var client = arrangement.Client;
        var verifier = NewVerifier();

        var begin = await client.PostJsonAsync<StepUpBeginResponse>("/api/users/me/step-up/begin",
            new StepUpBeginRequest("disable_2fa") { BindingVerifier = verifier });
        begin.AvailableMethods.Should().Contain("webauthn");

        var options = await client.PostJsonAsync<WebAuthnBeginAssertionResponse>("/api/users/me/step-up/webauthn/begin-assertion",
            new WebAuthnBeginAssertionRequest(begin.ChallengeToken) { BindingVerifier = verifier });

        AssertionOptions.FromJson(options.OptionsJson).AllowCredentials.Should().HaveCount(1);
    }

    [Fact]
    public async Task A_forged_assertion_mints_no_step_up_token()
    {
        var arrangement = await factory.ArrangeUserWithPasskeyAsync();
        using var client = arrangement.Client;
        var verifier = NewVerifier();

        var begin = await client.PostJsonAsync<StepUpBeginResponse>("/api/users/me/step-up/begin",
            new StepUpBeginRequest("disable_2fa") { BindingVerifier = verifier });
        await client.PostJsonAsync<WebAuthnBeginAssertionResponse>("/api/users/me/step-up/webauthn/begin-assertion",
            new WebAuthnBeginAssertionRequest(begin.ChallengeToken) { BindingVerifier = verifier });

        var response = await client.PostAsJsonAsync(
            "/api/users/me/step-up/webauthn/verify-assertion",
            new WebAuthnVerifyAssertionRequest(begin.ChallengeToken, "{\"id\":\"forged\",\"response\":{}}")
            {
                BindingVerifier = verifier
            });

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Begin_assertion_with_a_wrong_binding_verifier_is_refused_and_spends_no_attempt()
    {
        var arrangement = await factory.ArrangeUserWithPasskeyAsync();
        using var client = arrangement.Client;
        var verifier = NewVerifier();

        var begin = await client.PostJsonAsync<StepUpBeginResponse>("/api/users/me/step-up/begin",
            new StepUpBeginRequest("disable_2fa") { BindingVerifier = verifier });

        for (var attempt = 0; attempt < 6; attempt++)
        {
            var refused = await client.PostAsJsonAsync(
                "/api/users/me/step-up/webauthn/begin-assertion",
                new WebAuthnBeginAssertionRequest(begin.ChallengeToken) { BindingVerifier = NewVerifier() });
            refused.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        var options = await client.PostJsonAsync<WebAuthnBeginAssertionResponse>("/api/users/me/step-up/webauthn/begin-assertion",
            new WebAuthnBeginAssertionRequest(begin.ChallengeToken) { BindingVerifier = verifier });

        options.OptionsJson.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task Verify_assertion_with_a_wrong_binding_verifier_is_refused()
    {
        var arrangement = await factory.ArrangeUserWithPasskeyAsync();
        using var client = arrangement.Client;
        var verifier = NewVerifier();

        var begin = await client.PostJsonAsync<StepUpBeginResponse>("/api/users/me/step-up/begin",
            new StepUpBeginRequest("disable_2fa") { BindingVerifier = verifier });
        await client.PostJsonAsync<WebAuthnBeginAssertionResponse>("/api/users/me/step-up/webauthn/begin-assertion",
            new WebAuthnBeginAssertionRequest(begin.ChallengeToken) { BindingVerifier = verifier });

        var response = await client.PostAsJsonAsync(
            "/api/users/me/step-up/webauthn/verify-assertion",
            new WebAuthnVerifyAssertionRequest(begin.ChallengeToken, "{\"id\":\"forged\",\"response\":{}}")
            {
                BindingVerifier = NewVerifier()
            });

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await response.Content.ReadAsStringAsync()).Should().Contain("expired_challenge");
    }

    [Theory]
    [InlineData("begin-assertion")]
    [InlineData("verify-assertion")]
    public async Task The_assertion_doors_refuse_a_blank_binding_verifier(string route)
    {
        var arrangement = await factory.ArrangeUserWithPasskeyAsync();
        using var client = arrangement.Client;
        var verifier = NewVerifier();

        var begin = await client.PostJsonAsync<StepUpBeginResponse>("/api/users/me/step-up/begin",
            new StepUpBeginRequest("disable_2fa") { BindingVerifier = verifier });

        var response = await client.PostAsJsonAsync(
            $"/api/users/me/step-up/webauthn/{route}",
            route == "begin-assertion"
                ? new WebAuthnBeginAssertionRequest(begin.ChallengeToken)
                : (object)new WebAuthnVerifyAssertionRequest(begin.ChallengeToken, "{}"));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("binding_verifier_required");
    }

    [Fact]
    public async Task A_login_challenge_cannot_be_answered_at_the_step_up_assertion_door()
    {
        var arrangement = await factory.ArrangeUserWithPasskeyAsync();
        using var client = arrangement.Client;
        using var browser = factory.CreateClient();

        var verifier = NewVerifier();
        var login = await browser.PostAsJsonAsync(
            "/api/auth/login",
            new LoginRequest(arrangement.UserName, Password) { BindingVerifier = verifier });
        login.EnsureSuccessStatusCode();
        var loginChallenge = (await login.Content.ReadFromJsonAsync<LoginClientResponse>())!;
        loginChallenge.Requires2Fa.Should().BeTrue("the arrangement is meaningless without a live login challenge");

        var response = await client.PostAsJsonAsync(
            "/api/users/me/step-up/webauthn/begin-assertion",
            new WebAuthnBeginAssertionRequest(loginChallenge.ChallengeToken!) { BindingVerifier = verifier });

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Theory]
    [InlineData("begin-assertion")]
    [InlineData("verify-assertion")]
    public async Task The_assertion_doors_refuse_a_PAT(string route)
    {
        using var client = await ArrangePatAuthenticatedClientAsync();

        var response = await client.PostAsJsonAsync(
            $"/api/users/me/step-up/webauthn/{route}",
            route == "begin-assertion"
                ? new WebAuthnBeginAssertionRequest("irrelevant") { BindingVerifier = NewVerifier() }
                : (object)new WebAuthnVerifyAssertionRequest("irrelevant", "{}") { BindingVerifier = NewVerifier() });

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Theory]
    [InlineData("disable_2fa", StepUpPurpose.DisableTwoFactor)]
    [InlineData("revoke_credential", StepUpPurpose.RevokeCredential)]
    [InlineData("regenerate_backup_codes", StepUpPurpose.RegenerateBackupCodes)]
    [InlineData("reveal_secret", StepUpPurpose.RevealSecret)]
    public async Task Each_wire_purpose_round_trips_to_its_enum_value(string wirePurpose, StepUpPurpose expected)
    {
        var arrangement = await factory.ArrangeUserWithTotpAndCodesAsync();
        using var client = arrangement.Client;

        var forExpected = await client.MintStepUpTokenAsync(wirePurpose, arrangement.BackupCodes[0]);
        (await factory.RedeemAsync(forExpected, arrangement.UserId, expected)).Should().BeTrue(
            $"'{wirePurpose}' must map to {expected}");

        var other = Enum.GetValues<StepUpPurpose>().First(p => p != expected);
        var forOther = await client.MintStepUpTokenAsync(wirePurpose, arrangement.BackupCodes[1]);
        (await factory.RedeemAsync(forOther, arrangement.UserId, other)).Should().BeFalse(
            $"a token minted for '{wirePurpose}' must not perform {other}");
    }

    [Fact]
    public async Task An_unknown_purpose_is_refused()
    {
        var arrangement = await factory.ArrangeUserWithTotpAndCodesAsync();
        using var client = arrangement.Client;

        var response = await client.PostAsJsonAsync(
            "/api/users/me/step-up/begin",
            new StepUpBeginRequest("delete_everything") { BindingVerifier = NewVerifier() });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("unknown_purpose");
    }

    [Fact]
    public async Task The_enum_member_name_is_not_a_valid_wire_purpose()
    {
        var arrangement = await factory.ArrangeUserWithTotpAndCodesAsync();
        using var client = arrangement.Client;

        var response = await client.PostAsJsonAsync(
            "/api/users/me/step-up/begin",
            new StepUpBeginRequest("DisableTwoFactor") { BindingVerifier = NewVerifier() });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        (await response.Content.ReadAsStringAsync()).Should().Contain("unknown_purpose");
    }

    [Fact]
    public async Task Begin_without_a_binding_verifier_is_refused()
    {
        var arrangement = await factory.ArrangeUserWithTotpAndCodesAsync();
        using var client = arrangement.Client;

        var response = await client.PostAsJsonAsync(
            "/api/users/me/step-up/begin",
            new StepUpBeginRequest("disable_2fa"));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("binding_verifier_required");
    }

    [Fact]
    public async Task A_verify_that_omits_the_binding_verifier_entirely_is_refused()
    {
        var arrangement = await factory.ArrangeUserWithTotpAndCodesAsync();
        using var client = arrangement.Client;

        var begin = await client.PostJsonAsync<StepUpBeginResponse>("/api/users/me/step-up/begin",
            new StepUpBeginRequest("disable_2fa") { BindingVerifier = NewVerifier() });

        var stripped = await client.PostAsJsonAsync(
            "/api/users/me/step-up/verify",
            new StepUpVerifyRequest(begin.ChallengeToken, BackupCode: arrangement.BackupCodes[0]));

        stripped.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await stripped.Content.ReadAsStringAsync()).Should().Contain("expired_challenge");
    }

    [Fact]
    public async Task A_verify_carrying_the_wrong_binding_verifier_is_refused_and_spends_no_attempt()
    {
        var arrangement = await factory.ArrangeUserWithTotpAndCodesAsync();
        using var client = arrangement.Client;
        var verifier = NewVerifier();

        var begin = await client.PostJsonAsync<StepUpBeginResponse>("/api/users/me/step-up/begin",
            new StepUpBeginRequest("disable_2fa") { BindingVerifier = verifier });

        for (var attempt = 0; attempt < 6; attempt++)
        {
            var refused = await client.PostAsJsonAsync(
                "/api/users/me/step-up/verify",
                new StepUpVerifyRequest(begin.ChallengeToken, BackupCode: arrangement.BackupCodes[0])
                {
                    BindingVerifier = NewVerifier()
                });
            refused.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        var ok = await client.PostJsonAsync<StepUpVerifyResponse>("/api/users/me/step-up/verify",
            new StepUpVerifyRequest(begin.ChallengeToken, BackupCode: arrangement.BackupCodes[0])
            {
                BindingVerifier = verifier
            });

        ok.StepUpToken.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task A_challenge_begun_by_another_user_cannot_be_redeemed()
    {
        var owner = await factory.ArrangeUserWithTotpAndCodesAsync();
        using var ownerClient = owner.Client;
        var verifier = NewVerifier();

        var begin = await ownerClient.PostJsonAsync<StepUpBeginResponse>("/api/users/me/step-up/begin",
            new StepUpBeginRequest("disable_2fa") { BindingVerifier = verifier });

        var stranger = await factory.ArrangeUserWithTotpAndCodesAsync();
        using var strangerClient = stranger.Client;

        var response = await strangerClient.PostAsJsonAsync(
            "/api/users/me/step-up/verify",
            new StepUpVerifyRequest(begin.ChallengeToken, BackupCode: stranger.BackupCodes[0])
            {
                BindingVerifier = verifier
            });

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_login_challenge_cannot_be_answered_at_the_step_up_door()
    {
        var arrangement = await factory.ArrangeUserWithTotpAndCodesAsync();
        using var client = arrangement.Client;
        using var browser = factory.CreateClient();

        var verifier = NewVerifier();
        var login = await browser.PostAsJsonAsync(
            "/api/auth/login",
            new LoginRequest(arrangement.UserName, Password) { BindingVerifier = verifier });
        login.EnsureSuccessStatusCode();
        var loginChallenge = (await login.Content.ReadFromJsonAsync<LoginClientResponse>())!;
        loginChallenge.Requires2Fa.Should().BeTrue("the arrangement is meaningless without a live login challenge");

        var response = await client.PostAsJsonAsync(
            "/api/users/me/step-up/verify",
            new StepUpVerifyRequest(loginChallenge.ChallengeToken!, BackupCode: arrangement.BackupCodes[0])
            {
                BindingVerifier = verifier
            });

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_verify_with_neither_a_totp_nor_a_backup_code_is_refused()
    {
        var arrangement = await factory.ArrangeUserWithTotpAndCodesAsync();
        using var client = arrangement.Client;
        var verifier = NewVerifier();

        var begin = await client.PostJsonAsync<StepUpBeginResponse>("/api/users/me/step-up/begin",
            new StepUpBeginRequest("disable_2fa") { BindingVerifier = verifier });

        var response = await client.PostAsJsonAsync(
            "/api/users/me/step-up/verify",
            new StepUpVerifyRequest(begin.ChallengeToken) { BindingVerifier = verifier });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("totp_or_backup_code_required");
    }

    private async Task<HttpClient> ArrangePatAuthenticatedClientAsync()
    {
        var userId = await factory.CreateUserAsync($"step-up-pat-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = userId;

        using var issuing = factory.CreateClient();
        var created = await issuing.PostAsJsonAsync(
            "/api/users/me/tokens",
            new CreatePersonalAccessTokenRequest("step-up-attempt", null));
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var issued = await created.Content.ReadFromJsonAsync<CreatePersonalAccessTokenResponse>();

        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("Authorization", $"Bearer {issued!.Token}");
        return client;
    }

}
