using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Navigation;
using Reeve.Mobile.Core.Services;
using Reeve.Mobile.Core.ViewModels;

namespace Reeve.Mobile.Tests;

public sealed class SecurityViewModelPasskeyTests
{
    private sealed record Harness(
        SecurityViewModel Sut,
        FakeAuthApiClient AuthApi,
        FakePasskeyAuthenticator Authenticator,
        FakeDeviceNameProvider DeviceName,
        IPasskeyRecoveryCodeState CodeCarrier,
        FakeTwoFactorApiClient TwoFactorApi);

    private static Harness Build(IPasskeyRecoveryCodeState? codeCarrier = null)
    {
        var authApi = new FakeAuthApiClient();
        var authenticator = new FakePasskeyAuthenticator();
        var deviceName = new FakeDeviceNameProvider();
        var carrier = codeCarrier ?? new PasskeyRecoveryCodeState();
        var session = new SessionService(
            authApi, new FakeApiConfigurationStore(), new FakeCookieSessionStore(), new ChallengeBinding());

        var twoFactorApi = new FakeTwoFactorApiClient();

        var sut = new SecurityViewModel(
            twoFactorApi,
            new TwoFactorEnrollmentState(),
            new FakeDialogService(),
            new FakeAuthenticatorAppLauncher(),
            new FakeNavigator(),
            new PasskeyEnrollmentCoordinator(authApi, session, authenticator),
            deviceName,
            carrier,
            new FakeStepUpPrompt(),
            authApi,
            session);

        return new Harness(sut, authApi, authenticator, deviceName, carrier, twoFactorApi);
    }

    private static void MintCodes(FakeAuthApiClient authApi, params string[] codes)
    {
        authApi.FinishEnrollmentHandler = (_, _, _) => Task.FromResult(new WebAuthnFinishEnrollmentResponse(
            Guid.Parse("22222222-2222-2222-2222-222222222222"),
            "Phone",
            ["internal"],
            DateTimeOffset.UtcNow,
            null,
            null,
            codes));
    }

    [Fact]
    public async Task A_completed_enrolment_reports_the_stored_credential()
    {
        var h = Build();

        await h.Sut.AddPasskeyCommand.ExecuteAsync(null);

        h.Sut.StatusMessage.Should().Contain("Phone", "the user needs to see WHICH credential was just added");
        h.Sut.ErrorMessage.Should().BeEmpty();
        h.Sut.IsBusy.Should().BeFalse();
        h.Sut.CanAddPasskey.Should().BeTrue("a second passkey — a second phone — is a perfectly ordinary thing to add");
    }

    [Fact]
    public async Task An_unconfirmed_enrolment_is_reported_as_added_and_says_the_codes_were_not_shown()
    {
        var h = Build();
        h.AuthApi.FinishEnrollmentHandler = (_, _, _) => throw new WriteUnconfirmedException();

        await h.Sut.AddPasskeyCommand.ExecuteAsync(null);

        h.Sut.ErrorMessage.Should().BeEmpty();
        h.Sut.StatusMessage.Should().Contain(SecurityViewModel.PasskeyCodesNotShownMessage);
        h.Sut.Step.Should().NotBe(SecurityScreenStep.SavePasskeyCodes, "there are no codes to show");
    }

    [Fact]
    public async Task The_credential_is_named_after_this_phone()
    {
        var h = Build();
        h.DeviceName.DeviceName = "Work phone";
        string? observedName = null;
        h.AuthApi.BeginEnrollmentHandler = (_, request, _) =>
        {
            observedName = request.FriendlyName;
            return Task.FromResult(new WebAuthnBeginEnrollmentResponse("enrollment-token", "{}"));
        };

        await h.Sut.AddPasskeyCommand.ExecuteAsync(null);

        observedName.Should().Be(
            "Work phone", "the credential list is unreadable when every row is called the same thing");
    }

    [Fact]
    public async Task A_phone_with_no_name_still_gets_a_credential_rather_than_a_refusal()
    {
        var h = Build();
        h.DeviceName.DeviceName = "   ";
        string? observedName = null;
        h.AuthApi.BeginEnrollmentHandler = (_, request, _) =>
        {
            observedName = request.FriendlyName;
            return Task.FromResult(new WebAuthnBeginEnrollmentResponse("enrollment-token", "{}"));
        };

        await h.Sut.AddPasskeyCommand.ExecuteAsync(null);

        observedName.Should().Be(DeviceNameFallback.Value);
        h.Sut.ErrorMessage.Should().BeEmpty();
    }

    [Fact]
    public async Task Dismissing_the_system_sheet_says_nothing()
    {
        var h = Build();
        h.Authenticator.CreateHandler = (_, _) =>
            Task.FromResult(new PasskeyResult(PasskeyOutcome.Cancelled, null, null));

        await h.Sut.AddPasskeyCommand.ExecuteAsync(null);

        h.Sut.ErrorMessage.Should().BeEmpty();
        h.Sut.StatusMessage.Should().BeEmpty();
        h.Sut.CanAddPasskey.Should().BeTrue("the user closed a sheet; nothing about the phone or the server changed");
    }

    [Fact]
    public async Task A_phone_that_cannot_create_a_passkey_is_told_so_plainly_and_stops_being_offered_one()
    {
        var h = Build();
        h.Authenticator.IsSupported = false;

        await h.Sut.AddPasskeyCommand.ExecuteAsync(null);

        h.Sut.ErrorMessage.Should().Be(
            PasskeyEnrollmentCopy.NoCredentialProvider,
            "'it failed, try again' on a phone with no credential provider is an instruction to repeat something "
            + "impossible");
        h.Sut.CanAddPasskey.Should().BeFalse(
            "a phone that could not create a passkey once will not create one thirty seconds later; re-offering it "
            + "is a loop the user cannot leave");
        h.Sut.StatusMessage.Should().BeEmpty();
    }

    [Fact]
    public async Task A_server_that_was_never_set_up_for_passkeys_blames_neither_the_account_nor_the_phone()
    {
        var h = Build();
        h.AuthApi.BeginEnrollmentHandler = (_, _, _) => throw new ApiException(503, "webauthn_not_configured");

        await h.Sut.AddPasskeyCommand.ExecuteAsync(null);

        h.Sut.ErrorMessage.Should().Be(
            PasskeyEnrollmentCopy.NotConfigured,
            "every Kubernetes deployment is in this state today. Folding it into the generic failure tells the user "
            + "something broke, when in fact nothing is wrong with their account or their phone");
        h.Sut.ErrorMessage.Should().NotBe(PasskeyEnrollmentCopy.Failed);
        h.Sut.ErrorMessage.Should().NotBe(PasskeyEnrollmentCopy.NoCredentialProvider);
        h.Sut.CanAddPasskey.Should().BeFalse("no number of retries turns an unconfigured host into a configured one");
    }

    [Fact]
    public async Task A_503_that_is_merely_a_dead_backend_is_not_reported_as_a_deliberate_choice()
    {
        var h = Build();
        h.AuthApi.BeginEnrollmentHandler = (_, _, _) => throw new ApiException(503, "Service Unavailable");

        await h.Sut.AddPasskeyCommand.ExecuteAsync(null);

        h.Sut.ErrorMessage.Should().Be(PasskeyEnrollmentCopy.ServerUnavailable);
        h.Sut.CanAddPasskey.Should().BeTrue("a backend that is down comes back up; the control must survive it");
    }

    [Fact]
    public async Task An_unlisted_app_signature_gets_the_specific_copy()
    {
        var h = Build();
        h.AuthApi.FinishEnrollmentHandler = (_, _, _) => throw new ApiException(400, "origin_not_allowed");

        await h.Sut.AddPasskeyCommand.ExecuteAsync(null);

        h.Sut.ErrorMessage.Should().Be(
            PasskeyEnrollmentCopy.OriginNotAllowed,
            "enrolment is where a developer running a Debug build against a Release-configured host hits this first");
        h.Sut.CanAddPasskey.Should().BeTrue("it is the SERVER's allow-list that is wrong, not this phone");
    }

    [Fact]
    public async Task Server_prose_never_reaches_the_screen()
    {
        const string Prose = "System.ArgumentException: friendlyName at Reeve.Infrastructure.WebAuthnService";
        var h = Build();
        h.AuthApi.FinishEnrollmentHandler = (_, _, _) => throw new ApiException(400, Prose);

        await h.Sut.AddPasskeyCommand.ExecuteAsync(null);

        h.Sut.ErrorMessage.Should().Be(PasskeyEnrollmentCopy.Failed);
        h.Sut.ErrorMessage.Should().NotContain("System.");
        h.Sut.ErrorMessage.Should().NotContain("WebAuthnService");
    }

    [Fact]
    public async Task A_phone_that_is_already_registered_gets_an_answer_not_a_fault()
    {
        var h = Build();
        h.Authenticator.CreateHandler = (_, _) => Task.FromResult(new PasskeyResult(
            PasskeyOutcome.AlreadyRegistered,
            null,
            "androidx.credentials.exceptions.domerrors.InvalidStateError"));

        await h.Sut.AddPasskeyCommand.ExecuteAsync(null);

        h.Sut.StatusMessage.Should().Be(
            PasskeyEnrollmentCopy.AlreadyRegistered,
            "it belongs on the same channel as 'Passkey added' — this screen's channel for answers");
        h.Sut.ErrorMessage.Should().BeEmpty(
            "the fault colour is what turned a correct refusal into the reported error");
    }

    [Fact]
    public async Task An_already_registered_phone_does_not_withdraw_the_row()
    {
        var h = Build();
        h.Authenticator.CreateHandler = (_, _) => Task.FromResult(new PasskeyResult(
            PasskeyOutcome.AlreadyRegistered, null, null));

        await h.Sut.AddPasskeyCommand.ExecuteAsync(null);

        h.Sut.CanAddPasskey.Should().BeTrue();
        h.Sut.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task Adding_a_passkey_never_touches_the_two_factor_enrolment_flow()
    {
        var h = Build();

        await h.Sut.AddPasskeyCommand.ExecuteAsync(null);

        h.Sut.Step.Should().Be(SecurityScreenStep.Status);
        h.Sut.BackupCodes.Should().BeEmpty();
        h.Sut.Secret.Should().BeEmpty();
    }

    [Fact]
    public async Task A_second_tap_while_the_system_sheet_is_open_does_not_open_another()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var h = Build();
        h.Authenticator.CreateHandler = async (_, _) =>
        {
            await release.Task;
            return new PasskeyResult(PasskeyOutcome.Success, "{\"id\":\"attestation\"}", null);
        };

        var first = h.Sut.AddPasskeyCommand.ExecuteAsync(null);
        h.Sut.IsBusy.Should().BeTrue();
        await h.Sut.AddPasskeyCommand.ExecuteAsync(null);

        h.Authenticator.CreateCalls.Should().Be(
            1, "AsyncRelayCommand.ExecuteAsync does not consult CanExecute in toolkit 8.4.2, so the explicit guard "
            + "is the only thing standing there");

        release.SetResult();
        await first;
        h.Sut.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task A_stale_failure_from_an_earlier_action_is_cleared_before_the_sheet_opens()
    {
        var h = Build();
        h.Sut.ErrorMessage = SecurityViewModel.EnrollFailedMessage;

        await h.Sut.AddPasskeyCommand.ExecuteAsync(null);

        h.Sut.ErrorMessage.Should().BeEmpty("a sentence about a previous, unrelated action is not about this one");
    }

    [Fact]
    public async Task A_transport_failure_is_reported_rather_than_thrown_out_of_a_bound_command()
    {
        var h = Build();
        h.AuthApi.BeginEnrollmentHandler = (_, _, _) => throw new HttpRequestException("dns");

        var act = async () => await h.Sut.AddPasskeyCommand.ExecuteAsync(null);

        await act.Should().NotThrowAsync();
        h.Sut.ErrorMessage.Should().Be(SecurityViewModel.StatusUnreachableMessage);
        h.Sut.IsBusy.Should().BeFalse("a throw must not leave the screen wedged in its busy state");
    }

    private static WebAuthnCredentialResponse Credential(
        string friendlyName, string id = "33333333-3333-3333-3333-333333333333", int createdDaysAgo = 0) =>
        new(
            Guid.Parse(id),
            friendlyName,
            ["internal"],
            DateTimeOffset.UtcNow.AddDays(-createdDaysAgo),
            null,
            null);

    private static void Lists(FakeAuthApiClient authApi, params WebAuthnCredentialResponse[] credentials) =>
        authApi.CredentialsHandler = (_, _) =>
            Task.FromResult<IReadOnlyList<WebAuthnCredentialResponse>>(credentials);

    [Fact]
    public async Task Opening_the_screen_reads_the_account_s_passkeys()
    {
        var h = Build();
        Lists(h.AuthApi, Credential("Pixel 8"));

        await h.Sut.InitializeAsync();

        h.AuthApi.CredentialsCalls.Should().Be(1, "the list must come off the wire, not off a field default");
        h.Sut.Passkeys.Should().ContainSingle();
    }

    [Fact]
    public async Task Each_passkey_is_shown_by_the_name_it_was_registered_under()
    {
        var h = Build();
        Lists(
            h.AuthApi,
            Credential("Pixel 8", "11111111-1111-1111-1111-111111111111", createdDaysAgo: 0),
            Credential("Windows laptop", "44444444-4444-4444-4444-444444444444", createdDaysAgo: 2));

        await h.Sut.InitializeAsync();

        h.Sut.Passkeys.Select(p => p.FriendlyName).Should().Equal(
            "Pixel 8",
            "Windows laptop");
        h.Sut.Passkeys[0].Id.Should().Be(Guid.Parse("11111111-1111-1111-1111-111111111111"));
        h.Sut.Passkeys.Should().NotBeEmpty().And.OnlyContain(
            p => !string.IsNullOrWhiteSpace(p.AddedCaption),
            "the date is formatted HERE, in Core: a XAML converter is trimmed away in Release, and a row that says "
            + "only a name cannot tell two phones with the same model apart");
    }

    [Fact]
    public async Task Adding_a_passkey_puts_it_on_the_list_without_reopening_the_screen()
    {
        var h = Build();
        var registered = new List<WebAuthnCredentialResponse>();
        h.AuthApi.CredentialsHandler = (_, _) =>
            Task.FromResult<IReadOnlyList<WebAuthnCredentialResponse>>([.. registered]);
        await h.Sut.InitializeAsync();
        h.Sut.Passkeys.Should().BeEmpty("the arrangement starts on an account with no passkey");
        registered.Add(Credential("Pixel 8"));

        await h.Sut.AddPasskeyCommand.ExecuteAsync(null);

        h.Sut.Passkeys.Select(p => p.FriendlyName).Should().Equal(["Pixel 8"]);
    }

    [Fact]
    public async Task Adding_a_passkey_re_reads_the_status_so_the_account_stops_reading_as_unprotected()
    {
        var h = Build();
        h.TwoFactorApi.StatusResult = new TotpStatusClientResponse(false, false, null, null, 0);
        await h.Sut.InitializeAsync();
        h.Sut.TwoFactorEnabled.Should().BeFalse();

        h.TwoFactorApi.StatusResult = new TotpStatusClientResponse(false, false, null, null, 10)
        {
            TwoFactorEnabled = true,
            ActivePasskeys = 1,
        };
        await h.Sut.AddPasskeyCommand.ExecuteAsync(null);

        h.TwoFactorApi.StatusCalls.Should().Be(2, "the enrolment changed the account, so the status is read again");
        h.Sut.TwoFactorEnabled.Should().BeTrue();
        h.Sut.ActivePasskeys.Should().Be(1);
        h.Sut.ShowsEnrollAction.Should().BeFalse(
            "a Set-up call to action over the passkey the user has just registered is the reported defect, one tap "
            + "later");
        h.Sut.ShowsDisableAction.Should().BeTrue();
    }

    [Fact]
    public async Task A_passkey_list_that_cannot_be_read_does_not_break_the_rest_of_the_screen()
    {
        var h = Build();
        h.TwoFactorApi.StatusResult = new TotpStatusClientResponse(false, true, DateTimeOffset.UnixEpoch, null, 2)
        {
            TwoFactorEnabled = true,
            ActivePasskeys = 0,
        };
        h.AuthApi.CredentialsHandler = (_, _) => throw new ApiException(503, "webauthn_not_configured");

        var act = async () => await h.Sut.InitializeAsync();

        await act.Should().NotThrowAsync("InitializeAsync is driven from the page's async void OnAppearing");
        h.AuthApi.CredentialsCalls.Should().Be(
            1,
            "anti-vacuity: every clause below also reads this way on a screen that never asks for the list at all");
        h.Sut.StatusKnown.Should().BeTrue();
        h.Sut.StatusSummary.Should().NotBeEmpty();
        h.Sut.RemainingBackupCodes.Should().Be(2);
        h.Sut.ShowsRegenerateAction.Should().BeTrue("two codes left is the warning this account most needs");
        h.Sut.ShowsDisableAction.Should().BeTrue();
        h.Sut.ErrorMessage.Should().BeEmpty(
            "the status read succeeded, so there is nothing to report — an unreadable list is an absent list, not a "
            + "claim about the account");
        h.Sut.Passkeys.Should().BeEmpty();
        h.Sut.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task An_offline_passkey_read_leaves_the_screen_standing_too()
    {
        var h = Build();
        h.AuthApi.CredentialsHandler = (_, _) => throw new HttpRequestException("dns");

        var act = async () => await h.Sut.InitializeAsync();

        await act.Should().NotThrowAsync();
        h.AuthApi.CredentialsCalls.Should().Be(1, "anti-vacuity, as above");
        h.Sut.StatusKnown.Should().BeTrue();
        h.Sut.ErrorMessage.Should().BeEmpty();
    }

    [Fact]
    public async Task An_account_with_no_passkeys_shows_an_empty_list_not_an_error()
    {
        var h = Build();

        await h.Sut.InitializeAsync();

        h.AuthApi.CredentialsCalls.Should().Be(1);
        h.Sut.Passkeys.Should().BeEmpty();
        h.Sut.ErrorMessage.Should().BeEmpty();
        h.Sut.HasPasskeys.Should().BeFalse();
    }

    [Fact]
    public async Task Choosing_this_phone_starts_the_passkey_enrolment()
    {
        var h = Build();

        await h.Sut.ChoosePasskeyCommand.ExecuteAsync(null);

        h.AuthApi.BeginEnrollmentCalls.Should().Be(1, "the chooser row is what starts the enrolment now");
        h.Authenticator.CreateCalls.Should().Be(1, "and the system sheet is the whole of the interaction");
        h.Sut.StatusMessage.Should().Contain("Phone");
        h.Sut.ErrorMessage.Should().BeEmpty();
    }

    [Fact]
    public async Task The_chooser_closes_itself_when_a_passkey_enrolment_is_started_from_it()
    {
        var h = Build();
        await h.Sut.InitializeAsync();
        h.Sut.OpenMethodChooserCommand.Execute(null);
        h.Sut.ShowsChooseMethodStep.Should().BeTrue("the arrangement is a chooser that is really open");

        await h.Sut.ChoosePasskeyCommand.ExecuteAsync(null);

        h.Sut.Step.Should().Be(SecurityScreenStep.Status);
        h.Sut.ShowsChooseMethodStep.Should().BeFalse();
    }

    [Fact]
    public async Task Codes_minted_by_the_enrolment_are_shown()
    {
        var h = Build();
        MintCodes(h.AuthApi, "AAAAA-BBBBB", "CCCCC-DDDDD");

        await h.Sut.AddPasskeyCommand.ExecuteAsync(null);

        h.Sut.Step.Should().Be(
            SecurityScreenStep.SavePasskeyCodes,
            "this response is the ONLY place these codes will ever be readable — the server keeps hashes");
        h.Sut.PasskeyBackupCodes.Should().Equal("AAAAA-BBBBB", "CCCCC-DDDDD");
        h.Sut.PasskeyBackupCodesText.Should().Contain("AAAAA-BBBBB").And.Contain("CCCCC-DDDDD");
        h.Sut.ShowsPasskeyCodesStep.Should().BeTrue();
    }

    [Fact]
    public async Task An_enrolment_that_minted_nothing_shows_no_code_sheet()
    {
        var h = Build();

        await h.Sut.AddPasskeyCommand.ExecuteAsync(null);

        h.Sut.Step.Should().Be(SecurityScreenStep.Status);
        h.Sut.PasskeyBackupCodes.Should().BeEmpty();
        h.Sut.ShowsPasskeyCodesStep.Should().BeFalse();
        h.CodeCarrier.IsPending.Should().BeFalse("an empty set must never be parked");
    }

    [Fact]
    public async Task The_codes_are_parked_so_a_rebuilt_page_still_has_them()
    {
        var carrier = new PasskeyRecoveryCodeState();
        var first = Build(carrier);
        MintCodes(first.AuthApi, "AAAAA-BBBBB", "CCCCC-DDDDD");
        await first.Sut.AddPasskeyCommand.ExecuteAsync(null);

        var rebuilt = Build(carrier);
        await rebuilt.Sut.InitializeAsync();

        rebuilt.Sut.Step.Should().Be(SecurityScreenStep.SavePasskeyCodes);
        rebuilt.Sut.PasskeyBackupCodes.Should().Equal("AAAAA-BBBBB", "CCCCC-DDDDD");
    }

    [Fact]
    public async Task A_rebuilt_page_returns_to_the_codes_even_after_the_switch_was_flipped()
    {
        var carrier = new PasskeyRecoveryCodeState();
        var first = Build(carrier);
        MintCodes(first.AuthApi, "AAAAA-BBBBB", "CCCCC-DDDDD");
        await first.Sut.AddPasskeyCommand.ExecuteAsync(null);
        first.Sut.PasskeyCodesAcknowledged = true;

        var rebuilt = Build(carrier);
        await rebuilt.Sut.InitializeAsync();

        rebuilt.Sut.Step.Should().Be(SecurityScreenStep.SavePasskeyCodes);
        rebuilt.Sut.PasskeyBackupCodes.Should().Equal("AAAAA-BBBBB", "CCCCC-DDDDD");
        rebuilt.Sut.PasskeyCodesAcknowledged.Should().BeTrue("the user is not asked for the same statement twice");
    }

    [Fact]
    public async Task Done_refuses_until_the_user_says_they_saved_the_codes()
    {
        var h = Build();
        MintCodes(h.AuthApi, "AAAAA-BBBBB");
        await h.Sut.AddPasskeyCommand.ExecuteAsync(null);

        h.Sut.DismissPasskeyCodesCommand.Execute(null);

        h.Sut.Step.Should().Be(SecurityScreenStep.SavePasskeyCodes, "the one exit is the acknowledgement");
        h.Sut.ErrorMessage.Should().Be(SecurityViewModel.BackupCodesUnacknowledgedMessage);
        h.Sut.PasskeyBackupCodes.Should().Equal(["AAAAA-BBBBB"]);
    }

    [Fact]
    public async Task Done_sweeps_both_holders_once_the_codes_are_acknowledged()
    {
        var h = Build();
        MintCodes(h.AuthApi, "AAAAA-BBBBB");
        await h.Sut.AddPasskeyCommand.ExecuteAsync(null);
        h.Sut.PasskeyCodesAcknowledged = true;

        h.Sut.DismissPasskeyCodesCommand.Execute(null);

        h.Sut.Step.Should().Be(SecurityScreenStep.Status);
        h.Sut.PasskeyBackupCodes.Should().BeEmpty();
        h.Sut.PasskeyCodesAcknowledged.Should().BeFalse();
        h.CodeCarrier.IsPending.Should().BeFalse("the carrier is the copy that outlives this view-model");
        h.CodeCarrier.BackupCodes.Should().BeEmpty();
    }

    [Fact]
    public async Task The_passkey_sheet_never_touches_the_TOTP_carriers_codes()
    {
        var h = Build();
        MintCodes(h.AuthApi, "AAAAA-BBBBB");

        await h.Sut.AddPasskeyCommand.ExecuteAsync(null);

        h.Sut.BackupCodes.Should().BeEmpty("the TOTP holder is a different set with a different lifetime");
        h.Sut.BackupCodesAcknowledged.Should().BeFalse();
    }
}
