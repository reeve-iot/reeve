using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Tests;

public sealed class StepUpCoordinatorTests
{
    private sealed record Harness(
        StepUpCoordinator Sut,
        FakeAuthApiClient AuthApi,
        FakePasskeyAuthenticator Authenticator,
        ChallengeBinding Binding);

    private static Harness Build()
    {
        var authApi = new FakeAuthApiClient();
        var authenticator = new FakePasskeyAuthenticator();
        var binding = new ChallengeBinding();
        var session = new SessionService(
            authApi, new FakeApiConfigurationStore(), new FakeCookieSessionStore(), binding);

        return new Harness(
            new StepUpCoordinator(authApi, session, binding, authenticator), authApi, authenticator, binding);
    }

    [Fact]
    public async Task A_backup_code_returns_a_token()
    {
        var h = Build();
        h.AuthApi.StepUpBeginHandler = (_, _, _) => Task.FromResult(
            new StepUpBeginResponse("tok", ["backup_code"]));
        h.AuthApi.StepUpVerifyHandler = (_, _, _) => Task.FromResult(
            new StepUpVerifyResponse("step-up-token", DateTimeOffset.UtcNow.AddMinutes(5)));

        var result = await h.Sut.ConfirmWithBackupCodeAsync(StepUpPurpose.DisableTwoFactor, "AAAAA-BBBBB");

        result.Status.Should().Be(StepUpStatus.Confirmed);
        result.Token.Should().Be("step-up-token");
    }

    [Fact]
    public async Task A_totp_code_returns_a_token()
    {
        var h = Build();
        h.AuthApi.StepUpVerifyHandler = (_, _, _) => Task.FromResult(
            new StepUpVerifyResponse("step-up-token", DateTimeOffset.UtcNow.AddMinutes(5)));

        var result = await h.Sut.ConfirmWithTotpAsync(StepUpPurpose.RegenerateBackupCodes, "123456");

        result.Status.Should().Be(StepUpStatus.Confirmed);
        result.Token.Should().Be("step-up-token");
        h.AuthApi.LastStepUpVerifyRequest!.Totp.Should().Be("123456");
        h.AuthApi.LastStepUpVerifyRequest!.BackupCode.Should().BeNull(
            "the server refuses a request that carries neither and reads the TOTP branch first — sending both "
            + "would make which factor was actually spent depend on the server's arm order");
    }

    [Fact]
    public async Task A_refusal_carries_a_code_from_the_closed_vocabulary_and_never_the_servers_prose()
    {
        var h = Build();
        h.AuthApi.StepUpVerifyHandler = (_, _, _) =>
            throw new ApiException(401, "expired_challenge");

        var result = await h.Sut.ConfirmWithBackupCodeAsync(StepUpPurpose.DisableTwoFactor, "AAAAA-BBBBB");

        result.Status.Should().Be(StepUpStatus.Refused);
        result.Message.Should().NotContain("expired_challenge");
        result.Message.Should().Be(StepUpCopy.Refused);
    }

    [Fact]
    public async Task A_transport_failure_is_reported_rather_than_thrown_out_of_a_bound_command()
    {
        var h = Build();
        h.AuthApi.StepUpBeginHandler = (_, _, _) => throw new HttpRequestException("dns");

        var act = async () => await h.Sut.ConfirmWithBackupCodeAsync(StepUpPurpose.DisableTwoFactor, "x");

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task A_transport_failure_says_the_server_did_not_answer_rather_than_blaming_the_code()
    {
        var h = Build();
        h.AuthApi.StepUpBeginHandler = (_, _, _) => throw new HttpRequestException("dns");

        var result = await h.Sut.ConfirmWithBackupCodeAsync(StepUpPurpose.DisableTwoFactor, "AAAAA-BBBBB");

        result.Status.Should().Be(StepUpStatus.Refused);
        result.Token.Should().BeNull();
        result.Message.Should().Be(
            StepUpCopy.Unreachable,
            "\"check the code and try again\" over a dead connection sends the user to re-read a code that was "
            + "never looked at");
    }

    [Fact]
    public async Task Both_doors_carry_the_binding_verifier_and_it_is_the_same_value()
    {
        var h = Build();
        h.AuthApi.StepUpVerifyHandler = (_, _, _) => Task.FromResult(
            new StepUpVerifyResponse("step-up-token", DateTimeOffset.UtcNow.AddMinutes(5)));

        await h.Sut.ConfirmWithBackupCodeAsync(StepUpPurpose.DisableTwoFactor, "AAAAA-BBBBB");

        var minted = h.AuthApi.LastStepUpBeginRequest!.BindingVerifier;
        minted.Should().NotBeNullOrWhiteSpace();
        h.AuthApi.LastStepUpVerifyRequest!.BindingVerifier.Should().Be(minted);
    }

    [Fact]
    public async Task The_verifier_is_dropped_once_the_ceremony_is_over()
    {
        var h = Build();
        h.AuthApi.StepUpVerifyHandler = (_, _, _) => Task.FromResult(
            new StepUpVerifyResponse("step-up-token", DateTimeOffset.UtcNow.AddMinutes(5)));

        await h.Sut.ConfirmWithBackupCodeAsync(StepUpPurpose.DisableTwoFactor, "AAAAA-BBBBB");

        h.Binding.Verifier.Should().BeNull();
    }

    [Theory]
    [InlineData(StepUpPurpose.DisableTwoFactor, "disable_2fa")]
    [InlineData(StepUpPurpose.RevokeCredential, "revoke_credential")]
    [InlineData(StepUpPurpose.RegenerateBackupCodes, "regenerate_backup_codes")]
    [InlineData(StepUpPurpose.AddFactor, "add_factor")]
    [InlineData(StepUpPurpose.CreatePassword, "create_password")]
    public async Task The_purpose_reaches_the_server_in_the_spelling_it_maps(StepUpPurpose purpose, string wire)
    {
        var h = Build();
        h.AuthApi.StepUpVerifyHandler = (_, _, _) => Task.FromResult(
            new StepUpVerifyResponse("step-up-token", DateTimeOffset.UtcNow.AddMinutes(5)));

        await h.Sut.ConfirmWithBackupCodeAsync(purpose, "AAAAA-BBBBB");

        h.AuthApi.LastStepUpBeginRequest!.Purpose.Should().Be(wire);
    }

    [Fact]
    public async Task A_blank_answer_never_leaves_the_device()
    {
        var h = Build();

        var result = await h.Sut.ConfirmWithBackupCodeAsync(StepUpPurpose.DisableTwoFactor, "   ");

        result.Status.Should().Be(StepUpStatus.Refused);
        h.AuthApi.StepUpBeginCalls.Should().Be(
            0,
            "the begin door is rate-limited at ten per user per hour, and the server answers a blank answer "
            + "with a refusal the client can see coming");
    }

    [Fact]
    public async Task A_passkey_assertion_returns_a_token()
    {
        var h = Build();
        h.AuthApi.StepUpBeginHandler = (_, _, _) => Task.FromResult(
            new StepUpBeginResponse("tok", ["webauthn"]));
        h.AuthApi.StepUpVerifyAssertionHandler = (_, _, _) => Task.FromResult(
            new StepUpVerifyResponse("step-up-token", DateTimeOffset.UtcNow.AddMinutes(5)));

        var result = await h.Sut.ConfirmWithPasskeyAsync(StepUpPurpose.RevokeCredential);

        result.Status.Should().Be(StepUpStatus.Confirmed);
        result.Token.Should().Be("step-up-token");
        h.AuthApi.LastStepUpBeginAssertionRequest!.BindingVerifier.Should().NotBeNullOrWhiteSpace();
        h.AuthApi.LastStepUpVerifyAssertionRequest!.BindingVerifier.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task A_dismissed_system_sheet_is_a_cancel_and_says_nothing()
    {
        var h = Build();
        h.Authenticator.AssertionHandler = (_, _) =>
            Task.FromResult(new PasskeyResult(PasskeyOutcome.Cancelled, null, null));

        var result = await h.Sut.ConfirmWithPasskeyAsync(StepUpPurpose.DisableTwoFactor);

        result.Status.Should().Be(StepUpStatus.Cancelled);
        result.Message.Should().BeNull("the user closed the sheet themselves; reading it back to them is noise");
    }

    [Fact]
    public async Task A_phone_with_no_credential_provider_is_not_told_to_check_its_code()
    {
        var h = Build();
        h.Authenticator.IsSupported = false;

        var result = await h.Sut.ConfirmWithPasskeyAsync(StepUpPurpose.DisableTwoFactor);

        result.Status.Should().Be(StepUpStatus.Refused);
        result.Message.Should().Be(
            StepUpCopy.PasskeyUnavailable,
            "there is no code on this branch, so the generic refusal names something the user cannot act on");
        h.AuthApi.StepUpBeginCalls.Should().Be(0);
    }
}
