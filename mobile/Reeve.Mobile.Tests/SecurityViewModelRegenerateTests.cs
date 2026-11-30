using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Services;
using Reeve.Mobile.Core.ViewModels;

namespace Reeve.Mobile.Tests;

public sealed class SecurityViewModelRegenerateTests
{
    private sealed record Harness(
        SecurityViewModel Sut,
        FakeTwoFactorApiClient TwoFactorApi,
        FakeStepUpPrompt StepUp,
        IPasskeyRecoveryCodeState CodeCarrier,
        ITwoFactorEnrollmentState Enrollment);

    private static Harness Build(IPasskeyRecoveryCodeState? codeCarrier = null)
    {
        var twoFactorApi = new FakeTwoFactorApiClient();
        var stepUp = new FakeStepUpPrompt();
        var carrier = codeCarrier ?? new PasskeyRecoveryCodeState();
        var enrollment = new TwoFactorEnrollmentState();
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
            carrier,
            stepUp,
            authApi,
            session);

        return new Harness(sut, twoFactorApi, stepUp, carrier, enrollment);
    }

    private static TotpStatusClientResponse ConfirmedStatusWith(int remainingBackupCodes) =>
        new(true, true, DateTimeOffset.UtcNow, null, remainingBackupCodes)
        {
            TwoFactorEnabled = true,
            ActivePasskeys = 0,

            HasPassword = true,
        };

    private static async Task ArrangeRegenerateFormAsync(Harness h, int remaining = 2, string password = "hunter2")
    {
        h.TwoFactorApi.StatusResult = ConfirmedStatusWith(remaining);
        await h.Sut.InitializeAsync();
        h.Sut.BeginRegenerateCommand.Execute(null);
        h.Sut.CurrentPassword = password;
    }

    [Fact]
    public async Task Regeneration_shows_the_fresh_codes_in_the_recovery_sheet()
    {
        var h = Build();
        await ArrangeRegenerateFormAsync(h);
        h.StepUp.NextToken = "step-up-token";
        h.TwoFactorApi.RegenerateResult = ["NEW01-AAAAA", "NEW02-BBBBB"];

        await h.Sut.RegenerateBackupCodesCommand.ExecuteAsync(null);

        h.Sut.Step.Should().Be(SecurityScreenStep.SavePasskeyCodes);
        h.Sut.PasskeyBackupCodes.Should().Equal(["NEW01-AAAAA", "NEW02-BBBBB"]);
        h.Sut.ShowsRegenerateForm.Should().BeFalse();
        h.Sut.CurrentPassword.Should().BeEmpty("the account password does not outlive the call it was typed for");
    }

    [Fact]
    public async Task The_fresh_codes_are_parked_where_a_rebuilt_page_finds_them()
    {
        var carrier = new PasskeyRecoveryCodeState();
        var h = Build(carrier);
        await ArrangeRegenerateFormAsync(h);
        h.TwoFactorApi.RegenerateResult = ["NEW01-AAAAA", "NEW02-BBBBB"];

        await h.Sut.RegenerateBackupCodesCommand.ExecuteAsync(null);

        carrier.IsPending.Should().BeTrue();
        carrier.BackupCodes.Should().Equal(["NEW01-AAAAA", "NEW02-BBBBB"]);

        var rebuilt = Build(carrier);
        rebuilt.TwoFactorApi.StatusResult = ConfirmedStatusWith(10);
        await rebuilt.Sut.InitializeAsync();

        rebuilt.Sut.Step.Should().Be(SecurityScreenStep.SavePasskeyCodes);
        rebuilt.Sut.PasskeyBackupCodes.Should().Equal(["NEW01-AAAAA", "NEW02-BBBBB"]);
    }

    [Fact]
    public async Task The_sheet_says_the_old_codes_are_dead_even_after_a_rebuild()
    {
        var carrier = new PasskeyRecoveryCodeState();
        var h = Build(carrier);
        await ArrangeRegenerateFormAsync(h);

        await h.Sut.RegenerateBackupCodesCommand.ExecuteAsync(null);

        h.Sut.RecoveryCodesTitle.Should().Be(SecurityViewModel.ReplacementCodesTitle);
        h.Sut.RecoveryCodesExplanation.Should().Be(SecurityViewModel.ReplacementCodesExplanation);

        var rebuilt = Build(carrier);
        rebuilt.TwoFactorApi.StatusResult = ConfirmedStatusWith(10);
        await rebuilt.Sut.InitializeAsync();

        rebuilt.Sut.RecoveryCodesTitle.Should().Be(SecurityViewModel.ReplacementCodesTitle);
    }

    [Fact]
    public async Task Regeneration_without_a_confirmed_step_up_changes_nothing()
    {
        var h = Build();
        await ArrangeRegenerateFormAsync(h);
        h.StepUp.NextToken = null;

        await h.Sut.RegenerateBackupCodesCommand.ExecuteAsync(null);

        h.Sut.Step.Should().Be(SecurityScreenStep.Status);
        h.Sut.PasskeyBackupCodes.Should().BeEmpty("codes must never be replaced without a proven factor");
        h.TwoFactorApi.RegenerateRequests.Should().BeEmpty(
            "the request must not leave the device at all — the server would refuse it, and a refusal the client "
            + "could see coming still costs one of the five attempts per fifteen minutes the limiter allows");
        h.Sut.CurrentPassword.Should().Be(
            "hunter2",
            "the user was interrupted, not refused; clearing a masked box they filled in correctly punishes a "
            + "cancel and makes them type it again");
    }

    [Fact]
    public async Task The_step_up_token_reaches_the_wire()
    {
        var h = Build();
        await ArrangeRegenerateFormAsync(h);
        h.StepUp.NextToken = "step-up-token";

        await h.Sut.RegenerateBackupCodesCommand.ExecuteAsync(null);

        h.TwoFactorApi.RegenerateRequests.Should().ContainSingle().Which.StepUpToken.Should().Be("step-up-token");
        h.StepUp.Purposes.Should().Equal(
            [StepUpPurpose.RegenerateBackupCodes],
            "the purpose is bound into the minted token and compared at redemption, so asking for the wrong one "
            + "is a token the endpoint refuses");
    }

    [Fact]
    public async Task A_blank_password_never_costs_a_ceremony()
    {
        var h = Build();
        await ArrangeRegenerateFormAsync(h, password: "   ");

        await h.Sut.RegenerateBackupCodesCommand.ExecuteAsync(null);

        h.StepUp.Calls.Should().Be(
            0,
            "the endpoint answers a blank password with 400 current_password_required, and making the user "
            + "complete a whole second-factor ceremony to be told so is a step-up spent for nothing");
        h.Sut.ErrorMessage.Should().Be(SecurityViewModel.RegeneratePasswordRequiredMessage);
        h.Sut.CurrentPassword.Should().BeEmpty("this field is MASKED, so invisible whitespace left in it is "
            + "submitted in front of the right password on the next attempt");
    }

    [Fact]
    public async Task A_row_the_user_never_opened_sends_nothing()
    {
        var h = Build();
        h.TwoFactorApi.StatusResult = ConfirmedStatusWith(2);
        await h.Sut.InitializeAsync();
        h.Sut.CurrentPassword = "hunter2";

        await h.Sut.RegenerateBackupCodesCommand.ExecuteAsync(null);

        h.StepUp.Calls.Should().Be(0);
        h.TwoFactorApi.RegenerateRequests.Should().BeEmpty();
    }

    [Fact]
    public async Task Disabling_carries_a_step_up_token()
    {
        var h = Build();
        h.TwoFactorApi.StatusResult = ConfirmedStatusWith(5);
        await h.Sut.InitializeAsync();
        h.Sut.BeginDisableCommand.Execute(null);
        h.Sut.CurrentPassword = "hunter2";
        h.StepUp.NextToken = "step-up-token";

        await h.Sut.ConfirmDisableCommand.ExecuteAsync(null);

        h.TwoFactorApi.DisableRequests.Should().ContainSingle().Which.StepUpToken.Should().Be("step-up-token");
        h.StepUp.Purposes.Should().Equal([StepUpPurpose.DisableTwoFactor]);
    }

    [Fact]
    public async Task Disabling_without_a_confirmed_step_up_sends_nothing()
    {
        var h = Build();
        h.TwoFactorApi.StatusResult = ConfirmedStatusWith(5);
        await h.Sut.InitializeAsync();
        h.Sut.BeginDisableCommand.Execute(null);
        h.Sut.CurrentPassword = "hunter2";
        h.StepUp.NextToken = null;

        await h.Sut.ConfirmDisableCommand.ExecuteAsync(null);

        h.TwoFactorApi.DisableRequests.Should().BeEmpty(
            "an unlocked phone with a saved password must not be able to strip the account's second factor");
        h.Sut.Confirmed.Should().BeTrue("nothing local moves when the ceremony produced no token");
        h.Sut.ShowsDisableForm.Should().BeTrue(
            "the user was interrupted, not refused — closing the form would make them find the row again");
    }

    [Theory]
    [InlineData(4, false)]
    [InlineData(3, true)]
    [InlineData(1, true)]
    public async Task The_low_warning_matches_the_threshold(int remaining, bool expected)
    {
        var h = Build();
        h.TwoFactorApi.StatusResult = ConfirmedStatusWith(remaining);

        await h.Sut.InitializeAsync();

        h.Sut.HasFewBackupCodesLeft.Should().Be(expected);
    }

    [Fact]
    public async Task An_account_with_no_codes_left_is_still_offered_the_row()
    {
        var h = Build();
        h.TwoFactorApi.StatusResult = ConfirmedStatusWith(0);

        await h.Sut.InitializeAsync();

        h.Sut.HasFewBackupCodesLeft.Should().BeFalse("zero is the harsher state, and it has its own copy");
        h.Sut.HasNoBackupCodesLeft.Should().BeTrue();
        h.Sut.ShowsRegenerateAction.Should().BeTrue(
            "the one state that can cost the account outright must be the one state the fix is offered in");
    }

    [Theory]
    [InlineData(10)]
    [InlineData(4)]
    [InlineData(3)]
    [InlineData(0)]
    public async Task A_protected_account_is_offered_the_regenerate_row_at_every_count(int remaining)
    {
        var h = Build();
        h.TwoFactorApi.StatusResult = ConfirmedStatusWith(remaining);

        await h.Sut.InitializeAsync();

        h.Sut.ShowsRegenerateAction.Should().BeTrue(
            "regenerating is ordinary hygiene, not a last resort — at {0} codes the user who has lost the list "
            + "still needs the control that replaces it", remaining);
    }

    [Theory]
    [InlineData(10, false)]
    [InlineData(4, false)]
    [InlineData(3, true)]
    [InlineData(0, true)]
    public async Task The_regenerate_row_warns_only_when_the_count_is_low_or_spent(int remaining, bool warns)
    {
        var h = Build();
        h.TwoFactorApi.StatusResult = ConfirmedStatusWith(remaining);

        await h.Sut.InitializeAsync();

        h.Sut.RegenerateRowCaption.Should().Be(
            warns ? SecurityViewModel.FewBackupCodesSummary : SecurityViewModel.RegenerateCodesHint,
            "the row is always there now, so its SENTENCE is the only thing left carrying the urgency. A caption "
            + "that talks about running low, read by someone holding {0} codes, makes the row look inapplicable "
            + "to them", remaining);
    }

    [Fact]
    public async Task An_unread_status_offers_no_regenerate_row()
    {
        var h = Build();
        h.TwoFactorApi.StatusHandler = _ => throw new InvalidOperationException("the server is unreachable");

        await h.Sut.InitializeAsync();

        h.Sut.StatusKnown.Should().BeFalse("arrangement: the read failed");
        h.Sut.ShowsRegenerateAction.Should().BeFalse(
            "offering to replace codes on an account whose factors are unknown promises an action that may not "
            + "even apply");
    }

    [Fact]
    public async Task An_account_with_no_second_factor_is_offered_nothing()
    {
        var h = Build();
        h.TwoFactorApi.StatusResult = new TotpStatusClientResponse(false, false, null, null, 0)
        {
            TwoFactorEnabled = false,
            ActivePasskeys = 0,
        };

        await h.Sut.InitializeAsync();

        h.Sut.HasFewBackupCodesLeft.Should().BeFalse();
        h.Sut.ShowsRegenerateAction.Should().BeFalse(
            "there are no backup codes to run low on when there is no second factor");
    }

    [Fact]
    public async Task A_wrong_password_says_so_and_leaves_the_codes_alone()
    {
        var h = Build();
        await ArrangeRegenerateFormAsync(h);
        h.TwoFactorApi.RegenerateHandler = (_, _) => throw new ApiException(401, "Invalid password");

        await h.Sut.RegenerateBackupCodesCommand.ExecuteAsync(null);

        h.Sut.ErrorMessage.Should().Be(SecurityViewModel.WrongPasswordMessage);
        h.Sut.Step.Should().Be(SecurityScreenStep.Status);
        h.Sut.PasskeyBackupCodes.Should().BeEmpty();
    }

    [Fact]
    public async Task A_password_retry_reuses_the_proof_and_costs_no_second_ceremony()
    {
        var h = Build();
        await ArrangeRegenerateFormAsync(h, password: "wrong");
        h.StepUp.NextToken = "step-up-token";
        h.TwoFactorApi.RegenerateHandler = (_, _) => throw new ApiException(401, "Invalid password");

        await h.Sut.RegenerateBackupCodesCommand.ExecuteAsync(null);

        h.Sut.ErrorMessage.Should().Be(SecurityViewModel.WrongPasswordMessage);
        h.Sut.ShowsRegenerateForm.Should().BeTrue("the user has to have a box to retype into");

        h.TwoFactorApi.RegenerateResult = ["NEW01-AAAAA"];
        h.Sut.CurrentPassword = "hunter2";

        await h.Sut.RegenerateBackupCodesCommand.ExecuteAsync(null);

        h.Sut.Step.Should().Be(SecurityScreenStep.SavePasskeyCodes);
        h.Sut.PasskeyBackupCodes.Should().Equal(["NEW01-AAAAA"]);
        h.StepUp.Calls.Should().Be(
            1,
            "the endpoint peeks the proof, checks the password, and redeems only at the write — so the proof "
            + "survived the 401 and the retry must present it rather than spend another backup code on a new one");
        h.TwoFactorApi.RegenerateRequests.Should().HaveCount(2)
            .And.OnlyContain(r => r.StepUpToken == "step-up-token");
    }

    [Fact]
    public async Task A_dead_proof_asks_for_a_new_ceremony_and_names_what_it_costs()
    {
        var h = Build();
        await ArrangeRegenerateFormAsync(h);
        h.StepUp.NextToken = "step-up-token";
        h.TwoFactorApi.RegenerateHandler = (_, _) => throw new ApiException(400, "step_up_required");

        await h.Sut.RegenerateBackupCodesCommand.ExecuteAsync(null);

        h.Sut.ErrorMessage.Should().Be(SecurityViewModel.StepUpExpiredMessage);
        h.Sut.ErrorMessage.Should().NotContain("step_up_required", "the detail is a machine token, not a sentence");

        h.TwoFactorApi.RegenerateResult = ["NEW01-AAAAA"];
        h.Sut.CurrentPassword = "hunter2";

        await h.Sut.RegenerateBackupCodesCommand.ExecuteAsync(null);

        h.StepUp.Calls.Should().Be(2, "a proof the server has already discarded must not be presented again");
        h.Sut.Step.Should().Be(SecurityScreenStep.SavePasskeyCodes);
    }

    [Fact]
    public async Task A_successful_regeneration_does_not_leave_a_reusable_proof_behind()
    {
        var h = Build();
        await ArrangeRegenerateFormAsync(h);
        h.StepUp.NextToken = "step-up-token";
        h.TwoFactorApi.RegenerateResult = ["NEW01-AAAAA"];

        await h.Sut.RegenerateBackupCodesCommand.ExecuteAsync(null);

        h.TwoFactorApi.StatusResult = ConfirmedStatusWith(2);
        await h.Sut.InitializeAsync();
        h.Sut.BeginRegenerateCommand.Execute(null);
        h.Sut.CurrentPassword = "hunter2";

        await h.Sut.RegenerateBackupCodesCommand.ExecuteAsync(null);

        h.StepUp.Calls.Should().Be(2);
    }

    [Fact]
    public async Task A_server_refusal_never_reaches_the_screen_in_the_servers_own_words()
    {
        var h = Build();
        await ArrangeRegenerateFormAsync(h);
        h.TwoFactorApi.RegenerateHandler = (_, _) => throw new ApiException(400, "no_confirmed_factor");

        await h.Sut.RegenerateBackupCodesCommand.ExecuteAsync(null);

        h.Sut.ErrorMessage.Should().Be(SecurityViewModel.RegenerateFailedMessage);
        h.Sut.ErrorMessage.Should().NotContain("no_confirmed_factor");
    }

    [Fact]
    public async Task An_unreadable_response_does_not_promise_the_old_codes_still_work()
    {
        var h = Build();
        await ArrangeRegenerateFormAsync(h);
        h.TwoFactorApi.RegenerateHandler = (_, _) => throw new System.Text.Json.JsonException("trailing comma");

        await h.Sut.RegenerateBackupCodesCommand.ExecuteAsync(null);

        h.Sut.ErrorMessage.Should().Be(SecurityViewModel.RegenerateUnreadableResponseMessage);
        h.Sut.ErrorMessage.Should().NotBe(
            SecurityViewModel.RegenerateFailedMessage,
            "that sentence claims the current codes still work, and on this path the server has already "
            + "replaced them");
        h.Sut.ErrorMessage.Should().NotContain("still work");
        h.Sut.ErrorMessage.Should().NotContain("trailing comma", "the exception's own text never reaches a label");
    }

    [Fact]
    public async Task A_transport_failure_does_not_escape_a_bound_command()
    {
        var h = Build();
        await ArrangeRegenerateFormAsync(h);
        h.TwoFactorApi.RegenerateHandler = (_, _) => throw new HttpRequestException("dns");

        var act = async () => await h.Sut.RegenerateBackupCodesCommand.ExecuteAsync(null);

        await act.Should().NotThrowAsync();
        h.Sut.ErrorMessage.Should().Be(SecurityViewModel.StatusUnreachableMessage);
        h.Sut.CurrentPassword.Should().BeEmpty();
    }

    [Fact]
    public async Task A_stale_totp_enrolment_is_swept_without_taking_the_new_codes_off_the_screen()
    {
        var carrier = new PasskeyRecoveryCodeState();
        var h = Build(carrier);
        carrier.Present(["NEW01-AAAAA", "NEW02-BBBBB"], replacesPreviousCodes: true);
        h.Enrollment.Begin("SECRET", "otpauth://totp/x", ["OLD01-AAAAA"]);
        h.TwoFactorApi.StatusResult = ConfirmedStatusWith(10);

        await h.Sut.InitializeAsync();

        h.Sut.Step.Should().Be(
            SecurityScreenStep.SavePasskeyCodes,
            "these codes cannot be re-issued by anything, and this sheet is the only showing they get");
        h.Sut.PasskeyBackupCodes.Should().Equal(["NEW01-AAAAA", "NEW02-BBBBB"]);
        h.Enrollment.IsPending.Should().BeFalse(
            "a confirmed status IS proof the parked enrolment is stale — the reconcile still runs");
    }

    [Fact]
    public async Task A_failed_status_re_read_does_not_take_the_new_codes_off_the_screen()
    {
        var h = Build();
        await ArrangeRegenerateFormAsync(h);
        h.TwoFactorApi.RegenerateResult = ["NEW01-AAAAA"];

        var reads = 0;
        h.TwoFactorApi.StatusHandler = _ =>
        {
            reads++;
            return reads == 1
                ? Task.FromResult(ConfirmedStatusWith(2))
                : throw new ApiException(500, "boom");
        };
        await h.Sut.InitializeAsync();
        h.Sut.BeginRegenerateCommand.Execute(null);
        h.Sut.CurrentPassword = "hunter2";

        await h.Sut.RegenerateBackupCodesCommand.ExecuteAsync(null);

        h.Sut.Step.Should().Be(SecurityScreenStep.SavePasskeyCodes);
        h.Sut.PasskeyBackupCodes.Should().Equal(["NEW01-AAAAA"]);
        h.Sut.ErrorMessage.Should().Be(SecurityViewModel.StatusUnavailableMessage);
    }
}
