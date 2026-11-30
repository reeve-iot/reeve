using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Tests;

public sealed class StepUpPromptOfferTests
{
    private sealed record Harness(
        StepUpPrompt Sut, FakeDialogService Dialogs, FakeAuthApiClient AuthApi, FakePasskeyAuthenticator Passkey);

    private static Harness Build(bool passkeySupported, params string[] offeredMethods)
    {
        var authApi = new FakeAuthApiClient
        {
            StepUpBeginHandler = (_, _, _) => Task.FromResult(new StepUpBeginResponse("tok", offeredMethods)),
        };
        var binding = new ChallengeBinding();
        var session = new SessionService(
            authApi, new FakeApiConfigurationStore(), new FakeCookieSessionStore(), binding);
        var dialogs = new FakeDialogService();
        var passkey = new FakePasskeyAuthenticator { IsSupported = passkeySupported };

        return new Harness(
            new StepUpPrompt(dialogs, new StepUpCoordinator(authApi, session, binding, passkey)),
            dialogs,
            authApi,
            passkey);
    }

    private static void Types(Harness h, string answer) =>
        h.Dialogs.DisplayPromptHandler = (_, _, _, _, _, _, _, _) => Task.FromResult<string?>(answer);

    [Fact]
    public async Task An_offer_without_totp_never_invites_an_authenticator_code()
    {
        var h = Build(passkeySupported: false, "backup_code");
        Types(h, "123456");

        var token = await h.Sut.ConfirmAsync(StepUpPurpose.AddFactor);

        token.Should().Be("step-up-token");
        h.Dialogs.Prompts.Should().ContainSingle();
        h.Dialogs.Prompts[0].Message.Should().Be(StepUpPrompt.BackupCodeOnlyMessage);
        h.Dialogs.Prompts[0].Placeholder.Should().Be(StepUpPrompt.BackupCodeOnlyPlaceholder);

        h.AuthApi.LastStepUpVerifyRequest!.BackupCode.Should().Be("123456");
        h.AuthApi.LastStepUpVerifyRequest!.Totp.Should().BeNull();
    }

    [Fact]
    public async Task An_offer_without_backup_codes_asks_only_for_the_authenticator_code()
    {
        var h = Build(passkeySupported: false, "totp");
        Types(h, "123456");

        var token = await h.Sut.ConfirmAsync(StepUpPurpose.DisableTwoFactor);

        token.Should().Be("step-up-token");
        h.Dialogs.Prompts.Should().ContainSingle();
        h.Dialogs.Prompts[0].Message.Should().Be(StepUpPrompt.TotpOnlyMessage);
        h.Dialogs.Prompts[0].Placeholder.Should().Be(StepUpPrompt.TotpOnlyPlaceholder);
        h.AuthApi.LastStepUpVerifyRequest!.Totp.Should().Be("123456");
        h.AuthApi.LastStepUpVerifyRequest!.BackupCode.Should().BeNull();
    }

    [Fact]
    public async Task Both_code_doors_offered_is_the_sheet_that_already_shipped()
    {
        var h = Build(passkeySupported: false, "totp", "backup_code");
        Types(h, "ABCDE-FGHIJ");

        var token = await h.Sut.ConfirmAsync(StepUpPurpose.RegenerateBackupCodes);

        token.Should().Be("step-up-token");
        h.Dialogs.Prompts.Should().ContainSingle();
        h.Dialogs.Prompts[0].Message.Should().Be(
            "Enter the 6-digit code from your authenticator app, or one of your backup codes.");
        h.Dialogs.Prompts[0].Placeholder.Should().Be("000000 or a backup code");
        h.AuthApi.LastStepUpVerifyRequest!.BackupCode.Should().Be("ABCDE-FGHIJ");
    }

    [Fact]
    public async Task A_passkey_is_offered_when_the_server_offers_webauthn()
    {
        var h = Build(passkeySupported: true, "webauthn", "backup_code");
        h.Dialogs.DisplayConfirmHandler = (_, _, _, _) => Task.FromResult(true);

        var token = await h.Sut.ConfirmAsync(StepUpPurpose.AddFactor);

        token.Should().Be("step-up-token");
        h.Passkey.AssertionCalls.Should().Be(1, "the passkey door must actually be driven");
        h.Dialogs.Confirms.Should().ContainSingle();
        h.Dialogs.Confirms[0].Accept.Should().Be(StepUpPrompt.UsePasskeyAction);
        h.Dialogs.Confirms[0].Cancel.Should().Be(StepUpPrompt.EnterCodeAction);

        h.Dialogs.Prompts.Should().BeEmpty();
    }

    [Fact]
    public async Task Declining_the_passkey_falls_back_to_the_code_door_the_server_offered()
    {
        var h = Build(passkeySupported: true, "webauthn", "backup_code");
        h.Dialogs.DisplayConfirmHandler = (_, _, _, _) => Task.FromResult(false);
        Types(h, "ABCDE-FGHIJ");

        var token = await h.Sut.ConfirmAsync(StepUpPurpose.AddFactor);

        token.Should().Be("step-up-token");
        h.Passkey.AssertionCalls.Should().Be(0);
        h.Dialogs.Prompts.Should().ContainSingle();
        h.Dialogs.Prompts[0].Message.Should().Be(StepUpPrompt.BackupCodeOnlyMessage);
        h.AuthApi.LastStepUpVerifyRequest!.BackupCode.Should().Be("ABCDE-FGHIJ");
    }

    [Fact]
    public async Task A_passkey_only_account_is_taken_straight_to_the_sensor()
    {
        var h = Build(passkeySupported: true, "webauthn");

        var token = await h.Sut.ConfirmAsync(StepUpPurpose.RevokeCredential);

        token.Should().Be("step-up-token");
        h.Passkey.AssertionCalls.Should().Be(1);
        h.Dialogs.Prompts.Should().BeEmpty();
        h.Dialogs.Confirms.Should().BeEmpty();
    }

    [Fact]
    public async Task A_phone_with_no_credential_provider_says_so_rather_than_opening_a_dead_box()
    {
        var h = Build(passkeySupported: false, "webauthn");

        var token = await h.Sut.ConfirmAsync(StepUpPurpose.RevokeCredential);

        token.Should().BeNull();
        h.Dialogs.Prompts.Should().BeEmpty();
        h.Dialogs.Alerts.Should().ContainSingle();
        h.Dialogs.Alerts[0].Message.Should().Be(
            "This phone cannot answer with a passkey — no passkey provider is set up on it. Use a code "
            + "from your authenticator app or a backup code instead.");
    }

    [Fact]
    public async Task A_phone_with_no_credential_provider_is_not_interrupted_when_a_code_will_do()
    {
        var h = Build(passkeySupported: false, "webauthn", "backup_code");
        Types(h, "ABCDE-FGHIJ");

        var token = await h.Sut.ConfirmAsync(StepUpPurpose.AddFactor);

        token.Should().Be("step-up-token");
        h.Dialogs.Confirms.Should().BeEmpty();
        h.Dialogs.Alerts.Should().BeEmpty();
        h.Dialogs.Prompts.Should().ContainSingle();
        h.Dialogs.Prompts[0].Message.Should().Be(StepUpPrompt.BackupCodeOnlyMessage);
    }

    [Fact]
    public async Task An_account_whose_only_answer_is_its_password_is_asked_for_it_first()
    {
        var h = Build(passkeySupported: false, "password");
        Types(h, "hunter2");

        var token = await h.Sut.ConfirmAsync(StepUpPurpose.CreatePassword);

        token.Should().Be("step-up-token");
        h.Dialogs.Prompts.Should().ContainSingle();
        h.Dialogs.Prompts[0].Message.Should().Be(StepUpPrompt.PasswordMessage);
        h.AuthApi.LastStepUpVerifyPasswordRequest!.Password.Should().Be("hunter2");
    }

    [Fact]
    public async Task An_empty_offer_explains_itself_and_opens_nothing()
    {
        var h = Build(passkeySupported: true);

        var token = await h.Sut.ConfirmAsync(StepUpPurpose.AddFactor);

        token.Should().BeNull();
        h.Dialogs.Prompts.Should().BeEmpty();
        h.Dialogs.Alerts.Should().ContainSingle();
        h.Dialogs.Alerts[0].Message.Should().Be(
            "This account cannot confirm it's you on this server right now. Nothing you can do here will "
            + "change that — ask whoever operates this Reeve server to look at it.");

        h.Dialogs.Alerts[0].Message.Should().NotContainEquivalentOf("administrator to set a password");
    }
}
