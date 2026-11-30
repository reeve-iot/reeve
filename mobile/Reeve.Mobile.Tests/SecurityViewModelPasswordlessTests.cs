using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core.Services;
using Reeve.Mobile.Core.ViewModels;

namespace Reeve.Mobile.Tests;

public sealed class SecurityViewModelPasswordlessTests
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

    private static TotpStatusClientResponse ConfirmedStatus(bool hasPassword) =>
        new(true, true, DateTimeOffset.UtcNow, null, 2)
        {
            TwoFactorEnabled = true,
            ActivePasskeys = 0,
            HasPassword = hasPassword,
        };

    [Fact]
    public async Task An_account_with_no_password_is_not_shown_a_password_field()
    {
        var h = Build();
        h.TwoFactorApi.StatusResult = ConfirmedStatus(hasPassword: false);

        await h.Sut.InitializeAsync();

        h.Sut.RequiresPassword.Should().BeFalse(
            "the label and the masked entry on both forms are bound to this");
    }

    [Fact]
    public async Task An_account_with_a_password_is_shown_one()
    {
        var h = Build();
        h.TwoFactorApi.StatusResult = ConfirmedStatus(hasPassword: true);

        await h.Sut.InitializeAsync();

        h.Sut.RequiresPassword.Should().BeTrue();
    }

    [Fact]
    public void The_field_is_assumed_present_until_the_status_says_otherwise()
    {
        var h = Build();

        h.Sut.RequiresPassword.Should().BeTrue();
    }

    [Fact]
    public async Task The_notice_above_the_form_stops_promising_a_password_step_that_is_not_coming()
    {
        var h = Build();
        h.TwoFactorApi.StatusResult = ConfirmedStatus(hasPassword: false);
        await h.Sut.InitializeAsync();

        h.Sut.StepUpNotice.Should().Be(SecurityViewModel.StepUpAnnouncementWithoutPassword);
        h.Sut.StepUpNotice.Should().NotContain("After your password");
        h.Sut.StepUpNotice.Should().Contain(
            "passkey", "the sheet offers it whenever the server does, so the warning must name it");
        h.Sut.StepUpNotice.Should().Contain(
            "uses that code up", "the cost clause is the half that surprises people, on both wordings");
    }

    [Fact]
    public async Task The_notice_is_unchanged_for_an_account_that_has_a_password()
    {
        var h = Build();
        h.TwoFactorApi.StatusResult = ConfirmedStatus(hasPassword: true);
        await h.Sut.InitializeAsync();

        h.Sut.StepUpNotice.Should().Be(SecurityViewModel.StepUpAnnouncement);
    }

    [Fact]
    public async Task Turning_two_factor_off_needs_no_password_when_the_account_has_none()
    {
        var h = Build();
        h.TwoFactorApi.StatusResult = ConfirmedStatus(hasPassword: false);
        await h.Sut.InitializeAsync();
        h.Sut.BeginDisableCommand.Execute(null);

        await h.Sut.ConfirmDisableCommand.ExecuteAsync(null);

        h.Sut.ErrorMessage.Should().BeEmpty("nothing here is the user's fault to fix");
        h.TwoFactorApi.DisableRequests.Should().ContainSingle();
        h.TwoFactorApi.DisableRequests[0].StepUpToken.Should().Be("step-up-token");

        h.TwoFactorApi.DisableRequests[0].CurrentPassword.Should().BeNull();
    }

    [Fact]
    public async Task Turning_two_factor_off_still_demands_the_password_when_there_is_one()
    {
        var h = Build();
        h.TwoFactorApi.StatusResult = ConfirmedStatus(hasPassword: true);
        await h.Sut.InitializeAsync();
        h.Sut.BeginDisableCommand.Execute(null);

        await h.Sut.ConfirmDisableCommand.ExecuteAsync(null);

        h.Sut.ErrorMessage.Should().Be(SecurityViewModel.PasswordRequiredMessage);
        h.TwoFactorApi.DisableRequests.Should().BeEmpty();
        h.StepUp.Calls.Should().Be(0, "a blank box must not cost the user a ceremony");
    }

    [Fact]
    public async Task Regenerating_needs_no_password_when_the_account_has_none()
    {
        var h = Build();
        h.TwoFactorApi.StatusResult = ConfirmedStatus(hasPassword: false);
        await h.Sut.InitializeAsync();
        h.Sut.BeginRegenerateCommand.Execute(null);

        await h.Sut.RegenerateBackupCodesCommand.ExecuteAsync(null);

        h.Sut.ErrorMessage.Should().BeEmpty();
        h.TwoFactorApi.RegenerateRequests.Should().ContainSingle();
        h.TwoFactorApi.RegenerateRequests[0].StepUpToken.Should().Be("step-up-token");
        h.TwoFactorApi.RegenerateRequests[0].CurrentPassword.Should().BeNull();
    }

    [Fact]
    public async Task Regenerating_still_demands_the_password_when_there_is_one()
    {
        var h = Build();
        h.TwoFactorApi.StatusResult = ConfirmedStatus(hasPassword: true);
        await h.Sut.InitializeAsync();
        h.Sut.BeginRegenerateCommand.Execute(null);

        await h.Sut.RegenerateBackupCodesCommand.ExecuteAsync(null);

        h.Sut.ErrorMessage.Should().Be(SecurityViewModel.RegeneratePasswordRequiredMessage);
        h.TwoFactorApi.RegenerateRequests.Should().BeEmpty();
        h.StepUp.Calls.Should().Be(0);
    }
}
