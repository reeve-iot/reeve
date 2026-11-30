using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence;
using static Reeve.Api.IntegrationTests.Authentication.StepUpTestHelpers;

namespace Reeve.Api.IntegrationTests.Authentication;

[Collection("IntegrationTests")]
public sealed class EnrolmentStepUpTests : IDisposable
{
    private static readonly Guid DefaultUserId = Guid.Parse("4f2ce8f8-6d42-4f57-a0f5-a0eb326af41e");

    private readonly ReeveApiFactory factory;

    public EnrolmentStepUpTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        TestAuthHandler.UserId = DefaultUserId;
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
        factory.SeedHouseholdMemberAsync().GetAwaiter().GetResult();
    }

    public void Dispose() => TestAuthHandler.UserId = DefaultUserId;

    [Fact]
    public async Task Enrolling_TOTP_without_a_step_up_token_is_refused()
    {
        using var a = await factory.ArrangeUserWithPasswordAsync();

        var response = await a.Client.PostAsJsonAsync("/api/users/me/2fa/enroll", new { });

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await response.Content.ReadAsStringAsync()).Should().Contain("step_up_required");
    }

    [Fact]
    public async Task A_bodyless_enrolment_POST_is_refused_rather_than_model_bound()
    {
        using var a = await factory.ArrangeUserWithPasswordAsync();

        var response = await a.Client.PostAsync("/api/users/me/2fa/enroll", null);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await response.ReadDetailAsync()).Should().Be("step_up_required");
    }

    [Fact]
    public async Task Confirming_the_enrolment_without_a_step_up_token_is_refused()
    {
        using var a = await factory.ArrangeUserWithPasswordAsync();

        var response = await a.Client.PostAsJsonAsync(
            "/api/users/me/2fa/verify-enrollment", new { totp = "000000" });

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await response.ReadDetailAsync()).Should().Be("step_up_required");
    }

    [Fact]
    public async Task Registering_a_passkey_without_a_step_up_token_is_refused()
    {
        using var a = await factory.ArrangeUserWithPasswordAsync();

        var response = await a.Client.PostAsJsonAsync(
            "/api/users/me/2fa/webauthn/begin-enrollment", new { friendlyName = "Attacker's key" });

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await response.Content.ReadAsStringAsync()).Should().Contain("step_up_required");
    }

    [Fact]
    public async Task Finishing_a_passkey_registration_without_a_step_up_token_is_refused()
    {
        using var a = await factory.ArrangeUserWithPasswordAsync();

        var response = await a.Client.PostAsJsonAsync(
            "/api/users/me/2fa/webauthn/finish-enrollment",
            new { challengeToken = "irrelevant", attestationResponseJson = "{}" });

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await response.Content.ReadAsStringAsync()).Should().Contain("step_up_required");
    }

    [Fact]
    public async Task A_token_minted_for_regeneration_does_not_open_the_enrolment_door()
    {
        using var a = await factory.ArrangeUserWithPasswordAsync();
        var token = await a.MintStepUpTokenAsync("regenerate_backup_codes");

        var response = await a.Client.PostAsJsonAsync(
            "/api/users/me/2fa/enroll", new { stepUpToken = token });

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_token_minted_for_regeneration_does_not_open_the_passkey_door_either()
    {
        using var a = await factory.ArrangeUserWithPasswordAsync();
        var token = await a.MintStepUpTokenAsync("regenerate_backup_codes");

        var response = await a.Client.PostAsJsonAsync(
            "/api/users/me/2fa/webauthn/begin-enrollment",
            new { friendlyName = "Attacker's key", stepUpToken = token });

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_token_minted_by_another_user_does_not_open_the_enrolment_door()
    {
        using var stranger = await factory.ArrangeUserWithPasswordAsync();
        var strangersToken = await stranger.MintStepUpTokenAsync("add_factor");

        using var victim = await factory.ArrangeUserWithPasswordAsync();

        var response = await victim.Client.PostAsJsonAsync(
            "/api/users/me/2fa/enroll", new { stepUpToken = strangersToken });

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task The_whole_ceremony_costs_ONE_token()
    {
        using var a = await factory.ArrangeUserWithPasswordAsync();
        var token = await a.MintStepUpTokenAsync("add_factor");

        var enroll = await a.Client.PostAsJsonAsync("/api/users/me/2fa/enroll", new { stepUpToken = token });
        enroll.StatusCode.Should().Be(HttpStatusCode.OK,
            "body was {0}", await enroll.Content.ReadAsStringAsync());

        var confirm = await a.Client.PostAsJsonAsync("/api/users/me/2fa/verify-enrollment",
            new { totp = a.CurrentTotpCode(), stepUpToken = token });
        confirm.StatusCode.Should().Be(HttpStatusCode.NoContent,
            "body was {0}", await confirm.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task The_token_is_spent_once_the_factor_is_confirmed()
    {
        using var a = await factory.ArrangeUserWithPasswordAsync();
        var token = await a.MintStepUpTokenAsync("add_factor");

        await a.CompleteEnrolmentAsync(token);

        var again = await a.Client.PostAsJsonAsync("/api/users/me/2fa/enroll", new { stepUpToken = token });

        again.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_mistyped_code_does_not_burn_the_token()
    {
        using var a = await factory.ArrangeUserWithPasswordAsync();
        var token = await a.MintStepUpTokenAsync("add_factor");

        var enroll = await a.Client.PostAsJsonAsync("/api/users/me/2fa/enroll", new { stepUpToken = token });
        enroll.StatusCode.Should().Be(HttpStatusCode.OK);

        var fumbled = await a.Client.PostAsJsonAsync("/api/users/me/2fa/verify-enrollment",
            new { totp = "000000", stepUpToken = token });
        fumbled.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "a wrong code is a wrong code, not a missing proof");

        var retry = await a.Client.PostAsJsonAsync("/api/users/me/2fa/verify-enrollment",
            new { totp = a.CurrentTotpCode(), stepUpToken = token });
        retry.StatusCode.Should().Be(HttpStatusCode.NoContent,
            "body was {0}", await retry.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_matching_token_opens_the_passkey_door_and_survives_to_finish_it()
    {
        using var a = await factory.ArrangeUserWithPasswordAsync();
        var token = await a.MintStepUpTokenAsync("add_factor");

        var begin = await a.Client.PostAsJsonAsync(
            "/api/users/me/2fa/webauthn/begin-enrollment",
            new { friendlyName = "Test Key", stepUpToken = token });
        begin.StatusCode.Should().Be(HttpStatusCode.OK,
            "body was {0}", await begin.Content.ReadAsStringAsync());

        var finish = await a.Client.PostAsJsonAsync(
            "/api/users/me/2fa/webauthn/finish-enrollment",
            new { challengeToken = "not-a-live-challenge", attestationResponseJson = "{}", stepUpToken = token });

        finish.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "the gate must let a valid token THROUGH to the WebAuthn machinery, which is what then "
            + "refuses; body was " + await finish.Content.ReadAsStringAsync());
        (await finish.Content.ReadAsStringAsync()).Should().Contain("expired_challenge");
    }

    [Fact]
    public async Task A_refused_passkey_attestation_does_not_burn_the_token()
    {
        using var a = await factory.ArrangeUserWithPasswordAsync();
        var token = await a.MintStepUpTokenAsync("add_factor");

        var refused = await a.Client.PostAsJsonAsync(
            "/api/users/me/2fa/webauthn/finish-enrollment",
            new { challengeToken = "not-a-live-challenge", attestationResponseJson = "{}", stepUpToken = token });
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var begin = await a.Client.PostAsJsonAsync(
            "/api/users/me/2fa/webauthn/begin-enrollment",
            new { friendlyName = "Test Key", stepUpToken = token });

        begin.StatusCode.Should().Be(HttpStatusCode.OK,
            "body was {0}", await begin.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_proofless_finish_cannot_destroy_a_real_browsers_live_challenge()
    {
        using var a = await factory.ArrangeUserWithPasswordAsync();
        var token = await a.MintStepUpTokenAsync("add_factor");

        var begin = await a.Client.PostAsJsonAsync(
            "/api/users/me/2fa/webauthn/begin-enrollment",
            new { friendlyName = "Test Key", stepUpToken = token });
        begin.StatusCode.Should().Be(HttpStatusCode.OK,
            "body was {0}", await begin.Content.ReadAsStringAsync());
        var challengeToken =
            (await begin.Content.ReadFromJsonAsync<WebAuthnBeginEnrollmentResponse>())!.ChallengeToken;

        var proofless = await a.Client.PostAsJsonAsync(
            "/api/users/me/2fa/webauthn/finish-enrollment",
            new { challengeToken, attestationResponseJson = "{}" });
        proofless.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await proofless.ReadDetailAsync()).Should().Be("step_up_required");

        var finish = await a.Client.PostAsJsonAsync(
            "/api/users/me/2fa/webauthn/finish-enrollment",
            new { challengeToken, attestationResponseJson = "{}", stepUpToken = token });
        finish.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "body was {0}", await finish.Content.ReadAsStringAsync());
        (await finish.ReadDetailAsync()).Should().Be("attestation_invalid",
            "attestation_invalid means the challenge survived the proofless attempt above; "
            + "expired_challenge would mean the gate let a proofless caller destroy it");
    }

    [Fact]
    public async Task A_refused_enrolment_mints_no_secret_and_no_backup_codes()
    {
        using var a = await factory.ArrangeUserWithPasswordAsync();

        var response = await a.Client.PostAsJsonAsync("/api/users/me/2fa/enroll", new { });
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        (await dbContext.UserTotpEnrollments.AnyAsync(e => e.UserId == a.UserId))
            .Should().BeFalse("a refused enrolment must leave no secret behind");
        (await dbContext.UserBackupCodeSets.AnyAsync(c => c.UserId == a.UserId))
            .Should().BeFalse("nor a sheet of ten login credentials");
    }
}
