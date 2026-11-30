using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core.Services;
using Reeve.Mobile.Core.ViewModels;

namespace Reeve.Mobile.Tests;

public sealed class StepUpCoordinatorFallbackTests
{
    private sealed record Harness(StepUpCoordinator Sut, FakeAuthApiClient AuthApi, ChallengeBinding Binding);

    private static Harness Build()
    {
        var authApi = new FakeAuthApiClient();
        var binding = new ChallengeBinding();
        var session = new SessionService(
            authApi, new FakeApiConfigurationStore(), new FakeCookieSessionStore(), binding);

        return new Harness(
            new StepUpCoordinator(authApi, session, binding, new FakePasskeyAuthenticator()), authApi, binding);
    }

    private static void Offers(Harness h, params string[] methods) =>
        h.AuthApi.StepUpBeginHandler = (_, _, _) => Task.FromResult(new StepUpBeginResponse("tok", methods));

    [Fact]
    public async Task A_password_answers_the_challenge_when_the_server_offers_password()
    {
        var h = Build();
        Offers(h, "password");

        var result = await h.Sut.ConfirmWithPasswordAsync(StepUpPurpose.AddFactor, "hunter2");

        result.Status.Should().Be(StepUpStatus.Confirmed);
        result.Token.Should().Be("step-up-token");

        h.AuthApi.StepUpVerifyPasswordCalls.Should().Be(1);
        h.AuthApi.StepUpVerifyCalls.Should().Be(0);
        h.AuthApi.LastStepUpVerifyPasswordRequest!.Password.Should().Be("hunter2");
        h.AuthApi.LastStepUpVerifyPasswordRequest.BindingVerifier
            .Should().Be(h.AuthApi.LastStepUpBeginRequest!.BindingVerifier);
    }

    [Theory]
    [InlineData("totp")]
    [InlineData("webauthn")]
    [InlineData("backup_code")]
    public async Task A_password_is_never_sent_when_the_account_still_has_a_second_factor(string method)
    {
        var h = Build();
        Offers(h, method);

        var result = await h.Sut.ConfirmWithPasswordAsync(StepUpPurpose.AddFactor, "hunter2");

        result.Status.Should().Be(StepUpStatus.Refused);
        result.ErrorCode.Should().Be(StepUpCoordinator.PasswordNotOfferedCode);
        result.Message.Should().Be(StepUpCopy.PasswordNotOffered);

        h.AuthApi.StepUpVerifyPasswordCalls.Should().Be(0);
        h.AuthApi.LastStepUpVerifyPasswordRequest.Should().BeNull();
    }

    [Fact]
    public async Task A_provider_only_account_is_told_where_it_can_finish_rather_than_to_check_a_code()
    {
        var h = Build();
        Offers(h, "provider");

        var result = await h.Sut.ConfirmWithTotpAsync(StepUpPurpose.AddFactor, "123456");

        result.Status.Should().Be(StepUpStatus.Refused);
        result.ErrorCode.Should().Be(StepUpCoordinator.ProviderOnlyCode);
        result.Message.Should().Be(StepUpCopy.ProviderOnly);
        result.Message.Should().NotBe(StepUpCopy.Refused);

        h.AuthApi.StepUpVerifyCalls.Should().Be(0);
    }

    [Fact]
    public async Task An_empty_offer_explains_the_account_state_instead_of_blaming_the_code()
    {
        var h = Build();
        Offers(h);

        var result = await h.Sut.ConfirmWithTotpAsync(StepUpPurpose.AddFactor, "123456");

        result.Status.Should().Be(StepUpStatus.Refused);
        result.ErrorCode.Should().Be(StepUpCoordinator.NoMethodsCode);
        result.Message.Should().Be(StepUpCopy.NoMethods);

        result.Message.Should().Be(
            "This account cannot confirm it's you on this server right now. Nothing you can do here will change "
            + "that — ask whoever operates this Reeve server to look at it.");

        result.Message.Should().NotContainEquivalentOf("administrator to set a password");

        h.AuthApi.StepUpVerifyCalls.Should().Be(0);
    }

    [Fact]
    public async Task The_verifier_is_dropped_even_when_the_offer_is_refused_before_any_answer()
    {
        var h = Build();
        Offers(h);

        await h.Sut.ConfirmWithPasswordAsync(StepUpPurpose.CreatePassword, "hunter2");

        h.Binding.Verifier.Should().BeNull();
    }

    [Fact]
    public async Task A_blank_password_never_leaves_the_device()
    {
        var h = Build();

        var result = await h.Sut.ConfirmWithPasswordAsync(StepUpPurpose.CreatePassword, "");

        result.ErrorCode.Should().Be(StepUpCoordinator.AnswerRequiredCode);
        h.AuthApi.StepUpBeginCalls.Should().Be(0);
    }
}

public sealed class SecurityViewModelEnrolmentGateTests
{
    private sealed record Harness(SecurityViewModel Sut, FakeTwoFactorApiClient TwoFactorApi, FakeStepUpPrompt StepUp);

    private static Harness Build()
    {
        var twoFactorApi = new FakeTwoFactorApiClient();
        var stepUp = new FakeStepUpPrompt();
        var authApi = new FakeAuthApiClient();
        var session = new SessionService(
            authApi, new FakeApiConfigurationStore(), new FakeCookieSessionStore(), new ChallengeBinding());

        var sut = new SecurityViewModel(
            twoFactorApi,
            new TwoFactorEnrollmentState(),
            new FakeDialogService(),
            new FakeAuthenticatorAppLauncher(),
            new FakeNavigator(),
            new PasskeyEnrollmentCoordinator(authApi, session, new FakePasskeyAuthenticator()),
            new FakeDeviceNameProvider(),
            new PasskeyRecoveryCodeState(),
            stepUp,
            authApi,
            session);

        return new Harness(sut, twoFactorApi, stepUp);
    }

    [Fact]
    public async Task Both_halves_of_the_TOTP_enrolment_carry_the_SAME_proof_from_ONE_ceremony()
    {
        var h = Build();
        h.StepUp.NextToken = "proof-1";

        await h.Sut.BeginEnrollmentCommand.ExecuteAsync(null);
        h.Sut.BackupCodesAcknowledged = true;
        h.Sut.ContinueToConfirmCommand.Execute(null);
        h.Sut.TotpCode = "123456";
        await h.Sut.ConfirmEnrollmentCommand.ExecuteAsync(null);

        h.TwoFactorApi.EnrollRequests.Should().ContainSingle()
            .Which.StepUpToken.Should().Be("proof-1");
        h.TwoFactorApi.ConfirmRequests.Should().ContainSingle()
            .Which.StepUpToken.Should().Be("proof-1");

        h.StepUp.Calls.Should().Be(1);
        h.StepUp.Purposes.Should().AllBeEquivalentTo(StepUpPurpose.AddFactor);
    }

    [Fact]
    public async Task A_cancelled_ceremony_never_reaches_the_enrolment_door()
    {
        var h = Build();
        h.StepUp.NextToken = null;

        await h.Sut.BeginEnrollmentCommand.ExecuteAsync(null);

        h.TwoFactorApi.EnrollCalls.Should().Be(0);
        h.TwoFactorApi.EnrollRequests.Should().BeEmpty();
    }
}

public sealed class StepUpPromptPasswordFallbackTests
{
    private sealed record Harness(StepUpPrompt Sut, FakeDialogService Dialogs, FakeAuthApiClient AuthApi);

    private static Harness Build(params string[] offeredMethods)
    {
        var authApi = new FakeAuthApiClient
        {
            StepUpBeginHandler = (_, _, _) => Task.FromResult(new StepUpBeginResponse("tok", offeredMethods)),
        };
        var binding = new ChallengeBinding();
        var session = new SessionService(
            authApi, new FakeApiConfigurationStore(), new FakeCookieSessionStore(), binding);
        var dialogs = new FakeDialogService();

        return new Harness(
            new StepUpPrompt(
                dialogs, new StepUpCoordinator(authApi, session, binding, new FakePasskeyAuthenticator())),
            dialogs,
            authApi);
    }

    [Fact]
    public async Task An_account_whose_only_answer_is_its_password_is_asked_for_it()
    {
        var h = Build("password");
        h.Dialogs.DisplayPromptHandler = (_, _, _, _, _, _, _, _) => Task.FromResult<string?>("hunter2");

        var token = await h.Sut.ConfirmAsync(StepUpPurpose.CreatePassword);

        token.Should().Be("step-up-token");
        h.AuthApi.LastStepUpVerifyPasswordRequest!.Password.Should().Be("hunter2");

        h.Dialogs.Prompts.Should().ContainSingle();
        h.Dialogs.Prompts[0].Message.Should().Be(StepUpPrompt.PasswordMessage);

        h.Dialogs.Alerts.Should().BeEmpty();
    }

    [Fact]
    public async Task An_ordinary_account_is_never_asked_for_its_password()
    {
        var h = Build("totp");
        h.Dialogs.DisplayPromptHandler = (_, _, _, _, _, _, _, _) => Task.FromResult<string?>("123456");

        await h.Sut.ConfirmAsync(StepUpPurpose.AddFactor);

        h.Dialogs.Prompts.Should().ContainSingle();
        h.AuthApi.StepUpVerifyPasswordCalls.Should().Be(0);
    }

    [Fact]
    public async Task Declining_the_password_prompt_is_a_cancel_and_says_nothing()
    {
        var h = Build("password");
        h.Dialogs.DisplayPromptHandler = (_, _, _, _, _, _, _, _) => Task.FromResult<string?>(null);

        var token = await h.Sut.ConfirmAsync(StepUpPurpose.CreatePassword);

        token.Should().BeNull();
        h.Dialogs.Alerts.Should().BeEmpty();
        h.AuthApi.StepUpVerifyPasswordCalls.Should().Be(0);
    }
}
