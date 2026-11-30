using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Tests;

public sealed class PasskeyLoginCoordinatorTests
{
    private const string ChallengeToken = "parent-challenge-token";

    private static (PasskeyLoginCoordinator Sut, FakeSessionService Session, FakePasskeyAuthenticator Authenticator) BuildSut()
    {
        var session = new FakeSessionService
        {
            BeginPasskeyHandler = (token, _) =>
                Task.FromResult(new WebAuthnBeginAssertionResponse(token, "{\"challenge\":\"AAAA\"}")),
            CompletePasskeyHandler = (_, _, _) =>
                Task.FromResult(new LoginClientResponse(false, false, null, TestData.DefaultUser, null)),
        };
        var authenticator = new FakePasskeyAuthenticator();
        return (new PasskeyLoginCoordinator(session, authenticator), session, authenticator);
    }

    private static CurrentUserResponse UserOwingARotation() => TestData.DefaultUser with { MustChangePassword = true };

    [Fact]
    public async Task A_completed_assertion_signs_the_user_in()
    {
        var (sut, _, _) = BuildSut();

        var result = await sut.SignInAsync(ChallengeToken);

        result.Status.Should().Be(PasskeyLoginStatus.SignedIn);
        result.ErrorCode.Should().BeNull();
        PasskeyErrorCopy.Describe(result).Should().BeEmpty();
    }

    [Fact]
    public async Task The_backends_options_json_reaches_the_platform_untouched()
    {
        var (sut, session, authenticator) = BuildSut();
        const string OptionsJson =
            "{ \"challenge\": \"4zMsQhe-rYcv2H6AeEZRfQ\", \"rpId\": \"reeve.example.com\", "
            + "\"allowCredentials\": [], \"extensions\": { \"appid\": null } }";
        session.BeginPasskeyHandler = (token, _) => Task.FromResult(new WebAuthnBeginAssertionResponse(token, OptionsJson));

        await sut.SignInAsync(ChallengeToken);

        authenticator.LastRequestJson.Should().Be(OptionsJson,
            "Fido2NetLib already emits the WebAuthn-JSON serialisation Credential Manager consumes; reshaping it "
            + "here would be a second, untested implementation of a format that already matches");
    }

    [Fact]
    public async Task The_platforms_assertion_json_reaches_the_backend_untouched()
    {
        var (sut, session, authenticator) = BuildSut();
        const string ResponseJson = "{ \"id\": \"cred\", \"response\": { \"signature\": \"AAEC\" } }";
        authenticator.AssertionHandler = (_, _) => Task.FromResult(new PasskeyResult(PasskeyOutcome.Success, ResponseJson, null));

        await sut.SignInAsync(ChallengeToken);

        session.LastCompletePasskeyAssertionJson.Should().Be(ResponseJson,
            "Fido2NetLib verifies the platform authenticator's own bytes server-side, and one round of "
            + "re-encoding fails every signature check");
    }

    [Fact]
    public async Task A_phone_with_no_credential_manager_reports_Unavailable_without_calling_the_backend()
    {
        var (coordinator, backend, device) = BuildSut();
        device.IsSupported = false;

        var result = await coordinator.SignInAsync(ChallengeToken);

        result.Status.Should().Be(PasskeyLoginStatus.Unavailable,
            "the caller reads Unavailable as 'offer the other second factors', which is the whole degrade-to-TOTP path");
        backend.BeginPasskeyCalls.Should().Be(0, "there is no point spending a backend round trip to learn what the device already told us");
        device.AssertionCalls.Should().Be(0);
        PasskeyErrorCopy.Describe(result).Should().Be(PasskeyErrorCopy.Unavailable);
    }

    [Fact]
    public async Task A_platform_Unavailable_outcome_is_reported_as_Unavailable()
    {
        var (sut, session, authenticator) = BuildSut();
        authenticator.AssertionHandler = (_, _) =>
            Task.FromResult(new PasskeyResult(PasskeyOutcome.Unavailable, null, "androidx.credentials.exceptions.NoCredentialException"));

        var result = await sut.SignInAsync(ChallengeToken);

        result.Status.Should().Be(PasskeyLoginStatus.Unavailable);
        session.CompletePasskeyCalls.Should().Be(0, "there is no assertion to submit");
    }

    [Fact]
    public async Task A_platform_Failed_outcome_is_Rejected_not_Unavailable()
    {
        var (sut, session, authenticator) = BuildSut();
        authenticator.AssertionHandler = (_, _) =>
            Task.FromResult(new PasskeyResult(PasskeyOutcome.Failed, null, "androidx.credentials.exceptions.GetCredentialUnknownException"));

        var result = await sut.SignInAsync(ChallengeToken);

        result.Status.Should().Be(PasskeyLoginStatus.Rejected);
        session.CompletePasskeyCalls.Should().Be(0);
        PasskeyErrorCopy.Describe(result).Should().Be(PasskeyErrorCopy.Generic);
    }

    [Fact]
    public async Task A_success_outcome_with_no_response_json_is_Rejected_without_a_verify_call()
    {
        var (sut, session, authenticator) = BuildSut();
        authenticator.AssertionHandler = (_, _) => Task.FromResult(new PasskeyResult(PasskeyOutcome.Success, "  ", null));

        var result = await sut.SignInAsync(ChallengeToken);

        result.Status.Should().Be(PasskeyLoginStatus.Rejected);
        session.CompletePasskeyCalls.Should().Be(0);
    }

    [Fact]
    public async Task An_account_with_no_active_passkey_on_this_server_is_Unavailable_not_Rejected()
    {
        var (sut, session, _) = BuildSut();
        session.BeginPasskeyHandler = (_, _) => throw new ApiException(401, "unknown_credential");

        var result = await sut.SignInAsync(ChallengeToken);

        result.Status.Should().Be(PasskeyLoginStatus.Unavailable,
            "'this account has no passkey here' is not a failed login — it means show the remaining methods; "
            + "calling it Rejected would strand a user whose only real second factor is TOTP");
    }

    [Fact]
    public async Task An_unknown_credential_at_the_verify_door_is_Unavailable_too()
    {
        var (sut, session, _) = BuildSut();
        session.CompletePasskeyHandler = (_, _, _) => throw new ApiException(401, "unknown_credential");

        var result = await sut.SignInAsync(ChallengeToken);

        result.Status.Should().Be(PasskeyLoginStatus.Unavailable);
    }

    [Fact]
    public async Task A_host_with_WebAuthn_switched_off_is_Unavailable()
    {
        var (sut, session, _) = BuildSut();
        session.BeginPasskeyHandler = (_, _) => throw new ApiException(503, "webauthn_not_configured");

        var result = await sut.SignInAsync(ChallengeToken);

        result.Status.Should().Be(PasskeyLoginStatus.Unavailable);
    }

    [Fact]
    public async Task A_host_switched_off_between_the_two_calls_is_Unavailable_not_a_retryable_failure()
    {
        var (sut, session, _) = BuildSut();
        session.CompletePasskeyHandler = (_, _, _) => throw new ApiException(503, "webauthn_not_configured");

        var result = await sut.SignInAsync(ChallengeToken);

        result.Status.Should().Be(PasskeyLoginStatus.Unavailable);
        PasskeyErrorCopy.Describe(result).Should().NotBe(PasskeyErrorCopy.Generic);
    }

    [Fact]
    public async Task Dismissing_the_system_sheet_is_a_cancellation_not_a_failure()
    {
        var (sut, session, authenticator) = BuildSut();
        authenticator.AssertionHandler = (_, _) => Task.FromResult(new PasskeyResult(PasskeyOutcome.Cancelled, null, null));

        var result = await sut.SignInAsync(ChallengeToken);

        result.Status.Should().Be(PasskeyLoginStatus.Cancelled);
        session.CompletePasskeyCalls.Should().Be(0);
        PasskeyErrorCopy.Describe(result).Should().BeEmpty("the user knows what they just did; saying it back is noise");
    }

    [Fact]
    public async Task An_unlisted_app_signature_is_reported_distinguishably()
    {
        var (sut, session, _) = BuildSut();
        session.CompletePasskeyHandler = (_, _, _) => throw new ApiException(401, "origin_not_allowed");

        var result = await sut.SignInAsync(ChallengeToken);

        result.Status.Should().Be(PasskeyLoginStatus.Rejected);
        result.ErrorCode.Should().Be("origin_not_allowed");
        PasskeyErrorCopy.Describe(result).Should().Be(PasskeyErrorCopy.OriginNotAllowed);
        PasskeyErrorCopy.Describe(result).Should().NotBe(PasskeyErrorCopy.Generic,
            "the Debug and Release builds are signed differently, so this is the error a developer meets first — "
            + "'try again' would send them round the loop forever");
    }

    [Fact]
    public async Task A_rate_limited_challenge_is_spent()
    {
        var (sut, session, _) = BuildSut();
        session.CompletePasskeyHandler = (_, _, _) => throw new ApiException(429, "rate_limited");

        var result = await sut.SignInAsync(ChallengeToken);

        result.Status.Should().Be(PasskeyLoginStatus.ChallengeSpent,
            "the server has consumed the challenge; the only forward path is a fresh login");
        result.ErrorCode.Should().Be("rate_limited");
    }

    [Fact]
    public async Task A_429_with_an_unreadable_body_is_still_spent()
    {
        var (sut, session, _) = BuildSut();
        session.CompletePasskeyHandler = (_, _, _) => throw new ApiException(429, "Too Many Requests");

        var result = await sut.SignInAsync(ChallengeToken);

        result.Status.Should().Be(PasskeyLoginStatus.ChallengeSpent);
    }

    [Fact]
    public async Task An_expired_challenge_is_spent()
    {
        var (sut, session, _) = BuildSut();
        session.CompletePasskeyHandler = (_, _, _) => throw new ApiException(401, "expired_challenge");

        var result = await sut.SignInAsync(ChallengeToken);

        result.Status.Should().Be(PasskeyLoginStatus.ChallengeSpent);
        PasskeyErrorCopy.Describe(result).Should().Be(PasskeyErrorCopy.ChallengeSpent);
    }

    [Fact]
    public async Task The_TOTP_doors_reversed_spelling_of_a_dead_challenge_is_spent_too()
    {
        var (sut, session, _) = BuildSut();
        session.CompletePasskeyHandler = (_, _, _) => throw new ApiException(401, "challenge_expired");

        var result = await sut.SignInAsync(ChallengeToken);

        result.Status.Should().Be(PasskeyLoginStatus.ChallengeSpent,
            "both spellings name the same dead challenge; accepting only one leaves the other retrying forever");
        PasskeyErrorCopy.Describe(result).Should().Be(PasskeyErrorCopy.ChallengeSpent);
    }

    [Fact]
    public async Task An_unrelated_detail_that_merely_contains_the_word_expired_is_not_a_dead_challenge()
    {
        var (sut, session, _) = BuildSut();
        session.CompletePasskeyHandler = (_, _, _) => throw new ApiException(401, "credential_expired_by_admin");

        var result = await sut.SignInAsync(ChallengeToken);

        result.Status.Should().Be(PasskeyLoginStatus.Rejected,
            "only the two known spellings mean the parent challenge is gone");
    }

    [Fact]
    public async Task A_verified_assertion_that_issued_no_session_is_not_reported_as_a_sign_in()
    {
        var (sut, session, _) = BuildSut();
        session.CompletePasskeyHandler = (_, _, _) =>
            Task.FromResult(new LoginClientResponse(false, true, "another-challenge", null, ["totp"]));

        var result = await sut.SignInAsync(ChallengeToken);

        result.Status.Should().Be(PasskeyLoginStatus.Rejected,
            "claiming success without a user would send the app to Home with no session at all");
    }

    [Fact]
    public async Task A_verified_assertion_that_owes_a_password_rotation_says_so()
    {
        var (sut, session, _) = BuildSut();
        session.CompletePasskeyHandler = (_, _, _) =>
            Task.FromResult(new LoginClientResponse(true, false, null, null, null));

        var result = await sut.SignInAsync(ChallengeToken);

        result.Status.Should().Be(PasskeyLoginStatus.PasswordChangeRequired);
        result.Status.Should().NotBe(PasskeyLoginStatus.SignedIn);
        result.Status.Should().NotBe(PasskeyLoginStatus.Rejected);
        PasskeyErrorCopy.Describe(result).Should().BeEmpty("nothing failed — the code was right");
    }

    [Fact]
    public async Task A_signed_in_user_whose_own_flag_still_demands_a_rotation_says_so_too()
    {
        var (sut, session, _) = BuildSut();
        session.CompletePasskeyHandler = (_, _, _) =>
            Task.FromResult(new LoginClientResponse(false, false, null, UserOwingARotation(), null));

        var result = await sut.SignInAsync(ChallengeToken);

        result.Status.Should().Be(PasskeyLoginStatus.PasswordChangeRequired,
            "a second factor must never be a way past the forced rotation, whichever shape the answer arrives in");
    }

    [Fact]
    public async Task The_assertion_is_submitted_against_the_token_begin_handed_back()
    {
        var (sut, session, _) = BuildSut();
        session.BeginPasskeyHandler = (_, _) =>
            Task.FromResult(new WebAuthnBeginAssertionResponse("token-the-server-chose", "{}"));
        string? submittedToken = null;
        session.CompletePasskeyHandler = (token, _, _) =>
        {
            submittedToken = token;
            return Task.FromResult(new LoginClientResponse(false, false, null, TestData.DefaultUser, null));
        };

        await sut.SignInAsync(ChallengeToken);

        submittedToken.Should().Be("token-the-server-chose",
            "the begin response is authoritative about which token the verify call must carry");
    }

    [Fact]
    public async Task An_empty_challenge_token_is_rejected_before_anything_else_happens()
    {
        var (sut, session, authenticator) = BuildSut();

        var result = await sut.SignInAsync("   ");

        result.Status.Should().Be(PasskeyLoginStatus.Rejected);
        authenticator.AssertionCalls.Should().Be(0);
        session.BeginPasskeyCalls.Should().Be(0);
    }

    [Fact]
    public async Task Server_prose_never_reaches_the_error_code_or_the_user_copy()
    {
        var (sut, session, _) = BuildSut();
        session.CompletePasskeyHandler = (_, _, _) =>
            throw new ApiException(500, "Bad gateway from http://10.4.2.7:8080/api/auth/2fa/webauthn/verify-assertion");

        var result = await sut.SignInAsync(ChallengeToken);

        result.Status.Should().Be(PasskeyLoginStatus.Rejected);
        result.ErrorCode.Should().NotContain("10.4.2.7");
        result.ErrorCode.Should().Be(PasskeyLoginCoordinator.UnexpectedErrorCode);
        PasskeyErrorCopy.Describe(result).Should().Be(PasskeyErrorCopy.Generic);
        PasskeyErrorCopy.Describe(result).Should().NotContain("10.4.2.7");
    }

    [Fact]
    public async Task The_callers_cancellation_token_reaches_both_seams()
    {
        var (sut, session, authenticator) = BuildSut();
        using var cts = new CancellationTokenSource();
        CancellationToken beginToken = default;
        CancellationToken assertionToken = default;
        CancellationToken completeToken = default;
        session.BeginPasskeyHandler = (token, ct) =>
        {
            beginToken = ct;
            return Task.FromResult(new WebAuthnBeginAssertionResponse(token, "{}"));
        };
        authenticator.AssertionHandler = (_, ct) =>
        {
            assertionToken = ct;
            return Task.FromResult(new PasskeyResult(PasskeyOutcome.Success, "{\"id\":\"assertion\"}", null));
        };
        session.CompletePasskeyHandler = (_, _, ct) =>
        {
            completeToken = ct;
            return Task.FromResult(new LoginClientResponse(false, false, null, TestData.DefaultUser, null));
        };

        await sut.SignInAsync(ChallengeToken, cts.Token);

        beginToken.Should().Be(cts.Token);
        assertionToken.Should().Be(cts.Token, "a system sheet the user can no longer see must be abandonable");
        completeToken.Should().Be(cts.Token);
    }

    [Fact]
    public void Every_outcome_has_copy_the_screen_can_use_as_is()
    {
        PasskeyErrorCopy.Describe(new PasskeyLoginResult(PasskeyLoginStatus.SignedIn, null)).Should().BeEmpty();
        PasskeyErrorCopy.Describe(new PasskeyLoginResult(PasskeyLoginStatus.Cancelled, null)).Should().BeEmpty();
        PasskeyErrorCopy.Describe(new PasskeyLoginResult(PasskeyLoginStatus.PasswordChangeRequired, null)).Should().BeEmpty();
        PasskeyErrorCopy.Describe(new PasskeyLoginResult(PasskeyLoginStatus.Unavailable, "whatever"))
            .Should().Be(PasskeyErrorCopy.Unavailable);
        PasskeyErrorCopy.Describe(new PasskeyLoginResult(PasskeyLoginStatus.ChallengeSpent, "rate_limited"))
            .Should().Be(PasskeyErrorCopy.ChallengeSpent);
        PasskeyErrorCopy.Describe(new PasskeyLoginResult(PasskeyLoginStatus.Rejected, "signature_invalid"))
            .Should().Be(PasskeyErrorCopy.Generic);

        new[] { PasskeyErrorCopy.Unavailable, PasskeyErrorCopy.ChallengeSpent, PasskeyErrorCopy.Generic, PasskeyErrorCopy.OriginNotAllowed }
            .Should().OnlyHaveUniqueItems();
    }
}
