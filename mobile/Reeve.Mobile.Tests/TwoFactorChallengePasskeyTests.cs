using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Navigation;
using Reeve.Mobile.Core.Services;
using Reeve.Mobile.Core.ViewModels;

namespace Reeve.Mobile.Tests;

public sealed class TwoFactorChallengePasskeyTests
{
    private const string ChallengeToken = "challenge-token-abc123";

    private sealed record Harness(
        TwoFactorChallengeViewModel Sut,
        FakeSessionService Session,
        FakePasskeyAuthenticator Authenticator,
        FakeNavigator Navigator,
        TwoFactorChallengeState State,
        ChallengeBinding Binding,
        FakeBootstrapPasswordFlowState BootstrapFlow);

    private static Harness Build(params string[] methods)
    {
        var session = new FakeSessionService
        {
            BeginPasskeyHandler = (token, _) =>
                Task.FromResult(new WebAuthnBeginAssertionResponse(token, "{\"challenge\":\"AAAA\"}")),
            CompletePasskeyHandler = (_, _, _) =>
                Task.FromResult(new LoginClientResponse(false, false, null, TestData.DefaultUser, null)),
        };
        var authenticator = new FakePasskeyAuthenticator();
        var navigator = new FakeNavigator();
        var state = new TwoFactorChallengeState();
        var binding = new ChallengeBinding();
        var bootstrapFlow = new FakeBootstrapPasswordFlowState();

        state.Begin(
            ChallengeToken,
            methods.Length > 0
                ? methods
                : [TwoFactorChallengeState.TotpMethod, TwoFactorChallengeState.WebAuthnMethod]);

        binding.Mint();

        var sut = new TwoFactorChallengeViewModel(
            session,
            navigator,
            state,
            binding,
            bootstrapFlow,
            new PasskeyLoginCoordinator(session, authenticator));

        return new Harness(sut, session, authenticator, navigator, state, binding, bootstrapFlow);
    }

    [Fact]
    public void A_passkey_is_offered_when_the_server_listed_one()
    {
        var h = Build(TwoFactorChallengeState.TotpMethod, TwoFactorChallengeState.WebAuthnMethod);

        h.Sut.Initialize();

        h.Sut.CanUsePasskey.Should().BeTrue();
        h.Sut.ShowsCodeEntry.Should().BeTrue("the authenticator app is still on offer alongside it");
    }

    [Fact]
    public void A_passkey_only_account_is_no_longer_a_dead_end()
    {
        var h = Build(TwoFactorChallengeState.WebAuthnMethod);

        h.Sut.Initialize();

        h.Sut.IsSpent.Should().BeFalse();
        h.Sut.CanUsePasskey.Should().BeTrue();
        h.Sut.ShowsCodeEntry.Should().BeFalse("there is no code to type for this account");
        h.Sut.ErrorMessage.Should().BeEmpty();
        h.State.IsPending.Should().BeTrue("the challenge is completable now, so nothing may consume it on entry");
        h.Binding.Verifier.Should().NotBeNull(
            "the verifier authorises the assertion the user is about to make; dropping it on entry would 401 it");
    }

    [Fact]
    public void A_passkey_is_not_offered_when_the_server_listed_none()
    {
        var h = Build(TwoFactorChallengeState.TotpMethod, TwoFactorChallengeState.BackupCodeMethod);

        h.Sut.Initialize();

        h.Sut.CanUsePasskey.Should().BeFalse();
    }

    [Fact]
    public void A_method_this_app_has_never_heard_of_still_ends_the_challenge_honestly()
    {
        var h = Build("sms");

        h.Sut.Initialize();

        h.Sut.IsSpent.Should().BeTrue();
        h.Sut.CanUsePasskey.Should().BeFalse();
        h.Sut.ShowsCodeEntry.Should().BeFalse();
        h.Sut.ErrorMessage.Should().Be(TwoFactorChallengeViewModel.UnsupportedMethodMessage);
        h.State.IsPending.Should().BeFalse("a challenge this screen cannot finish is not left parked behind it");
    }

    [Fact]
    public async Task A_completed_assertion_lands_on_home_and_drops_the_parked_challenge()
    {
        var h = Build(TwoFactorChallengeState.WebAuthnMethod);
        h.Sut.Initialize();

        await h.Sut.UsePasskeyCommand.ExecuteAsync(null);

        h.Navigator.LastRoute.Should().Be("home");
        h.State.IsPending.Should().BeFalse("a consumed challenge must not be left parked behind the screen");
        h.Sut.ErrorMessage.Should().BeEmpty();
        h.Sut.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task A_verified_assertion_that_still_owes_a_rotation_opens_the_password_flow_and_hands_over()
    {
        var h = Build(TwoFactorChallengeState.WebAuthnMethod);
        h.Session.CompletePasskeyHandler = (_, _, _) =>
            Task.FromResult(new LoginClientResponse(true, false, null, null, null));
        h.Sut.Initialize();

        await h.Sut.UsePasskeyCommand.ExecuteAsync(null);

        h.Navigator.LastRoute.Should().Be("change-password");
        h.BootstrapFlow.IsPending.Should().BeTrue(
            "ChangePasswordViewModel.SubmitAsync refuses to send anything while the flow is closed, so handing over "
            + "without opening it swaps one dead end for another");
        h.BootstrapFlow.CurrentPassword.Should().BeEmpty(
            "this screen never had the password — the login form cleared it before pushing this modal");
        h.Sut.IsSpent.Should().BeTrue("the server answered, so the challenge is consumed");
        h.Sut.ErrorMessage.Should().BeEmpty("the assertion was correct; nothing failed here");
        h.State.IsPending.Should().BeFalse();
    }

    [Fact]
    public async Task Dismissing_the_system_sheet_says_nothing_and_keeps_the_method_on_offer()
    {
        var h = Build(TwoFactorChallengeState.TotpMethod, TwoFactorChallengeState.WebAuthnMethod);
        h.Authenticator.AssertionHandler = (_, _) =>
            Task.FromResult(new PasskeyResult(PasskeyOutcome.Cancelled, null, null));
        h.Sut.Initialize();

        await h.Sut.UsePasskeyCommand.ExecuteAsync(null);

        h.Sut.ErrorMessage.Should().BeEmpty("the user just closed the sheet themselves; reading it back is noise");
        h.Sut.CanUsePasskey.Should().BeTrue("a cancellation says nothing about whether this phone CAN do passkeys");
        h.Navigator.LastRoute.Should().BeNull();
        h.State.IsPending.Should().BeTrue();
    }

    [Fact]
    public async Task An_unavailable_platform_withdraws_the_passkey_and_leaves_the_authenticator_code_usable()
    {
        var h = Build(TwoFactorChallengeState.TotpMethod, TwoFactorChallengeState.WebAuthnMethod);
        h.Authenticator.IsSupported = false;
        h.Sut.Initialize();

        await h.Sut.UsePasskeyCommand.ExecuteAsync(null);

        h.Sut.CanUsePasskey.Should().BeFalse(
            "leaving a method on offer that this phone cannot complete is exactly the dead end to avoid");
        h.Sut.ErrorMessage.Should().Be(PasskeyErrorCopy.Unavailable);
        h.Sut.IsSpent.Should().BeFalse();
        h.Sut.ShowsCodeEntry.Should().BeTrue("the authenticator-app code is still the way in");
        h.State.IsPending.Should().BeTrue("the parent challenge was never touched");
    }

    [Fact]
    public async Task An_unavailable_platform_on_a_passkey_only_account_ends_the_challenge_honestly()
    {
        var h = Build(TwoFactorChallengeState.WebAuthnMethod);
        h.Authenticator.IsSupported = false;
        h.Sut.Initialize();

        await h.Sut.UsePasskeyCommand.ExecuteAsync(null);

        h.Sut.CanUsePasskey.Should().BeFalse();
        h.Sut.ShowsCodeEntry.Should().BeFalse();
        h.Sut.IsSpent.Should().BeTrue();
        h.Sut.ErrorMessage.Should().Be(TwoFactorChallengeViewModel.UnsupportedMethodMessage);
    }

    [Fact]
    public async Task A_host_that_never_enabled_webauthn_withdraws_the_method_rather_than_blaming_the_phone()
    {
        var h = Build(TwoFactorChallengeState.TotpMethod, TwoFactorChallengeState.WebAuthnMethod);
        h.Session.BeginPasskeyHandler = (_, _) => throw new ApiException(503, "webauthn_not_configured");
        h.Sut.Initialize();

        await h.Sut.UsePasskeyCommand.ExecuteAsync(null);

        h.Sut.CanUsePasskey.Should().BeFalse();
        h.Sut.ShowsCodeEntry.Should().BeTrue();
        h.Sut.IsSpent.Should().BeFalse();
        h.State.IsPending.Should().BeTrue();
    }

    [Fact]
    public async Task A_rate_limited_challenge_is_spent()
    {
        var h = Build(TwoFactorChallengeState.TotpMethod, TwoFactorChallengeState.WebAuthnMethod);
        h.Session.CompletePasskeyHandler = (_, _, _) => throw new ApiException(429, "rate_limited");
        h.Sut.Initialize();

        await h.Sut.UsePasskeyCommand.ExecuteAsync(null);

        h.Sut.IsSpent.Should().BeTrue("the server consumed the challenge; nothing can be retried against it");
        h.Sut.ErrorMessage.Should().Be(TwoFactorChallengeViewModel.RateLimitedMessage);
        h.State.IsPending.Should().BeFalse();
        h.Binding.Verifier.Should().BeNull("the token and the verifier are dropped together");
    }

    [Fact]
    public async Task The_webauthn_doors_own_spelling_of_a_dead_challenge_is_spent_too()
    {
        var h = Build(TwoFactorChallengeState.TotpMethod, TwoFactorChallengeState.WebAuthnMethod);
        h.Session.CompletePasskeyHandler = (_, _, _) => throw new ApiException(401, "expired_challenge");
        h.Sut.Initialize();

        await h.Sut.UsePasskeyCommand.ExecuteAsync(null);

        h.Sut.IsSpent.Should().BeTrue();
        h.Sut.ErrorMessage.Should().Be(TwoFactorChallengeViewModel.ExpiredMessage);
    }

    [Fact]
    public async Task An_unlisted_app_signature_gets_the_specific_copy_not_the_generic_one()
    {
        var h = Build(TwoFactorChallengeState.TotpMethod, TwoFactorChallengeState.WebAuthnMethod);
        h.Session.CompletePasskeyHandler = (_, _, _) => throw new ApiException(401, "origin_not_allowed");
        h.Sut.Initialize();

        await h.Sut.UsePasskeyCommand.ExecuteAsync(null);

        h.Sut.ErrorMessage.Should().Be(PasskeyErrorCopy.OriginNotAllowed);
        h.Sut.ErrorMessage.Should().NotBe(
            PasskeyErrorCopy.Generic,
            "the Debug and Release builds are signed differently, so this is the error a developer meets first — "
            + "'try again' would send them round the loop forever");
        h.Sut.CanUsePasskey.Should().BeTrue("the method is still on offer; it is the SERVER's allow-list that is wrong");
        h.Sut.IsSpent.Should().BeFalse();
    }

    [Fact]
    public async Task A_server_that_could_not_be_reached_at_all_says_so_and_keeps_the_challenge()
    {
        var h = Build(TwoFactorChallengeState.TotpMethod, TwoFactorChallengeState.WebAuthnMethod);
        h.Session.BeginPasskeyHandler = (_, _) => throw new HttpRequestException("dns");
        h.Sut.Initialize();

        await h.Sut.UsePasskeyCommand.ExecuteAsync(null);

        h.Sut.ErrorMessage.Should().Be(TwoFactorChallengeViewModel.UnreachableMessage);
        h.Sut.IsSpent.Should().BeFalse("we never asked, so nothing said the challenge is gone");
        h.Sut.IsBusy.Should().BeFalse("a throw must not leave the screen wedged in its busy state");
        h.State.IsPending.Should().BeTrue();
        h.Sut.CanUsePasskey.Should().BeTrue("a dropped connection says nothing about what this phone can do");
    }

    [Fact]
    public async Task A_second_tap_while_an_assertion_is_in_flight_does_not_start_a_second_one()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var h = Build(TwoFactorChallengeState.WebAuthnMethod);
        h.Authenticator.AssertionHandler = async (_, _) =>
        {
            await release.Task;
            return new PasskeyResult(PasskeyOutcome.Success, "{\"id\":\"assertion\"}", null);
        };
        h.Sut.Initialize();

        var first = h.Sut.UsePasskeyCommand.ExecuteAsync(null);
        h.Sut.IsBusy.Should().BeTrue("the screen must show the request is in flight");
        await h.Sut.UsePasskeyCommand.ExecuteAsync(null);

        h.Authenticator.AssertionCalls.Should().Be(1, "two system sheets for one tap-and-a-half is a mess to get out of");

        release.SetResult();
        await first;
        h.Sut.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task A_cancel_arriving_mid_assertion_does_not_strand_the_user_on_a_sign_in_form()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var h = Build(TwoFactorChallengeState.WebAuthnMethod);
        h.Authenticator.AssertionHandler = async (_, _) =>
        {
            await release.Task;
            return new PasskeyResult(PasskeyOutcome.Success, "{\"id\":\"assertion\"}", null);
        };
        h.Sut.Initialize();

        var assertion = h.Sut.UsePasskeyCommand.ExecuteAsync(null);
        await h.Sut.CancelCommand.ExecuteAsync(null);
        release.SetResult();
        await assertion;

        h.Navigator.LastRoute.Should().Be(
            "home",
            "the server verified the assertion and SessionService persisted the session before the cancel could "
            + "land; leaving the user on the sign-in form would be a flash of a form nobody can use, over a live "
            + "session");
        h.Navigator.LoginNavigations.Should().Be(0);
    }

    [Fact]
    public async Task A_cancel_arriving_mid_assertion_is_still_honoured_when_nothing_was_established()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var h = Build(TwoFactorChallengeState.TotpMethod, TwoFactorChallengeState.WebAuthnMethod);
        h.Authenticator.AssertionHandler = async (_, _) =>
        {
            await release.Task;
            return new PasskeyResult(PasskeyOutcome.Failed, null, "authenticator_failed");
        };
        h.Sut.Initialize();

        var assertion = h.Sut.UsePasskeyCommand.ExecuteAsync(null);
        await h.Sut.CancelCommand.ExecuteAsync(null);
        release.SetResult();
        await assertion;

        h.Navigator.LastRoute.Should().Be("login");
    }

    [Fact]
    public async Task A_challenge_the_carrier_no_longer_holds_is_reported_rather_than_sent()
    {
        var h = Build(TwoFactorChallengeState.WebAuthnMethod);
        h.Sut.Initialize();
        h.State.Clear();

        await h.Sut.UsePasskeyCommand.ExecuteAsync(null);

        h.Sut.IsSpent.Should().BeTrue();
        h.Sut.ErrorMessage.Should().Be(TwoFactorChallengeViewModel.MissingChallengeMessage);
        h.Session.BeginPasskeyCalls.Should().Be(0, "there was nothing to sign in against; no round trip is owed");
    }

    [Fact]
    public async Task A_build_with_no_coordinator_wired_offers_nothing_rather_than_a_dead_control()
    {
        var session = new FakeSessionService();
        var navigator = new FakeNavigator();
        var state = new TwoFactorChallengeState();
        state.Begin(ChallengeToken, [TwoFactorChallengeState.TotpMethod, TwoFactorChallengeState.WebAuthnMethod]);
        var sut = new TwoFactorChallengeViewModel(
            session, navigator, state, new ChallengeBinding(), new FakeBootstrapPasswordFlowState());

        sut.Initialize();
        await sut.UsePasskeyCommand.ExecuteAsync(null);

        sut.CanUsePasskey.Should().BeFalse();
        sut.ErrorMessage.Should().BeEmpty("nothing happened, and nothing should claim to have");
        navigator.LastRoute.Should().BeNull();
        session.BeginPasskeyCalls.Should().Be(0);
    }
}
