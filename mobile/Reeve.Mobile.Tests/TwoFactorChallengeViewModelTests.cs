using AwesomeAssertions;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Navigation;
using Reeve.Mobile.Core.Services;
using Reeve.Mobile.Core.ViewModels;

namespace Reeve.Mobile.Tests;

public sealed class TwoFactorChallengeViewModelTests
{
    private const string ChallengeToken = "challenge-token-abc123";

    private sealed record Harness(
        TwoFactorChallengeViewModel Sut,
        FakeAuthApiClient Api,
        FakeCookieSessionStore Cookies,
        FakeNavigator Navigator,
        SessionService Session,
        TwoFactorChallengeState State,
        ChallengeBinding Binding,
        FakeBootstrapPasswordFlowState BootstrapFlow,
        string? MintedVerifier,
        List<EventArgs> SessionRaises);

    private static Harness Build(IReadOnlyList<string>? methods = null, bool park = true)
    {
        var cookies = new FakeCookieSessionStore();
        var api = new FakeAuthApiClient();
        var binding = new ChallengeBinding();
        var session = new SessionService(api, new FakeApiConfigurationStore(), cookies, binding);
        var navigator = new FakeNavigator();
        var state = new TwoFactorChallengeState();
        var bootstrapFlow = new FakeBootstrapPasswordFlowState();
        string? mintedVerifier = null;
        if (park)
        {
            state.Begin(
                ChallengeToken,
                methods ?? [TwoFactorChallengeState.TotpMethod, TwoFactorChallengeState.BackupCodeMethod]);

            mintedVerifier = binding.Mint();
        }

        var raises = new List<EventArgs>();
        session.SessionChanged += (_, e) => raises.Add(e);

        var passkeyLogin = new PasskeyLoginCoordinator(session, new FakePasskeyAuthenticator());

        return new Harness(
            new TwoFactorChallengeViewModel(session, navigator, state, binding, bootstrapFlow, passkeyLogin),
            api,
            cookies,
            navigator,
            session,
            state,
            binding,
            bootstrapFlow,
            mintedVerifier,
            raises);
    }

    [Fact]
    public void Initialize_offers_a_choice_when_the_server_listed_more_than_one_method_this_app_can_finish()
    {
        var h = Build([TwoFactorChallengeState.TotpMethod, TwoFactorChallengeState.BackupCodeMethod]);

        h.Sut.Initialize();

        h.Sut.ShowsMethodChooser.Should().BeTrue();
        h.Sut.ShowsCodeEntry.Should().BeFalse("the code field waits until the user has picked a factor");
        h.Sut.IsSpent.Should().BeFalse();
        h.Sut.ErrorMessage.Should().BeEmpty();
    }

    [Fact]
    public void Initialize_skips_the_chooser_when_the_server_listed_one_method()
    {
        var h = Build([TwoFactorChallengeState.TotpMethod]);

        h.Sut.Initialize();

        h.Sut.ShowsMethodChooser.Should().BeFalse();
        h.Sut.ShowsTotpEntry.Should().BeTrue();
        h.Sut.ShowsBackupCodeEntry.Should().BeFalse();
        h.Sut.ShowsMethodSwitch.Should().BeFalse("there is no other factor to switch to");
    }

    [Fact]
    public void Initialize_goes_straight_to_backup_codes_when_that_is_the_only_method_offered()
    {
        var h = Build([TwoFactorChallengeState.BackupCodeMethod]);

        h.Sut.Initialize();

        h.Sut.ShowsMethodChooser.Should().BeFalse();
        h.Sut.ShowsBackupCodeEntry.Should().BeTrue();
        h.Sut.ShowsTotpEntry.Should().BeFalse();
    }

    [Fact]
    public void Initialize_skips_the_chooser_when_the_only_other_offered_factor_is_a_security_key()
    {
        var h = Build([TwoFactorChallengeState.TotpMethod, TwoFactorChallengeState.WebAuthnMethod]);

        h.Sut.Initialize();

        h.Sut.CanUsePasskey.Should().BeTrue("the passkey is on offer beside the code field, not behind a chooser");
        h.Sut.ShowsMethodChooser.Should().BeFalse();
        h.Sut.ShowsTotpEntry.Should().BeTrue();
        h.Sut.ShowsMethodSwitch.Should().BeFalse();
        h.Sut.IsSpent.Should().BeFalse();
    }

    [Fact]
    public void Initialize_keeps_the_chooser_for_the_two_code_factors_with_a_security_key_alongside_them()
    {
        var h = Build([
            TwoFactorChallengeState.TotpMethod,
            TwoFactorChallengeState.WebAuthnMethod,
            TwoFactorChallengeState.BackupCodeMethod]);

        h.Sut.Initialize();

        h.Sut.ShowsMethodChooser.Should().BeTrue(
            "two of the three offered factors can be finished here, so there is still a choice to make");
        h.Sut.IsSpent.Should().BeFalse();
    }

    [Fact]
    public void Initialize_offers_the_security_key_when_it_is_the_only_factor_the_server_listed()
    {
        var h = Build([TwoFactorChallengeState.WebAuthnMethod]);

        h.Sut.Initialize();

        h.Sut.IsSpent.Should().BeFalse();
        h.Sut.CanUsePasskey.Should().BeTrue();
        h.Sut.ShowsCodeEntry.Should().BeFalse("there is still no code to type for this account");
        h.Sut.ShowsMethodChooser.Should().BeFalse();
        h.Sut.ErrorMessage.Should().BeEmpty();
        h.State.IsPending.Should().BeTrue("the challenge the passkey is about to answer must still be parked");
        h.Binding.Verifier.Should().Be(
            h.MintedVerifier, "the verifier is what authorises the assertion; dropping it here would 401 it");
    }

    [Fact]
    public void Initialize_stops_honestly_when_nothing_the_server_listed_can_be_finished_here()
    {
        var h = Build(["sms"]);

        h.Sut.Initialize();

        h.Sut.IsSpent.Should().BeTrue();
        h.Sut.CanUsePasskey.Should().BeFalse();
        h.Sut.ShowsCodeEntry.Should().BeFalse();
        h.Sut.ShowsMethodChooser.Should().BeFalse();
        h.Sut.ErrorMessage.Should().Be(TwoFactorChallengeViewModel.UnsupportedMethodMessage);
        h.State.IsPending.Should().BeFalse("a challenge this screen cannot finish is not left parked behind it");
    }

    [Fact]
    public void A_challenge_this_screen_cannot_finish_discards_the_binding_verifier_the_login_minted()
    {
        var h = Build(["sms"]);
        h.MintedVerifier.Should().NotBeNullOrEmpty("the harness mints where SessionService.LoginAsync does");
        h.Binding.Verifier.Should().Be(h.MintedVerifier);

        h.Sut.Initialize();

        h.Binding.Verifier.Should().BeNull(
            "the token and the verifier are two halves of one authority and are dropped together");
    }

    [Fact]
    public void Initialize_stops_honestly_when_no_challenge_is_parked()
    {
        var h = Build(park: false);

        h.Sut.Initialize();

        h.Sut.IsSpent.Should().BeTrue();
        h.Sut.ShowsCodeEntry.Should().BeFalse();
        h.Sut.ErrorMessage.Should().Be(TwoFactorChallengeViewModel.MissingChallengeMessage);
    }

    [Fact]
    public void Initialize_is_idempotent_so_a_returning_screen_does_not_lose_what_it_was_showing()
    {
        var h = Build([TwoFactorChallengeState.TotpMethod, TwoFactorChallengeState.BackupCodeMethod]);
        h.Sut.Initialize();
        h.Sut.ChooseTotpCommand.Execute(null);
        h.Sut.TotpCode = "123";

        h.Sut.Initialize();

        h.Sut.TotpCode.Should().Be("123");
        h.Sut.ShowsMethodChooser.Should().BeFalse("the user already picked a factor");
        h.Sut.ShowsTotpEntry.Should().BeTrue();
    }

    [Fact]
    public void Re_entering_a_spent_screen_keeps_the_message_that_explains_why_it_is_spent()
    {
        var h = Build(["sms"]);
        h.Sut.Initialize();

        h.Sut.Initialize();

        h.Sut.ErrorMessage.Should().Be(TwoFactorChallengeViewModel.UnsupportedMethodMessage);
        h.Sut.IsSpent.Should().BeTrue();
    }

    [Fact]
    public void Choosing_the_backup_code_dismisses_the_chooser_and_shows_the_backup_field()
    {
        var h = Build();
        h.Sut.Initialize();

        h.Sut.ChooseBackupCodeCommand.Execute(null);

        h.Sut.ShowsMethodChooser.Should().BeFalse();
        h.Sut.ShowsBackupCodeEntry.Should().BeTrue();
        h.Sut.ShowsTotpEntry.Should().BeFalse();
        h.Sut.ShowsMethodSwitch.Should().BeTrue("the authenticator app is still on offer");
        h.Sut.MethodSwitchLabel.Should().Be(TwoFactorChallengeViewModel.UseTotpActionLabel);
    }

    [Fact]
    public void Choosing_the_authenticator_app_dismisses_the_chooser_and_shows_the_code_field()
    {
        var h = Build();
        h.Sut.Initialize();

        h.Sut.ChooseTotpCommand.Execute(null);

        h.Sut.ShowsMethodChooser.Should().BeFalse();
        h.Sut.ShowsTotpEntry.Should().BeTrue();
        h.Sut.MethodSwitchLabel.Should().Be(TwoFactorChallengeViewModel.UseBackupCodeActionLabel);
    }

    [Fact]
    public void Switching_factor_clears_the_half_typed_code_and_the_error_it_produced()
    {
        var h = Build();
        h.Sut.Initialize();
        h.Sut.ChooseTotpCommand.Execute(null);
        h.Sut.TotpCode = "1234";
        h.Sut.BackupCode = "AAAAA-BBBBB";
        h.Sut.ErrorMessage = TwoFactorChallengeViewModel.WrongCodeMessage;

        h.Sut.SwitchMethodCommand.Execute(null);

        h.Sut.ShowsBackupCodeEntry.Should().BeTrue();
        h.Sut.TotpCode.Should().BeEmpty();
        h.Sut.BackupCode.Should().BeEmpty();
        h.Sut.ErrorMessage.Should().BeEmpty();
    }

    [Fact]
    public void A_spent_challenge_offers_nothing_to_choose_or_switch()
    {
        var h = Build(["sms"]);

        h.Sut.Initialize();

        h.Sut.ShowsMethodSwitch.Should().BeFalse();
        h.Sut.ShowsCodeEntry.Should().BeFalse();
        h.Sut.Prompt.Should().BeEmpty(
            "a prompt to type a code the screen will not accept contradicts the message beside it");
    }

    [Fact]
    public async Task A_correct_authenticator_code_signs_in_persists_the_session_and_lands_on_home()
    {
        Reeve.Contracts.TotpLoginVerifyRequest? sent = null;
        var h = Build([TwoFactorChallengeState.TotpMethod]);
        h.Api.VerifyTwoFactorHandler = (_, request, _) =>
        {
            sent = request;
            return Task.FromResult(new Reeve.Contracts.LoginClientResponse(false, false, null, TestData.DefaultUser, null));
        };
        h.Sut.Initialize();
        h.Sut.TotpCode = "123456";

        await h.Sut.SubmitCommand.ExecuteAsync(null);

        sent!.ChallengeToken.Should().Be(ChallengeToken, "the parked challenge is what the code is verified against");
        sent.Totp.Should().Be("123456");
        sent.BackupCode.Should().BeNull();
        sent.BindingVerifier.Should().Be(
            h.MintedVerifier,
            "the challenge is redeemable only by the client that minted the verifier it was bound to. "
            + "A request without it is answered with a 401 challenge_expired, which this "
            + "screen renders as 'this sign-in request expired'; that reads as correct behaviour, "
            + "so the verifier has to be asserted here");

        h.Session.IsAuthenticated.Should().BeTrue();
        h.Session.CurrentUser!.UserName.Should().Be("alex");
        h.Cookies.HasPersistedCookie.Should().BeTrue(
            "the verified response carried Set-Cookie: rv_session, and a session that is not persisted does not "
            + "survive the next cold start");
        h.Navigator.LastRoute.Should().Be("home");
        h.State.IsPending.Should().BeFalse("a consumed challenge must not be left parked behind the screen");
        h.Binding.Verifier.Should().BeNull(
            "and neither must its verifier — the challenge was consumed server-side, so SessionService dropped "
            + "it as the token and the verifier are two halves of one spent authority");
        h.Sut.IsBusy.Should().BeFalse();
        h.Sut.ErrorMessage.Should().BeEmpty();
        h.SessionRaises.Should().ContainSingle().Which.Should().BeOfType<SessionChangedEventArgs>()
            .Which.IsAuthoritativeTeardown.Should().BeFalse(
                "a session appearing is never a teardown — flagging it would run the destructive external-surface "
                + "scrub behind a successful sign-in");
    }

    [Fact]
    public async Task A_correct_backup_code_signs_in()
    {
        Reeve.Contracts.TotpLoginVerifyRequest? sent = null;
        var h = Build();
        h.Api.VerifyTwoFactorHandler = (_, request, _) =>
        {
            sent = request;
            return Task.FromResult(new Reeve.Contracts.LoginClientResponse(false, false, null, TestData.DefaultUser, null));
        };
        h.Sut.Initialize();
        h.Sut.ChooseBackupCodeCommand.Execute(null);
        h.Sut.BackupCode = "ABCDE-FGHIJ";

        await h.Sut.SubmitCommand.ExecuteAsync(null);

        sent!.BackupCode.Should().Be("ABCDE-FGHIJ");
        sent.Totp.Should().BeNull();
        h.Session.IsAuthenticated.Should().BeTrue();
        h.Cookies.HasPersistedCookie.Should().BeTrue();
        h.Navigator.LastRoute.Should().Be("home");
    }

    private static Reeve.Contracts.CurrentUserResponse BootstrapUser => new(
        Guid.Parse("11111111-1111-1111-1111-111111111111"),
        "alex",
        "Alex",
        "alex@example.com",
        true,
        ["Member"],
        ["devices.view"]);

    [Fact]
    public async Task A_verified_second_factor_that_still_owes_a_password_change_does_not_land_on_home()
    {
        var h = Build([TwoFactorChallengeState.TotpMethod]);
        h.Api.VerifyTwoFactorHandler = (_, _, _) => Task.FromResult(
            new Reeve.Contracts.LoginClientResponse(true, false, null, BootstrapUser, null));
        h.Sut.Initialize();
        h.Sut.TotpCode = "123456";

        await h.Sut.SubmitCommand.ExecuteAsync(null);

        h.Navigator.LastRoute.Should().Be(
            "change-password",
            "a second factor is not a way past the forced rotation every user without one is made to do — "
            + "LoginViewModel routes exactly this flag to exactly this screen");

        h.BootstrapFlow.IsPending.Should().BeTrue(
            "LoginViewModel calls Begin() before it navigates, and the change-password screen refuses to submit "
            + "without it");
        h.BootstrapFlow.CurrentPassword.Should().BeEmpty(
            "the login form cleared the typed password before pushing this modal and this screen deliberately "
            + "never receives it, so the form arrives blank and the user retypes it — the one thing about "
            + "LoginViewModel's hand-over that is NOT mirrored, because mirroring it would mean parking a "
            + "password in a singleton to survive the hand-over");

        h.State.IsPending.Should().BeFalse("the challenge was consumed — leaving it parked survives the screen");
        h.Binding.Verifier.Should().BeNull("and its verifier goes with it, as on every other terminal exit");
        h.Sut.TotpCode.Should().BeEmpty();
        h.Sut.IsBusy.Should().BeFalse();
        h.Sut.ErrorMessage.Should().BeEmpty("nothing failed — the code was right");
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task The_rotation_hand_over_spends_the_challenge_like_every_other_terminal_exit(
        bool topLevelFlag,
        bool userFlag)
    {
        var h = Build([TwoFactorChallengeState.TotpMethod]);
        var user = userFlag ? BootstrapUser : TestData.DefaultUser;
        h.Api.VerifyTwoFactorHandler = (_, _, _) => Task.FromResult(
            new Reeve.Contracts.LoginClientResponse(topLevelFlag, false, null, user, null));
        h.Sut.Initialize();
        h.Sut.TotpCode = "123456";

        await h.Sut.SubmitCommand.ExecuteAsync(null);

        h.Navigator.LastRoute.Should().Be("change-password", "the arrangement is the rotation hand-over");
        h.Sut.IsSpent.Should().BeTrue(
            "the server answered and consumed the challenge — this is as terminal as an expiry, and every other "
            + "terminal exit says so");
        h.Sut.ShowsCodeEntry.Should().BeFalse("there is no code left to type against a spent challenge");
        h.Sut.ShowsTotpEntry.Should().BeFalse();
        h.Sut.ShowsMethodSwitch.Should().BeFalse("swapping factors on a consumed challenge is not on offer");
        h.Sut.Prompt.Should().BeEmpty("an instruction to type a code the screen will refuse contradicts itself");
        h.Sut.ErrorMessage.Should().BeEmpty(
            "spent is not failed: the code was RIGHT, and the label this screen explains itself through is "
            + "painted in the fault colour — MissingChallengeMessage, which a re-tap must not produce here, would "
            + "tell somebody the server has already signed in that their sign-in is gone");

        h.State.IsPending.Should().BeFalse();
        h.Binding.Verifier.Should().BeNull();
        h.BootstrapFlow.IsPending.Should().BeTrue("the change-password screen still refuses to submit without it");
    }

    [Fact]
    public async Task A_password_change_answer_that_carries_no_user_still_reaches_the_change_password_screen()
    {
        var h = Build([TwoFactorChallengeState.TotpMethod]);
        h.Api.VerifyTwoFactorHandler = (_, _, _) => Task.FromResult(
            new Reeve.Contracts.LoginClientResponse(true, false, null, null, null));
        h.Sut.Initialize();
        h.Sut.TotpCode = "123456";

        await h.Sut.SubmitCommand.ExecuteAsync(null);

        h.Navigator.LastRoute.Should().Be("change-password");
        h.BootstrapFlow.IsPending.Should().BeTrue();
        h.Sut.ErrorMessage.Should().BeEmpty();
        h.Session.IsAuthenticated.Should().BeFalse(
            "this shape carries no session and SessionService did not persist one — the rotation is what issues it");
        h.Binding.Verifier.Should().BeNull(
            "SessionService only drops the verifier when a User came back, so on THIS shape the screen has to — "
            + "the server answered, so the challenge is spent either way");
    }

    [Fact]
    public async Task A_verified_second_factor_owing_a_rotation_is_routed_by_the_users_own_flag()
    {
        var h = Build([TwoFactorChallengeState.TotpMethod]);
        h.Api.VerifyTwoFactorHandler = (_, _, _) => Task.FromResult(
            new Reeve.Contracts.LoginClientResponse(false, false, null, BootstrapUser, null));
        h.Sut.Initialize();
        h.Sut.TotpCode = "123456";

        await h.Sut.SubmitCommand.ExecuteAsync(null);

        h.Navigator.LastRoute.Should().Be(
            "change-password",
            "the payload's own user says the rotation is still owed, and a hard-coded false beside it does not "
            + "overrule the account's actual state");

        h.BootstrapFlow.IsPending.Should().BeTrue(
            "the change-password screen refuses to submit unless the flow was opened before the hand-over");
        h.BootstrapFlow.CurrentPassword.Should().BeEmpty(
            "this screen never had the password — the login form cleared it before pushing the modal");

        h.Session.IsAuthenticated.Should().BeTrue();

        h.State.IsPending.Should().BeFalse("the challenge was consumed — leaving it parked survives the screen");
        h.Binding.Verifier.Should().BeNull("and its verifier goes with it, as on every other terminal exit");
        h.Sut.TotpCode.Should().BeEmpty();
        h.Sut.IsBusy.Should().BeFalse();
        h.Sut.ErrorMessage.Should().BeEmpty("nothing failed — the code was right");
    }

    [Fact]
    public async Task A_verified_second_factor_that_owes_nothing_does_not_open_the_bootstrap_flow()
    {
        var h = Build([TwoFactorChallengeState.TotpMethod]);
        h.Api.VerifyTwoFactorHandler = (_, _, _) => Task.FromResult(
            new Reeve.Contracts.LoginClientResponse(false, false, null, TestData.DefaultUser, null));
        h.Sut.Initialize();
        h.Sut.TotpCode = "123456";

        await h.Sut.SubmitCommand.ExecuteAsync(null);

        h.Navigator.LastRoute.Should().Be("home");
        h.BootstrapFlow.IsPending.Should().BeFalse(
            "nothing demanded a rotation, and a flow left open here would strand the next sign-in on a form the "
            + "user has no reason to fill in");
        h.BootstrapFlow.CurrentPassword.Should().BeNull();
    }

    [Fact]
    public async Task A_password_change_answer_that_arrives_after_the_user_backed_out_drives_nowhere()
    {
        var h = Build([TwoFactorChallengeState.TotpMethod]);
        h.Api.VerifyTwoFactorHandler = (_, _, _) =>
        {
            h.State.Clear();
            return Task.FromResult(new Reeve.Contracts.LoginClientResponse(true, false, null, null, null));
        };
        h.Sut.Initialize();
        h.Sut.TotpCode = "123456";

        await h.Sut.SubmitCommand.ExecuteAsync(null);

        h.Navigator.LastRoute.Should().BeNull();
        h.BootstrapFlow.IsPending.Should().BeFalse("no flow is opened behind a screen the user has left");
    }

    [Fact]
    public async Task Codes_are_trimmed_before_they_are_sent()
    {
        Reeve.Contracts.TotpLoginVerifyRequest? sent = null;
        var h = Build([TwoFactorChallengeState.TotpMethod]);
        h.Api.VerifyTwoFactorHandler = (_, request, _) =>
        {
            sent = request;
            return Task.FromResult(new Reeve.Contracts.LoginClientResponse(false, false, null, TestData.DefaultUser, null));
        };
        h.Sut.Initialize();
        h.Sut.TotpCode = " 123456 ";

        await h.Sut.SubmitCommand.ExecuteAsync(null);

        sent!.Totp.Should().Be("123456");
    }

    [Fact]
    public async Task Backup_codes_are_trimmed_before_they_are_sent()
    {
        Reeve.Contracts.TotpLoginVerifyRequest? sent = null;
        var h = Build();
        h.Api.VerifyTwoFactorHandler = (_, request, _) =>
        {
            sent = request;
            return Task.FromResult(new Reeve.Contracts.LoginClientResponse(false, false, null, TestData.DefaultUser, null));
        };
        h.Sut.Initialize();
        h.Sut.ChooseBackupCodeCommand.Execute(null);
        h.Sut.BackupCode = " ABCDE-FGHIJ ";

        await h.Sut.SubmitCommand.ExecuteAsync(null);

        sent!.BackupCode.Should().Be("ABCDE-FGHIJ");
    }

    [Fact]
    public async Task An_incomplete_authenticator_code_never_reaches_the_server()
    {
        var calls = 0;
        var h = Build([TwoFactorChallengeState.TotpMethod]);
        h.Api.VerifyTwoFactorHandler = (_, _, _) =>
        {
            calls++;
            return Task.FromResult(new Reeve.Contracts.LoginClientResponse(false, false, null, TestData.DefaultUser, null));
        };
        h.Sut.Initialize();
        h.Sut.TotpCode = "12345";

        await h.Sut.SubmitCommand.ExecuteAsync(null);

        calls.Should().Be(0);
        h.Sut.ErrorMessage.Should().Be(TwoFactorChallengeViewModel.TotpIncompleteMessage);
        h.Sut.IsSpent.Should().BeFalse("nothing was spent, so the challenge is still good");
        h.State.IsPending.Should().BeTrue();
    }

    [Fact]
    public async Task An_empty_backup_code_never_reaches_the_server()
    {
        var calls = 0;
        var h = Build();
        h.Api.VerifyTwoFactorHandler = (_, _, _) =>
        {
            calls++;
            return Task.FromResult(new Reeve.Contracts.LoginClientResponse(false, false, null, TestData.DefaultUser, null));
        };
        h.Sut.Initialize();
        h.Sut.ChooseBackupCodeCommand.Execute(null);

        await h.Sut.SubmitCommand.ExecuteAsync(null);

        calls.Should().Be(0);
        h.Sut.ErrorMessage.Should().Be(TwoFactorChallengeViewModel.BackupCodeRequiredMessage);
    }

    [Fact]
    public async Task A_two_hundred_that_carries_no_user_is_not_treated_as_a_sign_in()
    {
        var h = Build([TwoFactorChallengeState.TotpMethod]);
        h.Api.VerifyTwoFactorHandler = (_, _, _) => Task.FromResult(
            new Reeve.Contracts.LoginClientResponse(false, true, "another-challenge", null, ["totp"]));
        h.Sut.Initialize();
        h.Sut.TotpCode = "123456";

        await h.Sut.SubmitCommand.ExecuteAsync(null);

        h.Session.IsAuthenticated.Should().BeFalse();
        h.Navigator.LastRoute.Should().BeNull();
        h.Sut.ErrorMessage.Should().Be(TwoFactorChallengeViewModel.VerificationFailedMessage);
    }

    [Fact]
    public async Task A_second_tap_while_a_verification_is_in_flight_does_not_send_a_second_attempt()
    {
        var calls = 0;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var h = Build([TwoFactorChallengeState.TotpMethod]);
        h.Api.VerifyTwoFactorHandler = async (_, _, _) =>
        {
            calls++;
            await release.Task;
            return new Reeve.Contracts.LoginClientResponse(false, false, null, TestData.DefaultUser, null);
        };
        h.Sut.Initialize();
        h.Sut.TotpCode = "123456";

        var first = h.Sut.SubmitCommand.ExecuteAsync(null);
        h.Sut.IsBusy.Should().BeTrue("the screen must show the request is in flight");

        var second = h.Sut.SubmitCommand.ExecuteAsync(null);
        calls.Should().Be(1);

        release.SetResult();
        await first;
        await second;
        h.Sut.IsBusy.Should().BeFalse();
    }

    private static Harness BuildRejecting(int statusCode, string detail, IReadOnlyList<string>? methods = null)
    {
        var h = Build(methods ?? [TwoFactorChallengeState.TotpMethod]);
        h.Api.VerifyTwoFactorHandler = (_, _, _) => throw new ApiException(statusCode, detail);
        h.Sut.Initialize();
        h.Sut.TotpCode = "123456";
        return h;
    }

    [Fact]
    public async Task A_wrong_code_says_so_and_leaves_the_challenge_usable()
    {
        var h = BuildRejecting(401, "wrong_code");

        await h.Sut.SubmitCommand.ExecuteAsync(null);

        h.Sut.ErrorMessage.Should().Be(TwoFactorChallengeViewModel.WrongCodeMessage);
        h.Sut.IsSpent.Should().BeFalse();
        h.Sut.ShowsCodeEntry.Should().BeTrue("the user has attempts left and must be able to use them");
        h.State.IsPending.Should().BeTrue("the challenge the server kept is the challenge the screen keeps");
        h.Binding.Verifier.Should().Be(
            h.MintedVerifier,
            "the half that is easy to get backwards: a RETRYABLE rejection must leave the verifier alone. "
            + "Clearing it here would make the very next attempt — the one this screen is inviting — come back "
            + "401 challenge_expired, so a user who simply mistyped once would be told their sign-in request "
            + "expired and could never get past it");
        h.Session.IsAuthenticated.Should().BeFalse();
        h.Cookies.PersistCalls.Should().Be(0);
        h.Cookies.ClearCalls.Should().Be(0);
        h.SessionRaises.Should().BeEmpty("a mistyped digit is not a session transition of any kind");
        h.Navigator.LastRoute.Should().BeNull();
        h.Sut.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task A_wrong_code_leaves_the_typed_code_where_the_user_can_correct_it()
    {
        var h = BuildRejecting(401, "wrong_code");

        await h.Sut.SubmitCommand.ExecuteAsync(null);

        h.Sut.TotpCode.Should().Be("123456", "the user retypes one digit, not all six");
        h.Sut.ShowsMethodSwitch.Should().BeFalse("this challenge listed only the authenticator app");
    }

    [Fact]
    public async Task An_unknown_backup_code_says_so_and_leaves_the_challenge_usable()
    {
        var h = Build();
        h.Api.VerifyTwoFactorHandler = (_, _, _) => throw new ApiException(401, "unknown_or_used_backup_code");
        h.Sut.Initialize();
        h.Sut.ChooseBackupCodeCommand.Execute(null);
        h.Sut.BackupCode = "ABCDE-FGHIJ";

        await h.Sut.SubmitCommand.ExecuteAsync(null);

        h.Sut.ErrorMessage.Should().Be(TwoFactorChallengeViewModel.UnknownBackupCodeMessage);
        h.Sut.IsSpent.Should().BeFalse();
        h.Sut.ShowsBackupCodeEntry.Should().BeTrue();
        h.Binding.Verifier.Should().Be(h.MintedVerifier, "retryable, so the verifier the retry needs stays");
    }

    [Fact]
    public async Task An_expired_challenge_is_spent_and_cannot_be_retried()
    {
        var h = BuildRejecting(401, "challenge_expired");

        await h.Sut.SubmitCommand.ExecuteAsync(null);

        h.Sut.ErrorMessage.Should().Be(TwoFactorChallengeViewModel.ExpiredMessage);
        h.Sut.IsSpent.Should().BeTrue();
        h.Sut.ShowsCodeEntry.Should().BeFalse("there is nothing left to submit against");
        h.State.IsPending.Should().BeFalse();
        h.Binding.Verifier.Should().BeNull(
            "terminal, so the verifier goes with the token — the two are one authority and neither outlives the "
            + "challenge they belong to");
        h.Sut.TotpCode.Should().BeEmpty("a stale code must not sit in a field the user could tap Verify beside");

        h.Navigator.LastRoute.Should().BeNull(
            "the message is the whole point of telling challenge_expired apart from wrong_code, and an automatic "
            + "navigation would throw it away one frame after showing it");
        h.Sut.ShowsMethodSwitch.Should().BeFalse("Back to sign in is the only thing left to do");
    }

    [Fact]
    public async Task An_expired_challenge_is_spent_even_when_the_account_had_a_second_usable_factor()
    {
        var h = BuildRejecting(
            401,
            "challenge_expired",
            [TwoFactorChallengeState.TotpMethod, TwoFactorChallengeState.BackupCodeMethod]);
        h.Sut.ChooseTotpCommand.Execute(null);
        h.Sut.TotpCode = "123456";
        h.Sut.ShowsMethodSwitch.Should().BeTrue("the backup code is on offer until the challenge dies");

        await h.Sut.SubmitCommand.ExecuteAsync(null);

        h.Sut.IsSpent.Should().BeTrue();
        h.Sut.ShowsMethodSwitch.Should().BeFalse("Back to sign in is the only thing left to do");
        h.Sut.ErrorMessage.Should().Be(TwoFactorChallengeViewModel.ExpiredMessage);
    }

    [Fact]
    public async Task A_rate_limited_challenge_is_spent_and_cannot_be_retried()
    {
        var h = BuildRejecting(429, "rate_limited");

        await h.Sut.SubmitCommand.ExecuteAsync(null);

        h.Sut.ErrorMessage.Should().Be(TwoFactorChallengeViewModel.RateLimitedMessage);
        h.Sut.IsSpent.Should().BeTrue();
        h.Sut.ShowsCodeEntry.Should().BeFalse();
        h.State.IsPending.Should().BeFalse();
        h.Binding.Verifier.Should().BeNull("terminal, so the verifier goes with the token");
        h.Navigator.LastRoute.Should().BeNull("same deviation, same reason as the expiry case above");
        h.Sut.ShowsMethodSwitch.Should().BeFalse("Back to sign in is the only thing left to do");
    }

    [Fact]
    public async Task A_spent_challenge_cannot_be_submitted_again()
    {
        var calls = 0;
        var h = Build([TwoFactorChallengeState.TotpMethod]);
        h.Api.VerifyTwoFactorHandler = (_, _, _) =>
        {
            calls++;
            throw new ApiException(401, "challenge_expired");
        };
        h.Sut.Initialize();
        h.Sut.TotpCode = "123456";
        await h.Sut.SubmitCommand.ExecuteAsync(null);

        h.Sut.TotpCode = "654321";
        await h.Sut.SubmitCommand.ExecuteAsync(null);

        calls.Should().Be(1);
        h.Sut.ErrorMessage.Should().Be(
            TwoFactorChallengeViewModel.ExpiredMessage,
            "the original explanation must survive the second tap rather than be replaced by a fresher-looking one");
    }

    [Fact]
    public async Task A_rate_limit_whose_body_carries_no_code_is_still_terminal()
    {
        var h = BuildRejecting(429, "Too Many Requests");

        await h.Sut.SubmitCommand.ExecuteAsync(null);

        h.Sut.IsSpent.Should().BeTrue();
        h.Sut.ErrorMessage.Should().Be(TwoFactorChallengeViewModel.RateLimitedMessage);
        h.Binding.Verifier.Should().BeNull("terminal by status, and the verifier goes with the token either way");
    }

    [Fact]
    public async Task A_wrong_code_answered_with_a_401_is_not_read_as_the_expiry_that_shares_its_status()
    {
        var wrong = BuildRejecting(401, "wrong_code");
        var expired = BuildRejecting(401, "challenge_expired");

        await wrong.Sut.SubmitCommand.ExecuteAsync(null);
        await expired.Sut.SubmitCommand.ExecuteAsync(null);

        wrong.Sut.IsSpent.Should().BeFalse();
        expired.Sut.IsSpent.Should().BeTrue();
        wrong.Sut.ErrorMessage.Should().NotBe(
            expired.Sut.ErrorMessage,
            "two 401s that mean opposite things must not read the same on screen");
    }

    [Fact]
    public async Task An_unrecognised_server_error_is_reported_without_claiming_the_code_was_wrong()
    {
        var h = BuildRejecting(500, "Internal Server Error");

        await h.Sut.SubmitCommand.ExecuteAsync(null);

        h.Sut.ErrorMessage.Should().Be(TwoFactorChallengeViewModel.VerificationFailedMessage);
        h.Sut.IsSpent.Should().BeFalse("nothing said the challenge is gone, so it stays usable");
        h.Binding.Verifier.Should().Be(h.MintedVerifier, "and so does the verifier bound to it");
    }

    [Fact]
    public async Task An_unreachable_server_says_so_and_leaves_the_challenge_usable()
    {
        var h = Build([TwoFactorChallengeState.TotpMethod]);
        h.Api.VerifyTwoFactorHandler = (_, _, _) => throw new HttpRequestException("no network");
        h.Sut.Initialize();
        h.Sut.TotpCode = "123456";

        await h.Sut.SubmitCommand.ExecuteAsync(null);

        h.Sut.ErrorMessage.Should().Be(TwoFactorChallengeViewModel.UnreachableMessage);
        h.Sut.IsSpent.Should().BeFalse(
            "a request that never reached the server did not consume an attempt, and the code may be good");
        h.State.IsPending.Should().BeTrue();
        h.Binding.Verifier.Should().Be(
            h.MintedVerifier,
            "the challenge and its binding both outlive a request that never arrived — the retry, once the "
            + "network is back, is the same attempt against the same challenge");
        h.Sut.IsBusy.Should().BeFalse("the screen must not stay stuck showing a request that has already failed");
    }

    [Fact]
    public async Task A_transport_failure_does_not_put_the_exception_text_on_a_sign_in_screen()
    {
        var h = Build([TwoFactorChallengeState.TotpMethod]);
        h.Api.VerifyTwoFactorHandler = (_, _, _) =>
            throw new HttpRequestException("No such host is known (reeve-internal.corp.example:8443)");
        h.Sut.Initialize();
        h.Sut.TotpCode = "123456";

        await h.Sut.SubmitCommand.ExecuteAsync(null);

        h.Sut.ErrorMessage.Should().Be(TwoFactorChallengeViewModel.UnreachableMessage);
        h.Sut.ErrorMessage.Should().NotContain("reeve-internal");
    }

    [Fact]
    public async Task Cancelling_returns_to_sign_in_and_leaves_no_session_no_cookie_and_no_teardown()
    {
        var h = Build();
        h.Sut.Initialize();
        h.Sut.ChooseTotpCommand.Execute(null);
        h.Sut.TotpCode = "1234";

        await h.Sut.CancelCommand.ExecuteAsync(null);

        h.Navigator.LastRoute.Should().Be("login");
        h.State.IsPending.Should().BeFalse("an abandoned challenge must not be waiting for the next screen");
        h.State.ChallengeToken.Should().BeNull();
        h.Binding.Verifier.Should().BeNull(
            "the abandoned challenge's verifier must not outlive it either. A verifier that survives a "
            + "cancel is a bearer credential the process keeps for no reason, and the next sign-in would then "
            + "depend on the mint overwriting it rather than on this screen having cleaned up after itself");
        h.Session.IsAuthenticated.Should().BeFalse();
        h.Cookies.PersistCalls.Should().Be(0, "no session was ever established, so nothing can have been written");
        h.Cookies.ClearCalls.Should().Be(
            0,
            "and nothing may be purged either — the cookie store is shared, and a purge here is the tail end of a "
            + "teardown that has no session to tear down");
        h.SessionRaises.Should().BeEmpty(
            "an authoritative teardown would fan the destructive external-surface scrub out over the PREVIOUS "
            + "user's shortcuts, tiles, widgets and offline cache, for a session that never existed");
    }

    [Fact]
    public async Task Cancelling_does_not_tear_down_the_session_of_whoever_was_signed_in_last()
    {
        var h = Build(park: false);
        await h.Session.LoginAsync("previous-user", "correct horse battery staple");
        h.Session.IsAuthenticated.Should().BeTrue("the previous user is signed in when the new attempt begins");
        var raisesAfterSignIn = h.SessionRaises.Count;
        var persistsAfterSignIn = h.Cookies.PersistCalls;
        h.Binding.Verifier.Should().BeNull(
            "that login minted a verifier before it asked, as every login does, and dropped it as soon as "
            + "the answer said no challenge was owed");

        h.State.Begin(ChallengeToken, [TwoFactorChallengeState.TotpMethod]);
        var mintedForTheSecondAttempt = h.Binding.Mint();
        h.Binding.Verifier.Should().Be(
            mintedForTheSecondAttempt,
            "the arrangement must actually hold a verifier, or the cancel below clears nothing and the "
            + "assertion on it proves nothing");
        h.Sut.Initialize();

        await h.Sut.CancelCommand.ExecuteAsync(null);

        h.Navigator.LastRoute.Should().Be("login");
        h.State.IsPending.Should().BeFalse();
        h.Binding.Verifier.Should().BeNull("the abandoned challenge's own state is what a cancel clears");

        h.Session.IsAuthenticated.Should().BeTrue(
            "abandoning somebody else's half-finished sign-in is not a sign-out of the session that already exists");
        h.Session.CurrentUser!.UserName.Should().Be("alex");
        h.Cookies.ClearCalls.Should().Be(0, "the previous user's persisted rv_session must survive intact");
        h.Cookies.HasPersistedCookie.Should().BeTrue();
        h.Cookies.PersistCalls.Should().Be(persistsAfterSignIn, "and nothing may be rewritten either");
        h.SessionRaises.Should().HaveCount(
            raisesAfterSignIn,
            "not one further raise: the authoritative-teardown provenance is what fans the destructive scrub out "
            + "over the signed-in user's external surfaces, and a cancel has nothing to tear down");
    }

    [Fact]
    public async Task Cancelling_a_spent_challenge_still_returns_to_sign_in()
    {
        var h = BuildRejecting(401, "challenge_expired");
        await h.Sut.SubmitCommand.ExecuteAsync(null);
        h.Navigator.LastRoute.Should().BeNull("the expiry itself does not navigate");

        await h.Sut.CancelCommand.ExecuteAsync(null);

        h.Navigator.LastRoute.Should().Be("login");
        h.State.IsPending.Should().BeFalse();
        h.Binding.Verifier.Should().BeNull("MarkSpent already dropped it; the cancel drops it again, harmlessly");
        h.Session.IsAuthenticated.Should().BeFalse();
        h.Cookies.PersistCalls.Should().Be(0, "a rejected challenge never established a session to persist");
        h.Cookies.ClearCalls.Should().Be(0, "and there is none to purge either");
        h.SessionRaises.Should().BeEmpty();
    }

    [Fact]
    public async Task Cancelling_mid_flight_still_lands_on_home_because_the_sign_in_really_did_happen()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var h = Build([TwoFactorChallengeState.TotpMethod]);
        h.Api.VerifyTwoFactorHandler = async (_, _, _) =>
        {
            await release.Task;
            return new Reeve.Contracts.LoginClientResponse(false, false, null, TestData.DefaultUser, null);
        };
        h.Sut.Initialize();
        h.Sut.TotpCode = "123456";
        var verify = h.Sut.SubmitCommand.ExecuteAsync(null);

        await h.Sut.CancelCommand.ExecuteAsync(null);
        release.SetResult();
        await verify;

        h.Navigator.LastRoute.Should().Be(
            "home",
            "the session is real and already persisted, so Home is where this user IS — the host applies that "
            + "state from the raise regardless, and a screen that drove to login instead would only add a flash "
            + "of a form nobody can use");
        h.State.IsPending.Should().BeFalse();
        h.Binding.Verifier.Should().BeNull(
            "cleared by the cancel. The in-flight request was built — verifier and all — before the await, so "
            + "clearing mid-flight cannot and must not unbind it; the server still decides on the code the user "
            + "actually submitted");

        h.Session.IsAuthenticated.Should().BeTrue(
            "the second factor really was verified server-side before the cancel; the session stays and the next "
            + "cold start rehydrates it, exactly as it would for any other sign-in");
        h.Cookies.HasPersistedCookie.Should().BeTrue();
    }

    [Fact]
    public async Task Cancelling_mid_flight_still_pays_a_rotation_the_verified_answer_demanded()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var h = Build([TwoFactorChallengeState.TotpMethod]);
        h.Api.VerifyTwoFactorHandler = async (_, _, _) =>
        {
            await release.Task;
            return new Reeve.Contracts.LoginClientResponse(false, false, null, BootstrapUser, null);
        };
        h.Sut.Initialize();
        h.Sut.TotpCode = "123456";
        var verify = h.Sut.SubmitCommand.ExecuteAsync(null);

        await h.Sut.CancelCommand.ExecuteAsync(null);
        release.SetResult();
        await verify;

        h.Session.IsAuthenticated.Should().BeTrue("the code was verified before the cancel was tapped");
        h.Navigator.LastRoute.Should().Be(
            "change-password",
            "a session exists and the account still owes a rotation; leaving the user on Home with it unpaid is "
            + "exactly the hole enrolling in a second factor is supposed to close");
        h.BootstrapFlow.IsPending.Should().BeTrue(
            "the change-password screen refuses to submit unless the flow was opened before the hand-over");
    }

    [Fact]
    public async Task A_cancel_still_navigating_when_the_answer_lands_does_not_rest_on_the_sign_in_form()
    {
        var verifyReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseVerify = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loginNavigationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLoginNavigation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var h = Build([TwoFactorChallengeState.TotpMethod]);
        h.Api.VerifyTwoFactorHandler = async (_, _, _) =>
        {
            verifyReached.TrySetResult();
            await releaseVerify.Task;
            return new Reeve.Contracts.LoginClientResponse(false, false, null, TestData.DefaultUser, null);
        };
        h.Navigator.BeforeLoginNavigation = async () =>
        {
            loginNavigationStarted.TrySetResult();
            await releaseLoginNavigation.Task;
        };

        h.Sut.Initialize();
        h.Sut.TotpCode = "123456";

        var verify = h.Sut.SubmitCommand.ExecuteAsync(null);
        await verifyReached.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var cancel = h.Sut.CancelCommand.ExecuteAsync(null);

        await Task.WhenAny(loginNavigationStarted.Task, cancel).WaitAsync(TimeSpan.FromSeconds(10));

        releaseVerify.SetResult();
        await verify.WaitAsync(TimeSpan.FromSeconds(10));

        releaseLoginNavigation.SetResult();
        await cancel.WaitAsync(TimeSpan.FromSeconds(10));

        h.Session.IsAuthenticated.Should().BeTrue(
            "the server verified the code and SessionService persisted rv_session before either navigation "
            + "resolved — this is the live session the sign-in form would be sitting over");
        h.Cookies.HasPersistedCookie.Should().BeTrue();

        h.Navigator.LastRoute.Should().Be(
            "home",
            "whatever the tap order was, the app must not come to REST on a sign-in screen while a session is "
            + "live: the cookie exists whatever the client believes, and Home is where this user actually is");
        h.Navigator.LoginNavigations.Should().Be(
            0,
            "and not by winning a second race either — the sign-in form must never be driven to once an answer "
            + "that could establish a session is outstanding, or the user sees a flash of a form nobody can use");
    }

    [Fact]
    public async Task A_cancel_deferred_past_a_rejection_still_returns_to_sign_in()
    {
        var verifyReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseVerify = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var h = Build([TwoFactorChallengeState.TotpMethod]);
        h.Api.VerifyTwoFactorHandler = async (_, _, _) =>
        {
            verifyReached.TrySetResult();
            await releaseVerify.Task;
            throw new ApiException(401, "wrong_code");
        };
        h.Sut.Initialize();
        h.Sut.TotpCode = "123456";

        var verify = h.Sut.SubmitCommand.ExecuteAsync(null);
        await verifyReached.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var cancel = h.Sut.CancelCommand.ExecuteAsync(null);
        releaseVerify.SetResult();
        await verify.WaitAsync(TimeSpan.FromSeconds(10));
        await cancel.WaitAsync(TimeSpan.FromSeconds(10));

        h.Navigator.LastRoute.Should().Be(
            "login",
            "the answer established nothing, so there is no session for the invariant to protect and the tap the "
            + "user actually made is the whole story");
        h.Session.IsAuthenticated.Should().BeFalse("a rejected code signs nobody in");
        h.Cookies.PersistCalls.Should().Be(0);
        h.State.IsPending.Should().BeFalse();
        h.Binding.Verifier.Should().BeNull();
    }

    [Fact]
    public async Task A_cancel_deferred_past_the_bootstrap_shape_still_returns_to_sign_in()
    {
        var verifyReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseVerify = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var h = Build([TwoFactorChallengeState.TotpMethod]);
        h.Api.VerifyTwoFactorHandler = async (_, _, _) =>
        {
            verifyReached.TrySetResult();
            await releaseVerify.Task;
            return new Reeve.Contracts.LoginClientResponse(true, false, null, null, null);
        };
        h.Sut.Initialize();
        h.Sut.TotpCode = "123456";

        var verify = h.Sut.SubmitCommand.ExecuteAsync(null);
        await verifyReached.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var cancel = h.Sut.CancelCommand.ExecuteAsync(null);
        releaseVerify.SetResult();
        await verify.WaitAsync(TimeSpan.FromSeconds(10));
        await cancel.WaitAsync(TimeSpan.FromSeconds(10));

        h.Navigator.LastRoute.Should().Be("login");
        h.BootstrapFlow.IsPending.Should().BeFalse(
            "no rotation flow is opened behind a screen the user has left, and none is owed by a session that "
            + "was never established");
        h.Session.IsAuthenticated.Should().BeFalse();
        h.Cookies.PersistCalls.Should().Be(0);
    }

    [Fact]
    public async Task A_cancel_that_beats_the_request_out_of_the_door_cancels_and_signs_nobody_in()
    {
        var h = Build([TwoFactorChallengeState.TotpMethod]);
        var sent = 0;
        h.Api.VerifyTwoFactorHandler = (_, _, _) =>
        {
            sent++;
            return Task.FromResult(
                new Reeve.Contracts.LoginClientResponse(false, false, null, TestData.DefaultUser, null));
        };
        h.Sut.Initialize();
        h.Sut.TotpCode = "123456";

        await h.Sut.CancelCommand.ExecuteAsync(null);

        h.Navigator.LastRoute.Should().Be("login", "nothing was in flight, so this cancel navigates immediately");
        h.Navigator.LoginNavigations.Should().Be(1);

        await h.Sut.SubmitCommand.ExecuteAsync(null);

        sent.Should().Be(0, "the challenge the cancel abandoned must not still be submittable");
        h.Session.IsAuthenticated.Should().BeFalse();
        h.Cookies.PersistCalls.Should().Be(0);
        h.Navigator.LastRoute.Should().Be("login", "and nothing may drive off the sign-in screen it chose");
    }
}
