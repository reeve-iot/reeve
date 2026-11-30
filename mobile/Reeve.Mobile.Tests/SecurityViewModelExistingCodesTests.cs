using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Services;
using Reeve.Mobile.Core.ViewModels;

namespace Reeve.Mobile.Tests;

public sealed class SecurityViewModelExistingCodesTests
{
    private sealed record Harness(
        SecurityViewModel Sut,
        FakeTwoFactorApiClient TwoFactorApi,
        ITwoFactorEnrollmentState Enrollment);

    private static Harness Build(ITwoFactorEnrollmentState? enrollmentState = null)
    {
        var twoFactorApi = new FakeTwoFactorApiClient();
        var enrollment = enrollmentState ?? new TwoFactorEnrollmentState();
        var authApi = new FakeAuthApiClient();
        var session = new SessionService(
            authApi, new FakeApiConfigurationStore(), new FakeCookieSessionStore(), new ChallengeBinding());

        var sut = new SecurityViewModel(
            twoFactorApi,
            enrollment,
            new FakeDialogService(),
            new FakeAuthenticatorAppLauncher(),
            new FakeNavigator(),
            new PasskeyEnrollmentCoordinator(authApi, session, new FakePasskeyAuthenticator()),
            new FakeDeviceNameProvider(),
            new PasskeyRecoveryCodeState(),
            new FakeStepUpPrompt(),
            authApi,
            session);

        return new Harness(sut, twoFactorApi, enrollment);
    }

    private static void EnrollmentMintsNoCodes(FakeTwoFactorApiClient api) =>
        api.EnrollHandler = _ => Task.FromResult(new TotpEnrollClientResponse(
            "JBSWY3DPEHPK3PXP",
            "otpauth://totp/Reeve:alex%40example.com?secret=JBSWY3DPEHPK3PXP&issuer=Reeve",
            []));

    [Fact]
    public async Task An_enrolment_that_minted_no_codes_skips_the_codes_step()
    {
        var h = Build();
        EnrollmentMintsNoCodes(h.TwoFactorApi);

        await h.Sut.BeginEnrollmentCommand.ExecuteAsync(null);

        h.Sut.Step.Should().Be(
            SecurityScreenStep.ConfirmCode,
            "there is nothing to save, and the codes step over an empty box tells the user their account's whole "
            + "recovery is a blank page");
        h.Sut.ShowsBackupCodesStep.Should().BeFalse();
        h.Sut.EnrollmentIssuedCodes.Should().BeFalse();
    }

    [Fact]
    public async Task An_enrolment_that_minted_codes_still_shows_them()
    {
        var h = Build();

        await h.Sut.BeginEnrollmentCommand.ExecuteAsync(null);

        h.Sut.Step.Should().Be(SecurityScreenStep.SaveCodes);
        h.Sut.EnrollmentIssuedCodes.Should().BeTrue();
        h.Sut.BackupCodes.Should().NotBeEmpty();
    }

    [Fact]
    public async Task The_skipped_step_is_explained_rather_than_merely_dropped()
    {
        var h = Build();
        EnrollmentMintsNoCodes(h.TwoFactorApi);

        await h.Sut.BeginEnrollmentCommand.ExecuteAsync(null);

        h.Sut.ShowsExistingCodesNotice.Should().BeTrue();
        SecurityViewModel.ExistingCodesKeptNotice.Should().Contain(
            "still works", "the point of the sentence is that nothing was lost");
        SecurityViewModel.ExistingCodesKeptNotice.Should().Contain(
            SecurityViewModel.RegenerateCodesActionLabel,
            "a user who no longer has the set needs the name of the row that replaces it, not reassurance");
    }

    [Fact]
    public async Task The_notice_stays_off_when_this_enrolment_issued_its_own_codes()
    {
        var h = Build();

        await h.Sut.BeginEnrollmentCommand.ExecuteAsync(null);
        h.Sut.BackupCodesAcknowledged = true;
        h.Sut.ContinueToConfirmCommand.Execute(null);

        h.Sut.Step.Should().Be(SecurityScreenStep.ConfirmCode);
        h.Sut.ShowsExistingCodesNotice.Should().BeFalse(
            "these codes were shown, one screen back — telling this user nothing was issued is false");
    }

    [Fact]
    public async Task Confirming_is_not_gated_on_acknowledging_codes_that_were_never_shown()
    {
        var h = Build();
        EnrollmentMintsNoCodes(h.TwoFactorApi);
        await h.Sut.BeginEnrollmentCommand.ExecuteAsync(null);
        h.Sut.TotpCode = "123456";

        await h.Sut.ConfirmEnrollmentCommand.ExecuteAsync(null);

        h.Sut.BackupCodesAcknowledged.Should().BeFalse("nothing asked for it, and nothing could have");
        h.TwoFactorApi.ConfirmedCodes.Should().ContainSingle().Which.Should().Be("123456");
        h.Sut.ErrorMessage.Should().BeEmpty();
    }

    [Fact]
    public async Task Confirming_is_still_gated_when_codes_were_shown_and_not_acknowledged()
    {
        var h = Build();
        await h.Sut.BeginEnrollmentCommand.ExecuteAsync(null);
        h.Sut.BackupCodesAcknowledged = true;
        h.Sut.ContinueToConfirmCommand.Execute(null);
        h.Sut.BackupCodesAcknowledged = false;
        h.Sut.TotpCode = "123456";

        await h.Sut.ConfirmEnrollmentCommand.ExecuteAsync(null);

        h.TwoFactorApi.ConfirmedCodes.Should().BeEmpty();
        h.Sut.ErrorMessage.Should().Be(SecurityViewModel.BackupCodesUnacknowledgedMessage);
    }

    [Fact]
    public async Task A_rebuilt_screen_returns_to_the_confirm_step_not_the_empty_sheet()
    {
        var carrier = new TwoFactorEnrollmentState();
        var first = Build(carrier);
        EnrollmentMintsNoCodes(first.TwoFactorApi);
        await first.Sut.BeginEnrollmentCommand.ExecuteAsync(null);

        var rebuilt = Build(carrier);
        await rebuilt.Sut.InitializeAsync();

        rebuilt.Sut.Step.Should().Be(SecurityScreenStep.ConfirmCode);
        rebuilt.Sut.Secret.Should().Be("JBSWY3DPEHPK3PXP", "the enrolment itself is still the one to finish");
        rebuilt.Sut.ShowsExistingCodesNotice.Should().BeTrue();
    }

    [Fact]
    public async Task A_rebuilt_screen_still_returns_to_codes_it_has_not_finished_showing()
    {
        var carrier = new TwoFactorEnrollmentState();
        var first = Build(carrier);
        await first.Sut.BeginEnrollmentCommand.ExecuteAsync(null);
        first.Sut.BackupCodesAcknowledged = true;

        var rebuilt = Build(carrier);
        await rebuilt.Sut.InitializeAsync();

        rebuilt.Sut.Step.Should().Be(SecurityScreenStep.SaveCodes);
        rebuilt.Sut.BackupCodes.Should().NotBeEmpty();
    }
}
