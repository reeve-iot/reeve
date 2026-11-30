using System.Globalization;
using System.Net;
using System.Reflection;
using System.Text;
using AwesomeAssertions;
using AwesomeAssertions.Execution;
using Reeve.Contracts;
using Reeve.Mobile.Core.Navigation;
using Reeve.Mobile.Core.Qr;
using Reeve.Mobile.Core.Services;
using Reeve.Mobile.Core.ViewModels;

namespace Reeve.Mobile.Tests;

public sealed class SecurityViewModelTests
{
    private sealed record Harness(
        SecurityViewModel Sut,
        FakeTwoFactorApiClient Api,
        TwoFactorEnrollmentState State,
        FakeDialogService Dialog,
        FakeAuthenticatorAppLauncher Launcher,
        FakeNavigator Navigator,
        FakeStepUpPrompt StepUp);

    private static Harness Build(TwoFactorEnrollmentState? state = null)
    {
        var api = new FakeTwoFactorApiClient();
        var carrier = state ?? new TwoFactorEnrollmentState();
        var dialog = new FakeDialogService();
        var launcher = new FakeAuthenticatorAppLauncher();
        var navigator = new FakeNavigator();

        var stepUp = new FakeStepUpPrompt();
        var authApi = new FakeAuthApiClient();
        var session = new SessionService(
            authApi, new FakeApiConfigurationStore(), new FakeCookieSessionStore(), new ChallengeBinding());
        return new Harness(
            new SecurityViewModel(
                api, carrier, dialog, launcher, navigator, PasskeyEnrollment(authApi, session),
                new FakeDeviceNameProvider(), new PasskeyRecoveryCodeState(), stepUp, authApi, session),
            api, carrier, dialog, launcher, navigator, stepUp);
    }

    private static PasskeyEnrollmentCoordinator PasskeyEnrollment(
        FakeAuthApiClient authApi, SessionService session) =>
        new(authApi, session, new FakePasskeyAuthenticator());

    private static TotpStatusClientResponse Status(
        bool enrolled, bool confirmed, int remainingBackupCodes) =>
        new(enrolled, confirmed, confirmed ? DateTimeOffset.UnixEpoch : null, null, remainingBackupCodes)
        {
            TwoFactorEnabled = confirmed,
            ActivePasskeys = 0,

            HasPassword = true,
        };

    private static TotpStatusClientResponse AccountStatus(
        int activePasskeys,
        bool enrolled,
        bool confirmed,
        bool twoFactorEnabled,
        int remainingBackupCodes) =>
        new(enrolled, confirmed, confirmed ? DateTimeOffset.UnixEpoch : null, null, remainingBackupCodes)
        {
            TwoFactorEnabled = twoFactorEnabled,
            ActivePasskeys = activePasskeys,
            HasPassword = true,
        };

    private static TotpStatusClientResponse PasskeyOnlyStatus(int remainingBackupCodes, int activePasskeys = 1) =>
        AccountStatus(
            activePasskeys, enrolled: false, confirmed: false, twoFactorEnabled: true, remainingBackupCodes);

    private static string Digits(int value) => value.ToString(CultureInfo.CurrentCulture);

    [Theory]
    [InlineData(9)]
    [InlineData(3)]
    public async Task A_confirmed_second_factor_names_how_many_backup_codes_are_left(int remaining)
    {
        var harness = Build();
        harness.Api.StatusHandler = _ => Task.FromResult(Status(enrolled: true, confirmed: true, remaining));

        await harness.Sut.InitializeAsync();

        harness.Api.StatusCalls.Should().Be(1, "the values must come off the wire, not off a field default");
        harness.Sut.Enrolled.Should().BeTrue();
        harness.Sut.Confirmed.Should().BeTrue();
        harness.Sut.StatusKnown.Should().BeTrue();
        harness.Sut.RemainingBackupCodes.Should().Be(remaining);
        harness.Sut.StatusSummary.Should().Contain(
            Digits(remaining),
            "a count the user cannot see is a count they cannot act on before it reaches zero");
        harness.Sut.StatusSummary.Should().NotBe(SecurityViewModel.StatusOffSummary);
        harness.Sut.StatusSummary.Should().NotBe(SecurityViewModel.StatusUnfinishedSummary);
        harness.Sut.HasNoBackupCodesLeft.Should().BeFalse();
        harness.Sut.ShowsDisableAction.Should().BeTrue("a confirmed second factor is the one you can turn off");
        harness.Sut.ShowsEnrollAction.Should().BeFalse("offering setup on a confirmed account is an affordance lie");
        harness.Sut.Step.Should().Be(SecurityScreenStep.Status);
        harness.Sut.ShowsStatusStep.Should().BeTrue();
        harness.Sut.ErrorMessage.Should().BeEmpty();
    }

    [Fact]
    public async Task An_account_with_no_second_factor_is_offered_setup_and_not_a_way_to_turn_it_off()
    {
        var harness = Build();
        harness.Api.StatusHandler = _ => Task.FromResult(Status(enrolled: false, confirmed: false, 0));

        await harness.Sut.InitializeAsync();

        harness.Api.StatusCalls.Should().Be(1);
        harness.Sut.StatusSummary.Should().Be(SecurityViewModel.StatusOffSummary);
        harness.Sut.StatusKnown.Should().BeTrue();
        harness.Sut.ShowsEnrollAction.Should().BeTrue();
        harness.Sut.ShowsDisableAction.Should().BeFalse();
        harness.Sut.HasNoBackupCodesLeft.Should().BeFalse(
            "an account with no second factor has nothing to warn about — the zero-codes cliff belongs to a "
            + "CONFIRMED factor, and firing it here would put a lock-out warning on a screen that is merely off");
        harness.Sut.Step.Should().Be(SecurityScreenStep.Status);
    }

    [Fact]
    public async Task An_enrollment_the_server_still_holds_unconfirmed_is_named_as_unfinished()
    {
        var harness = Build();
        harness.Api.StatusHandler = _ => Task.FromResult(Status(enrolled: true, confirmed: false, 10));

        await harness.Sut.InitializeAsync();

        harness.Sut.Enrolled.Should().BeTrue();
        harness.Sut.Confirmed.Should().BeFalse();
        harness.Sut.StatusSummary.Should().Be(
            SecurityViewModel.StatusUnfinishedSummary,
            "enrolled-but-unconfirmed protects nothing; calling it On would tell the user they are covered when "
            + "their next sign-in will not ask for a code");
        harness.Sut.ShowsEnrollAction.Should().BeTrue("the way out of unconfirmed is to run setup again");
        harness.Sut.ShowsDisableAction.Should().BeFalse(
            "there is nothing to turn off: DELETE /2fa answers an unconfirmed enrollment by asking for the "
            + "password to remove protection the account never had");
        harness.Sut.HasNoBackupCodesLeft.Should().BeFalse();
    }

    [Fact]
    public async Task A_confirmed_factor_with_every_backup_code_spent_says_so_instead_of_counting_to_zero()
    {
        var harness = Build();
        harness.Api.StatusHandler = _ => Task.FromResult(Status(enrolled: true, confirmed: true, 0));

        await harness.Sut.InitializeAsync();

        harness.Sut.HasNoBackupCodesLeft.Should().BeTrue();
        harness.Sut.StatusSummary.Should().StartWith(
            SecurityViewModel.StatusTotpOnlySummary,
            "the status line names the factor first now — this account's is an authenticator app");
        harness.Sut.StatusSummary.Should().Contain(SecurityViewModel.StatusNoBackupCodesSummary);
        harness.Sut.StatusSummary.Should().NotContain(
            string.Format(CultureInfo.CurrentCulture, SecurityViewModel.StatusOnSummaryFormat, 0),
            "\"0 backup codes left\" reads as an inventory line, not as the one status on this screen that costs the "
            + "user their account if the phone in their hand is lost");
        harness.Sut.ShowsDisableAction.Should().BeTrue();
        harness.Sut.ShowsEnrollAction.Should().BeFalse();
    }

    [Fact]
    public async Task The_last_remaining_backup_code_is_counted_in_the_singular()
    {
        var harness = Build();
        harness.Api.StatusHandler = _ => Task.FromResult(Status(enrolled: true, confirmed: true, 1));

        await harness.Sut.InitializeAsync();

        harness.Sut.StatusSummary.Should().StartWith(SecurityViewModel.StatusTotpOnlySummary);
        harness.Sut.StatusSummary.Should().Contain(SecurityViewModel.StatusOneBackupCodeSummary);
        harness.Sut.StatusSummary.Should().Contain(Digits(1));
        harness.Sut.HasNoBackupCodesLeft.Should().BeFalse("one code is not none");
        harness.Sut.ShowsDisableAction.Should().BeTrue();
    }

    [Fact]
    public async Task A_confirmed_flag_decides_the_screen_even_if_the_enrolled_flag_disagrees_with_it()
    {
        var harness = Build();
        harness.Api.StatusHandler = _ => Task.FromResult(Status(enrolled: false, confirmed: true, 5));

        await harness.Sut.InitializeAsync();

        harness.Sut.StatusSummary.Should().Contain(Digits(5));
        harness.Sut.StatusSummary.Should().NotBe(SecurityViewModel.StatusOffSummary);
        harness.Sut.ShowsDisableAction.Should().BeTrue();
        harness.Sut.ShowsEnrollAction.Should().BeFalse();
    }

    [Fact]
    public async Task An_account_with_only_a_passkey_is_not_offered_the_enrol_call_to_action()
    {
        var harness = Build();
        harness.Api.StatusHandler = _ => Task.FromResult(PasskeyOnlyStatus(remainingBackupCodes: 8));

        await harness.Sut.InitializeAsync();

        harness.Sut.TwoFactorEnabled.Should().BeTrue("the login gate demands a factor from this account");
        harness.Sut.ActivePasskeys.Should().Be(1);
        harness.Sut.HasPasskeys.Should().BeTrue();
        harness.Sut.Confirmed.Should().BeFalse(
            "Confirmed is the TOTP enrolment and only that — it is the trap, not a bug, and it stays true to itself");
        harness.Sut.StatusKnown.Should().BeTrue();
        harness.Sut.ShowsEnrollAction.Should().BeFalse(
            "the account already has a second factor; a Set-up call to action over it is the reported defect");
    }

    [Fact]
    public async Task An_account_with_only_a_passkey_is_offered_the_way_out()
    {
        var harness = Build();
        harness.Api.StatusHandler = _ => Task.FromResult(PasskeyOnlyStatus(remainingBackupCodes: 8));

        await harness.Sut.InitializeAsync();

        harness.Sut.ShowsDisableAction.Should().BeTrue(
            "a factor the user cannot turn off from the screen that owns it is a setting they have no way to undo");
    }

    [Fact]
    public async Task An_account_with_only_a_passkey_sees_its_backup_code_count()
    {
        var harness = Build();
        harness.Api.StatusHandler = _ => Task.FromResult(PasskeyOnlyStatus(remainingBackupCodes: 8));

        await harness.Sut.InitializeAsync();

        harness.Sut.RemainingBackupCodes.Should().Be(
            8,
            "the passkey enrolment path is what MINTED these codes (WebAuthnService.FinishEnrollmentAsync), so the "
            + "account that cannot see them is the very account they belong to");
        harness.Sut.HasNoBackupCodesLeft.Should().BeFalse("eight is not none");
        harness.Sut.HasFewBackupCodesLeft.Should().BeFalse("nor is it few");
    }

    [Fact]
    public async Task An_account_with_only_a_passkey_is_warned_when_its_codes_run_low()
    {
        var harness = Build();
        harness.Api.StatusHandler = _ => Task.FromResult(
            PasskeyOnlyStatus(remainingBackupCodes: AuthConstants.LowBackupCodeThreshold));

        await harness.Sut.InitializeAsync();

        harness.Sut.HasFewBackupCodesLeft.Should().BeTrue(
            "the warning exists to be read while there is still a factor left to confirm a regeneration with");
        harness.Sut.HasNoBackupCodesLeft.Should().BeFalse();
        harness.Sut.ShowsRegenerateAction.Should().BeTrue();
    }

    [Fact]
    public async Task An_account_with_only_a_passkey_can_reach_the_regenerate_row()
    {
        var harness = Build();
        harness.Api.StatusHandler = _ => Task.FromResult(PasskeyOnlyStatus(remainingBackupCodes: 0));

        await harness.Sut.InitializeAsync();

        harness.Sut.HasNoBackupCodesLeft.Should().BeTrue();
        harness.Sut.ShowsRegenerateAction.Should().BeTrue(
            "the one state that can cost the account outright must be the one state the fix is offered in");
    }

    [Fact]
    public void An_unread_status_still_offers_nothing()
    {
        var harness = Build();

        using var _ = new AssertionScope();
        harness.Sut.StatusKnown.Should().BeFalse("arrangement: nothing has been read");
        harness.Sut.TwoFactorEnabled.Should().BeFalse();
        harness.Sut.ActivePasskeys.Should().Be(0);
        harness.Sut.HasPasskeys.Should().BeFalse();
        harness.Sut.ShowsEnrollAction.Should().BeFalse("an unread status must not invite an enrolment");
        harness.Sut.ShowsDisableAction.Should().BeFalse();
        harness.Sut.HasFewBackupCodesLeft.Should().BeFalse();
        harness.Sut.HasNoBackupCodesLeft.Should().BeFalse();
        harness.Sut.ShowsRegenerateAction.Should().BeFalse();
    }

    [Fact]
    public async Task A_passkey_a_host_cannot_verify_is_not_treated_as_protection()
    {
        var harness = Build();
        harness.Api.StatusHandler = _ => Task.FromResult(AccountStatus(
            activePasskeys: 1,
            enrolled: false,
            confirmed: false,
            twoFactorEnabled: false,
            remainingBackupCodes: 4));

        await harness.Sut.InitializeAsync();

        using var _ = new AssertionScope();
        harness.Sut.ActivePasskeys.Should().Be(1, "the credential row is still on the account");
        harness.Sut.ShowsDisableAction.Should().BeFalse("there is nothing the front door is enforcing to turn off");
        harness.Sut.ShowsEnrollAction.Should().BeTrue("and setting a factor up is the thing this account should do");
        harness.Sut.HasFewBackupCodesLeft.Should().BeFalse(
            "codes are a fallback for a factor that is being demanded; on this host none is");
    }

    [Theory]
    [InlineData(0, false, false, false, SecurityViewModel.StatusOffSummary)]
    [InlineData(0, true, false, false, SecurityViewModel.StatusUnfinishedSummary)]
    [InlineData(1, false, false, false, SecurityViewModel.StatusOffSummary)]
    [InlineData(1, false, false, true, SecurityViewModel.StatusPasskeyOnlySummary)]
    [InlineData(2, false, false, true, "On — 2 passkeys.")]
    [InlineData(1, true, false, true, SecurityViewModel.StatusPasskeyOnlySummary)]
    [InlineData(0, false, true, true, SecurityViewModel.StatusTotpOnlySummary)]
    [InlineData(1, false, true, true, SecurityViewModel.StatusBothFactorsSummary)]
    [InlineData(2, true, true, true, SecurityViewModel.StatusBothFactorsSummary)]
    public async Task The_summary_names_the_factors_the_account_actually_has(
        int activePasskeys, bool enrolled, bool confirmed, bool twoFactorEnabled, string expected)
    {
        var harness = Build();
        harness.Api.StatusHandler = _ => Task.FromResult(
            AccountStatus(activePasskeys, enrolled, confirmed, twoFactorEnabled, remainingBackupCodes: 5));

        await harness.Sut.InitializeAsync();

        harness.Sut.StatusSummary.Should().StartWith(
            expected,
            "the first sentence of this screen is the answer to \"will my password alone sign me in?\", and it has "
            + "to name the factors the account really holds");
    }

    [Fact]
    public async Task A_protected_account_counts_its_codes_after_it_names_its_factors()
    {
        var harness = Build();
        harness.Api.StatusHandler = _ => Task.FromResult(PasskeyOnlyStatus(remainingBackupCodes: 5));

        await harness.Sut.InitializeAsync();

        using var _ = new AssertionScope();
        harness.Sut.StatusSummary.Should().StartWith(SecurityViewModel.StatusPasskeyOnlySummary);
        harness.Sut.StatusSummary.Should().Contain(
            string.Format(CultureInfo.CurrentCulture, SecurityViewModel.StatusOnSummaryFormat, 5),
            "the codes the passkey enrolment minted are exactly the ones this screen shows");
        harness.Sut.StatusSummary.Should().Contain(Digits(5));
    }

    [Fact]
    public async Task An_account_with_no_second_factor_hears_nothing_about_backup_codes()
    {
        var harness = Build();
        harness.Api.StatusHandler = _ => Task.FromResult(Status(enrolled: false, confirmed: false, 0));

        await harness.Sut.InitializeAsync();

        harness.Sut.StatusSummary.Should().Be(
            SecurityViewModel.StatusOffSummary, "one sentence, and it is the whole truth about this account");
    }

    [Fact]
    public void The_status_summary_says_a_different_thing_for_each_shape_of_protection()
    {
        string[] copy =
        [
            SecurityViewModel.StatusOffSummary,
            SecurityViewModel.StatusUnfinishedSummary,
            SecurityViewModel.StatusPasskeyOnlySummary,
            SecurityViewModel.StatusManyPasskeysSummaryFormat,
            SecurityViewModel.StatusTotpOnlySummary,
            SecurityViewModel.StatusBothFactorsSummary,
            SecurityViewModel.StatusOnSummaryFormat,
            SecurityViewModel.StatusOneBackupCodeSummary,
            SecurityViewModel.StatusNoBackupCodesSummary,
        ];

        using var _ = new AssertionScope();
        copy.Should().OnlyHaveUniqueItems();
        foreach (var line in copy)
        {
            line.Should().NotBeNullOrWhiteSpace();
        }

        SecurityViewModel.StatusManyPasskeysSummaryFormat.Should().Contain(
            "{0}", "a count sentence with no placeholder renders the same number for every account");
        SecurityViewModel.StatusOnSummaryFormat.Should().Contain("{0}");
        SecurityViewModel.StatusOnSummaryFormat.Should().NotStartWith(
            "On.",
            "the code sentence follows the factor sentence now, and two \"On\"s in one status line read as two "
            + "different answers to the same question");
    }

    [Fact]
    public void A_screen_that_has_not_read_anything_yet_offers_neither_action()
    {
        var harness = Build();

        harness.Sut.StatusKnown.Should().BeFalse();
        harness.Sut.StatusSummary.Should().BeEmpty();
        harness.Sut.ShowsEnrollAction.Should().BeFalse(
            "the enroll row must not be on screen for the frame between the page appearing and the status arriving — "
            + "the account may already be protected");
        harness.Sut.ShowsDisableAction.Should().BeFalse();
        harness.Sut.Step.Should().Be(SecurityScreenStep.Status);
    }

    [Fact]
    public async Task A_status_read_the_server_rejects_says_so_instead_of_showing_a_confident_Off()
    {
        var harness = Build();
        harness.Api.StatusHandler = _ => throw new ApiException(503, "Service Unavailable");

        await harness.Sut.InitializeAsync();

        harness.Sut.ErrorMessage.Should().Be(SecurityViewModel.StatusUnavailableMessage);
        harness.Sut.ErrorMessage.Should().NotContain(
            "Service Unavailable",
            "the transport's own words are not this screen's copy — the sibling challenge screen settled that, and a "
            + "ProblemDetails detail can name an internal host");
        harness.Sut.Confirmed.Should().BeFalse();
        harness.Sut.StatusKnown.Should().BeFalse();
        harness.Sut.StatusSummary.Should().BeEmpty(
            "an unread status is not a status; rendering the default Off copy would tell the user their second "
            + "factor is off when the app simply never found out");
        harness.Sut.ShowsEnrollAction.Should().BeFalse(
            "an Off-looking screen invites a fresh enrollment on an account that may already be confirmed — which "
            + "POST /enroll answers with a 409 the user cannot interpret");
        harness.Sut.ShowsDisableAction.Should().BeFalse();
        harness.Sut.IsBusy.Should().BeFalse("the screen must not be stuck busy after a failed read");
    }

    [Fact]
    public async Task A_status_read_that_never_reached_the_server_says_that_and_names_no_address()
    {
        var harness = Build();
        harness.Api.StatusHandler =
            _ => throw new HttpRequestException("No connection could be made to 10.42.0.7:5001");

        await harness.Sut.InitializeAsync();

        harness.Sut.ErrorMessage.Should().Be(SecurityViewModel.StatusUnreachableMessage);
        harness.Sut.ErrorMessage.Should().NotContain("10.42.0.7", "an error label is not a place to publish the LAN");
        harness.Sut.StatusKnown.Should().BeFalse();
        harness.Sut.StatusSummary.Should().BeEmpty();
        harness.Sut.ShowsEnrollAction.Should().BeFalse();
        harness.Sut.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task A_status_read_that_times_out_is_reported_rather_than_thrown_at_the_page()
    {
        var harness = Build();
        harness.Api.StatusHandler = _ => throw new TaskCanceledException("The request was canceled due to timeout.");

        var read = async () => await harness.Sut.InitializeAsync();

        await read.Should().NotThrowAsync("OnAppearing is async void — an escape here is a crash, not an error label");
        harness.Sut.ErrorMessage.Should().Be(SecurityViewModel.StatusTimedOutMessage);
        harness.Sut.StatusKnown.Should().BeFalse();
        harness.Sut.StatusSummary.Should().BeEmpty();
        harness.Sut.ShowsEnrollAction.Should().BeFalse();
        harness.Sut.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task A_dead_session_does_not_turn_the_screen_into_an_invitation_to_enroll()
    {
        var harness = Build();
        harness.Api.StatusHandler = _ => throw new ApiException(401, "Unauthorized");

        await harness.Sut.InitializeAsync();

        harness.Sut.StatusKnown.Should().BeFalse();
        harness.Sut.StatusSummary.Should().BeEmpty();
        harness.Sut.ShowsEnrollAction.Should().BeFalse();
        harness.Sut.ShowsDisableAction.Should().BeFalse();
        harness.Sut.ErrorMessage.Should().NotBeEmpty("a blank screen with no explanation is its own dead end");
    }

    [Fact]
    public async Task A_refresh_that_fails_leaves_the_status_it_already_read_standing()
    {
        var harness = Build();
        harness.Api.StatusHandler = _ => Task.FromResult(Status(enrolled: true, confirmed: true, 6));
        await harness.Sut.InitializeAsync();

        harness.Api.StatusHandler = _ => throw new ApiException(500, "Internal Server Error");
        await harness.Sut.InitializeAsync();

        harness.Api.StatusCalls.Should().Be(2);
        harness.Sut.Confirmed.Should().BeTrue("nothing said the second factor went away");
        harness.Sut.StatusKnown.Should().BeTrue();
        harness.Sut.StatusSummary.Should().Contain(Digits(6));
        harness.Sut.ShowsDisableAction.Should().BeTrue();
        harness.Sut.ShowsEnrollAction.Should().BeFalse();
        harness.Sut.ErrorMessage.Should().Be(SecurityViewModel.StatusUnavailableMessage);
    }

    [Fact]
    public async Task A_read_that_succeeds_after_a_failure_takes_the_error_off_the_screen()
    {
        var harness = Build();
        harness.Api.StatusHandler = _ => throw new ApiException(500, "Internal Server Error");
        await harness.Sut.InitializeAsync();

        harness.Api.StatusHandler = _ => Task.FromResult(Status(enrolled: false, confirmed: false, 0));
        await harness.Sut.InitializeAsync();

        harness.Sut.ErrorMessage.Should().BeEmpty("a stale failure standing beside a fresh status is a third claim");
        harness.Sut.StatusKnown.Should().BeTrue();
        harness.Sut.StatusSummary.Should().Be(SecurityViewModel.StatusOffSummary);
        harness.Sut.ShowsEnrollAction.Should().BeTrue();
    }

    [Fact]
    public async Task A_read_started_while_another_is_in_flight_does_not_reach_the_server_twice()
    {
        var harness = Build();
        var gate = new TaskCompletionSource<TotpStatusClientResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Api.StatusHandler = _ => gate.Task;

        var first = harness.Sut.InitializeAsync();

        first.IsCompleted.Should().BeFalse("the fake is holding the read open");
        harness.Sut.IsBusy.Should().BeTrue("the page's spinner is bound to this");
        harness.Api.StatusCalls.Should().Be(1);

        var second = harness.Sut.InitializeAsync();

        second.IsCompleted.Should().BeTrue("the re-entrant call falls straight through — it does not queue behind");
        harness.Api.StatusCalls.Should().Be(1, "OnAppearing firing twice must not double-fire the request");

        gate.SetResult(Status(enrolled: true, confirmed: true, 8));
        await Task.WhenAll(first, second);

        harness.Sut.IsBusy.Should().BeFalse();
        harness.Sut.RemainingBackupCodes.Should().Be(8);

        harness.Api.StatusHandler = _ => Task.FromResult(Status(enrolled: true, confirmed: true, 2));
        await harness.Sut.InitializeAsync();

        harness.Api.StatusCalls.Should().Be(2, "the guard must not latch: a read after the first finished has to run");
        harness.Sut.RemainingBackupCodes.Should().Be(2);
    }

    [Fact]
    public async Task A_status_read_raises_the_notifications_the_page_binds_through()
    {
        var harness = Build();
        harness.Api.StatusHandler = _ => Task.FromResult(Status(enrolled: true, confirmed: true, 7));
        var raised = new List<string>();
        harness.Sut.PropertyChanged += (_, e) => raised.Add(e.PropertyName ?? string.Empty);

        await harness.Sut.InitializeAsync();

        string[] expected =
        [
            nameof(SecurityViewModel.IsBusy),
            nameof(SecurityViewModel.Enrolled),
            nameof(SecurityViewModel.Confirmed),
            nameof(SecurityViewModel.RemainingBackupCodes),
            nameof(SecurityViewModel.StatusSummary),
            nameof(SecurityViewModel.StatusKnown),
            nameof(SecurityViewModel.ShowsEnrollAction),
            nameof(SecurityViewModel.ShowsDisableAction),
            nameof(SecurityViewModel.HasNoBackupCodesLeft),
        ];

        foreach (var property in expected)
        {
            raised.Contains(property).Should().BeTrue(
                "the page binds {0}, so a status read that does not announce it renders the previous frame forever. "
                + "Raised: {1}",
                property,
                string.Join(", ", raised));
        }
    }

    [Fact]
    public async Task The_first_read_of_an_account_with_2FA_off_announces_the_enroll_row_off_the_read_flag_alone()
    {
        var harness = Build();
        harness.Api.StatusHandler = _ => Task.FromResult(Status(enrolled: false, confirmed: false, 0));
        var raised = new List<string>();
        harness.Sut.PropertyChanged += (_, e) => raised.Add(e.PropertyName ?? string.Empty);

        await harness.Sut.InitializeAsync();

        using var _ = new AssertionScope();
        harness.Sut.ShowsEnrollAction.Should().BeTrue(
            "arrangement: a read status with no confirmed factor is the one state the enroll row belongs on");
        raised.Should().NotContain(
            nameof(SecurityViewModel.Confirmed),
            "arrangement: Confirmed was false before this read and is false after it, so nothing on the account's "
            + "protection moved — this is what makes the announcement below attributable to StatusKnown alone. "
            + "Raised: {0}",
            string.Join(", ", raised));
        raised.Should().NotContain(
            nameof(SecurityViewModel.RemainingBackupCodes),
            "and the count did not move either — an unprotected account has no codes to count");
        raised.Should().Contain(
            nameof(SecurityViewModel.ShowsEnrollAction),
            "the page binds the enroll row's visibility to this computed property, and on the commonest account state "
            + "StatusKnown is the ONLY input to it that this read moves. Unannounced, the primary action on the "
            + "screen never appears. Raised: {0}",
            string.Join(", ", raised));
    }

    [Fact]
    public async Task The_first_read_of_a_confirmed_factor_announces_the_turn_off_row_once_it_is_actually_visible()
    {
        var harness = Build();
        harness.Api.StatusHandler = _ => Task.FromResult(Status(enrolled: true, confirmed: true, 10));
        var announcements = new List<(string Name, bool ShowsDisableAction)>();
        harness.Sut.PropertyChanged += (_, e) =>
            announcements.Add((e.PropertyName ?? string.Empty, harness.Sut.ShowsDisableAction));

        await harness.Sut.InitializeAsync();

        var forTheDisableRow = announcements
            .Where(a => a.Name == nameof(SecurityViewModel.ShowsDisableAction))
            .ToList();

        using var _ = new AssertionScope();
        harness.Sut.ShowsDisableAction.Should().BeTrue("arrangement: a confirmed factor is the one you can turn off");
        forTheDisableRow.Should().NotBeEmpty(
            "the page binds the Turn-off row to this computed property. Raised: {0}",
            string.Join(", ", announcements.Select(a => a.Name)));
        forTheDisableRow.Should().Contain(
            announcement => announcement.ShowsDisableAction,
            "at least one announcement has to carry the TRUE value, or the last thing the page heard about this "
            + "property is that the row is hidden. ApplyStatus assigns Confirmed before StatusKnown, so the "
            + "Confirmed-driven announcement fires while StatusKnown is still false and the row still evaluates "
            + "false — StatusKnown's own attribute is the only one that can announce it visible. Announcements "
            + "carried: {0}",
            string.Join(", ", forTheDisableRow.Select(a => a.ShowsDisableAction)));
    }

    [Fact]
    public async Task Spending_the_last_backup_code_announces_the_lock_out_warning_off_the_count_alone()
    {
        var harness = Build();
        harness.Api.StatusHandler = _ => Task.FromResult(Status(enrolled: true, confirmed: true, 1));
        await harness.Sut.InitializeAsync();
        harness.Sut.HasNoBackupCodesLeft.Should().BeFalse("arrangement: one code is not none");

        var raised = new List<string>();
        harness.Sut.PropertyChanged += (_, e) => raised.Add(e.PropertyName ?? string.Empty);
        harness.Api.StatusHandler = _ => Task.FromResult(Status(enrolled: true, confirmed: true, 0));
        await harness.Sut.InitializeAsync();

        using var _ = new AssertionScope();
        harness.Sut.HasNoBackupCodesLeft.Should().BeTrue("the last code was spent between the two reads");
        raised.Should().NotContain(
            nameof(SecurityViewModel.Confirmed),
            "arrangement: the factor was already confirmed and still is, so the other input to the warning did not "
            + "move. Raised: {0}",
            string.Join(", ", raised));
        raised.Should().NotContain(
            nameof(SecurityViewModel.StatusKnown), "and the status was already known, so that did not move either");
        raised.Should().Contain(
            nameof(SecurityViewModel.HasNoBackupCodesLeft),
            "the page binds the lock-out warning to this, and the count is the only input to it this read moves. "
            + "Unannounced, a user one lost phone from being locked out of their own account is never told. "
            + "Raised: {0}",
            string.Join(", ", raised));
    }

    private static readonly string[] TenCodes =
    [
        "A1B2C-D3E4F", "G5H6J-K7L8M", "N9P2Q-R3S4T", "U5V6W-X7Y8Z", "B2C3D-E4F5G",
        "H6J7K-L8M9N", "P2Q3R-S4T5U", "V6W7X-Y8Z9B", "C3D4E-F5G6H", "J7K8L-M9N2P",
    ];

    private const string EnrollSecret = "KRSXG5CTMVRXEZLUKB";
    private const string EnrollUri =
        "otpauth://totp/Reeve:alex%40example.com?secret=KRSXG5CTMVRXEZLUKB&issuer=Reeve";

    private static void ArrangeEnrollment(Harness harness)
    {
        harness.Api.StatusHandler = _ => Task.FromResult(Status(enrolled: false, confirmed: false, 0));
        harness.Api.EnrollHandler = _ =>
            Task.FromResult(new TotpEnrollClientResponse(EnrollSecret, EnrollUri, TenCodes));
    }

    [Fact]
    public async Task Starting_setup_puts_the_backup_codes_on_screen_and_confirms_nothing()
    {
        var harness = Build();
        ArrangeEnrollment(harness);
        await harness.Sut.InitializeAsync();

        await harness.Sut.BeginEnrollmentCommand.ExecuteAsync(null);

        harness.Api.EnrollCalls.Should().Be(
            1, "the codes on screen have to be the ones the server just issued, not a field default");
        harness.Sut.Step.Should().Be(SecurityScreenStep.SaveCodes);
        harness.Sut.ShowsBackupCodesStep.Should().BeTrue();
        harness.Sut.ShowsStatusStep.Should().BeFalse();
        harness.Sut.BackupCodes.Should().Equal(TenCodes);
        harness.Sut.BackupCodesText.Should().Contain("A1B2C-D3E4F").And.Contain("J7K8L-M9N2P");
        harness.Sut.BackupCodesText.Split(Environment.NewLine).Should().HaveCount(
            TenCodes.Length,
            "the block the page renders IS the block the head copies to the clipboard — a join that merged or "
            + "dropped lines hands the user a set they cannot type back in, and they get no second look at it");
        harness.Sut.Secret.Should().Be(EnrollSecret);
        harness.Sut.OtpAuthUri.Should().Be(EnrollUri);
        harness.Sut.BackupCodesAcknowledged.Should().BeFalse();
        harness.Sut.ErrorMessage.Should().BeEmpty();
        harness.Sut.StatusMessage.Should().BeEmpty();
        harness.Sut.IsBusy.Should().BeFalse();

        harness.Api.ConfirmedCodes.Should().BeEmpty(
            "issuing codes must not also confirm the enrollment — verify-enrollment is the irreversible step and it "
            + "belongs to the user, after they have saved these");
        harness.Sut.Confirmed.Should().BeFalse(
            "the server is holding an UNCONFIRMED enrollment. A screen that raises its own Confirmed flag here tells "
            + "the user the account is protected while the very next sign-in still will not ask for a code");
        harness.Sut.ShowsDisableAction.Should().BeFalse();
        harness.Sut.StatusSummary.Should().Be(
            SecurityViewModel.StatusOffSummary,
            "no status was re-read, so the status line still says exactly what the last read said");
    }

    [Fact]
    public async Task Starting_setup_parks_the_enrollment_so_it_outlives_this_view_model()
    {
        var harness = Build();
        ArrangeEnrollment(harness);

        await harness.Sut.BeginEnrollmentCommand.ExecuteAsync(null);

        harness.State.IsPending.Should().BeTrue();
        harness.State.Secret.Should().Be(EnrollSecret);
        harness.State.OtpAuthUri.Should().Be(EnrollUri);
        harness.State.BackupCodes.Should().Equal(TenCodes);
        harness.State.BackupCodesAcknowledged.Should().BeFalse(
            "a freshly issued set has been saved by nobody yet; parking it as acknowledged would wave the user "
            + "straight past codes they never looked at");
    }

    [Fact]
    public async Task Starting_setup_on_an_account_that_already_has_it_says_so_rather_than_leaking_the_status_code()
    {
        var harness = Build();
        harness.Api.StatusHandler = _ => Task.FromResult(Status(enrolled: true, confirmed: true, 10));
        harness.Api.EnrollHandler = _ => throw new ApiException(409, "TOTP is already enrolled and confirmed.");
        await harness.Sut.InitializeAsync();

        await harness.Sut.BeginEnrollmentCommand.ExecuteAsync(null);

        harness.Sut.ErrorMessage.Should().Be(SecurityViewModel.AlreadyOnMessage);
        harness.Sut.ErrorMessage.Should().NotContain("409").And.NotContain(
            "TOTP is already enrolled",
            "the server's sentence is not this screen's copy, and it names an internal concept the user never sees");
        harness.Sut.ErrorMessage.Should().NotBe(
            SecurityViewModel.EnrollFailedMessage,
            "a 409 is not a fault: the account is protected already, and the copy has to name the one way forward");
        harness.Sut.Step.Should().Be(
            SecurityScreenStep.Status, "a refused setup must leave the user where they were, not on an empty step");
        harness.Sut.BackupCodes.Should().BeEmpty();
        harness.Sut.Secret.Should().BeEmpty();
        harness.State.IsPending.Should().BeFalse("the server issued nothing, so there is nothing to park");
        harness.Sut.ShowsDisableAction.Should().BeTrue(
            "the status this screen read is still the status — turning it off is exactly what this account can do");
        harness.Sut.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task A_failed_enroll_leaves_no_half_started_setup_behind()
    {
        var harness = Build();
        harness.Api.EnrollHandler = _ => throw new ApiException(503, "Service Unavailable");

        await harness.Sut.BeginEnrollmentCommand.ExecuteAsync(null);

        harness.Sut.ErrorMessage.Should().Be(SecurityViewModel.EnrollFailedMessage);
        harness.Sut.ErrorMessage.Should().NotContain(
            "Service Unavailable",
            "the transport's own words are not this screen's copy — the class remarks and the sibling challenge "
            + "screen both forbid it, and a ProblemDetails detail can name an internal host");
        harness.Sut.ErrorMessage.Should().NotBe(
            SecurityViewModel.StatusUnavailableMessage,
            "\"your two-factor settings could not be read\" describes a status READ; nothing was read here — a setup "
            + "the user asked for was refused, and pointing them at the wrong operation is its own dead end");
        harness.State.IsPending.Should().BeFalse(
            "nothing was issued, so parking a pending enrollment would offer the user a Resume that resumes nothing");
        harness.State.Secret.Should().BeNull();
        harness.Sut.BackupCodes.Should().BeEmpty();
        harness.Sut.Step.Should().Be(SecurityScreenStep.Status);
        harness.Sut.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task A_rate_limited_setup_attempt_is_named_as_a_wait_not_as_a_server_fault()
    {
        var harness = Build();
        harness.Api.EnrollHandler = _ => throw new ApiException(429, "Too Many Requests");

        await harness.Sut.BeginEnrollmentCommand.ExecuteAsync(null);

        harness.Sut.ErrorMessage.Should().Be(
            SecurityViewModel.EnrollRateLimitedMessage,
            "POST /enroll carries [EnableRateLimiting(\"2fa-enroll-verify\")] at ten per user per hour, so this is "
            + "an ordinary outcome of retrying setup — surfacing the bare reason phrase 'Too Many Requests' names "
            + "an HTTP status at a user rather than telling them the one thing they can act on, which is to wait");
        harness.Sut.ErrorMessage.Should().NotContain("Too Many Requests");
        harness.Sut.ErrorMessage.Should().NotBe(
            SecurityViewModel.AlreadyOnMessage,
            "the two refusals are opposites. 409 says stop, this account is protected; 429 says wait, then carry on. "
            + "Telling a rate-limited user their second factor is already on sends them to Turn Off on an account "
            + "that has nothing to turn off");
        harness.Sut.ErrorMessage.Should().NotBe(
            SecurityViewModel.EnrollFailedMessage,
            "a wait the user can end by waiting is not the same news as a server that could not do it at all");
        harness.State.IsPending.Should().BeFalse();
        harness.Sut.Step.Should().Be(SecurityScreenStep.Status);
    }

    [Fact]
    public async Task A_setup_attempt_that_never_reached_the_server_says_so_and_names_no_address()
    {
        var harness = Build();
        harness.Api.EnrollHandler =
            _ => throw new HttpRequestException("No connection could be made to 10.42.0.7:5001");

        await harness.Sut.BeginEnrollmentCommand.ExecuteAsync(null);

        harness.Sut.ErrorMessage.Should().Be(SecurityViewModel.StatusUnreachableMessage);
        harness.Sut.ErrorMessage.Should().NotContain("10.42.0.7", "an error label is not a place to publish the LAN");
        harness.State.IsPending.Should().BeFalse();
        harness.Sut.Step.Should().Be(SecurityScreenStep.Status);
        harness.Sut.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task A_setup_attempt_that_times_out_is_reported_rather_than_thrown_at_the_page()
    {
        var harness = Build();
        harness.Api.EnrollHandler = _ => throw new TaskCanceledException("The request was canceled due to timeout.");

        var enroll = async () => await harness.Sut.BeginEnrollmentCommand.ExecuteAsync(null);

        await enroll.Should().NotThrowAsync("the page taps this command and walks away — an escape here is a crash");
        harness.Sut.ErrorMessage.Should().Be(SecurityViewModel.StatusTimedOutMessage);
        harness.Sut.ErrorMessage.Should().NotContain("canceled");
        harness.State.IsPending.Should().BeFalse();
        harness.Sut.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task A_second_tap_while_the_first_setup_is_in_flight_does_not_mint_a_second_secret()
    {
        var harness = Build();
        var gate = new TaskCompletionSource<TotpEnrollClientResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Api.EnrollHandler = _ => gate.Task;

        var first = harness.Sut.BeginEnrollmentCommand.ExecuteAsync(null);

        first.IsCompleted.Should().BeFalse("the fake is holding POST /enroll open");
        harness.Sut.IsBusy.Should().BeTrue("the page's spinner is bound to this");
        harness.Api.EnrollCalls.Should().Be(1);

        var second = harness.Sut.BeginEnrollmentCommand.ExecuteAsync(null);

        second.IsCompleted.Should().BeTrue("the re-entrant tap falls straight through — it does not queue behind");
        harness.Api.EnrollCalls.Should().Be(
            1, "the second secret would silently invalidate the codes the user is writing down");

        gate.SetResult(new TotpEnrollClientResponse(EnrollSecret, EnrollUri, TenCodes));
        await Task.WhenAll(first, second);

        harness.Sut.IsBusy.Should().BeFalse();
        harness.Sut.Step.Should().Be(SecurityScreenStep.SaveCodes);
        harness.State.BackupCodes.Should().Equal(TenCodes);

        harness.Api.EnrollHandler = _ =>
            Task.FromResult(new TotpEnrollClientResponse("A", "otpauth://totp/second", ["ZZZZZ-ZZZZZ"]));
        await harness.Sut.BeginEnrollmentCommand.ExecuteAsync(null);

        harness.Api.EnrollCalls.Should().Be(
            2, "the guard must not latch: starting setup over once the first attempt finished has to reach the server");
    }

    [Fact]
    public async Task Issuing_the_codes_announces_the_computed_block_the_page_binds()
    {
        var harness = Build();
        ArrangeEnrollment(harness);
        var raised = new List<string>();
        harness.Sut.PropertyChanged += (_, e) => raised.Add(e.PropertyName ?? string.Empty);

        await harness.Sut.BeginEnrollmentCommand.ExecuteAsync(null);

        string[] expected =
        [
            nameof(SecurityViewModel.BackupCodes),
            nameof(SecurityViewModel.BackupCodesText),
            nameof(SecurityViewModel.Secret),
            nameof(SecurityViewModel.OtpAuthUri),
            nameof(SecurityViewModel.Step),
            nameof(SecurityViewModel.ShowsBackupCodesStep),
        ];

        foreach (var property in expected)
        {
            raised.Contains(property).Should().BeTrue(
                "the page binds {0}, so an enrollment that does not announce it renders the previous frame forever. "
                + "Raised: {1}",
                property,
                string.Join(", ", raised));
        }
    }

    private static readonly string[] SecondSetOfCodes =
    [
        "Z9Y8X-W7V6U", "T5S4R-Q3P2N", "M9L8K-J7H6G", "F5E4D-C3B2A", "Y8X7W-V6U5T",
        "S4R3Q-P2N9M", "L8K7J-H6G5F", "E4D3C-B2A9Z", "X7W6V-U5T4S", "R3Q2P-N9M8L",
    ];

    private const string SecondSecret = "MFRGGZDFMZTWQ2LKONXW4";
    private const string SecondUri =
        "otpauth://totp/Reeve:alex%40example.com?secret=MFRGGZDFMZTWQ2LKONXW4&issuer=Reeve";

    [Fact]
    public async Task The_codes_cannot_be_left_behind_until_the_user_says_they_have_saved_them()
    {
        var harness = Build();
        ArrangeEnrollment(harness);
        await harness.Sut.BeginEnrollmentCommand.ExecuteAsync(null);

        harness.Sut.ContinueToConfirmCommand.Execute(null);

        using var _ = new AssertionScope();
        harness.Sut.Step.Should().Be(
            SecurityScreenStep.SaveCodes, "the only forward control on this step is gated on the acknowledgement");
        harness.Sut.ShowsConfirmStep.Should().BeFalse(
            "the confirm step is the only route to verify-enrollment, the one irreversible call on this screen");
        harness.Sut.ShowsBackupCodesStep.Should().BeTrue();
        harness.Sut.ErrorMessage.Should().Be(SecurityViewModel.BackupCodesUnacknowledgedMessage);
        harness.Sut.BackupCodes.Should().Equal(TenCodes, "and the codes stay exactly where they were");
        harness.State.BackupCodes.Should().Equal(
            TenCodes, "a refusal must not disturb the carrier either — it is where the codes actually live");
        harness.State.IsPending.Should().BeTrue("nothing was abandoned; the user was asked to confirm they saved");
        harness.State.BackupCodesAcknowledged.Should().BeFalse(
            "a refused Continue must not record the acknowledgement it just refused to accept");
    }

    [Fact]
    public async Task Saying_the_codes_are_saved_opens_the_way_forward_and_is_recorded_off_the_view_model()
    {
        var harness = Build();
        ArrangeEnrollment(harness);
        await harness.Sut.BeginEnrollmentCommand.ExecuteAsync(null);

        harness.Sut.BackupCodesAcknowledged = true;
        harness.Sut.ContinueToConfirmCommand.Execute(null);

        using var _ = new AssertionScope();
        harness.Sut.Step.Should().Be(SecurityScreenStep.ConfirmCode);
        harness.Sut.ShowsConfirmStep.Should().BeTrue("the page binds this, not the enum");
        harness.Sut.ShowsBackupCodesStep.Should().BeFalse();
        harness.Sut.ErrorMessage.Should().BeEmpty();
        harness.Sut.Secret.Should().Be(EnrollSecret, "the confirm step is where the secret is typed in by hand");
        harness.State.BackupCodesAcknowledged.Should().BeTrue(
            "the acknowledgement is parked alongside the codes, so a rebuilt screen does not ask for it twice");
        harness.State.BackupCodes.Should().Equal(
            TenCodes,
            "moving on is not saving them for the user — the codes stay on the carrier until the enrollment is "
            + "confirmed or abandoned, because the confirm step's own back button leads to them");
    }

    [Fact]
    public async Task Ticking_the_switch_after_a_refusal_takes_that_refusal_off_the_confirm_step()
    {
        var harness = Build();
        ArrangeEnrollment(harness);
        await harness.Sut.BeginEnrollmentCommand.ExecuteAsync(null);

        harness.Sut.ContinueToConfirmCommand.Execute(null);
        harness.Sut.ErrorMessage.Should().Be(
            SecurityViewModel.BackupCodesUnacknowledgedMessage,
            "arrangement: the refusal is on screen, which is the only state this clear is load-bearing over");

        harness.Sut.BackupCodesAcknowledged = true;
        harness.Sut.ContinueToConfirmCommand.Execute(null);

        using var _ = new AssertionScope();
        harness.Sut.Step.Should().Be(SecurityScreenStep.ConfirmCode, "the gate is satisfied now");
        harness.Sut.ErrorMessage.Should().BeEmpty(
            "the user ticked the switch and tapped again; a stale \"confirm you have saved your backup codes\" "
            + "standing over the confirm step asks them to do what they have just done, and on the step where "
            + "verify-enrollment lives that reads as a refusal of the code they are about to type");
    }

    [Fact]
    public async Task A_tick_the_user_takes_back_closes_the_way_forward_again()
    {
        var harness = Build();
        ArrangeEnrollment(harness);
        await harness.Sut.BeginEnrollmentCommand.ExecuteAsync(null);

        harness.Sut.BackupCodesAcknowledged = true;
        harness.State.BackupCodesAcknowledged.Should().BeTrue(
            "arrangement: the carrier recorded the statement, which is what makes the retraction below a divergence");

        harness.Sut.BackupCodesAcknowledged = false;

        harness.Sut.ContinueToConfirmCommand.Execute(null);

        using var _ = new AssertionScope();
        harness.Sut.Step.Should().Be(
            SecurityScreenStep.SaveCodes,
            "the gate asks the switch, not the carrier: the user has taken the statement back, and the confirm step is "
            + "the only route to the one irreversible call on this screen");
        harness.Sut.ShowsConfirmStep.Should().BeFalse();
        harness.Sut.ErrorMessage.Should().Be(SecurityViewModel.BackupCodesUnacknowledgedMessage);
        harness.State.BackupCodesAcknowledged.Should().BeTrue(
            "and the carrier still holds the earlier statement, because OnBackupCodesAcknowledgedChanged writes only "
            + "the TRUE transition — which is exactly why it cannot be what the gate reads");
    }

    [Fact]
    public async Task A_screen_rebuilt_after_a_trip_to_another_app_still_has_the_codes()
    {
        var carrier = new TwoFactorEnrollmentState();
        var first = Build(carrier);
        ArrangeEnrollment(first);
        await first.Sut.BeginEnrollmentCommand.ExecuteAsync(null);

        var second = Build(carrier);
        second.Api.StatusHandler = _ => Task.FromResult(Status(enrolled: true, confirmed: false, 10));
        await second.Sut.InitializeAsync();

        using var _ = new AssertionScope();
        second.Sut.Should().NotBeSameAs(
            first.Sut,
            "the whole scenario is a REBUILT view-model; reusing the first instance would test a field it never lost");
        second.State.Should().BeSameAs(first.State, "and the carrier is the one thing that is NOT rebuilt");
        second.Sut.BackupCodes.Should().Equal(
            TenCodes,
            "these ten strings exist nowhere else on earth except the user's notes; a rebuilt page that came back "
            + "empty would have destroyed them for the price of switching apps");
        second.Sut.BackupCodesText.Split(Environment.NewLine).Should().HaveCount(
            TenCodes.Length, "the block the page renders and the head copies has to come back whole");
        second.Sut.Step.Should().Be(SecurityScreenStep.SaveCodes);
        second.Sut.ShowsBackupCodesStep.Should().BeTrue();
        second.Sut.Secret.Should().Be(EnrollSecret);
        second.Sut.OtpAuthUri.Should().Be(EnrollUri, "the deep link and the QR payload are restored with them");
        second.Sut.BackupCodesAcknowledged.Should().BeFalse(
            "the user has not said anything yet — resuming as acknowledged would wave them past codes they came back "
            + "to read");
        second.Api.EnrollCalls.Should().Be(0, "resuming must not mint a second set and invalidate the first");
    }

    [Fact]
    public async Task A_rebuilt_screen_comes_back_to_the_codes_even_when_they_were_already_acknowledged()
    {
        var carrier = new TwoFactorEnrollmentState();
        var first = Build(carrier);
        ArrangeEnrollment(first);
        await first.Sut.BeginEnrollmentCommand.ExecuteAsync(null);
        first.Sut.BackupCodesAcknowledged = true;
        first.Sut.ContinueToConfirmCommand.Execute(null);
        first.Sut.Step.Should().Be(
            SecurityScreenStep.ConfirmCode, "arrangement: the user acknowledged and moved on before backgrounding");

        var second = Build(carrier);
        second.Api.StatusHandler = _ => Task.FromResult(Status(enrolled: true, confirmed: false, 10));
        await second.Sut.InitializeAsync();

        using var _ = new AssertionScope();
        second.Sut.Should().NotBeSameAs(first.Sut);
        second.Sut.Step.Should().Be(
            SecurityScreenStep.SaveCodes,
            "the codes are the only thing on this screen that cannot be re-read, so the rebuild lands where they are. "
            + "Landing on the confirm step made the rest of the set permanently unreachable for a user who flipped the "
            + "switch while still copying");
        second.Sut.ShowsBackupCodesStep.Should().BeTrue();
        second.Sut.BackupCodes.Should().Equal(
            TenCodes, "the codes are still the carrier's until the enrollment is confirmed or abandoned");
        second.Sut.BackupCodesText.Split(Environment.NewLine).Should().HaveCount(TenCodes.Length);
        second.Sut.BackupCodesAcknowledged.Should().BeTrue(
            "the statement the user already made stands — they are not asked for it twice, so Continue is one tap");
        second.Sut.Secret.Should().Be(
            EnrollSecret, "the confirm step still needs the secret, and the server is still holding this one");

        second.Sut.ContinueToConfirmCommand.Execute(null);
        second.Sut.Step.Should().Be(SecurityScreenStep.ConfirmCode);
        second.Sut.ErrorMessage.Should().BeEmpty();
    }

    [Fact]
    public async Task The_next_user_to_sign_in_finds_no_trace_of_the_previous_users_enrollment()
    {
        var carrier = new TwoFactorEnrollmentState();
        var session = new FakeSessionService();
        using var coordinator = new SessionSurfaceCoordinator(
            session, new RecordingBabyMonitorSessions(), new FakeCameraStills(), twoFactorEnrollmentState: carrier, log: _ => { });

        var alex = Build(carrier);
        ArrangeEnrollment(alex);
        await alex.Sut.BeginEnrollmentCommand.ExecuteAsync(null);
        carrier.IsPending.Should().BeTrue("arrangement: the enrollment is parked, which is what the feature does");

        await session.LogoutAsync();
        await coordinator.Completion;

        var sam = Build(carrier);
        sam.Api.StatusHandler = _ => Task.FromResult(Status(enrolled: false, confirmed: false, 0));
        await sam.Sut.InitializeAsync();

        using var _ = new AssertionScope();
        sam.Sut.Should().NotBeSameAs(alex.Sut);
        sam.Sut.Step.Should().Be(
            SecurityScreenStep.Status,
            "Sam's screen must open on Sam's status, not resume a stranger's half-finished enrollment");
        sam.Sut.ShowsBackupCodesStep.Should().BeFalse();
        sam.Sut.BackupCodes.Should().BeEmpty(
            "these ten strings are live single-use second factors on ALEX's account: rendered here they are one "
            + "Copy codes tap away from Sam's clipboard");
        sam.Sut.BackupCodesText.Should().BeEmpty();
        sam.Sut.Secret.Should().BeEmpty("the base32 secret is the same credential in another spelling");
        sam.Sut.OtpAuthUri.Should().BeEmpty(
            "and the URI carries both the secret and Alex's account label, which the QR would publish");
        sam.Sut.BackupCodesAcknowledged.Should().BeFalse();
        sam.Sut.StatusSummary.Should().Be(
            SecurityViewModel.StatusOffSummary, "Sam's own status is what the screen reports");

        carrier.IsPending.Should().BeFalse("and nothing is left on the carrier for the tap after this one either");
        carrier.Secret.Should().BeNull();
        carrier.BackupCodes.Should().BeEmpty();
    }

    [Fact]
    public async Task Restoring_happens_even_when_the_status_read_fails()
    {
        var carrier = new TwoFactorEnrollmentState();
        var first = Build(carrier);
        ArrangeEnrollment(first);
        await first.Sut.BeginEnrollmentCommand.ExecuteAsync(null);

        var second = Build(carrier);
        second.Api.StatusHandler = _ => throw new ApiException(503, "Service Unavailable");
        await second.Sut.InitializeAsync();

        using var _ = new AssertionScope();
        second.Sut.BackupCodes.Should().Equal(
            TenCodes,
            "the restore is local and must run BEFORE the network read; ordering it after would mean a dropped "
            + "Wi-Fi connection erases the codes from the screen");
        second.Sut.Step.Should().Be(SecurityScreenStep.SaveCodes);
        second.Sut.Secret.Should().Be(EnrollSecret);
        second.Sut.ErrorMessage.Should().Be(SecurityViewModel.StatusUnavailableMessage);
        second.Sut.ErrorMessage.Should().NotContain(
            "Service Unavailable",
            "the transport's own words are not this screen's copy; the house copy the status read already ships is shown instead");
        second.Sut.StatusKnown.Should().BeFalse("the read failed, so the status line still knows nothing");
        second.Sut.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task A_second_set_of_codes_is_never_waved_past_on_the_first_sets_acknowledgement()
    {
        var harness = Build();
        ArrangeEnrollment(harness);
        await harness.Sut.BeginEnrollmentCommand.ExecuteAsync(null);
        harness.Sut.BackupCodesAcknowledged = true;
        harness.Sut.ContinueToConfirmCommand.Execute(null);
        harness.Sut.Step.Should().Be(SecurityScreenStep.ConfirmCode, "arrangement: the FIRST set was acknowledged");

        var gate = new TaskCompletionSource<TotpEnrollClientResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Api.EnrollHandler = _ => gate.Task;
        var restart = harness.Sut.BeginEnrollmentCommand.ExecuteAsync(null);

        harness.Sut.ContinueToConfirmCommand.Execute(null);

        gate.SetResult(new TotpEnrollClientResponse(SecondSecret, SecondUri, SecondSetOfCodes));
        await restart;

        using (new AssertionScope())
        {
            harness.Sut.BackupCodes.Should().Equal(SecondSetOfCodes, "arrangement: a genuinely new set was issued");
            harness.Sut.Step.Should().Be(
                SecurityScreenStep.SaveCodes, "a set nobody has looked at is shown, not skipped");
            harness.Sut.BackupCodesAcknowledged.Should().BeFalse(
                "the switch the user sees must not come up already on over codes they have never read");
            harness.State.BackupCodesAcknowledged.Should().BeFalse(
                "and the carrier — which is what a rebuilt screen resumes from — must not hold it either");
        }

        harness.Sut.ContinueToConfirmCommand.Execute(null);

        using var _ = new AssertionScope();
        harness.Sut.Step.Should().Be(
            SecurityScreenStep.SaveCodes,
            "the gate has to ask again for the new set: passing on the old answer is how a user reaches the "
            + "irreversible confirm over ten strings that were never on their screen");
        harness.Sut.ErrorMessage.Should().Be(SecurityViewModel.BackupCodesUnacknowledgedMessage);
    }

    [Fact]
    public async Task Leaving_the_codes_unsaved_warns_first_and_only_discards_on_a_second_ask()
    {
        var harness = Build();
        ArrangeEnrollment(harness);
        await harness.Sut.BeginEnrollmentCommand.ExecuteAsync(null);
        harness.Sut.TotpCode = "123456";

        await harness.Sut.CancelEnrollmentCommand.ExecuteAsync(null);

        using (new AssertionScope())
        {
            var alert = harness.Dialog.Alerts.Should().ContainSingle().Subject;
            alert.Title.Should().Be(SecurityViewModel.DiscardWarningTitle);
            alert.Message.Should().Be(SecurityViewModel.DiscardWarningMessage);
            alert.Message.Should().Contain(
                "Cancel",
                "a two-tap confirmation only works if the warning names the exact next tap; a warning that states "
                + "the cost and not the action leaves the user hunting for the control that accepts it");
            alert.Cancel.Should().Be(SecurityViewModel.DiscardWarningDismiss);
            harness.Sut.Step.Should().Be(
                SecurityScreenStep.SaveCodes,
                "the first Cancel is a warning, so the codes are still on screen behind it");
            harness.Sut.BackupCodes.Should().Equal(TenCodes);
            harness.State.IsPending.Should().BeTrue();
            harness.State.BackupCodes.Should().Equal(TenCodes, "a warning discards nothing");
        }

        await harness.Sut.CancelEnrollmentCommand.ExecuteAsync(null);

        using var _ = new AssertionScope();
        harness.Dialog.Alerts.Should().HaveCount(1, "the warning is shown once, not on every tap");
        harness.Sut.Step.Should().Be(SecurityScreenStep.Status);
        harness.Sut.ShowsStatusStep.Should().BeTrue();
        harness.Sut.BackupCodes.Should().BeEmpty();
        harness.Sut.BackupCodesText.Should().BeEmpty("the block the head copies to the clipboard goes too");
        harness.Sut.Secret.Should().BeEmpty();
        harness.Sut.OtpAuthUri.Should().BeEmpty();
        harness.Sut.TotpCode.Should().BeEmpty(
            "a half-typed code left in the box would be posted against the NEXT enrollment's secret");
        harness.Sut.BackupCodesAcknowledged.Should().BeFalse();
        harness.Sut.ErrorMessage.Should().BeEmpty("an abandoned setup is not an error");
        harness.State.IsPending.Should().BeFalse();
        harness.State.Secret.Should().BeNull(
            "a partial clear that kept the secret leaves a live enrollment readable on a process-lived singleton");
        harness.State.OtpAuthUri.Should().BeNull("and the URI embeds that same secret");
        harness.State.BackupCodes.Should().BeEmpty();
        harness.State.BackupCodesAcknowledged.Should().BeFalse();
    }

    [Fact]
    public async Task Leaving_after_saving_the_codes_needs_no_warning_at_all()
    {
        var harness = Build();
        ArrangeEnrollment(harness);
        await harness.Sut.BeginEnrollmentCommand.ExecuteAsync(null);
        harness.Sut.BackupCodesAcknowledged = true;

        await harness.Sut.CancelEnrollmentCommand.ExecuteAsync(null);

        using var _ = new AssertionScope();
        harness.Dialog.Alerts.Should().BeEmpty(
            "the user has already said they saved them; warning again would train them to dismiss the warning");
        harness.Sut.Step.Should().Be(SecurityScreenStep.Status);
        harness.Sut.BackupCodes.Should().BeEmpty();
        harness.Sut.BackupCodesAcknowledged.Should().BeFalse();
        harness.State.IsPending.Should().BeFalse();
        harness.State.Secret.Should().BeNull();
        harness.State.BackupCodes.Should().BeEmpty();
        harness.State.BackupCodesAcknowledged.Should().BeFalse();
    }

    [Fact]
    public async Task Every_new_set_of_codes_gets_its_own_first_warning()
    {
        var harness = Build();
        ArrangeEnrollment(harness);
        await harness.Sut.BeginEnrollmentCommand.ExecuteAsync(null);
        await harness.Sut.CancelEnrollmentCommand.ExecuteAsync(null);
        harness.Dialog.Alerts.Should().HaveCount(1, "arrangement: the first set has been warned about once");

        harness.Api.EnrollHandler = _ =>
            Task.FromResult(new TotpEnrollClientResponse(SecondSecret, SecondUri, SecondSetOfCodes));
        await harness.Sut.BeginEnrollmentCommand.ExecuteAsync(null);
        await harness.Sut.CancelEnrollmentCommand.ExecuteAsync(null);

        using var _ = new AssertionScope();
        harness.Dialog.Alerts.Should().HaveCount(
            2, "a set nobody has read yet gets its own first warning — the flag is per set, not per screen");
        harness.Sut.Step.Should().Be(SecurityScreenStep.SaveCodes, "so the second set is still on screen behind it");
        harness.Sut.BackupCodes.Should().Equal(SecondSetOfCodes);
        harness.State.IsPending.Should().BeTrue();
    }

    [Fact]
    public async Task A_set_issued_after_the_last_one_was_discarded_gets_its_own_first_warning()
    {
        var harness = Build();
        ArrangeEnrollment(harness);
        await harness.Sut.BeginEnrollmentCommand.ExecuteAsync(null);
        await harness.Sut.CancelEnrollmentCommand.ExecuteAsync(null);
        await harness.Sut.CancelEnrollmentCommand.ExecuteAsync(null);

        using (new AssertionScope())
        {
            harness.Dialog.Alerts.Should().HaveCount(1, "arrangement: warned once");
            harness.Sut.Step.Should().Be(SecurityScreenStep.Status, "arrangement: and then actually discarded");
            harness.State.IsPending.Should().BeFalse("arrangement: the carrier was swept with it");
        }

        harness.Api.EnrollHandler = _ =>
            Task.FromResult(new TotpEnrollClientResponse(SecondSecret, SecondUri, SecondSetOfCodes));
        await harness.Sut.BeginEnrollmentCommand.ExecuteAsync(null);
        await harness.Sut.CancelEnrollmentCommand.ExecuteAsync(null);

        using var _ = new AssertionScope();
        harness.Dialog.Alerts.Should().HaveCount(
            2,
            "the second set is ten strings nobody has read, so the first Cancel over THEM warns too — a budget that "
            + "survived the discard would let a fresh set be thrown away on a single tap");
        harness.Sut.Step.Should().Be(SecurityScreenStep.SaveCodes, "so the second set is still on screen behind it");
        harness.Sut.BackupCodes.Should().Equal(SecondSetOfCodes);
        harness.State.IsPending.Should().BeTrue("a warning discards nothing");
    }

    [Fact]
    public async Task Closing_the_screen_pops_the_modal()
    {
        var harness = Build();

        await harness.Sut.CloseCommand.ExecuteAsync(null);

        harness.Navigator.LastRoute.Should().Be("back");
        harness.Api.StatusCalls.Should().Be(0, "leaving reads nothing");
    }

    private const string ParameterisedEnrollUri =
        "otpauth://totp/Reeve%20Home:alex%40example.com?secret=KRSXG5CTMVRXEZLUKB&issuer=Reeve%20Home"
        + "&algorithm=SHA1&digits=6&period=30";

    private static async Task<Harness> AtTheConfirmStepAsync(string otpAuthUri = EnrollUri)
    {
        var harness = Build();
        ArrangeEnrollment(harness);
        harness.Api.EnrollHandler = _ =>
            Task.FromResult(new TotpEnrollClientResponse(EnrollSecret, otpAuthUri, TenCodes));

        await harness.Sut.BeginEnrollmentCommand.ExecuteAsync(null);
        harness.Sut.BackupCodesAcknowledged = true;
        harness.Sut.ContinueToConfirmCommand.Execute(null);

        harness.Sut.Step.Should().Be(SecurityScreenStep.ConfirmCode, "arrangement: the confirm step is reachable");
        return harness;
    }

    [Theory]
    [InlineData(EnrollUri)]
    [InlineData(ParameterisedEnrollUri)]
    public async Task The_confirm_step_offers_the_secret_and_the_deep_link_the_server_built(string uri)
    {
        var harness = await AtTheConfirmStepAsync(uri);

        using var _ = new AssertionScope();
        harness.Sut.Secret.Should().Be(
            EnrollSecret, "typing the key by hand is the fallback when no app claims the scheme");
        harness.Sut.OtpAuthUri.Should().Be(
            uri,
            "the backend already composes the otpauth URI including the issuer, the account label and any "
            + "algorithm/digits/period it chose; re-deriving it in the app would be a second source of truth that can "
            + "silently disagree with the secret the server will actually verify against");
    }

    [Theory]
    [InlineData(EnrollUri)]
    [InlineData(ParameterisedEnrollUri)]
    public async Task Tapping_the_deep_link_hands_the_servers_uri_to_an_authenticator_app(string uri)
    {
        var harness = await AtTheConfirmStepAsync(uri);

        await harness.Sut.OpenAuthenticatorAppCommand.ExecuteAsync(null);

        harness.Launcher.Opened.Should().ContainSingle().Which.Should().Be(
            uri,
            "the URI the authenticator receives has to be the one the server built, byte for byte — an app that "
            + "trimmed or rebuilt it would enroll a factor the server then refuses to verify");
    }

    [Fact]
    public async Task A_second_tap_that_finds_an_authenticator_takes_the_failure_copy_off_the_screen()
    {
        var harness = await AtTheConfirmStepAsync();
        harness.Launcher.Result = false;
        await harness.Sut.OpenAuthenticatorAppCommand.ExecuteAsync(null);
        harness.Sut.ErrorMessage.Should().Be(
            SecurityViewModel.NoAuthenticatorAppMessage, "arrangement: the failure copy is on screen");

        harness.Launcher.Result = true;
        await harness.Sut.OpenAuthenticatorAppCommand.ExecuteAsync(null);

        harness.Sut.ErrorMessage.Should().BeEmpty(
            "the user installed an authenticator and tapped again; a stale \"no app answered\" standing over a tap "
            + "that just worked tells them the enrollment failed when it is in fact underway in the other app");
        harness.Launcher.Opened.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_phone_with_no_authenticator_app_is_told_so_and_pointed_at_the_two_ways_round_it()
    {
        var harness = await AtTheConfirmStepAsync();
        harness.Launcher.Result = false;

        await harness.Sut.OpenAuthenticatorAppCommand.ExecuteAsync(null);

        using var _ = new AssertionScope();
        harness.Launcher.Opened.Should().ContainSingle(
            "the false has to come from the seam having been ASKED — a guard that never called it would produce the "
            + "same label for a different reason and leave this branch unproven");
        harness.Sut.ErrorMessage.Should().Be(
            SecurityViewModel.NoAuthenticatorAppMessage,
            "a tap that opened nothing and said nothing is the dead-surface failure this app bans: the user would "
            + "conclude the button is broken rather than that they need an authenticator");
        SecurityViewModel.NoAuthenticatorAppMessage.Should().Contain(
            "key", "naming the failure without naming the way round it leaves the user on a screen they cannot finish");
        SecurityViewModel.NoAuthenticatorAppMessage.Should().Contain(
            "QR", "the square is the other way round it — an authenticator on a SECOND device can scan it");
        harness.Sut.Step.Should().Be(
            SecurityScreenStep.ConfirmCode, "the enrollment is untouched; only the deep link failed");
        harness.Sut.Secret.Should().Be(EnrollSecret, "and the fallback the copy names is still on screen");
        harness.Sut.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task A_launcher_that_throws_is_reported_rather_than_thrown_at_the_page_and_leaks_no_secret()
    {
        var harness = await AtTheConfirmStepAsync();
        harness.Launcher.Fault = () => new InvalidOperationException(
            "No Activity found to handle Intent { act=android.intent.action.VIEW dat=" + EnrollUri + " }");

        var tap = async () => await harness.Sut.OpenAuthenticatorAppCommand.ExecuteAsync(null);

        await tap.Should().NotThrowAsync(
            "the page taps this command and walks away — a platform launcher that throws is a crash, not a label");

        using var _ = new AssertionScope();
        harness.Sut.ErrorMessage.Should().Be(
            SecurityViewModel.NoAuthenticatorAppMessage,
            "the user cannot act differently on \"nothing claimed the scheme\" and \"the launcher threw\": both are a "
            + "tap that opened nothing, and both are answered by typing the key or scanning the square");
        harness.Sut.ErrorMessage.Should().NotContain(
            EnrollSecret,
            "the exception's own text carries the otpauth URI and therefore the BASE32 SECRET. Assigning it to the "
            + "label would publish the credential into a string the page renders, the clipboard can take and a crash "
            + "reporter can ship");
        harness.Sut.ErrorMessage.Should().NotContain("otpauth", "and the URI it is embedded in goes no further either");
        harness.Sut.ErrorMessage.Should().NotContain("Intent", "nor does the platform's own diagnostic");
        harness.Sut.IsBusy.Should().BeFalse();
    }

    [Fact]
    public void The_launcher_failure_copy_is_house_text_that_carries_no_credential()
    {
        using var _ = new AssertionScope();
        SecurityViewModel.NoAuthenticatorAppMessage.Should().NotContain(EnrollSecret);
        SecurityViewModel.NoAuthenticatorAppMessage.Should().NotContain("otpauth");
        SecurityViewModel.NoAuthenticatorAppMessage.Should().NotContain("secret=");
    }

    [Fact]
    public async Task A_deep_link_tap_with_no_enrollment_in_flight_reaches_no_launcher_at_all()
    {
        var harness = Build();
        harness.Api.StatusHandler = _ => Task.FromResult(Status(enrolled: false, confirmed: false, 0));
        await harness.Sut.InitializeAsync();

        await harness.Sut.OpenAuthenticatorAppCommand.ExecuteAsync(null);

        harness.Launcher.Opened.Should().BeEmpty("there is no otpauth URI to open — handing out an empty one is worse");
        harness.Sut.ErrorMessage.Should().BeEmpty(
            "and it is not an error the user caused: the control simply has nothing behind it yet");
    }

    [Fact]
    public async Task The_QR_is_a_second_affordance_the_user_asks_for_not_the_default()
    {
        var harness = await AtTheConfirmStepAsync();

        using var _ = new AssertionScope();
        harness.Sut.ShowsQrCode.Should().BeFalse(
            "enrollment is happening ON the phone that would have to scan it, so the square is the secondary "
            + "affordance — it is for enrolling a DIFFERENT device");
        harness.Sut.QrPayload.Should().BeEmpty(
            "a plate that is not on screen must not be holding a live credential it could carry into a snapshot");

        harness.Sut.ToggleQrCodeCommand.Execute(null);

        harness.Sut.ShowsQrCode.Should().BeTrue();
        harness.Sut.QrPayload.Should().Be(
            EnrollUri, "the square carries exactly the same otpauth URI the deep link does");

        harness.Sut.ToggleQrCodeCommand.Execute(null);

        harness.Sut.ShowsQrCode.Should().BeFalse();
        harness.Sut.QrPayload.Should().BeEmpty();
    }

    [Fact]
    public async Task The_square_cannot_be_opened_over_an_enrollment_that_does_not_exist()
    {
        var harness = Build();
        harness.Api.StatusHandler = _ => Task.FromResult(Status(enrolled: false, confirmed: false, 0));
        await harness.Sut.InitializeAsync();

        harness.Sut.ToggleQrCodeCommand.Execute(null);

        using var _ = new AssertionScope();
        harness.Sut.ShowsQrCode.Should().BeFalse("there is no payload, so there is nothing to reveal");
        harness.Sut.QrPayload.Should().BeEmpty();
        QrMatrix.Encode(string.Empty).PayloadSize.Should().BeGreaterThan(
            0,
            "the reason the guard is on the TOGGLE and not on the renderer: the encoder answers an empty payload with "
            + "a valid square, so nothing downstream would ever report the mistake");
    }

    [Fact]
    public async Task Discarding_the_enrollment_collapses_the_square_and_the_next_one_does_not_reopen_it()
    {
        var harness = await AtTheConfirmStepAsync();
        harness.Sut.ToggleQrCodeCommand.Execute(null);
        harness.Sut.ShowsQrCode.Should().BeTrue("arrangement: the square is open");

        await harness.Sut.CancelEnrollmentCommand.ExecuteAsync(null);

        using (new AssertionScope())
        {
            harness.Dialog.Alerts.Should().BeEmpty("the codes were acknowledged, so the discard needs no warning");
            harness.Sut.Step.Should().Be(SecurityScreenStep.Status);
            harness.Sut.ShowsQrCode.Should().BeFalse();
            harness.Sut.QrPayload.Should().BeEmpty();
        }

        harness.Api.EnrollHandler = _ =>
            Task.FromResult(new TotpEnrollClientResponse(SecondSecret, SecondUri, SecondSetOfCodes));
        await harness.Sut.BeginEnrollmentCommand.ExecuteAsync(null);

        using var _ = new AssertionScope();
        harness.Sut.OtpAuthUri.Should().Be(SecondUri, "arrangement: a second enrollment is in flight");
        harness.Sut.ShowsQrCode.Should().BeFalse(
            "a latched toggle would put the new secret on screen as a scannable square on the strength of a tap the "
            + "user made about a set of codes that no longer exists");
        harness.Sut.QrPayload.Should().BeEmpty();
    }

    [Fact]
    public async Task A_second_enrollment_never_repaints_the_square_over_the_new_secret()
    {
        var harness = await AtTheConfirmStepAsync();
        harness.Sut.ToggleQrCodeCommand.Execute(null);
        harness.Sut.QrPayload.Should().Be(EnrollUri, "arrangement: the square is open over the FIRST secret");

        var payloadFrames = new List<string>();
        harness.Sut.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SecurityViewModel.QrPayload))
            {
                payloadFrames.Add(harness.Sut.QrPayload);
            }
        };

        harness.Api.EnrollHandler = _ =>
            Task.FromResult(new TotpEnrollClientResponse(SecondSecret, SecondUri, SecondSetOfCodes));
        await harness.Sut.BeginEnrollmentCommand.ExecuteAsync(null);

        using (new AssertionScope())
        {
            harness.Sut.ShowsQrCode.Should().BeFalse();
            harness.Sut.QrPayload.Should().BeEmpty();
            payloadFrames.Should().NotBeEmpty("collapsing the square is a change the plate has to be told about");
            payloadFrames.Should().NotContain(
                SecondUri,
                "the square has to be taken down BEFORE the new URI lands, not after: adopting the enrollment first "
                + "publishes one frame in which the plate is still visible and already carries the second secret");
        }

        harness.Sut.BackupCodesAcknowledged = true;
        harness.Sut.ContinueToConfirmCommand.Execute(null);
        harness.Sut.ToggleQrCodeCommand.Execute(null);

        harness.Sut.QrPayload.Should().Be(
            SecondUri, "and when the user does ask again, the square carries the enrollment that is actually live");
    }

    [Fact]
    public async Task A_rebuilt_screen_comes_back_with_the_square_collapsed()
    {
        var carrier = new TwoFactorEnrollmentState();
        var first = Build(carrier);
        ArrangeEnrollment(first);
        await first.Sut.BeginEnrollmentCommand.ExecuteAsync(null);
        first.Sut.BackupCodesAcknowledged = true;
        first.Sut.ContinueToConfirmCommand.Execute(null);
        first.Sut.ToggleQrCodeCommand.Execute(null);
        first.Sut.ShowsQrCode.Should().BeTrue("arrangement: the square was open when the user left");

        var second = Build(carrier);
        second.Api.StatusHandler = _ => Task.FromResult(Status(enrolled: true, confirmed: false, 10));
        await second.Sut.InitializeAsync();

        using var _ = new AssertionScope();
        second.Sut.Should().NotBeSameAs(first.Sut, "the scenario is a REBUILT view-model");
        second.Sut.Step.Should().Be(
            SecurityScreenStep.SaveCodes,
            "the enrollment itself does come back — at its CODES, whatever the acknowledgement says. "
            + "This fact's subject is the square, not the step");
        second.Sut.OtpAuthUri.Should().Be(EnrollUri);
        second.Sut.ShowsQrCode.Should().BeFalse();
        second.Sut.QrPayload.Should().BeEmpty(
            "resuming into a live plate would put the secret back on screen on the strength of a tap made before the "
            + "phone left the user's hand");

        second.Sut.ToggleQrCodeCommand.Execute(null);

        second.Sut.QrPayload.Should().Be(EnrollUri, "and asking for it again is the one tap it always was");
    }

    [Theory]
    [InlineData(EnrollUri)]
    [InlineData(ParameterisedEnrollUri)]
    public async Task The_QR_payload_is_encodable_by_the_renderer_the_page_draws_it_through(string uri)
    {
        var harness = await AtTheConfirmStepAsync(uri);
        harness.Sut.ToggleQrCodeCommand.Execute(null);

        var act = () => QrMatrix.Encode(harness.Sut.QrPayload);

        act.Should().NotThrow(
            "the page draws this payload through QrMatrix; a URI the encoder refuses would render as the plate's "
            + "failure caption on a screen whose whole point is being scannable");
        QrMatrix.Encode(harness.Sut.QrPayload).PayloadSize.Should().BeGreaterThan(
            QrMatrix.Encode(string.Empty).PayloadSize,
            "an empty payload encodes to a perfectly valid version-1 square, so \"the matrix is non-empty\" is a "
            + "vacuous check — the symbol has to be bigger than the one a payload of nothing produces");
    }

    [Fact]
    public async Task Revealing_and_hiding_the_square_announces_both_properties_the_plate_binds()
    {
        var harness = await AtTheConfirmStepAsync();
        var raised = new List<string>();
        harness.Sut.PropertyChanged += (_, e) => raised.Add(e.PropertyName ?? string.Empty);

        harness.Sut.ToggleQrCodeCommand.Execute(null);

        string[] expected =
        [
            nameof(SecurityViewModel.ShowsQrCode),
            nameof(SecurityViewModel.QrPayload),
        ];

        foreach (var property in expected)
        {
            raised.Contains(property).Should().BeTrue(
                "the page binds {0}, so revealing the square without announcing it renders the previous frame "
                + "forever. Raised: {1}",
                property,
                string.Join(", ", raised));
        }

        raised.Clear();
        harness.Sut.ToggleQrCodeCommand.Execute(null);

        foreach (var property in expected)
        {
            raised.Contains(property).Should().BeTrue(
                "and hiding it again has to announce {0} too — a plate that is told to appear but never told to go "
                + "keeps a live credential on screen. Raised: {1}",
                property,
                string.Join(", ", raised));
        }
    }

    private static async Task<Harness> AtTheConfirmStepWithAReadStatusAsync()
    {
        var harness = await AtTheConfirmStepAsync();
        await harness.Sut.InitializeAsync();

        harness.Api.StatusCalls.Should().Be(1, "arrangement: the page has appeared once and read the status");
        harness.Sut.StatusKnown.Should().BeTrue("arrangement: and that read succeeded");
        harness.Sut.Confirmed.Should().BeFalse("arrangement: nothing is confirmed yet");

        harness.Sut.Step.Should().Be(SecurityScreenStep.SaveCodes, "arrangement: the enrollment resumed at its codes");
        harness.Sut.BackupCodesAcknowledged.Should().BeTrue("arrangement: and the acknowledgement came back with it");
        harness.Sut.ContinueToConfirmCommand.Execute(null);
        harness.Sut.Step.Should().Be(SecurityScreenStep.ConfirmCode, "arrangement: back on the confirm step");
        return harness;
    }

    private const string WrongCodeFailure = "a wrong code (400 enrollment_unconfirmed)";
    private const string RateLimitedFailure = "the 2fa-enroll-verify limiter (429)";
    private const string TimedOutFailure = "an HttpClient timeout";
    private const string UnreachableFailure = "a server that was never reached";

    private static Exception ConfirmFaultFor(string mode) => mode switch
    {
        WrongCodeFailure => new ApiException(400, SecurityViewModel.EnrollmentUnconfirmedDetail),
        RateLimitedFailure => new ApiException(429, "Too Many Requests"),
        TimedOutFailure => new TaskCanceledException("The request was canceled due to timeout."),
        UnreachableFailure => new HttpRequestException("No connection could be made to 10.42.0.7:5001"),
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "unknown failure mode"),
    };

    [Fact]
    public async Task A_correct_code_confirms_the_enrollment_and_lands_back_on_a_freshly_read_status()
    {
        var harness = await AtTheConfirmStepWithAReadStatusAsync();
        harness.Api.StatusHandler = _ => Task.FromResult(Status(enrolled: true, confirmed: true, 10));
        harness.Sut.TotpCode = "123456";

        await harness.Sut.ConfirmEnrollmentCommand.ExecuteAsync(null);

        using var _ = new AssertionScope();
        harness.Api.ConfirmedCodes.Should().Equal(
            ["123456"], "the six digits the user typed are what verify-enrollment is given, once");
        harness.Api.StatusCalls.Should().Be(
            2,
            "the status has just CHANGED, and this screen is the one claiming what it is. A confirm that does not "
            + "re-read leaves the line saying the account has no second factor while the next sign-in asks for a code");
        harness.Sut.Confirmed.Should().BeTrue();
        harness.Sut.Enrolled.Should().BeTrue();
        harness.Sut.RemainingBackupCodes.Should().Be(
            10, "the count comes off the fresh read — a screen that kept the pre-confirm zero has invented a status");
        harness.Sut.StatusSummary.Should().Contain(Digits(10));
        harness.Sut.ShowsDisableAction.Should().BeTrue("the one action a confirmed factor has is turning it off");
        harness.Sut.ShowsEnrollAction.Should().BeFalse(
            "still offering Set up would invite a second POST /enroll that the server answers with a 409");
        harness.Sut.Step.Should().Be(SecurityScreenStep.Status);
        harness.Sut.ShowsStatusStep.Should().BeTrue();
        harness.Sut.ShowsConfirmStep.Should().BeFalse();
        harness.Sut.StatusMessage.Should().Be(
            SecurityViewModel.EnabledNotice,
            "the user typed six digits into a box and the screen went back to a list; something has to say what "
            + "just happened");
        harness.Sut.ErrorMessage.Should().BeEmpty();
        harness.Sut.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task A_code_pasted_with_surrounding_whitespace_is_trimmed_before_it_is_sent()
    {
        var harness = await AtTheConfirmStepWithAReadStatusAsync();
        harness.Api.StatusHandler = _ => Task.FromResult(Status(enrolled: true, confirmed: true, 10));
        harness.Sut.TotpCode = " 123456\n";

        await harness.Sut.ConfirmEnrollmentCommand.ExecuteAsync(null);

        using var _ = new AssertionScope();
        harness.Api.ConfirmedCodes.Should().Equal(
            ["123456"],
            "the whitespace is stripped on the way out, not left for the server to reject — and the client-side "
            + "length check has to be measured on the SAME trimmed string, or a pasted code is refused before it is "
            + "ever cleaned up");
        harness.Sut.Confirmed.Should().BeTrue("a trimmed correct code is a correct code");
        harness.Sut.ErrorMessage.Should().BeEmpty();
    }

    [Fact]
    public async Task Confirming_ends_the_one_showing_of_the_codes_and_leaves_nothing_of_the_enrollment_behind()
    {
        var harness = await AtTheConfirmStepWithAReadStatusAsync();
        harness.Sut.ToggleQrCodeCommand.Execute(null);
        harness.Sut.QrPayload.Should().Be(EnrollUri, "arrangement: the square is open over the live secret");
        harness.Api.StatusHandler = _ => Task.FromResult(Status(enrolled: true, confirmed: true, 10));
        harness.Sut.TotpCode = "123456";

        await harness.Sut.ConfirmEnrollmentCommand.ExecuteAsync(null);

        using (new AssertionScope())
        {
            harness.Sut.BackupCodes.Should().BeEmpty(
                "these are the codes of an enrollment that is now confirmed; the server will not reissue them and "
                + "the screen has no business still holding them");
            harness.Sut.BackupCodesText.Should().BeEmpty("the block the head copies to the clipboard goes too");
            harness.Sut.Secret.Should().BeEmpty("a confirmed secret has no business staying on a screen");
            harness.Sut.OtpAuthUri.Should().BeEmpty("and the URI is that same secret in another spelling");
            harness.Sut.ShowsQrCode.Should().BeFalse(
                "a latched toggle would repaint the square the moment the next enrollment lands");
            harness.Sut.QrPayload.Should().BeEmpty();
            harness.Sut.BackupCodesAcknowledged.Should().BeFalse();
            harness.Sut.TotpCode.Should().BeEmpty(
                "the six digits that were just spent are not left in the box: the backend refuses a code whose step "
                + "counter it has already recorded, so re-submitting them fails for a reason nobody can see");
            harness.State.IsPending.Should().BeFalse();
            harness.State.Secret.Should().BeNull(
                "a partial clear leaves a live enrollment readable on a singleton for the rest of the process");
            harness.State.OtpAuthUri.Should().BeNull();
            harness.State.BackupCodes.Should().BeEmpty();
            harness.State.BackupCodesAcknowledged.Should().BeFalse();
        }

        var rebuilt = Build(harness.State);
        rebuilt.Api.StatusHandler = _ => Task.FromResult(Status(enrolled: true, confirmed: true, 10));
        await rebuilt.Sut.InitializeAsync();

        using var _ = new AssertionScope();
        rebuilt.Sut.BackupCodes.Should().BeEmpty(
            "exactly once means the codes do not come back when the screen does");
        rebuilt.Sut.Secret.Should().BeEmpty();
        rebuilt.Sut.OtpAuthUri.Should().BeEmpty();
        rebuilt.Sut.Step.Should().Be(SecurityScreenStep.Status);
        rebuilt.Sut.ShowsDisableAction.Should().BeTrue("the rebuilt screen reads a confirmed factor, and offers off");
        rebuilt.Api.EnrollCalls.Should().Be(0, "and it does not quietly start a second setup");

        harness.Sut.TotpCode = "123456";
        await harness.Sut.ConfirmEnrollmentCommand.ExecuteAsync(null);

        harness.Api.ConfirmedCodes.Should().HaveCount(
            1,
            "verify-enrollment cannot fire a second time off a screen whose enrollment is over — the account is "
            + "already confirmed and the endpoint's only answers to that are ones the user cannot act on");
    }

    [Theory]
    [InlineData(WrongCodeFailure)]
    [InlineData(RateLimitedFailure)]
    [InlineData(TimedOutFailure)]
    [InlineData(UnreachableFailure)]
    public async Task A_confirmation_that_fails_never_costs_the_user_the_codes_the_server_will_not_reissue(string mode)
    {
        var harness = await AtTheConfirmStepWithAReadStatusAsync();
        harness.Api.ConfirmHandler = (_, _) => throw ConfirmFaultFor(mode);
        harness.Sut.TotpCode = "123456";

        var confirm = async () => await harness.Sut.ConfirmEnrollmentCommand.ExecuteAsync(null);

        await confirm.Should().NotThrowAsync(
            "the page taps this command and walks away — an escape here is a crash, not an error label");

        using var _ = new AssertionScope();
        harness.Api.ConfirmedCodes.Should().Equal(
            ["123456"], "arrangement: the call was really made and really failed");
        harness.State.IsPending.Should().BeTrue("the enrollment is still there to try the next code against");
        harness.State.Secret.Should().Be(EnrollSecret, "and the secret the server will verify against is still parked");
        harness.State.OtpAuthUri.Should().Be(EnrollUri);
        harness.State.BackupCodes.Should().Equal(
            TenCodes,
            "the ten codes are the one thing on this screen that cannot be re-read. Losing them to a mistyped digit "
            + "leaves a user whose account may be half-enrolled with no way back in if the phone goes");
        harness.State.BackupCodesAcknowledged.Should().BeTrue(
            "and the acknowledgement they already made is not asked for again over the same set");
        harness.Sut.BackupCodes.Should().Equal(TenCodes);
        harness.Sut.Secret.Should().Be(EnrollSecret, "the confirm step still shows the key for typing in by hand");
        harness.Sut.OtpAuthUri.Should().Be(EnrollUri);
        harness.Sut.Step.Should().Be(
            SecurityScreenStep.ConfirmCode, "the user is left on the step that can retry, not on an empty one");
        harness.Sut.ShowsConfirmStep.Should().BeTrue();
        harness.Sut.Confirmed.Should().BeFalse("nothing was confirmed, and the status line must not say it was");
        harness.Sut.StatusMessage.Should().BeEmpty("the enabled notice belongs to a confirm that happened");
        harness.Sut.TotpCode.Should().BeEmpty(
            "the stale digits are cleared so the next attempt is a fresh one — a 30-second code is expired by now");
        harness.Sut.ErrorMessage.Should().NotBeEmpty("a tap that did nothing visible is its own dead end");
        harness.Sut.ErrorMessage.Should().NotContain(EnrollSecret, "an error label is not a place to publish a secret");
        harness.Sut.ErrorMessage.Should().NotContain("otpauth", "nor the URI that carries it");
        harness.Sut.ErrorMessage.Should().NotContain(TenCodes[0], "nor a backup code");
        harness.Sut.ErrorMessage.Should().NotContain("123456", "nor the code the user just typed");
        harness.Sut.IsBusy.Should().BeFalse("the screen must not be stuck busy after a failed confirm");
        harness.Api.StatusCalls.Should().Be(
            1, "nothing changed server-side, so there is no new status to read — and the failure copy stands");
    }

    [Fact]
    public async Task A_wrong_code_says_it_did_not_match_and_leaves_the_step_usable()
    {
        var harness = await AtTheConfirmStepWithAReadStatusAsync();
        harness.Api.ConfirmHandler = (_, _) =>
            throw new ApiException(400, SecurityViewModel.EnrollmentUnconfirmedDetail);
        harness.Sut.TotpCode = "000000";

        await harness.Sut.ConfirmEnrollmentCommand.ExecuteAsync(null);

        using var _ = new AssertionScope();
        harness.Sut.ErrorMessage.Should().Be(SecurityViewModel.WrongTotpMessage);
        harness.Sut.ErrorMessage.Should().NotContain(
            SecurityViewModel.EnrollmentUnconfirmedDetail,
            "\"enrollment_unconfirmed\" is a discriminator the client keys on, not a sentence for a user");
        harness.Sut.ErrorMessage.Should().NotContain("400");
        harness.Sut.ErrorMessage.Should().NotBe(
            SecurityViewModel.EnrollRateLimitedMessage,
            "a code that did not match is not a budget that ran out: telling this user to wait leaves them sitting "
            + "in front of a code that changes every thirty seconds");
        harness.Sut.ErrorMessage.Should().NotBe(
            SecurityViewModel.EnrollmentGoneMessage,
            "the enrollment is still there; sending this user back to start setup over throws away ten live codes");
        harness.Sut.ErrorMessage.Should().NotBe(
            SecurityViewModel.ConfirmFailedMessage,
            "\"could not be checked\" describes a server that did not answer — this one answered, and said no");
        harness.Sut.Step.Should().Be(SecurityScreenStep.ConfirmCode);
        harness.Sut.TotpCode.Should().BeEmpty("the stale six digits are cleared so the next attempt is a fresh one");
    }

    [Fact]
    public async Task A_confirmation_the_server_says_is_not_enrolled_at_all_does_not_blame_the_users_clock()
    {
        var harness = await AtTheConfirmStepWithAReadStatusAsync();
        harness.Api.ConfirmHandler = (_, _) =>
            throw new ApiException(400, "TOTP 2FA is not enrolled for this account.");
        harness.Sut.TotpCode = "123456";

        await harness.Sut.ConfirmEnrollmentCommand.ExecuteAsync(null);

        using var _ = new AssertionScope();
        harness.Sut.ErrorMessage.Should().Be(SecurityViewModel.EnrollmentGoneMessage);
        harness.Sut.ErrorMessage.Should().NotBe(
            SecurityViewModel.WrongTotpMessage,
            "\"check the current code\" is the one instruction that cannot help here: there is nothing on the "
            + "account for any code to be checked against");
        harness.Sut.ErrorMessage.Should().NotContain(
            "TOTP 2FA is not enrolled",
            "the server said the true thing in the server's words. This screen's remarks forbid forwarding them — a "
            + "ProblemDetails detail is written for an operator, and the screen shows its own copy instead "
            + "of ErrorMessage = exception.Message");
        harness.Sut.ErrorMessage.Should().NotContain("TOTP", "and the internal spelling of the feature goes with it");
        harness.State.IsPending.Should().BeTrue(
            "the client does not get to conclude the codes are worthless from one 400 it may have misread — the way "
            + "out is the Cancel the copy names, which sweeps the carrier deliberately");
        harness.Sut.Step.Should().Be(SecurityScreenStep.ConfirmCode);
    }

    [Fact]
    public async Task A_rate_limited_confirmation_is_named_as_a_wait()
    {
        var harness = await AtTheConfirmStepWithAReadStatusAsync();
        harness.Api.ConfirmHandler = (_, _) => throw new ApiException(429, "Too Many Requests");
        harness.Sut.TotpCode = "123456";

        await harness.Sut.ConfirmEnrollmentCommand.ExecuteAsync(null);

        using var _ = new AssertionScope();
        harness.Sut.ErrorMessage.Should().Be(
            SecurityViewModel.EnrollRateLimitedMessage,
            "verify-enrollment shares POST /enroll's ten-per-hour 2fa-enroll-verify budget, and a user who has spent "
            + "it on mistyped codes needs to be told to wait, not shown an HTTP reason phrase");
        harness.Sut.ErrorMessage.Should().NotContain("Too Many Requests");
        harness.Sut.ErrorMessage.Should().NotContain("429");
        harness.Sut.ErrorMessage.Should().NotBe(
            SecurityViewModel.WrongTotpMessage,
            "the code was never checked. Telling this user it did not match sends them to type another one, which "
            + "is refused the same way and takes the wait with it");
        harness.Sut.ErrorMessage.Should().NotBe(
            SecurityViewModel.ConfirmFailedMessage,
            "a wait the user can end by waiting is not a server that could not do it at all");
        harness.Sut.ErrorMessage.Should().NotBe(
            SecurityViewModel.AlreadyOnMessage,
            "and it is not the 409 either: that one says stop, this one says wait, and they point opposite ways");
        harness.State.IsPending.Should().BeTrue("the enrollment survives a refused attempt");
    }

    [Fact]
    public async Task A_confirmation_the_server_refuses_for_another_reason_is_not_reported_in_the_servers_words()
    {
        var harness = await AtTheConfirmStepWithAReadStatusAsync();
        harness.Api.ConfirmHandler = (_, _) => throw new ApiException(503, "Service Unavailable");
        harness.Sut.TotpCode = "123456";

        await harness.Sut.ConfirmEnrollmentCommand.ExecuteAsync(null);

        using var _ = new AssertionScope();
        harness.Sut.ErrorMessage.Should().Be(SecurityViewModel.ConfirmFailedMessage);
        harness.Sut.ErrorMessage.Should().NotContain(
            "Service Unavailable",
            "the transport's own words are not this screen's copy, and a ProblemDetails detail can name an internal "
            + "host — the status read and the enroll next door both already hold to this");
        harness.Sut.ErrorMessage.Should().NotBe(
            SecurityViewModel.WrongTotpMessage, "nothing checked the code, so nothing can say it did not match");
        harness.Sut.ErrorMessage.Should().NotBe(
            SecurityViewModel.EnrollFailedMessage,
            "\"setup could not be started\" points at the button the user already pressed successfully");
        harness.State.IsPending.Should().BeTrue();
        harness.Sut.Step.Should().Be(SecurityScreenStep.ConfirmCode);
        harness.Sut.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task A_confirmation_that_never_reached_the_server_says_so_and_names_no_address()
    {
        var harness = await AtTheConfirmStepWithAReadStatusAsync();
        harness.Api.ConfirmHandler =
            (_, _) => throw new HttpRequestException("No connection could be made to 10.42.0.7:5001");
        harness.Sut.TotpCode = "123456";

        await harness.Sut.ConfirmEnrollmentCommand.ExecuteAsync(null);

        using var _ = new AssertionScope();
        harness.Sut.ErrorMessage.Should().Be(SecurityViewModel.StatusUnreachableMessage);
        harness.Sut.ErrorMessage.Should().NotContain("10.42.0.7", "an error label is not a place to publish the LAN");
        harness.Sut.ErrorMessage.Should().NotBe(
            SecurityViewModel.WrongTotpMessage,
            "a code that never left the phone cannot have failed to match — and \"check the current one\" sends the "
            + "user to burn codes against a server that is not there");
        harness.State.IsPending.Should().BeTrue();
        harness.Sut.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task A_confirmation_that_times_out_is_reported_rather_than_thrown_at_the_page()
    {
        var harness = await AtTheConfirmStepWithAReadStatusAsync();
        harness.Api.ConfirmHandler =
            (_, _) => throw new TaskCanceledException("The request was canceled due to timeout.");
        harness.Sut.TotpCode = "123456";

        var confirm = async () => await harness.Sut.ConfirmEnrollmentCommand.ExecuteAsync(null);

        await confirm.Should().NotThrowAsync("the page taps this command and walks away");

        using var _ = new AssertionScope();
        harness.Sut.ErrorMessage.Should().Be(SecurityViewModel.StatusTimedOutMessage);
        harness.Sut.ErrorMessage.Should().NotContain("canceled", "the platform's word for it is not the user's");
        harness.Sut.ErrorMessage.Should().NotBe(
            SecurityViewModel.WrongTotpMessage, "a request that ran out of time never got an answer about the code");
        harness.State.IsPending.Should().BeTrue();
        harness.Sut.IsBusy.Should().BeFalse();
    }

    [Theory]
    [InlineData("")]
    [InlineData("123")]
    [InlineData("1234567")]
    [InlineData("123 456")]
    public async Task A_code_that_is_not_six_digits_never_reaches_the_server(string typed)
    {
        var harness = await AtTheConfirmStepWithAReadStatusAsync();
        harness.Sut.TotpCode = typed;

        await harness.Sut.ConfirmEnrollmentCommand.ExecuteAsync(null);

        using var _ = new AssertionScope();
        harness.Api.ConfirmedCodes.Should().BeEmpty(
            "the enroll/verify pair is limited to ten per user per hour, so spending one on a code the client can "
            + "already see is the wrong length spends a budget the user needs for real attempts");
        harness.Sut.ErrorMessage.Should().Be(SecurityViewModel.TotpCodeLengthMessage);
        harness.Sut.ErrorMessage.Should().NotBe(
            SecurityViewModel.WrongTotpMessage,
            "nothing checked it against the secret, so \"that code did not match\" is a claim this screen cannot make");
        harness.Sut.TotpCode.Should().Be(
            typed,
            "and what the user typed stays in the box: a local refusal that also erased it turns a stray character "
            + "into six digits to find again");
        harness.Sut.Step.Should().Be(SecurityScreenStep.ConfirmCode);
        harness.State.IsPending.Should().BeTrue();
        harness.State.BackupCodes.Should().Equal(TenCodes);
        harness.Sut.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task Confirming_is_refused_while_the_codes_are_unacknowledged_even_if_the_step_is_reached()
    {
        var harness = Build();
        ArrangeEnrollment(harness);
        await harness.Sut.BeginEnrollmentCommand.ExecuteAsync(null);
        harness.Sut.TotpCode = "123456";

        await harness.Sut.ConfirmEnrollmentCommand.ExecuteAsync(null);

        using var _ = new AssertionScope();
        harness.Api.ConfirmedCodes.Should().BeEmpty(
            "confirming is the irreversible step: after it the codes are gone forever and cannot be re-read");
        harness.Sut.ErrorMessage.Should().Be(SecurityViewModel.BackupCodesUnacknowledgedMessage);
        harness.Sut.Step.Should().Be(SecurityScreenStep.SaveCodes, "the codes are still the thing on screen");
        harness.Sut.BackupCodes.Should().Equal(TenCodes);
        harness.State.BackupCodes.Should().Equal(TenCodes, "and the carrier is untouched by a refusal");
        harness.State.BackupCodesAcknowledged.Should().BeFalse(
            "a refused confirm must not record the acknowledgement it just refused to accept");
    }

    [Fact]
    public async Task A_second_confirm_tap_while_the_first_is_in_flight_spends_only_one_code()
    {
        var harness = await AtTheConfirmStepWithAReadStatusAsync();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Api.ConfirmHandler = (_, _) => gate.Task;
        harness.Sut.TotpCode = "123456";

        var first = harness.Sut.ConfirmEnrollmentCommand.ExecuteAsync(null);

        first.IsCompleted.Should().BeFalse("the fake is holding verify-enrollment open");
        harness.Sut.IsBusy.Should().BeTrue("the page's spinner is bound to this");
        harness.Api.ConfirmedCodes.Should().HaveCount(1);

        var second = harness.Sut.ConfirmEnrollmentCommand.ExecuteAsync(null);

        second.IsCompleted.Should().BeTrue("the re-entrant tap falls straight through — it does not queue behind");
        harness.Api.ConfirmedCodes.Should().HaveCount(
            1,
            "the second submit of the same digits is refused by the server anyway once the first has recorded the "
            + "step counter, and both of them cost a tenth of the hour's budget");
        harness.Sut.ErrorMessage.Should().BeEmpty("a second tap on a button that is already working is not an error");

        gate.SetException(new ApiException(400, SecurityViewModel.EnrollmentUnconfirmedDetail));
        await Task.WhenAll(first, second);

        harness.Sut.IsBusy.Should().BeFalse();
        harness.Sut.ErrorMessage.Should().Be(SecurityViewModel.WrongTotpMessage);

        harness.Api.ConfirmHandler = (_, _) => Task.CompletedTask;
        harness.Api.StatusHandler = _ => Task.FromResult(Status(enrolled: true, confirmed: true, 10));
        harness.Sut.TotpCode = "654321";
        await harness.Sut.ConfirmEnrollmentCommand.ExecuteAsync(null);

        harness.Api.ConfirmedCodes.Should().Equal(
            ["123456", "654321"],
            "the guard must not latch: the attempt after a failed one has to reach the server, or a mistyped digit "
            + "leaves the user on a dead screen with ten codes they cannot use");
        harness.Sut.Confirmed.Should().BeTrue();
    }

    [Fact]
    public async Task A_status_read_that_fails_after_a_successful_confirm_never_reports_the_confirm_as_failed()
    {
        var harness = await AtTheConfirmStepWithAReadStatusAsync();
        harness.Api.StatusHandler = _ => throw new ApiException(503, "Service Unavailable");
        harness.Sut.TotpCode = "123456";

        var confirm = async () => await harness.Sut.ConfirmEnrollmentCommand.ExecuteAsync(null);

        await confirm.Should().NotThrowAsync();

        using var _ = new AssertionScope();
        harness.Api.ConfirmedCodes.Should().Equal(
            ["123456"], "arrangement: the irreversible call went through");
        harness.Api.StatusCalls.Should().Be(2, "arrangement: and the re-read was attempted, and failed");
        harness.Sut.StatusMessage.Should().Be(
            SecurityViewModel.EnabledNotice, "what the user did happened, and it is still true");
        harness.Sut.ErrorMessage.Should().Be(
            SecurityViewModel.StatusUnavailableMessage,
            "the only thing that failed is the read, so that is the only thing the label may describe");
        harness.Sut.ErrorMessage.Should().NotBe(
            SecurityViewModel.WrongTotpMessage,
            "the code matched. Telling the user it did not, over an account that is now protected, sends them to "
            + "spend another attempt confirming an enrollment that no longer exists");
        harness.Sut.ErrorMessage.Should().NotBe(SecurityViewModel.EnrollRateLimitedMessage);
        harness.Sut.ErrorMessage.Should().NotBe(SecurityViewModel.ConfirmFailedMessage);
        harness.Sut.ErrorMessage.Should().NotContain(
            "Service Unavailable", "and the server's words are not this screen's copy on any path");
        harness.State.IsPending.Should().BeFalse("the confirm happened, so the codes are gone whatever the read did");
        harness.Sut.BackupCodes.Should().BeEmpty();
        harness.Sut.Secret.Should().BeEmpty();
        harness.Sut.Step.Should().Be(SecurityScreenStep.Status);
        harness.Sut.IsBusy.Should().BeFalse();
    }


    [Fact]
    public async Task A_confirmed_status_dislodges_the_enrollment_a_lost_confirm_response_left_parked()
    {
        var harness = await AtTheConfirmStepWithAReadStatusAsync();
        harness.Api.ConfirmHandler = (_, _) => throw new HttpRequestException("connection reset by peer");
        harness.Sut.TotpCode = "123456";
        await harness.Sut.ConfirmEnrollmentCommand.ExecuteAsync(null);

        harness.State.IsPending.Should().BeTrue(
            "arrangement: a transport failure keeps the enrollment, because the confirm may have been served");
        harness.Sut.Step.Should().Be(SecurityScreenStep.ConfirmCode, "arrangement: and the screen stays where it was");

        harness.Api.StatusHandler = _ => Task.FromResult(Status(enrolled: true, confirmed: true, 10));
        await harness.Sut.InitializeAsync();

        using var _ = new AssertionScope();
        harness.Sut.Confirmed.Should().BeTrue("arrangement: the read succeeded and says the account is protected");
        harness.Sut.Step.Should().Be(
            SecurityScreenStep.Status,
            "a confirmed status makes any parked enrollment stale: it is the one the server just confirmed, and there "
            + "is nothing left to type six digits at");
        harness.Sut.ShowsStatusStep.Should().BeTrue(
            "and until this is true the status line the screen computed is never actually rendered");
        harness.Sut.StatusSummary.Should().StartWith(
            SecurityViewModel.StatusTotpOnlySummary,
            "the true copy — 'On' — is what the user must be able to read");
        harness.Sut.StatusSummary.Should().Contain(
            string.Format(CultureInfo.CurrentCulture, SecurityViewModel.StatusOnSummaryFormat, 10));
        harness.Sut.ShowsDisableAction.Should().BeTrue("and the one action a confirmed factor has is reachable again");
        harness.Sut.ShowsEnrollAction.Should().BeFalse();
        harness.Sut.ErrorMessage.Should().BeEmpty(
            "the false 'your setup is still waiting' must not survive the read that disproved it");

        harness.State.IsPending.Should().BeFalse("the carrier is swept, not merely stepped past");
        harness.State.Secret.Should().BeNull();
        harness.State.OtpAuthUri.Should().BeNull();
        harness.State.BackupCodes.Should().BeEmpty(
            "the codes' one showing ended when the confirm the user acknowledged them for succeeded — which it did, "
            + "and this read is how the screen finds out");
        harness.Sut.Secret.Should().BeEmpty();
        harness.Sut.BackupCodes.Should().BeEmpty();
        harness.Sut.TotpCode.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_unconfirmed_status_never_dislodges_a_legitimately_parked_enrollment(bool enrolledServerSide)
    {
        var harness = await AtTheConfirmStepWithAReadStatusAsync();
        harness.Api.StatusHandler = _ => Task.FromResult(
            Status(enrolled: enrolledServerSide, confirmed: false, 10));

        await harness.Sut.InitializeAsync();

        using var _ = new AssertionScope();
        harness.State.IsPending.Should().BeTrue(
            "an unconfirmed status is what an in-flight enrollment looks like; sweeping on it would empty the screen "
            + "the user came back to");
        harness.State.BackupCodes.Should().Equal(TenCodes);
        harness.Sut.BackupCodes.Should().Equal(TenCodes);
        harness.Sut.Secret.Should().Be(EnrollSecret);
        harness.Sut.Step.Should().NotBe(
            SecurityScreenStep.Status, "and the user is left on a step that can still finish the setup");
    }

    [Fact]
    public async Task A_confirm_the_server_refuses_because_the_factor_is_already_on_stops_claiming_it_is_waiting()
    {
        var harness = await AtTheConfirmStepWithAReadStatusAsync();
        harness.Api.ConfirmHandler = (_, _) => throw new ApiException(409, "TOTP is already enrolled");
        harness.Api.StatusHandler = _ => Task.FromResult(Status(enrolled: true, confirmed: true, 10));
        harness.Sut.TotpCode = "123456";

        await harness.Sut.ConfirmEnrollmentCommand.ExecuteAsync(null);

        using var _ = new AssertionScope();
        harness.Sut.ErrorMessage.Should().NotBe(
            SecurityViewModel.ConfirmFailedMessage,
            "'Your setup is still waiting — try again in a moment' is false here, and repeating it on every retry is "
            + "the wedge: the account is protected and there is nothing to wait for");
        harness.Sut.ErrorMessage.Should().Be(SecurityViewModel.AlreadyOnMessage);
        harness.Sut.Step.Should().Be(
            SecurityScreenStep.Status, "a 409 proves the factor is on, so the confirm step has nothing left to do");
        harness.Api.StatusCalls.Should().Be(
            2,
            "the same re-read a successful confirm does. Landing back on the status step with the PREVIOUS read still "
            + "in the line would say 'Setup was started but never finished' over an account that is protected — the "
            + "same misreport, one step further along");
        harness.Sut.Confirmed.Should().BeTrue();
        harness.Sut.StatusSummary.Should().StartWith(SecurityViewModel.StatusTotpOnlySummary);
        harness.Sut.StatusSummary.Should().Contain(
            string.Format(CultureInfo.CurrentCulture, SecurityViewModel.StatusOnSummaryFormat, 10));
        harness.Sut.ShowsDisableAction.Should().BeTrue();
        harness.State.IsPending.Should().BeFalse("and the enrollment it was about is the one that got confirmed");
        harness.State.BackupCodes.Should().BeEmpty();
        harness.Sut.Secret.Should().BeEmpty();
        harness.Sut.TotpCode.Should().BeEmpty();
    }

    [Fact]
    public void The_confirm_step_says_a_different_thing_for_each_way_it_can_fail()
    {
        string[] copy =
        [
            SecurityViewModel.WrongTotpMessage,
            SecurityViewModel.EnrollmentGoneMessage,
            SecurityViewModel.EnrollRateLimitedMessage,
            SecurityViewModel.ConfirmFailedMessage,
            SecurityViewModel.StatusTimedOutMessage,
            SecurityViewModel.StatusUnreachableMessage,
            SecurityViewModel.TotpCodeLengthMessage,
            SecurityViewModel.EnabledNotice,
            SecurityViewModel.ClipboardFailedMessage,
            SecurityViewModel.AlreadyOnMessage,
        ];

        using var _ = new AssertionScope();
        copy.Should().OnlyHaveUniqueItems(
            "each of these answers a different situation with a different instruction; two of them being the same "
            + "string means one group of users is being told to do something that cannot help them");
        foreach (var line in copy)
        {
            line.Should().NotBeEmpty();
            line.Should().NotContain("otpauth", "no line of this screen's copy carries the enrollment URI");
            line.Should().NotContain("secret=", "nor the query parameter that holds the key");
            line.Should().NotContain(EnrollSecret, "nor the base32 secret itself");
        }

        SecurityViewModel.EnrollRateLimitedMessage.Should().Contain(
            "Wait", "a limiter the user can only outlast has to say so");
        SecurityViewModel.ConfirmFailedMessage.Should().NotContain(
            "did not match", "a server that never answered cannot be quoted blaming the user's code");
        SecurityViewModel.EnabledNotice.Should().NotContain(
            "backup code",
            "the notice is about the factor being on; the codes it replaces are gone and naming them here invites a "
            + "look for something that is no longer on screen");
    }

    [Fact]
    public async Task Confirming_announces_the_properties_the_page_binds()
    {
        var harness = await AtTheConfirmStepWithAReadStatusAsync();
        harness.Api.StatusHandler = _ => Task.FromResult(Status(enrolled: true, confirmed: true, 10));
        harness.Sut.TotpCode = "123456";
        var raised = new List<string>();
        harness.Sut.PropertyChanged += (_, e) => raised.Add(e.PropertyName ?? string.Empty);

        await harness.Sut.ConfirmEnrollmentCommand.ExecuteAsync(null);

        string[] expected =
        [
            nameof(SecurityViewModel.Step),
            nameof(SecurityViewModel.ShowsStatusStep),
            nameof(SecurityViewModel.ShowsConfirmStep),
            nameof(SecurityViewModel.BackupCodes),
            nameof(SecurityViewModel.BackupCodesText),
            nameof(SecurityViewModel.Secret),
            nameof(SecurityViewModel.OtpAuthUri),
            nameof(SecurityViewModel.TotpCode),
            nameof(SecurityViewModel.StatusMessage),
            nameof(SecurityViewModel.StatusSummary),
            nameof(SecurityViewModel.Confirmed),
            nameof(SecurityViewModel.ShowsDisableAction),
            nameof(SecurityViewModel.ShowsEnrollAction),
        ];

        foreach (var property in expected)
        {
            raised.Contains(property).Should().BeTrue(
                "the page binds {0}, so a confirm that does not announce it renders the previous frame forever. "
                + "Raised: {1}",
                property,
                string.Join(", ", raised));
        }
    }

    private const string RightPassword = "Sup3rSecret!";
    private const string WrongPassword = "not-my-password";

    private static async Task<Harness> WithTwoFactorOnAsync()
    {
        var harness = Build();
        harness.Api.StatusHandler = _ => Task.FromResult(Status(enrolled: true, confirmed: true, 10));
        await harness.Sut.InitializeAsync();

        harness.Sut.ShowsDisableAction.Should().BeTrue("arrangement: a confirmed factor is the only one to turn off");
        harness.Sut.ShowsDisableForm.Should().BeFalse("arrangement: the password box is not on screen unasked");
        return harness;
    }

    private static async Task<Harness> AtTheDisableFormAsync(string typed = RightPassword)
    {
        var harness = await WithTwoFactorOnAsync();
        harness.Sut.BeginDisableCommand.Execute(null);

        harness.Sut.ShowsDisableForm.Should().BeTrue("arrangement: the password re-entry is open");
        harness.Sut.CurrentPassword = typed;
        return harness;
    }

    [Fact]
    public async Task Turning_it_off_asks_for_the_password_before_anything_is_sent()
    {
        var harness = await WithTwoFactorOnAsync();

        harness.Sut.BeginDisableCommand.Execute(null);

        using var _ = new AssertionScope();
        harness.Sut.ShowsDisableForm.Should().BeTrue();
        harness.Sut.CurrentPassword.Should().BeEmpty("the box comes up empty; nothing is carried between asks");
        harness.Api.DisablePasswords.Should().BeEmpty("opening the form is not the request");
        harness.Dialog.Alerts.Should().BeEmpty(
            "the password re-entry is the confirmation — see the remarks for why a dialog in front of it would be a "
            + "second confirmation idiom guarding an action that is reversible from this very screen");
        harness.Dialog.Prompts.Should().BeEmpty(
            "and the password is typed into the page's own masked field, not collected by a modal prompt that no "
            + "amount of copy can distinguish from a phishing overlay");
        harness.Sut.Confirmed.Should().BeTrue("nothing has been turned off yet");
        harness.Sut.ShowsDisableAction.Should().BeTrue();
        harness.Sut.StatusSummary.Should().Contain(Digits(10), "and the status line still says what it said");
        harness.Sut.ErrorMessage.Should().BeEmpty();
        harness.Sut.StatusMessage.Should().BeEmpty();
        harness.Api.StatusCalls.Should().Be(1, "opening a form reads nothing either");
    }

    [Fact]
    public async Task Opening_the_password_box_empties_whatever_was_left_in_it()
    {
        var harness = await WithTwoFactorOnAsync();

        harness.Sut.CurrentPassword = "a-password-from-an-earlier-ask";

        harness.Sut.BeginDisableCommand.Execute(null);

        using var _ = new AssertionScope();
        harness.Sut.ShowsDisableForm.Should().BeTrue("arrangement: the form did open");
        harness.Sut.CurrentPassword.Should().BeEmpty(
            "the account's own password is the most sensitive string this screen holds, and a box that comes up "
            + "pre-filled invites a submit nobody typed — against a limiter that allows five in fifteen minutes");
        harness.Api.DisablePasswords.Should().BeEmpty("and opening the form is still not the request");
    }

    [Fact]
    public async Task Opening_the_password_box_takes_the_just_turned_on_notice_off_the_screen()
    {
        var harness = await AtTheConfirmStepWithAReadStatusAsync();
        harness.Api.StatusHandler = _ => Task.FromResult(Status(enrolled: true, confirmed: true, 10));
        harness.Sut.TotpCode = "123456";
        await harness.Sut.ConfirmEnrollmentCommand.ExecuteAsync(null);

        harness.Sut.StatusMessage.Should().Be(
            SecurityViewModel.EnabledNotice, "arrangement: the confirm's notice is the only way this label is written");
        harness.Sut.ShowsDisableAction.Should().BeTrue("arrangement: and the Turn-off row is now the one on offer");

        harness.Sut.BeginDisableCommand.Execute(null);

        using var _ = new AssertionScope();
        harness.Sut.ShowsDisableForm.Should().BeTrue();
        harness.Sut.StatusMessage.Should().BeEmpty(
            "\"Two-factor sign-in is on\" over a password box that exists to turn it off is the previous step's "
            + "outcome reported as this step's instruction");
        harness.Sut.ErrorMessage.Should().BeEmpty();
    }

    [Fact]
    public async Task Starting_setup_takes_the_just_turned_off_notice_off_the_screen()
    {
        var harness = await AtTheDisableFormAsync();
        harness.Api.StatusHandler = _ => Task.FromResult(Status(enrolled: false, confirmed: false, 0));
        await harness.Sut.ConfirmDisableCommand.ExecuteAsync(null);

        harness.Sut.StatusMessage.Should().Be(
            SecurityViewModel.DisabledNotice, "arrangement: a successful disable is the only way this label is written");
        harness.Sut.ShowsEnrollAction.Should().BeTrue("arrangement: and setup is now the one action on offer");
        harness.Api.EnrollHandler = _ =>
            Task.FromResult(new TotpEnrollClientResponse(EnrollSecret, EnrollUri, TenCodes));

        await harness.Sut.BeginEnrollmentCommand.ExecuteAsync(null);

        using var _ = new AssertionScope();
        harness.Sut.Step.Should().Be(SecurityScreenStep.SaveCodes, "arrangement: the codes are on screen");
        harness.Sut.StatusMessage.Should().BeEmpty(
            "\"Two-factor sign-in is off\" over the ten codes of a setup that is underway contradicts the step the "
            + "user is standing on, and this is the step whose contents cannot be re-read");
        harness.Sut.ErrorMessage.Should().BeEmpty();
    }

    [Fact]
    public async Task Neither_the_password_box_nor_the_delete_is_reachable_over_a_status_nobody_has_read()
    {
        var harness = Build();
        harness.Sut.StatusKnown.Should().BeFalse("arrangement: no read has succeeded");
        harness.Sut.Confirmed.Should().BeFalse(
            "arrangement — and this is the flag that actually closes the gate below, because a view-model that has "
            + "read nothing has both at their defaults. See the remarks");

        harness.Sut.BeginDisableCommand.Execute(null);
        harness.Sut.CurrentPassword = RightPassword;
        await harness.Sut.ConfirmDisableCommand.ExecuteAsync(null);

        using var _ = new AssertionScope();
        harness.Sut.ShowsDisableForm.Should().BeFalse(
            "asking for the account password to remove protection the screen has never confirmed exists is the "
            + "affordance lie this screen is built against — and over an unread status the account may have no second "
            + "factor at all");
        harness.Api.DisablePasswords.Should().BeEmpty(
            "and the DELETE only ever leaves from behind the form the user deliberately opened — a password sent over "
            + "an unread status burns one of five attempts per fifteen minutes to be told nothing was enrolled");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task Neither_the_password_box_nor_the_delete_is_reachable_over_an_account_with_nothing_to_turn_off(
        bool enrolled, bool confirmed)
    {
        var harness = Build();
        harness.Api.StatusHandler = _ => Task.FromResult(Status(enrolled, confirmed, 0));
        await harness.Sut.InitializeAsync();
        harness.Sut.StatusKnown.Should().BeTrue("arrangement: the status was read, and it says nothing is confirmed");

        harness.Sut.BeginDisableCommand.Execute(null);
        harness.Sut.CurrentPassword = RightPassword;
        await harness.Sut.ConfirmDisableCommand.ExecuteAsync(null);

        using var _ = new AssertionScope();
        harness.Sut.ShowsDisableForm.Should().BeFalse(
            "DELETE /api/users/me/2fa on an account with no CONFIRMED factor asks for the password to remove "
            + "protection the account does not have");
        harness.Api.DisablePasswords.Should().BeEmpty();
        harness.Sut.ShowsEnrollAction.Should().BeTrue("the action this account does have is still on offer");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task An_empty_password_never_reaches_the_rate_limited_endpoint(string typed)
    {
        var harness = await AtTheDisableFormAsync(typed);

        await harness.Sut.ConfirmDisableCommand.ExecuteAsync(null);

        using var _ = new AssertionScope();
        harness.Api.DisablePasswords.Should().BeEmpty(
            "the endpoint shares the password-change limiter at five per user per fifteen minutes, so a blank "
            + "submission would burn one of the five attempts the user needs for real ones");
        harness.Sut.ErrorMessage.Should().Be(SecurityViewModel.PasswordRequiredMessage);
        harness.Sut.ErrorMessage.Should().NotBe(
            SecurityViewModel.WrongPasswordMessage,
            "nothing was checked against anything, so \"that password is not correct\" is a claim this screen cannot "
            + "make — and it is the one that sends a user to reset a password that was never typed");
        harness.Sut.CurrentPassword.Should().BeEmpty(
            "unlike the six-digit box next door, this field is MASKED: leaving three invisible spaces in it means the "
            + "next attempt silently submits them in front of the right password and comes back 401");
        harness.Sut.ShowsDisableForm.Should().BeTrue("the user is left on the form they can fix, not sent back");
        harness.Sut.Confirmed.Should().BeTrue("nothing was turned off");
        harness.Sut.ShowsDisableAction.Should().BeTrue();
        harness.Api.StatusCalls.Should().Be(1, "and nothing changed, so there is nothing to re-read");
        harness.Sut.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task A_password_is_sent_exactly_as_it_was_typed_and_never_trimmed()
    {
        const string paddedPassword = " Sup3rSecret! ";
        var harness = await AtTheDisableFormAsync(paddedPassword);
        harness.Api.StatusHandler = _ => Task.FromResult(Status(enrolled: false, confirmed: false, 0));

        await harness.Sut.ConfirmDisableCommand.ExecuteAsync(null);

        harness.Api.DisablePasswords.Should().Equal(
            [paddedPassword],
            "trimming a password changes it. The TOTP box is trimmed because a pasted code carries stray whitespace "
            + "that is never part of the code; a password's whitespace may be part of the password");
    }

    [Fact]
    public async Task The_right_password_turns_it_off_and_the_screen_re_reads_the_status()
    {
        var harness = await AtTheDisableFormAsync();
        harness.Api.StatusHandler = _ => Task.FromResult(Status(enrolled: false, confirmed: false, 0));

        await harness.Sut.ConfirmDisableCommand.ExecuteAsync(null);

        using (new AssertionScope())
        {
            harness.Api.DisablePasswords.Should().Equal(
                [RightPassword], "the password the user typed is what the endpoint re-verifies, once");
            harness.Api.StatusCalls.Should().Be(
                2,
                "the status has just CHANGED, and this screen is the one claiming what it is. A disable that does not "
                + "re-read leaves the line saying the account is protected when the next sign-in will not ask");
            harness.Sut.ShowsDisableForm.Should().BeFalse("the form has done its job");
            harness.Sut.CurrentPassword.Should().BeEmpty(
                "the account password has no business surviving the one call it was collected for — it is bound to a "
                + "property the page renders and the head could copy, on a screen that stays alive behind it");
            harness.Sut.Confirmed.Should().BeFalse();
            harness.Sut.Enrolled.Should().BeFalse();
            harness.Sut.RemainingBackupCodes.Should().Be(
                0, "the count comes off the fresh read, not off a field the disable left standing");
            harness.Sut.StatusSummary.Should().Be(SecurityViewModel.StatusOffSummary);
            harness.Sut.StatusMessage.Should().Be(
                SecurityViewModel.DisabledNotice,
                "the user typed their password into a box and the screen went back to a list; something has to say "
                + "that their account is now one password away from a stranger");
            harness.Sut.StatusMessage.Should().NotBe(
                SecurityViewModel.EnabledNotice,
                "the two notices point opposite ways, and this is the one direction where getting it wrong tells a "
                + "user they are protected while their next sign-in asks for nothing");
            harness.Sut.ShowsDisableAction.Should().BeFalse("there is nothing left to turn off");
            harness.Sut.ShowsEnrollAction.Should().BeTrue("and setting it up again is the action this account has");
            harness.Sut.HasNoBackupCodesLeft.Should().BeFalse(
                "zero codes over an account with no second factor is not a lock-out cliff, it is simply off");
            harness.Sut.Step.Should().Be(SecurityScreenStep.Status);
            harness.Sut.ErrorMessage.Should().BeEmpty();
            harness.Sut.IsBusy.Should().BeFalse();
            harness.Dialog.Alerts.Should().BeEmpty();
        }

        var rebuilt = Build(harness.State);
        rebuilt.Api.StatusHandler = _ => Task.FromResult(Status(enrolled: false, confirmed: false, 0));
        await rebuilt.Sut.InitializeAsync();

        using var _ = new AssertionScope();
        rebuilt.Sut.CurrentPassword.Should().BeEmpty(
            "the password is deliberately NOT parked on the process-lived carrier the codes are parked on: a rebuilt "
            + "screen that came back with it filled in would hold the account password for the life of the process");
        rebuilt.Sut.ShowsDisableForm.Should().BeFalse("and the form does not come back open either");
        rebuilt.Sut.ShowsEnrollAction.Should().BeTrue();
    }

    [Fact]
    public async Task Leaving_the_screen_forgets_the_password_that_was_typed_into_the_form()
    {
        var harness = await AtTheDisableFormAsync();

        await harness.Sut.CloseCommand.ExecuteAsync(null);

        using var _ = new AssertionScope();
        harness.Navigator.LastRoute.Should().Be("back", "leaving still leaves");
        harness.Sut.CurrentPassword.Should().BeEmpty();
        harness.Sut.ShowsDisableForm.Should().BeFalse();
        harness.Api.DisablePasswords.Should().BeEmpty("closing the screen is not submitting the form");
    }

    [Fact]
    public async Task Backing_out_of_the_disable_form_forgets_the_password()
    {
        var harness = await AtTheDisableFormAsync();

        harness.Sut.CancelDisableCommand.Execute(null);

        using var _ = new AssertionScope();
        harness.Sut.ShowsDisableForm.Should().BeFalse();
        harness.Sut.CurrentPassword.Should().BeEmpty();
        harness.Api.DisablePasswords.Should().BeEmpty();
        harness.Sut.ErrorMessage.Should().BeEmpty("changing your mind is not an error");
        harness.Sut.Confirmed.Should().BeTrue("and the factor the user decided to keep is still on");
        harness.Sut.ShowsDisableAction.Should().BeTrue("so the row that opens the form again is still there");
    }

    [Fact]
    public async Task A_wrong_password_says_so_and_leaves_the_factor_on_and_the_form_open()
    {
        var harness = await AtTheDisableFormAsync(WrongPassword);
        harness.Api.DisableHandler = (_, _) => throw new ApiException(401, "Invalid password");

        await harness.Sut.ConfirmDisableCommand.ExecuteAsync(null);

        using var _ = new AssertionScope();
        harness.Api.DisablePasswords.Should().Equal([WrongPassword], "arrangement: the call was made and refused");
        harness.Sut.ErrorMessage.Should().Be(SecurityViewModel.WrongPasswordMessage);
        harness.Sut.ErrorMessage.Should().NotContain(
            WrongPassword,
            "an error label is not a place to publish what the user typed into a masked field — the page renders it, "
            + "the head can copy it and a crash reporter can ship it");
        harness.Sut.ErrorMessage.Should().NotContain(
            "Invalid password", "and the server's own sentence is not this screen's copy on any path");
        harness.Sut.ErrorMessage.Should().NotContain("401");
        harness.Sut.ErrorMessage.Should().NotBe(
            SecurityViewModel.PasswordRequiredMessage,
            "a password that was typed and rejected is not a box that was left blank");
        harness.Sut.ErrorMessage.Should().NotBe(
            SecurityViewModel.DisableRateLimitedMessage,
            "telling this user to wait leaves them waiting out a limiter that is not what refused them");
        harness.Sut.ErrorMessage.Should().NotBe(SecurityViewModel.DisableFailedMessage);
        harness.Sut.ShowsDisableForm.Should().BeTrue(
            "closing the form on a typo would make the user re-navigate to try again");
        harness.Sut.CurrentPassword.Should().BeEmpty(
            "the rejected attempt is cleared rather than left to be resubmitted verbatim against a limiter that "
            + "allows five");
        harness.Sut.Confirmed.Should().BeTrue("nothing was turned off, so the status must not claim otherwise");
        harness.Sut.StatusKnown.Should().BeTrue();
        harness.Sut.ShowsDisableAction.Should().BeTrue("and the way to try again is still on screen");
        harness.Sut.ShowsEnrollAction.Should().BeFalse(
            "offering Set up here would invite a POST /enroll the server answers with a 409, on an account that is "
            + "still protected");
        harness.Sut.StatusSummary.Should().Contain(
            Digits(10), "the status line still says exactly what the last successful read said");
        harness.Sut.StatusMessage.Should().BeEmpty(
            "the off notice belongs to a disable that happened — printing it here is the misreport that matters most "
            + "on this screen, because the user would stop expecting a code that is still required");
        harness.Api.StatusCalls.Should().Be(1, "nothing changed server-side, so there is no new status to read");
        harness.Sut.IsBusy.Should().BeFalse();
    }

    private sealed class RoutingStubHandler : HttpMessageHandler
    {
        public Func<HttpResponseMessage> StatusResponder { get; set; } = () =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """
                    {"enrolled":true,"confirmed":true,"confirmedAt":null,"lastUsedAt":null,
                     "remainingBackupCodes":10,"twoFactorEnabled":true,"activePasskeys":0}
                    """,
                    Encoding.UTF8,
                    "application/json"),
            };

        public Func<HttpResponseMessage> DisableResponder { get; set; } =
            () => new HttpResponseMessage(HttpStatusCode.NoContent);

        public List<(HttpMethod Method, string Path, string Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);

            Requests.Add((request.Method, request.RequestUri!.AbsolutePath, body));
            return request.Method == HttpMethod.Delete ? DisableResponder() : StatusResponder();
        }
    }

    private static HttpResponseMessage Unauthorized(string detail) =>
        new(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent(
                $"{{\"detail\":\"{detail}\",\"status\":401}}", Encoding.UTF8, "application/problem+json"),
        };

    [Fact]
    public async Task A_wrong_password_leaves_the_session_alive_all_the_way_down_through_the_real_client()
    {
        var handler = new RoutingStubHandler { DisableResponder = () => Unauthorized("Invalid password") };
        var session = new FakeSessionManager { BaseUrl = "https://home.example.local" };

        var passkeyApi = new FakeAuthApiClient();
        var passkeySession = new SessionService(
            passkeyApi, new FakeApiConfigurationStore(), new FakeCookieSessionStore(), new ChallengeBinding());
        var sut = new SecurityViewModel(
            new TwoFactorApiClient(new HttpClient(handler), session),
            new TwoFactorEnrollmentState(),
            new FakeDialogService(),
            new FakeAuthenticatorAppLauncher(),
            new FakeNavigator(),
            PasskeyEnrollment(passkeyApi, passkeySession),
            new FakeDeviceNameProvider(),
            new PasskeyRecoveryCodeState(),
            new FakeStepUpPrompt(),
            passkeyApi,
            passkeySession);

        await sut.InitializeAsync();
        sut.ShowsDisableAction.Should().BeTrue("arrangement: the real client read a confirmed status off the wire");

        sut.BeginDisableCommand.Execute(null);
        sut.CurrentPassword = WrongPassword;
        await sut.ConfirmDisableCommand.ExecuteAsync(null);

        using (new AssertionScope())
        {
            handler.Requests.Should().Contain(
                r => r.Method == HttpMethod.Delete && r.Path == "/api/users/me/2fa",
                "arrangement: the DELETE really went out and really came back 401");
            session.UnauthorizedNotifications.Should().Be(
                0,
                "a mistyped password must not sign the user out. Routing this 401 through the dead-session teardown "
                + "would drop them on the sign-in screen mid-edit and destroy the session they were using to prove "
                + "they are present");
            session.IsAuthenticated.Should().BeTrue("the session was never invalidated, only the password rejected");
            sut.ErrorMessage.Should().Be(
                SecurityViewModel.WrongPasswordMessage,
                "and the detail survives the wire: a 401 whose ProblemDetails were discarded reads as "
                + "\"Unauthorized\", which is the dead-session case this route exists to keep separate");
            sut.ErrorMessage.Should().NotContain(WrongPassword);
            sut.Confirmed.Should().BeTrue("the factor is still on, because nothing was deleted");
            sut.ShowsDisableForm.Should().BeTrue();
            sut.CurrentPassword.Should().BeEmpty();
        }

        handler.StatusResponder = () => Unauthorized("Unauthenticated");
        await sut.InitializeAsync();

        session.UnauthorizedNotifications.Should().Be(
            1,
            "the positive control: the SAME client, the SAME session and the SAME 401 status code do tear the session "
            + "down on the status read, which has no password to be wrong about. Without this, the zero above is "
            + "satisfied by a fixture that could never observe a teardown at all");
    }

    [Fact]
    public async Task Too_many_password_attempts_is_named_as_a_wait_not_as_a_wrong_password()
    {
        var harness = await AtTheDisableFormAsync();
        harness.Api.DisableHandler = (_, _) => throw new ApiException(429, "Too Many Requests");

        await harness.Sut.ConfirmDisableCommand.ExecuteAsync(null);

        using var _ = new AssertionScope();
        harness.Sut.ErrorMessage.Should().Be(
            SecurityViewModel.DisableRateLimitedMessage,
            "telling a user with the RIGHT password that it is wrong sends them to a password reset they do not need");
        harness.Sut.ErrorMessage.Should().NotContain("Too Many Requests");
        harness.Sut.ErrorMessage.Should().NotContain("429");
        harness.Sut.ErrorMessage.Should().NotBe(
            SecurityViewModel.WrongPasswordMessage,
            "the password was never checked: DELETE /api/users/me/2fa shares the password-change limiter at five per "
            + "user per fifteen minutes, and this one was refused before it reached the check");
        harness.Sut.ErrorMessage.Should().NotBe(SecurityViewModel.PasswordRequiredMessage);
        harness.Sut.ErrorMessage.Should().NotBe(SecurityViewModel.DisableFailedMessage);
        harness.Sut.ErrorMessage.Should().NotBe(
            SecurityViewModel.EnrollRateLimitedMessage,
            "the two limiters are different budgets on different clocks — 2fa-enroll-verify is ten per hour, this one "
            + "five per fifteen minutes — and \"wait a while\" over the wrong one is advice that expires wrong");
        harness.Sut.CurrentPassword.Should().BeEmpty(
            "there is a wait to sit out now, and the account password must not sit in a bound property through it");
        harness.Sut.ShowsDisableForm.Should().BeTrue();
        harness.Sut.Confirmed.Should().BeTrue("nothing was turned off");
        harness.Sut.StatusMessage.Should().BeEmpty();
        harness.Api.StatusCalls.Should().Be(1);
    }

    [Theory]
    [InlineData(503, "Service Unavailable")]
    [InlineData(400, "current_password_required")]
    public async Task A_disable_the_server_refuses_for_another_reason_is_not_reported_in_the_servers_words(
        int statusCode, string detail)
    {
        var harness = await AtTheDisableFormAsync();
        harness.Api.DisableHandler = (_, _) => throw new ApiException(statusCode, detail);

        await harness.Sut.ConfirmDisableCommand.ExecuteAsync(null);

        using var _ = new AssertionScope();
        harness.Sut.ErrorMessage.Should().Be(SecurityViewModel.DisableFailedMessage);
        harness.Sut.ErrorMessage.Should().NotContain(detail, "the transport's own words are not this screen's copy");
        harness.Sut.ErrorMessage.Should().NotBe(
            SecurityViewModel.WrongPasswordMessage,
            "nothing checked the password, so \"that password is not correct\" is a claim this screen cannot make — "
            + "and it is the one that sends a user off to reset a password that was right");
        harness.Sut.ErrorMessage.Should().NotBe(
            SecurityViewModel.StatusUnavailableMessage,
            "\"your two-factor settings could not be read\" describes a status READ; nothing was read here");
        harness.Sut.ErrorMessage.Should().NotBe(
            SecurityViewModel.EnrollFailedMessage,
            "\"setup could not be started\" points at the opposite operation on the same screen");
        harness.Sut.Confirmed.Should().BeTrue("nothing was deleted, so the factor is still on");
        harness.Sut.ShowsDisableForm.Should().BeTrue();
        harness.Sut.CurrentPassword.Should().BeEmpty();
        harness.Sut.StatusMessage.Should().BeEmpty();
        harness.Sut.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task A_disable_that_never_reached_the_server_says_so_and_names_no_address()
    {
        var harness = await AtTheDisableFormAsync();
        harness.Api.DisableHandler =
            (_, _) => throw new HttpRequestException("No connection could be made to 10.42.0.7:5001");

        await harness.Sut.ConfirmDisableCommand.ExecuteAsync(null);

        using var _ = new AssertionScope();
        harness.Sut.ErrorMessage.Should().Be(SecurityViewModel.StatusUnreachableMessage);
        harness.Sut.ErrorMessage.Should().NotContain("10.42.0.7", "an error label is not a place to publish the LAN");
        harness.Sut.ErrorMessage.Should().NotBe(
            SecurityViewModel.WrongPasswordMessage,
            "a password that never left the phone cannot have been rejected by anything");
        harness.Sut.Confirmed.Should().BeTrue();
        harness.Sut.StatusMessage.Should().BeEmpty();
        harness.Sut.CurrentPassword.Should().BeEmpty();
        harness.Sut.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task A_disable_that_times_out_is_reported_rather_than_thrown_at_the_page()
    {
        var harness = await AtTheDisableFormAsync();
        harness.Api.DisableHandler =
            (_, _) => throw new TaskCanceledException("The request was canceled due to timeout.");

        var disable = async () => await harness.Sut.ConfirmDisableCommand.ExecuteAsync(null);

        await disable.Should().NotThrowAsync("the page taps this command and walks away");

        using var _ = new AssertionScope();
        harness.Sut.ErrorMessage.Should().Be(SecurityViewModel.StatusTimedOutMessage);
        harness.Sut.ErrorMessage.Should().NotContain("canceled", "the platform's word for it is not the user's");
        harness.Sut.Confirmed.Should().BeTrue(
            "the outcome is genuinely unknown — the DELETE may have been served before the connection died — and the "
            + "screen may not resolve that by guessing. The next appearance re-reads the status, which settles it");
        harness.Sut.StatusMessage.Should().BeEmpty();
        harness.Sut.CurrentPassword.Should().BeEmpty();
        harness.Sut.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task A_status_read_that_fails_after_a_successful_disable_never_reports_the_disable_as_failed()
    {
        var harness = await AtTheDisableFormAsync();
        harness.Api.StatusHandler = _ => throw new ApiException(503, "Service Unavailable");

        var disable = async () => await harness.Sut.ConfirmDisableCommand.ExecuteAsync(null);

        await disable.Should().NotThrowAsync();

        using var _ = new AssertionScope();
        harness.Api.DisablePasswords.Should().Equal(
            [RightPassword], "arrangement: the DELETE went through and the account's factor is off");
        harness.Api.StatusCalls.Should().Be(2, "arrangement: and the re-read was attempted, and failed");
        harness.Sut.StatusMessage.Should().Be(
            SecurityViewModel.DisabledNotice, "what the user did happened, and it is still true");
        harness.Sut.ErrorMessage.Should().Be(
            SecurityViewModel.StatusUnavailableMessage,
            "the only thing that failed is the read, so that is the only thing the label may describe");
        harness.Sut.ErrorMessage.Should().NotBe(
            SecurityViewModel.WrongPasswordMessage,
            "the password was right. Telling this user it was wrong, over an account whose second factor is now off, "
            + "sends them to reset a password that works and to keep expecting a code they will not be asked for");
        harness.Sut.ErrorMessage.Should().NotBe(SecurityViewModel.DisableRateLimitedMessage);
        harness.Sut.ErrorMessage.Should().NotBe(SecurityViewModel.DisableFailedMessage);
        harness.Sut.ErrorMessage.Should().NotContain(
            "Service Unavailable", "and the server's words are not this screen's copy on any path");
        harness.Sut.ShowsDisableForm.Should().BeFalse("the form is done — the call it collected the password for won");
        harness.Sut.CurrentPassword.Should().BeEmpty(
            "and a failed READ is no reason to keep the account password in a bound property");
        harness.Sut.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task A_second_disable_tap_while_the_first_is_in_flight_spends_only_one_attempt()
    {
        var harness = await AtTheDisableFormAsync(WrongPassword);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Api.DisableHandler = (_, _) => gate.Task;

        var first = harness.Sut.ConfirmDisableCommand.ExecuteAsync(null);

        first.IsCompleted.Should().BeFalse("the fake is holding the DELETE open");
        harness.Sut.IsBusy.Should().BeTrue("the page's spinner is bound to this");
        harness.Api.DisablePasswords.Should().HaveCount(1);

        var second = harness.Sut.ConfirmDisableCommand.ExecuteAsync(null);

        second.IsCompleted.Should().BeTrue("the re-entrant tap falls straight through — it does not queue behind");
        harness.Api.DisablePasswords.Should().HaveCount(
            1,
            "two of the five attempts per fifteen minutes for one fumbled tap would lock the user out of their own "
            + "security screen — and the second request carries the account password a second time");
        harness.Sut.ErrorMessage.Should().BeEmpty("a second tap on a button that is already working is not an error");

        gate.SetException(new ApiException(401, "Invalid password"));
        await Task.WhenAll(first, second);

        harness.Sut.IsBusy.Should().BeFalse();
        harness.Sut.ErrorMessage.Should().Be(SecurityViewModel.WrongPasswordMessage);
        harness.Sut.ShowsDisableForm.Should().BeTrue();

        harness.Api.DisableHandler = (_, _) => Task.CompletedTask;
        harness.Api.StatusHandler = _ => Task.FromResult(Status(enrolled: false, confirmed: false, 0));
        harness.Sut.CurrentPassword = RightPassword;
        await harness.Sut.ConfirmDisableCommand.ExecuteAsync(null);

        harness.Api.DisablePasswords.Should().Equal(
            [WrongPassword, RightPassword],
            "the guard must not latch: the attempt after a rejected one has to reach the server, or one typo leaves "
            + "the user on a screen whose only action is dead");
        harness.Sut.Confirmed.Should().BeFalse();
    }

    [Fact]
    public async Task Turning_it_off_sweeps_the_parked_enrollment_the_server_has_just_deleted_with_it()
    {
        var harness = Build();
        ArrangeEnrollment(harness);
        harness.Api.StatusHandler = _ => Task.FromResult(Status(enrolled: true, confirmed: true, 10));
        await harness.Sut.InitializeAsync();
        harness.Sut.ShowsDisableAction.Should().BeTrue("arrangement: the read status says there is one to turn off");

        harness.Sut.BeginDisableCommand.Execute(null);
        await harness.Sut.BeginEnrollmentCommand.ExecuteAsync(null);
        harness.State.IsPending.Should().BeTrue("arrangement: an unconfirmed enrollment is parked on the carrier");
        harness.Sut.CurrentPassword = RightPassword;
        harness.Api.StatusHandler = _ => Task.FromResult(Status(enrolled: false, confirmed: false, 0));
        await harness.Sut.ConfirmDisableCommand.ExecuteAsync(null);

        using var _ = new AssertionScope();
        harness.Api.DisablePasswords.Should().Equal([RightPassword], "arrangement: the DELETE went through");
        harness.State.IsPending.Should().BeFalse(
            "the server deleted the whole TOTP record, this enrollment included — leaving it parked hands the next "
            + "appearance of this screen ten backup codes that no longer open anything");
        harness.State.Secret.Should().BeNull(
            "a partial clear leaves a dead secret readable on a process-lived singleton for the rest of the app's life");
        harness.State.OtpAuthUri.Should().BeNull("and the URI is that same secret in another spelling");
        harness.State.BackupCodes.Should().BeEmpty();
        harness.State.BackupCodesAcknowledged.Should().BeFalse();
        harness.Sut.BackupCodes.Should().BeEmpty();
        harness.Sut.BackupCodesText.Should().BeEmpty("the block the head copies to the clipboard goes too");
        harness.Sut.Secret.Should().BeEmpty();
        harness.Sut.OtpAuthUri.Should().BeEmpty();
        harness.Sut.Step.Should().Be(SecurityScreenStep.Status);
        harness.Sut.StatusMessage.Should().Be(SecurityViewModel.DisabledNotice);
        harness.Sut.ErrorMessage.Should().BeEmpty();
        harness.Sut.ShowsEnrollAction.Should().BeTrue("and setting up a fresh one is the action that is left");
    }

    [Fact]
    public async Task A_refused_disable_leaves_the_parked_enrollment_exactly_where_it_was()
    {
        var harness = Build();
        ArrangeEnrollment(harness);
        harness.Api.StatusHandler = _ => Task.FromResult(Status(enrolled: true, confirmed: true, 10));
        await harness.Sut.InitializeAsync();

        harness.Sut.BeginDisableCommand.Execute(null);
        await harness.Sut.BeginEnrollmentCommand.ExecuteAsync(null);
        harness.Sut.CurrentPassword = WrongPassword;
        harness.Api.DisableHandler = (_, _) => throw new ApiException(401, "Invalid password");
        await harness.Sut.ConfirmDisableCommand.ExecuteAsync(null);

        using var _ = new AssertionScope();
        harness.Sut.ErrorMessage.Should().Be(SecurityViewModel.WrongPasswordMessage);
        harness.State.IsPending.Should().BeTrue("nothing was deleted, so nothing may be swept");
        harness.State.Secret.Should().Be(EnrollSecret);
        harness.State.OtpAuthUri.Should().Be(EnrollUri);
        harness.State.BackupCodes.Should().Equal(
            TenCodes,
            "the ten codes are the one thing on this screen that cannot be re-read; a typo in a password box is no "
            + "reason to destroy them");
        harness.Sut.BackupCodes.Should().Equal(TenCodes);
        harness.Sut.Secret.Should().Be(EnrollSecret);
    }

    [Fact]
    public async Task A_copy_the_clipboard_refuses_is_reported_and_costs_the_screen_nothing()
    {
        var harness = Build();
        ArrangeEnrollment(harness);
        await harness.Sut.BeginEnrollmentCommand.ExecuteAsync(null);

        harness.Sut.NoteClipboardFailure();

        using var _ = new AssertionScope();
        harness.Sut.ErrorMessage.Should().Be(
            SecurityViewModel.ClipboardFailedMessage,
            "a tap that did nothing visible is its own dead end — and on this row the user is midway through getting "
            + "ten codes off the device");
        harness.Sut.ErrorMessage.Should().NotContain(EnrollSecret, "the label never carries the credential");
        harness.Sut.ErrorMessage.Should().NotContain(TenCodes[0]);
        harness.Sut.BackupCodes.Should().Equal(
            TenCodes, "a failed copy changes nothing about what is on screen; the codes are still there to read");
        harness.Sut.Secret.Should().Be(EnrollSecret);
        harness.Sut.Step.Should().Be(SecurityScreenStep.SaveCodes);
        harness.State.IsPending.Should().BeTrue("and nothing about the enrollment is touched by a clipboard failure");
    }

    [Fact]
    public async Task A_cancel_tap_that_lands_mid_confirm_never_costs_the_codes_a_failed_confirm_would_have_kept()
    {
        var harness = await AtTheConfirmStepWithAReadStatusAsync();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Api.ConfirmHandler = (_, _) => gate.Task;
        harness.Sut.TotpCode = "123456";

        var confirm = harness.Sut.ConfirmEnrollmentCommand.ExecuteAsync(null);
        harness.Sut.IsBusy.Should().BeTrue("arrangement: verify-enrollment is on the wire");

        await harness.Sut.CancelEnrollmentCommand.ExecuteAsync(null);

        using (new AssertionScope())
        {
            harness.State.IsPending.Should().BeTrue(
                "the outcome of the call in flight is not known yet, so nothing may be thrown away on its behalf");
            harness.State.BackupCodes.Should().Equal(TenCodes);
            harness.Sut.Step.Should().Be(
                SecurityScreenStep.ConfirmCode, "and the screen must not walk away from a call it is waiting on");
            harness.Dialog.Alerts.Should().BeEmpty("no warning was due either — nothing was being discarded");
        }

        gate.SetException(new ApiException(400, SecurityViewModel.EnrollmentUnconfirmedDetail));
        await confirm;

        using var _ = new AssertionScope();
        harness.Sut.ErrorMessage.Should().Be(SecurityViewModel.WrongTotpMessage);
        harness.State.IsPending.Should().BeTrue("a failed confirm never touches the enrollment");
        harness.State.BackupCodes.Should().Equal(
            TenCodes,
            "ten codes destroyed by a Cancel tap made a second before a wrong-code answer is the same permanent loss "
            + "the failure arm refuses to cause itself");
        harness.Sut.BackupCodes.Should().Equal(TenCodes);
        harness.Sut.Step.Should().Be(SecurityScreenStep.ConfirmCode, "the user is left where they can retry");
        harness.Sut.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task A_keep_it_on_tap_that_lands_mid_disable_leaves_the_answer_somewhere_it_can_be_read()
    {
        var harness = Build();
        harness.Api.StatusHandler = _ => Task.FromResult(Status(enrolled: true, confirmed: true, 10));
        await harness.Sut.InitializeAsync();
        harness.Sut.BeginDisableCommand.Execute(null);
        harness.Sut.CurrentPassword = WrongPassword;

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Api.DisableHandler = (_, _) => gate.Task;
        var disable = harness.Sut.ConfirmDisableCommand.ExecuteAsync(null);
        harness.Sut.IsBusy.Should().BeTrue("arrangement: the DELETE is on the wire");

        harness.Sut.CancelDisableCommand.Execute(null);

        harness.Sut.ShowsDisableForm.Should().BeTrue(
            "closing the form under a call in flight leaves its answer with nowhere to land");

        gate.SetException(new ApiException(401, "Invalid password"));
        await disable;

        using var _ = new AssertionScope();
        harness.Sut.ErrorMessage.Should().Be(SecurityViewModel.WrongPasswordMessage);
        harness.Sut.ShowsDisableForm.Should().BeTrue(
            "a 401 rendered over a closed form is a screen that says the password was wrong with no box to retype it "
            + "into — the user's only move is to find the Turn off row again and start over");
        harness.Sut.Confirmed.Should().BeTrue("and nothing was turned off");
    }

    [Fact]
    public async Task A_continue_tap_that_lands_mid_enroll_leaves_no_refusal_over_the_codes_it_opens()
    {
        var harness = Build();
        ArrangeEnrollment(harness);
        var gate = new TaskCompletionSource<TotpEnrollClientResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Api.EnrollHandler = _ => gate.Task;

        var enroll = harness.Sut.BeginEnrollmentCommand.ExecuteAsync(null);
        harness.Sut.Step.Should().Be(SecurityScreenStep.Status, "arrangement: the codes have not arrived yet");

        harness.Sut.ContinueToConfirmCommand.Execute(null);

        harness.Sut.ErrorMessage.Should().BeEmpty(
            "there is nothing to continue FROM yet, so there is nothing to refuse");

        gate.SetResult(new TotpEnrollClientResponse(EnrollSecret, EnrollUri, TenCodes));
        await enroll;

        using var _ = new AssertionScope();
        harness.Sut.Step.Should().Be(SecurityScreenStep.SaveCodes);
        harness.Sut.ErrorMessage.Should().BeEmpty(
            "the codes must not arrive under a refusal to leave them: the enroll clears the label on the way in, so a "
            + "message written mid-flight is still there when the ten codes land on top of it");
        harness.Sut.BackupCodes.Should().Equal(TenCodes);
    }

    [Fact]
    public async Task A_cancel_tap_that_lands_after_the_confirm_succeeded_warns_about_nothing()
    {
        var harness = await AtTheConfirmStepWithAReadStatusAsync();
        harness.Api.StatusHandler = _ => Task.FromResult(Status(enrolled: true, confirmed: true, 10));
        harness.Sut.TotpCode = "123456";
        await harness.Sut.ConfirmEnrollmentCommand.ExecuteAsync(null);

        using (new AssertionScope())
        {
            harness.Sut.Step.Should().Be(
                SecurityScreenStep.Status, "arrangement: the confirm succeeded and took the screen off the codes");
            harness.Sut.BackupCodesAcknowledged.Should().BeFalse(
                "arrangement: the sweep lowered it, so the warning's second condition is satisfied");
            harness.Dialog.Alerts.Should().BeEmpty("arrangement: nothing has warned about anything yet");
        }

        await harness.Sut.CancelEnrollmentCommand.ExecuteAsync(null);

        using var _ = new AssertionScope();
        harness.Dialog.Alerts.Should().BeEmpty(
            "there are no codes on this screen and no setup to leave — a discard warning here tells a user who has "
            + "just protected their account that they are about to lose ten codes, which is both false and alarming");
        harness.Sut.Step.Should().Be(SecurityScreenStep.Status, "and the screen stays on the status it just re-read");
        harness.Sut.Confirmed.Should().BeTrue("nothing about the account the user just protected moved");
        harness.Sut.StatusMessage.Should().Be(
            SecurityViewModel.EnabledNotice, "and the one sentence saying what the six digits accomplished survives");
        harness.State.IsPending.Should().BeFalse("the enrollment was already swept by the successful confirm");
    }

    [Fact]
    public void The_disable_step_says_a_different_thing_for_each_way_it_can_fail()
    {
        string[] copy =
        [
            SecurityViewModel.PasswordRequiredMessage,
            SecurityViewModel.WrongPasswordMessage,
            SecurityViewModel.DisableRateLimitedMessage,
            SecurityViewModel.DisableFailedMessage,
            SecurityViewModel.StatusTimedOutMessage,
            SecurityViewModel.StatusUnreachableMessage,
            SecurityViewModel.DisabledNotice,
            SecurityViewModel.EnabledNotice,
        ];

        using var _ = new AssertionScope();
        copy.Should().OnlyHaveUniqueItems(
            "each of these answers a different situation with a different instruction; two of them being the same "
            + "string means one group of users is being told to do something that cannot help them");
        foreach (var line in copy)
        {
            line.Should().NotBeEmpty();
            line.Should().NotContain(RightPassword, "no line of this screen's copy carries a password");
            line.Should().NotContain("otpauth", "nor the enrollment URI");
            line.Should().NotContain("secret=", "nor the query parameter that holds the key");
        }

        SecurityViewModel.DisableRateLimitedMessage.Should().Contain(
            "Wait", "a limiter the user can only outlast has to say so");
        SecurityViewModel.WrongPasswordMessage.Should().NotContain(
            "Invalid password", "the server's own detail is not a sentence for a user");
        SecurityViewModel.DisabledNotice.Should().NotContain(
            "code",
            "the notice is about the factor being OFF; naming codes here invites a look for backup codes that no "
            + "longer exist and cannot be reissued without setting the factor up again");
    }

    [Fact]
    public async Task Turning_it_off_announces_the_properties_the_page_binds()
    {
        var harness = await AtTheDisableFormAsync();
        harness.Api.StatusHandler = _ => Task.FromResult(Status(enrolled: false, confirmed: false, 0));
        var raised = new List<string>();
        harness.Sut.PropertyChanged += (_, e) => raised.Add(e.PropertyName ?? string.Empty);

        await harness.Sut.ConfirmDisableCommand.ExecuteAsync(null);

        string[] expected =
        [
            nameof(SecurityViewModel.IsBusy),
            nameof(SecurityViewModel.ShowsDisableForm),
            nameof(SecurityViewModel.CurrentPassword),
            nameof(SecurityViewModel.StatusMessage),
            nameof(SecurityViewModel.Confirmed),
            nameof(SecurityViewModel.Enrolled),
            nameof(SecurityViewModel.RemainingBackupCodes),
            nameof(SecurityViewModel.StatusSummary),
            nameof(SecurityViewModel.ShowsDisableAction),
            nameof(SecurityViewModel.ShowsEnrollAction),
            nameof(SecurityViewModel.HasNoBackupCodesLeft),
        ];

        foreach (var property in expected)
        {
            raised.Contains(property).Should().BeTrue(
                "the page binds {0}, so a disable that does not announce it renders the previous frame forever. "
                + "Raised: {1}",
                property,
                string.Join(", ", raised));
        }
    }

    [Fact]
    public async Task Turning_two_factor_on_opens_the_chooser_rather_than_starting_a_TOTP_enrolment()
    {
        var harness = Build();
        harness.Api.StatusHandler = _ => Task.FromResult(Status(enrolled: false, confirmed: false, 0));
        await harness.Sut.InitializeAsync();

        harness.Sut.ShowsEnrollAction.Should().BeTrue("this is the account the enable row is for");
        harness.Sut.OpenMethodChooserCommand.Execute(null);

        harness.Sut.Step.Should().Be(SecurityScreenStep.ChooseMethod);
        harness.Sut.ShowsChooseMethodStep.Should().BeTrue();
        harness.Sut.ShowsStatusStep.Should().BeFalse("the chooser replaces the status card, it does not sit under it");
        harness.Api.EnrollCalls.Should().Be(
            0,
            "the tap must not mint a secret and ten backup codes on behalf of a user who has not yet said they want "
            + "an authenticator app at all");
    }

    [Fact]
    public async Task Adding_another_way_opens_the_same_chooser()
    {
        var harness = Build();
        harness.Api.StatusHandler = _ => Task.FromResult(PasskeyOnlyStatus(remainingBackupCodes: 8));
        await harness.Sut.InitializeAsync();

        harness.Sut.ShowsEnrollAction.Should().BeFalse("this account already has a factor");
        harness.Sut.ShowsAddAnotherWayAction.Should().BeTrue(
            "a protected account can still add the factor it does not have yet — that is the row for it");

        harness.Sut.OpenMethodChooserCommand.Execute(null);

        harness.Sut.Step.Should().Be(SecurityScreenStep.ChooseMethod);
        harness.Api.EnrollCalls.Should().Be(0);
    }

    [Fact]
    public async Task Choosing_the_authenticator_app_starts_the_TOTP_enrolment()
    {
        var harness = Build();
        harness.Api.StatusHandler = _ => Task.FromResult(Status(enrolled: false, confirmed: false, 0));
        await harness.Sut.InitializeAsync();
        harness.Sut.OpenMethodChooserCommand.Execute(null);

        await harness.Sut.ChooseAuthenticatorAppCommand.ExecuteAsync(null);

        harness.Api.EnrollCalls.Should().Be(1, "the chooser row is what starts the enrolment now");
        harness.Sut.Step.Should().Be(
            SecurityScreenStep.SaveCodes,
            "the existing flow is unchanged behind the chooser — the codes come first, as they always have");
        harness.Sut.BackupCodes.Should().NotBeEmpty();
    }

    [Fact]
    public async Task Cancelling_the_chooser_returns_to_the_status_card_with_nothing_started()
    {
        var harness = Build();
        harness.Api.StatusHandler = _ => Task.FromResult(Status(enrolled: false, confirmed: false, 0));
        await harness.Sut.InitializeAsync();
        harness.Sut.OpenMethodChooserCommand.Execute(null);

        harness.Sut.CancelMethodChoiceCommand.Execute(null);

        harness.Sut.Step.Should().Be(SecurityScreenStep.Status);
        harness.Sut.ShowsChooseMethodStep.Should().BeFalse();
        harness.Api.EnrollCalls.Should().Be(0, "backing out of a choice must cost the user nothing at all");
        harness.Sut.BackupCodes.Should().BeEmpty();
        harness.Sut.ErrorMessage.Should().BeEmpty("nothing failed; the user simply changed their mind");
    }

    [Fact]
    public async Task The_chooser_says_so_when_a_phone_is_already_registered()
    {
        var harness = Build();
        harness.Api.StatusHandler = _ => Task.FromResult(PasskeyOnlyStatus(remainingBackupCodes: 8));
        await harness.Sut.InitializeAsync();

        harness.Sut.OpenMethodChooserCommand.Execute(null);

        harness.Sut.HasPasskeys.Should().BeTrue(
            "this is the gate the chooser's already-registered note and its accent both read");
        SecurityViewModel.PasskeyAlreadyRegisteredHint.Should().NotBeNullOrWhiteSpace();
        SecurityViewModel.PasskeyAlreadyRegisteredHint.Should().NotBe(
            SecurityViewModel.ChoosePasskeyHint,
            "the ordinary second line invites the tap; this one explains why the tap will be refused");
    }

    [Fact]
    public async Task An_account_with_no_passkey_gets_no_already_registered_note()
    {
        var harness = Build();
        harness.Api.StatusHandler = _ => Task.FromResult(Status(enrolled: false, confirmed: false, 0));
        await harness.Sut.InitializeAsync();

        harness.Sut.OpenMethodChooserCommand.Execute(null);

        harness.Sut.HasPasskeys.Should().BeFalse(
            "telling a user with no passkey that a phone is already registered sends them looking for something to "
            + "remove that does not exist");
    }

    [Fact]
    public async Task Opening_the_chooser_starts_no_enrolment_of_either_kind()
    {
        var harness = Build();
        harness.Api.StatusHandler = _ => Task.FromResult(Status(enrolled: false, confirmed: false, 0));
        await harness.Sut.InitializeAsync();

        harness.Sut.OpenMethodChooserCommand.Execute(null);

        harness.Api.EnrollCalls.Should().Be(0);
        harness.Sut.BackupCodes.Should().BeEmpty();
        harness.Sut.Secret.Should().BeEmpty();
        harness.Sut.IsBusy.Should().BeFalse("opening a card is not a call");
    }

    [Fact]
    public void The_chooser_is_not_offered_before_a_status_has_been_read()
    {
        var harness = Build();

        harness.Sut.StatusKnown.Should().BeFalse();
        harness.Sut.ShowsEnrollAction.Should().BeFalse();
        harness.Sut.ShowsAddAnotherWayAction.Should().BeFalse();

        harness.Sut.OpenMethodChooserCommand.Execute(null);

        harness.Sut.Step.Should().Be(
            SecurityScreenStep.Status,
            "an unread status is not 'off'; opening a chooser over it invites an enrolment the server may answer "
            + "with a 409 the user cannot act on");
    }

    [Fact]
    public void Every_label_the_page_renders_is_present_distinct_and_never_blank()
    {
        var labels = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [nameof(SecurityViewModel.Headline)] = SecurityViewModel.Headline,
            [nameof(SecurityViewModel.CloseActionLabel)] = SecurityViewModel.CloseActionLabel,
            [nameof(SecurityViewModel.EnableActionLabel)] = SecurityViewModel.EnableActionLabel,
            [nameof(SecurityViewModel.AddAnotherWayActionLabel)] = SecurityViewModel.AddAnotherWayActionLabel,
            [nameof(SecurityViewModel.DisableActionLabel)] = SecurityViewModel.DisableActionLabel,
            [nameof(SecurityViewModel.PasswordFieldLabel)] = SecurityViewModel.PasswordFieldLabel,
            [nameof(SecurityViewModel.ConfirmDisableActionLabel)] = SecurityViewModel.ConfirmDisableActionLabel,
            [nameof(SecurityViewModel.CancelDisableActionLabel)] = SecurityViewModel.CancelDisableActionLabel,
            [nameof(SecurityViewModel.SaveCodesTitle)] = SecurityViewModel.SaveCodesTitle,
            [nameof(SecurityViewModel.SaveCodesExplanation)] = SecurityViewModel.SaveCodesExplanation,
            [nameof(SecurityViewModel.CopyCodesActionLabel)] = SecurityViewModel.CopyCodesActionLabel,
            [nameof(SecurityViewModel.AcknowledgeCodesLabel)] = SecurityViewModel.AcknowledgeCodesLabel,
            [nameof(SecurityViewModel.ContinueActionLabel)] = SecurityViewModel.ContinueActionLabel,
            [nameof(SecurityViewModel.CancelEnrollmentActionLabel)] = SecurityViewModel.CancelEnrollmentActionLabel,
            [nameof(SecurityViewModel.ConfirmStepTitle)] = SecurityViewModel.ConfirmStepTitle,
            [nameof(SecurityViewModel.OpenAuthenticatorActionLabel)] = SecurityViewModel.OpenAuthenticatorActionLabel,
            [nameof(SecurityViewModel.ManualKeyHint)] = SecurityViewModel.ManualKeyHint,
            [nameof(SecurityViewModel.CopySecretActionLabel)] = SecurityViewModel.CopySecretActionLabel,
            [nameof(SecurityViewModel.ShowQrActionLabel)] = SecurityViewModel.ShowQrActionLabel,
            [nameof(SecurityViewModel.TotpFieldHint)] = SecurityViewModel.TotpFieldHint,
            [nameof(SecurityViewModel.TotpPlaceholder)] = SecurityViewModel.TotpPlaceholder,
            [nameof(SecurityViewModel.ConfirmEnrollmentActionLabel)] = SecurityViewModel.ConfirmEnrollmentActionLabel,
            [nameof(SecurityViewModel.ChooseMethodTitle)] = SecurityViewModel.ChooseMethodTitle,
            [nameof(SecurityViewModel.ChoosePasskeyActionLabel)] = SecurityViewModel.ChoosePasskeyActionLabel,
            [nameof(SecurityViewModel.ChoosePasskeyHint)] = SecurityViewModel.ChoosePasskeyHint,
            [nameof(SecurityViewModel.PasskeyAlreadyRegisteredHint)] = SecurityViewModel.PasskeyAlreadyRegisteredHint,
            [nameof(SecurityViewModel.ChooseTotpActionLabel)] = SecurityViewModel.ChooseTotpActionLabel,
            [nameof(SecurityViewModel.ChooseTotpHint)] = SecurityViewModel.ChooseTotpHint,
            [nameof(SecurityViewModel.CancelMethodChoiceActionLabel)] = SecurityViewModel.CancelMethodChoiceActionLabel,
            [nameof(SecurityViewModel.PasskeysSectionHeading)] = SecurityViewModel.PasskeysSectionHeading,
            [nameof(SecurityViewModel.PasskeyCodesTitle)] = SecurityViewModel.PasskeyCodesTitle,
            [nameof(SecurityViewModel.PasskeyCodesExplanation)] = SecurityViewModel.PasskeyCodesExplanation,
            [nameof(SecurityViewModel.PasskeyCodesDoneActionLabel)] = SecurityViewModel.PasskeyCodesDoneActionLabel,

            [nameof(SecurityViewModel.RegenerateCodesActionLabel)] = SecurityViewModel.RegenerateCodesActionLabel,
            [nameof(SecurityViewModel.FewBackupCodesSummary)] = SecurityViewModel.FewBackupCodesSummary,
            [nameof(SecurityViewModel.RegenerateCodesHint)] = SecurityViewModel.RegenerateCodesHint,
            [nameof(SecurityViewModel.ConfirmRegenerateActionLabel)] = SecurityViewModel.ConfirmRegenerateActionLabel,
            [nameof(SecurityViewModel.CancelRegenerateActionLabel)] = SecurityViewModel.CancelRegenerateActionLabel,
            [nameof(SecurityViewModel.RegenerateWarning)] = SecurityViewModel.RegenerateWarning,

            [nameof(SecurityViewModel.ChooseMethodTitle)] = SecurityViewModel.ChooseMethodTitle,
            [nameof(SecurityViewModel.ChoosePasskeyHint)] = SecurityViewModel.ChoosePasskeyHint,
            [nameof(SecurityViewModel.ChooseTotpHint)] = SecurityViewModel.ChooseTotpHint,
            [nameof(SecurityViewModel.PasskeyAlreadyRegisteredHint)] = SecurityViewModel.PasskeyAlreadyRegisteredHint,

            [nameof(SecurityViewModel.StepUpAnnouncement)] = SecurityViewModel.StepUpAnnouncement,
            [nameof(SecurityViewModel.ReplacementCodesTitle)] = SecurityViewModel.ReplacementCodesTitle,
            [nameof(SecurityViewModel.ReplacementCodesExplanation)] = SecurityViewModel.ReplacementCodesExplanation,
        };

        using var scope = new AssertionScope();

        foreach (var (name, value) in labels)
        {
            value.Should().NotBeNullOrWhiteSpace(
                "{0} is rendered by the page through x:Static; blank, it is an invisible control the user cannot "
                + "find and no crash reports", name);
        }

        labels.Values.Should().OnlyHaveUniqueItems(
            "two actions on this screen that read identically are a mis-tap waiting to happen, and one of them "
            + "turns the account's second factor off");

        const BindingFlags publicStatic = BindingFlags.Public | BindingFlags.Static;
        var declaredActionLabels = typeof(SecurityViewModel)
            .GetFields(publicStatic)
            .Where(field => field.FieldType == typeof(string))
            .Select(field => field.Name)
            .Concat(typeof(SecurityViewModel)
                .GetProperties(publicStatic)
                .Where(property => property.PropertyType == typeof(string))
                .Select(property => property.Name))
            .Where(name => name.EndsWith("ActionLabel", StringComparison.Ordinal))
            .ToList();

        declaredActionLabels.Should().HaveCountGreaterThan(
            10, "a shrunken reflection sweep is a broken sweep, and a broken sweep is GREEN");
        declaredActionLabels.Should().BeSubsetOf(
            labels.Keys,
            "every tappable label the view-model declares must be in the list above, or the page can render copy "
            + "that no test has ever read");
    }

    [Fact]
    public void The_step_up_announcement_names_the_second_factor_and_what_a_backup_code_costs()
    {
        var announcement = SecurityViewModel.StepUpAnnouncement;

        using var scope = new AssertionScope();

        announcement.Should().Contain(
            "authenticator app",
            "the user has to be told WHICH proof is coming; \"confirm again\" over an unnamed factor is what sent "
            + "the owner looking for a broken feature");
        announcement.Should().Contain(
            "backup code",
            "the authenticator is not the only answer, and the user whose phone is the thing they are re-securing "
            + "has only the other one");
        announcement.Should().Contain(
            "uses that code up",
            "the COST is the half that surprises people — a backup code is spent by confirming, and a user who is "
            + "regenerating BECAUSE they are short of codes is spending one of the very codes they came to replace");
        announcement.Should().StartWith(
            "After your password",
            "it must say WHEN, because the order is password-first on purpose: running the ceremony first would "
            + "charge a backup code to a form the user may never submit");

        SecurityViewModel.RegenerateWarning.Should().NotContain(
            "second factor",
            "the regenerate form does not make this promise in its own words; two sentences promising one ceremony "
            + "differently on a single form is how the weaker of them gets believed. It says it once, in the "
            + "shared constant, and the disable form says exactly the same thing");
    }
}
