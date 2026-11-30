using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Tests;

public sealed class PasskeyEnrollmentCoordinatorTests
{
    private static (PasskeyEnrollmentCoordinator Sut, FakeAuthApiClient Api, FakePasskeyAuthenticator Authenticator, FakeSessionService Session) BuildSut()
    {
        var api = new FakeAuthApiClient();
        var authenticator = new FakePasskeyAuthenticator();
        var session = new FakeSessionService();
        return (new PasskeyEnrollmentCoordinator(api, session, authenticator), api, authenticator, session);
    }

    [Fact]
    public async Task A_completed_creation_returns_the_stored_credential()
    {
        var (sut, _, _, _) = BuildSut();

        var result = await sut.EnrollAsync("Pixel 8", "step-up-token");

        result.Status.Should().Be(PasskeyEnrollmentStatus.Enrolled);
        result.Credential.Should().NotBeNull();
        result.Credential!.FriendlyName.Should().Be("Phone");
        result.ErrorCode.Should().BeNull();
        result.Message.Should().BeNull("a success screen has nothing to apologise for");
    }

    [Fact]
    public async Task An_unconfirmed_finish_is_an_enrolled_passkey_whose_codes_were_not_shown()
    {
        var (sut, api, _, _) = BuildSut();
        api.FinishEnrollmentHandler = (_, _, _) => throw new WriteUnconfirmedException();

        var result = await sut.EnrollAsync("Pixel 8", "step-up-token");

        result.Status.Should().Be(PasskeyEnrollmentStatus.Enrolled);
        result.CodesNotShown.Should().BeTrue();
        result.BackupCodes.Should().BeEmpty();
    }

    [Fact]
    public async Task The_friendly_name_the_user_typed_reaches_the_backend()
    {
        var (sut, api, _, _) = BuildSut();
        string? observedName = null;
        api.BeginEnrollmentHandler = (_, request, _) =>
        {
            observedName = request.FriendlyName;
            return Task.FromResult(new WebAuthnBeginEnrollmentResponse("enrollment-token", "{}"));
        };

        await sut.EnrollAsync("Work phone", "step-up-token");

        observedName.Should().Be("Work phone", "the credential list is unreadable when every row is called the same thing");
    }

    [Fact]
    public async Task Surrounding_whitespace_is_trimmed_off_the_name_before_it_is_stored_forever()
    {
        var (sut, api, _, _) = BuildSut();

        await sut.EnrollAsync("  Work phone \n", "step-up-token");

        api.LastBeginEnrollmentRequest!.FriendlyName.Should().Be("Work phone");
    }

    [Fact]
    public async Task The_enrolment_goes_to_the_address_the_session_holds()
    {
        var (sut, api, _, session) = BuildSut();
        session.BaseUrl = "https://reeve.example.org";
        string? beginBaseUrl = null;
        string? finishBaseUrl = null;
        api.BeginEnrollmentHandler = (baseUrl, _, _) =>
        {
            beginBaseUrl = baseUrl;
            return Task.FromResult(new WebAuthnBeginEnrollmentResponse("t", "{}"));
        };
        api.FinishEnrollmentHandler = (baseUrl, _, _) =>
        {
            finishBaseUrl = baseUrl;
            return Task.FromResult(new WebAuthnFinishEnrollmentResponse(Guid.NewGuid(), "Phone", ["internal"], DateTimeOffset.UtcNow, null, null, []));
        };

        await sut.EnrollAsync("Pixel 8", "step-up-token");

        beginBaseUrl.Should().Be("https://reeve.example.org");
        finishBaseUrl.Should().Be("https://reeve.example.org", "both doors must land on the SAME host the session is signed in to");
    }

    [Fact]
    public async Task The_attestation_is_submitted_against_the_token_begin_handed_back()
    {
        var (sut, api, _, _) = BuildSut();
        api.BeginEnrollmentHandler = (_, _, _) =>
            Task.FromResult(new WebAuthnBeginEnrollmentResponse("token-the-server-chose", "{}"));
        string? submittedToken = null;
        api.FinishEnrollmentHandler = (_, request, _) =>
        {
            submittedToken = request.ChallengeToken;
            return Task.FromResult(new WebAuthnFinishEnrollmentResponse(Guid.NewGuid(), "Phone", ["internal"], DateTimeOffset.UtcNow, null, null, []));
        };

        await sut.EnrollAsync("Pixel 8", "step-up-token");

        submittedToken.Should().Be("token-the-server-chose");
    }

    [Fact]
    public async Task The_webauthn_json_crosses_both_ways_verbatim()
    {
        var (sut, api, authenticator, _) = BuildSut();
        const string OptionsJson = "{\n  \"publicKey\": {\n    \"challenge\": \"AA A=\",\n    \"rp\": { \"id\": \"reeve.example.org\" }\n  }\n}";
        const string AttestationJson = "{\n  \"id\": \"abc\",\n  \"response\": { \"attestationObject\": \"o2M= x\" }\n}";
        api.BeginEnrollmentHandler = (_, _, _) => Task.FromResult(new WebAuthnBeginEnrollmentResponse("t", OptionsJson));
        authenticator.CreateHandler = (_, _) => Task.FromResult(new PasskeyResult(PasskeyOutcome.Success, AttestationJson, null));

        await sut.EnrollAsync("Pixel 8", "step-up-token");

        authenticator.LastRequestJson.Should().Be(OptionsJson, "Fido2NetLib already emits what Credential Manager consumes");
        api.LastFinishEnrollmentRequest!.AttestationResponseJson.Should().Be(AttestationJson,
            "one round of re-encoding fails every server-side check");
    }

    [Fact]
    public async Task A_phone_with_no_credential_manager_reports_Unavailable_without_calling_the_backend()
    {
        var (sut, api, authenticator, _) = BuildSut();
        authenticator.IsSupported = false;
        var beginCalls = 0;
        api.BeginEnrollmentHandler = (_, _, _) =>
        {
            beginCalls++;
            return Task.FromResult(new WebAuthnBeginEnrollmentResponse("t", "{}"));
        };

        var result = await sut.EnrollAsync("Pixel 8", "step-up-token");

        result.Status.Should().Be(PasskeyEnrollmentStatus.Unavailable,
            "the security screen must be able to say 'not on this phone' rather than leaving a button that does nothing");
        result.Message.Should().Be(PasskeyEnrollmentCopy.NoCredentialProvider);
        beginCalls.Should().Be(0);
    }

    [Fact]
    public async Task An_Unavailable_verdict_from_the_attempt_itself_is_also_Unavailable()
    {
        var (sut, api, authenticator, _) = BuildSut();
        authenticator.CreateHandler = (_, _) => Task.FromResult(new PasskeyResult(PasskeyOutcome.Unavailable, null, "no_create_provider"));

        var result = await sut.EnrollAsync("Pixel 8", "step-up-token");

        result.Status.Should().Be(PasskeyEnrollmentStatus.Unavailable,
            "IsSupported is a cheap probe, not a promise — the authoritative answer comes from the attempt");
        result.Message.Should().Be(PasskeyEnrollmentCopy.NoCredentialProvider);
        api.LastFinishEnrollmentRequest.Should().BeNull();
    }

    [Fact]
    public async Task An_unconfigured_server_is_told_apart_from_a_broken_one()
    {
        var (sut, api, _, _) = BuildSut();
        api.BeginEnrollmentHandler = (_, _, _) => throw new ApiException(503, "webauthn_not_configured");

        var result = await sut.EnrollAsync("Pixel 8", "step-up-token");

        result.Status.Should().Be(PasskeyEnrollmentStatus.NotConfigured,
            "503 webauthn_not_configured is a deployment fact — every Helm install today — not a fault");
        result.ErrorCode.Should().Be("webauthn_not_configured");
        result.Message.Should().Be(PasskeyEnrollmentCopy.NotConfigured);
        result.Message.Should().NotContain("webauthn_not_configured", "the frontend shipped that raw token to users once already");
    }

    [Fact]
    public async Task The_finish_door_reports_an_unconfigured_server_the_same_way()
    {
        var (sut, api, _, _) = BuildSut();
        api.FinishEnrollmentHandler = (_, _, _) => throw new ApiException(503, "webauthn_not_configured");

        var result = await sut.EnrollAsync("Pixel 8", "step-up-token");

        result.Status.Should().Be(PasskeyEnrollmentStatus.NotConfigured,
            "WebAuthnController gates BOTH enrolment doors (:74 and :123); covering one leaves the other lying");
    }

    [Fact]
    public async Task A_bare_503_is_NOT_reported_as_a_deliberate_operator_choice()
    {
        var (sut, api, _, _) = BuildSut();

        api.BeginEnrollmentHandler = (_, _, _) => throw new ApiException(503, "Service Unavailable");

        var result = await sut.EnrollAsync("Pixel 8", "step-up-token");

        result.Status.Should().Be(PasskeyEnrollmentStatus.Rejected);
        result.Status.Should().NotBe(PasskeyEnrollmentStatus.NotConfigured);
        result.ErrorCode.Should().Be("server_unavailable");
        result.Message.Should().Be(PasskeyEnrollmentCopy.ServerUnavailable);
    }

    [Fact]
    public async Task Dismissing_the_system_sheet_is_a_cancellation()
    {
        var (sut, api, authenticator, _) = BuildSut();
        authenticator.CreateHandler = (_, _) => Task.FromResult(new PasskeyResult(PasskeyOutcome.Cancelled, null, null));

        var result = await sut.EnrollAsync("Pixel 8", "step-up-token");

        result.Status.Should().Be(PasskeyEnrollmentStatus.Cancelled);
        result.Message.Should().BeNull("the user knows what they just dismissed; say nothing and stay put");
        api.LastFinishEnrollmentRequest.Should().BeNull();
    }

    [Fact]
    public async Task An_unlisted_app_signature_is_reported_distinguishably()
    {
        var (sut, api, _, _) = BuildSut();
        api.FinishEnrollmentHandler = (_, _, _) => throw new ApiException(400, "origin_not_allowed");

        var result = await sut.EnrollAsync("Pixel 8", "step-up-token");

        result.Status.Should().Be(PasskeyEnrollmentStatus.Rejected);
        result.ErrorCode.Should().Be("origin_not_allowed",
            "enrolment is where a developer running a Debug build against a Release-configured host hits this first");
        result.Message.Should().Be(PasskeyEnrollmentCopy.OriginNotAllowed);
    }

    [Fact]
    public async Task An_empty_name_is_refused_before_the_system_sheet_appears()
    {
        var (sut, api, authenticator, _) = BuildSut();

        var result = await sut.EnrollAsync("  ", "step-up-token");

        result.Status.Should().Be(PasskeyEnrollmentStatus.Rejected);
        result.ErrorCode.Should().Be("friendly_name_required");
        result.Message.Should().Be(PasskeyEnrollmentCopy.FriendlyNameRequired);
        authenticator.CreateCalls.Should().Be(0,
            "prompting for a fingerprint and then failing on a field we could have checked first is a rude flow");
        api.LastBeginEnrollmentRequest.Should().BeNull();
    }

    [Fact]
    public async Task A_failing_begin_never_reaches_the_system_sheet()
    {
        var (sut, api, authenticator, _) = BuildSut();
        api.BeginEnrollmentHandler = (_, _, _) => throw new ApiException(401, "Unauthenticated");

        var result = await sut.EnrollAsync("Pixel 8", "step-up-token");

        result.Status.Should().Be(PasskeyEnrollmentStatus.Rejected);
        result.ErrorCode.Should().Be("not_signed_in");
        result.Message.Should().Be(PasskeyEnrollmentCopy.NotSignedIn);
        authenticator.CreateCalls.Should().Be(0, "a fingerprint prompt for a call that already failed is theatre");
    }

    [Fact]
    public async Task A_platform_failure_is_a_rejection_that_keeps_its_diagnostic()
    {
        var (sut, _, authenticator, _) = BuildSut();
        authenticator.CreateHandler = (_, _) => Task.FromResult(new PasskeyResult(PasskeyOutcome.Failed, null, "create_credential_interrupted"));

        var result = await sut.EnrollAsync("Pixel 8", "step-up-token");

        result.Status.Should().Be(PasskeyEnrollmentStatus.Rejected);
        result.ErrorCode.Should().Be("create_credential_interrupted", "the head's own diagnostics are ours, and they are what a log needs");
        result.Message.Should().Be(PasskeyEnrollmentCopy.Failed);
    }

    [Fact]
    public async Task The_screen_tells_the_user_this_phone_is_already_on_the_account()
    {
        var (sut, api, authenticator, _) = BuildSut();
        authenticator.CreateHandler = (_, _) => Task.FromResult(new PasskeyResult(
            PasskeyOutcome.AlreadyRegistered, null, "androidx.credentials.exceptions.domerrors.InvalidStateError"));

        var result = await sut.EnrollAsync("Pixel 8", "step-up-token");

        result.Status.Should().Be(
            PasskeyEnrollmentStatus.AlreadyRegistered,
            "a correct refusal is its own answer. Folding it into Rejected costs the user the only sentence that "
            + "explains what happened, and folding it into Unavailable would withdraw the row from a phone that can "
            + "perfectly well hold a passkey — it already holds one");
        result.ErrorCode.Should().Be(
            "androidx.credentials.exceptions.domerrors.InvalidStateError",
            "the head's own diagnostic is ours, and it is what a log needs to tell this refusal from any other");
        result.Message.Should().Be(PasskeyEnrollmentCopy.AlreadyRegistered);
        result.Message.Should().NotBe(
            PasskeyEnrollmentCopy.Failed, "the right answer must not arrive as an apology");
        api.LastFinishEnrollmentRequest.Should().BeNull(
            "nothing was created, so there is no attestation to post — and the finish door would answer with prose");
    }

    [Fact]
    public void The_already_registered_copy_says_what_to_do_about_it()
    {
        PasskeyEnrollmentCopy.AlreadyRegistered.Should().Contain(
            "already registered",
            "the user's whole question is why adding the passkey failed. The answer names the cause in the first "
            + "sentence, in the same words the chooser uses");
        PasskeyEnrollmentCopy.AlreadyRegistered.Should().Contain(
            "remove",
            "no answer is a dead end: a user who really does want to re-register this phone has to be told that "
            + "removing the existing passkey is the way, or the screen has refused them with nowhere to go");
        PasskeyEnrollmentCopy.AlreadyRegistered.Should().NotContain(
            "could not be created",
            "the generic apology is exactly the wording this outcome exists to stop repeating");
    }

    [Fact]
    public void The_generic_failure_copy_names_the_likeliest_cause()
    {
        PasskeyEnrollmentCopy.Failed.Should().Contain(
            "already registered",
            "by a wide margin the likeliest reason an enrolment fails on a phone that can do passkeys is that this "
            + "phone is already on the account. A generic apology that names no cause leaves the user retrying the "
            + "one thing that cannot succeed");
        PasskeyEnrollmentCopy.Failed.Should().Contain(
            "authenticator app",
            "no answer is a dead end — the other second factor still works, and the copy has always said so");
    }

    [Fact]
    public async Task A_success_with_no_attestation_is_refused_rather_than_posted_as_an_empty_string()
    {
        var (sut, api, authenticator, _) = BuildSut();
        authenticator.CreateHandler = (_, _) => Task.FromResult(new PasskeyResult(PasskeyOutcome.Success, "   ", null));

        var result = await sut.EnrollAsync("Pixel 8", "step-up-token");

        result.Status.Should().Be(PasskeyEnrollmentStatus.Rejected);
        result.ErrorCode.Should().Be("empty_attestation");
        api.LastFinishEnrollmentRequest.Should().BeNull("the server answers attestation_response_required, which tells the user nothing");
    }

    [Theory]
    [InlineData("expired_challenge")]
    [InlineData("challenge_expired")]
    public async Task Both_spellings_of_a_dead_challenge_mean_start_again(string wireDetail)
    {
        var (sut, api, _, _) = BuildSut();
        api.FinishEnrollmentHandler = (_, _, _) => throw new ApiException(400, wireDetail);

        var result = await sut.EnrollAsync("Pixel 8", "step-up-token");

        result.Status.Should().Be(PasskeyEnrollmentStatus.Rejected);
        result.ErrorCode.Should().Be("expired_challenge");
        result.Message.Should().Be(PasskeyEnrollmentCopy.ExpiredChallenge);
    }

    [Theory]
    [InlineData("rate_limited")]
    [InlineData("Too Many Requests")]
    public async Task Too_many_attempts_says_so_instead_of_blaming_the_phone(string wireDetail)
    {
        var (sut, api, _, _) = BuildSut();
        api.FinishEnrollmentHandler = (_, _, _) => throw new ApiException(429, wireDetail);

        var result = await sut.EnrollAsync("Pixel 8", "step-up-token");

        result.ErrorCode.Should().Be("rate_limited");
        result.Message.Should().Be(PasskeyEnrollmentCopy.RateLimited);
    }

    [Theory]
    [InlineData(400, "FriendlyName must be at most 100 characters. (Parameter 'friendlyName')")]
    [InlineData(400, "One or more validation errors occurred.")]
    [InlineData(502, "Connection refused connecting to http://192.168.1.50:5000/api/users/me/2fa/webauthn/begin-enrollment")]
    [InlineData(500, "Internal Server Error")]
    public async Task Server_prose_never_becomes_user_facing_copy_nor_an_error_code(int status, string serverText)
    {
        var (sut, api, _, _) = BuildSut();
        api.BeginEnrollmentHandler = (_, _, _) => throw new ApiException(status, serverText);

        var result = await sut.EnrollAsync("Pixel 8", "step-up-token");

        result.Status.Should().Be(PasskeyEnrollmentStatus.Rejected);
        result.ErrorCode.Should().Be("enrollment_failed",
            "an unrecognised server string is not a code — passing it through is how server text reaches a screen");
        result.ErrorCode.Should().NotBe(serverText);
        result.Message.Should().Be(PasskeyEnrollmentCopy.Failed);
        result.Message.Should().NotContain("192.168", "a LAN address in a user-facing string is both noise and a disclosure");
        result.Message.Should().NotContain("Parameter");
    }

    [Theory]
    [InlineData(PasskeyEnrollmentStatus.Unavailable)]
    [InlineData(PasskeyEnrollmentStatus.NotConfigured)]
    [InlineData(PasskeyEnrollmentStatus.AlreadyRegistered)]
    [InlineData(PasskeyEnrollmentStatus.Rejected)]
    public void Every_status_the_user_has_to_read_about_has_copy_that_is_not_a_wire_token(PasskeyEnrollmentStatus status)
    {
        var message = PasskeyEnrollmentCopy.For(status, null);

        message.Should().NotBeNullOrWhiteSpace();
        message.Should().NotContain("_", "snake_case is the wire's vocabulary, never the user's");
        char.IsUpper(message![0]).Should().BeTrue();
        message.Should().EndWith(".");
    }

    [Fact]
    public void The_two_dead_end_answers_point_at_something_the_user_can_still_do()
    {
        PasskeyEnrollmentCopy.NoCredentialProvider.Should().Contain("authenticator app");
        PasskeyEnrollmentCopy.NotConfigured.Should().Contain("authenticator app");
    }

    [Fact]
    public void The_unconfigured_copy_blames_neither_the_account_nor_the_phone()
    {
        PasskeyEnrollmentCopy.NotConfigured.Should().Contain("has not been set up");
        PasskeyEnrollmentCopy.NotConfigured.Should().NotContain("error");
        PasskeyEnrollmentCopy.NotConfigured.Should().NotContain("failed");
    }

    [Fact]
    public void The_status_enum_covers_the_six_answers_the_screen_behaves_differently_about()
    {
        Enum.GetNames<PasskeyEnrollmentStatus>().Should().BeEquivalentTo(
            new[] { "Enrolled", "Cancelled", "Unavailable", "NotConfigured", "AlreadyRegistered", "Rejected" },
            "NotConfigured is separate from Rejected because 'your operator has not enabled this' and 'something "
            + "broke' need opposite words, and separate from Unavailable because one is the server and one is the "
            + "phone. AlreadyRegistered is separate from all three because the attempt did not fail at all: the "
            + "server excluded this phone's own credential and the authenticator obeyed. It keeps the row on the "
            + "screen, unlike Unavailable and NotConfigured, because the phone can hold a passkey — it holds one");
    }
}
